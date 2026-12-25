
using System.Drawing;

namespace PddP014Capture;

internal sealed record VisibleCustomerRow(Rectangle Bounds, string? TimeLabel, Rectangle? Badge, int? BadgeCount, string Basis);

internal sealed record CustomerPaneLayout(Rectangle Region, int DividerX, int HeaderStart, int RowsTop,
    string Basis, IReadOnlyList<VisibleCustomerRow> VisibleRows)
{
    private const double QueueThreshold = 0.74;

    internal sealed record QueueRow(int Y, int Hits, int Samples, int GrayHits, double Score)
    {
        public QueueEdge? Edge { get; init; }
    }

    internal sealed record EdgeSupport(int Hits, double Score, double MinimumSectionSupport, int LongestGap);
    internal sealed record QueueEdge(EdgeSupport Strong, EdgeSupport LowContrast, int? LowContrastDrop,
        int LegacyHits, string? QualifiedAs);
    internal sealed record QueueSearch(string Reason, int PreviousStartY, int PreviousEndY,
        bool SelectedOutsidePreviousRange, IReadOnlyList<int> CandidateYs, IReadOnlyList<QueueRow> OutsideRows)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public TodoQueueEvidence? Todo { get; init; }
    }

    internal sealed record TodoQueueCandidate(int Y, string Reason);
    internal sealed record TodoQueueEvidence(string Reason, Rectangle? Filter, IReadOnlyList<Rectangle> BuyerTitles,
        IReadOnlyList<TodoQueueCandidate> Candidates, int? SelectedY);

    internal sealed record QueueBoundaryEvidence(string FrameSha256, int Width, int Height, int Dpi,
        Rectangle? CropBounds, int? LeftDivider, int? RightDivider, int? TabTop, int? TabBottom,
        int? SearchStartY, int? SearchEndY, int? SampleStartX, int? SampleEndX, int SampleStepX,
        int CompareDy, double Threshold, IReadOnlyList<QueueRow> Rows, QueueRow? Best, QueueRow? Selected,
        string Result)
    {
        public QueueSearch? Search { get; init; }
    }

    internal static Action<Bitmap, QueueBoundaryEvidence>? QueueBoundaryObserver { get; set; }

    public int StructuralRows => VisibleRows.Count;

    public static CustomerPaneLayout Locate(Bitmap frame, int dpi)
    {
        int P(int value) => ListenerVision.Scale(value, dpi);
        var observer = QueueBoundaryObserver;
        int? searchStart = null;
        int? searchEnd = null;
        QueueSearch? search = null;

        var left = FindDivider(P(42), P(64));
        if (left < 0)
        {
            Report("layout_customer_left_divider_missing");
            throw new InvalidOperationException("layout_customer_left_divider_missing");
        }
        var right = FindDivider(left + P(275), left + P(357));
        if (right < 0)
        {
            Report("layout_customer_chat_divider_missing", left);
            throw new InvalidOperationException("layout_customer_chat_divider_missing");
        }

        var innerLeft = left + P(13);
        var innerRight = right - P(20);
        var bands = new List<(int Y, int X1, int X2)>();
        for (var y = P(147); y <= P(202); y++)
        {
            var blueXs = Enumerable.Range(innerLeft, innerRight - innerLeft + 1)
                .Where(x => IsSelectedOutline(frame.GetPixel(x, y))).ToArray();
            if (blueXs.Length >= P(57) && blueXs[^1] - blueXs[0] <= P(132) &&
                blueXs.Length >= (blueXs[^1] - blueXs[0] + 1) * 0.72 &&
                TabOutlineSupport(y) >= 0.65)
                bands.Add((y, blueXs[0], blueXs[^1]));
        }

        var found = false;
        var top = 0;
        var bottom = 0;
        var tabLeft = 0;
        var tabRight = 0;
        foreach (var start in bands)
        {
            var end = bands.FirstOrDefault(candidate => candidate.Y - start.Y >= P(26) &&
                candidate.Y - start.Y <= P(37) && Math.Abs(candidate.X1 - start.X1) <= P(4) &&
                Math.Abs(candidate.X2 - start.X2) <= P(4));
            if (end == default)
                continue;
            top = start.Y;
            bottom = end.Y;
            tabLeft = start.X1;
            tabRight = start.X2;
            found = true;
            break;
        }
        if (!found)
        {
            Report("layout_customer_tab_structure_unconfirmed", left, right);
            throw new InvalidOperationException("layout_customer_tab_structure_unconfirmed");
        }

        var tabHeight = bottom - top;
        var paneWidth = right - left;
        var context = P(4);
        // Clear the toolbar below the selected tab and stop before deeper list-row separators.
        var firstY = bottom + (7 * tabHeight + 3) / 4;
        var lastY = Math.Min(bottom + Math.Min(4 * tabHeight, 2 * paneWidth / 5), frame.Height - context - 1);
        searchStart = firstY;
        searchEnd = lastY;
        var sampleStart = left + P(7);
        var sampleEnd = right - P(13);
        var rows = Scan(firstY, lastY);
        var candidates = rows.Where(IsQualified).ToArray();
        var previousStart = bottom + P(79);
        var previousEnd = previousStart + P(39) - 1;
        var outside = candidates.Length == 0
            ? Scan(lastY + 1, Math.Min(lastY + tabHeight / 2, frame.Height - context - 1))
            : [];
        var todo = candidates.Length != 0 && IsTodoTab(frame, left, right, top, bottom, tabLeft, tabRight, dpi)
            ? CheckTodoQueue(frame, left, right, bottom, lastY, candidates, dpi)
            : null;
        var queue = todo is null
            ? (candidates.Length == 1 ? candidates[0] : null)
            : candidates.SingleOrDefault(candidate => candidate.Y == todo.SelectedY);
        var outsidePrevious = queue is not null && (queue.Y < previousStart || queue.Y > previousEnd);
        var reason = todo?.Reason ?? (candidates.Length switch
        {
            > 1 => "multiple_qualified_edges",
            0 when outside.Any(IsQualified) => "edge_below_geometric_search",
            0 when rows.Any(row => row.Edge!.LowContrast.Score >= QueueThreshold) => "low_contrast_support_insufficient",
            0 => "no_reliable_edge",
            _ => queue!.Edge!.QualifiedAs!
        });
        search = new QueueSearch(reason, previousStart, previousEnd, outsidePrevious,
            candidates.Select(candidate => candidate.Y).ToArray(), outside) { Todo = todo };
        if (queue is null)
        {
            var result = reason switch
            {
                "multiple_qualified_edges" or "todo_buyer_titles_ambiguous" or "todo_entry_candidates_ambiguous"
                    => "layout_customer_queue_boundary_ambiguous",
                _ when todo is not null => "layout_customer_queue_boundary_todo_unconfirmed",
                "edge_below_geometric_search" => "layout_customer_queue_boundary_outside_search",
                _ => "layout_customer_queue_boundary_missing"
            };
            Report(result, left, right, top, bottom, rows);
            throw new InvalidOperationException(result);
        }

        var scene = Rectangle.FromLTRB(left + 1, top - P(54), right, frame.Height - P(30));
        if (scene.Bottom <= queue.Y + P(45))
        {
            Report("layout_customer_queue_height_insufficient", left, right, top, bottom, rows, queue);
            throw new InvalidOperationException("layout_customer_queue_height_insufficient");
        }
        Report("accepted", left, right, top, bottom, rows, queue);
        return new CustomerPaneLayout(scene, right, top, queue.Y + 1, "workbench_sidebar_structure", []);

        QueueRow[] Scan(int first, int last) => Enumerable.Range(first, Math.Max(0, last - first + 1))
            .Select(y => MeasureQueueEdge(frame, y, sampleStart, sampleEnd, P(3), P(2), context)).ToArray();

        static bool IsQualified(QueueRow row) => row.Edge?.QualifiedAs is not null;

        void Report(string result, int? leftX = null, int? rightX = null, int? tabTop = null,
            int? tabBottom = null, IReadOnlyList<QueueRow>? samples = null, QueueRow? selected = null)
        {
            if (observer is null)
                return;

            // Retain the three-pixel neighborhoods needed to replay the accepted vertical dividers.
            var fullFrame = new Rectangle(Point.Empty, frame.Size);
            Rectangle? crop = rightX is { } divider ? Rectangle.Intersect(fullFrame,
                Rectangle.FromLTRB(P(42) - P(3), P(109), divider + P(3) + 1, frame.Height - P(30))) : null;
            var best = samples?.OrderByDescending(row => row.Score).ThenBy(row => row.Y).FirstOrDefault();
            try
            {
                observer(frame, new QueueBoundaryEvidence(MessageEvidence.Pixels(frame, fullFrame),
                    frame.Width, frame.Height, dpi, crop, leftX, rightX, tabTop, tabBottom,
                    searchStart, searchEnd, leftX + P(7), rightX - P(13), P(3), P(2), QueueThreshold,
                    samples ?? [], best, selected, result) { Search = search });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning("Queue boundary diagnostic failed: {0}", ex.Message);
            }
        }

        int FindDivider(int start, int end)
        {
            var best = -1;
            var score = 0.80;
            for (var x = start; x <= end; x++)
            {
                var fraction = Support(P(109), P(259), P(2), y =>
                {
                    var line = frame.GetPixel(x, y);
                    return IsStroke(line) && frame.GetPixel(x - P(3), y).R - line.R >= 9 &&
                        frame.GetPixel(x + P(3), y).R - line.R >= 9;
                });
                if (fraction > score)
                {
                    score = fraction;
                    best = x;
                }
            }
            return best;
        }

        double TabOutlineSupport(int y) =>
            Support(innerLeft + P(3), innerRight - P(3), P(2),
                x => IsStroke(frame.GetPixel(x, y)) || IsSelectedOutline(frame.GetPixel(x, y)));
    }

    private static bool IsTodoTab(Bitmap frame, int left, int right, int top, int bottom, int tabLeft, int tabRight, int dpi)
    {
        int P(int value) => ListenerVision.Scale(value, dpi);
        // The known strip has two inactive tabs before the selected, rightmost tab.
        var tabWidth = tabRight - tabLeft + 1;
        var stripStart = tabLeft - 2 * tabWidth;
        if (stripStart - left < P(8) || stripStart - left > P(24) || right - tabRight < P(12) || right - tabRight > P(31))
            return false;

        foreach (var start in new[] { stripStart, stripStart + tabWidth })
        {
            if (Support(start + P(5), start + tabWidth - P(5), P(2),
                    x => IsStroke(frame.GetPixel(x, top)) && IsStroke(frame.GetPixel(x, bottom))) < 0.85)
                return false;
            if (!Enumerable.Range(start - P(3), 2 * P(3) + 1).Any(x =>
                    Support(top + P(5), bottom - P(5), P(2), y => IsStroke(frame.GetPixel(x, y)) &&
                        frame.GetPixel(x - P(3), y).R - frame.GetPixel(x, y).R >= 9 &&
                        frame.GetPixel(x + P(3), y).R - frame.GetPixel(x, y).R >= 9) >= 0.85))
                return false;
        }
        return true;
    }

    private static TodoQueueEvidence CheckTodoQueue(Bitmap frame, int left, int right, int tabBottom, int searchEnd,
        IReadOnlyList<QueueRow> candidates, int dpi)
    {
        int P(int value) => ListenerVision.Scale(value, dpi);
        var filters = FindTodoFilters(frame, left, tabBottom, dpi);
        if (filters.Length != 1)
            return Unsupported(filters.Length == 0 ? "todo_filter_unconfirmed" : "todo_filters_ambiguous", null, []);

        var filter = filters[0];
        var titleLimit = Math.Min(frame.Height, searchEnd + P(48));
        var buyerTitles = PixelBands(filter.Bottom, titleLimit, y => Light(frame.GetPixel(left + P(3), y)) &&
            Support(left + P(94), right - P(10), P(3), x => Light(frame.GetPixel(x, y))) >= 0.92)
            .Where(band => band.From > filter.Bottom && band.To < titleLimit && band.To - band.From >= P(29) &&
                band.To - band.From <= P(44) && IsBuyerTitle(band.From, band.To))
            .Select(band => Rectangle.FromLTRB(left + 1, band.From, right, band.To)).ToArray();
        if (buyerTitles.Length != 1)
            return Unsupported(buyerTitles.Length == 0 ? "todo_buyer_title_unconfirmed" : "todo_buyer_titles_ambiguous", filter, buyerTitles);

        var title = buyerTitles[0];
        // Visible card content above the title means it may be a later group, not the queue entrance.
        if (Enumerable.Range(filter.Bottom, title.Top - filter.Bottom).Any(y =>
                Support(left + P(4), right - P(6), P(2), x =>
                {
                    var pixel = frame.GetPixel(x, y);
                    return pixel.R >= 232 && Math.Abs(pixel.R - pixel.G) <= 3 && Math.Abs(pixel.R - pixel.B) <= 3;
                }) < 0.96))
            return Unsupported("todo_content_before_buyer_title", filter, buyerTitles);

        var eligible = candidates.Where(edge => edge.Y >= filter.Bottom && edge.Y < title.Top).ToArray();
        var selected = eligible.Length == 1 ? eligible[0].Y : (int?)null;
        var reasons = candidates.Select(edge => new TodoQueueCandidate(edge.Y, edge.Y < filter.Bottom ? "before_filter_end" :
            edge.Y >= title.Top ? "at_or_below_first_buyer_title" : selected is not null ? "unique_between_filter_and_first_buyer_title" :
            "competing_between_filter_and_first_buyer_title")).ToArray();
        var reason = eligible.Length switch
        {
            1 => "todo_unique_queue_entry",
            0 => "todo_no_entry_before_buyer_title",
            _ => "todo_entry_candidates_ambiguous"
        };
        return new TodoQueueEvidence(reason, filter, buyerTitles, reasons, selected);

        TodoQueueEvidence Unsupported(string reason, Rectangle? control, Rectangle[] titles) =>
            new(reason, control, titles, candidates.Select(edge => new TodoQueueCandidate(edge.Y, reason)).ToArray(), null);

        bool IsBuyerTitle(int first, int end)
        {
            var x = left + P(23);
            var y = (first + end - 1) / 2;
            var radius = P(9);
            if (!Light(frame.GetPixel(x - radius, y - radius)) || !Light(frame.GetPixel(x + radius, y - radius)) ||
                !Light(frame.GetPixel(x - radius, y + radius)) || !Light(frame.GetPixel(x + radius, y + radius)))
                return false;
            var axis = P(7);
            var portrait = new[] { frame.GetPixel(x - axis, y), frame.GetPixel(x + axis, y),
                frame.GetPixel(x, y - axis), frame.GetPixel(x, y + axis) };
            return portrait.Count(pixel => pixel.R < 233) >= 3 && portrait.Max(pixel => pixel.R) - portrait.Min(pixel => pixel.R) >= 24 &&
                Enumerable.Range(y - P(7), P(15)).Count(row => Enumerable.Range(left + P(36), P(40))
                    .Count(col => Ink(frame.GetPixel(col, row))) >= P(3)) >= P(5);
        }
    }

    private static Rectangle[] FindTodoFilters(Bitmap frame, int left, int tabBottom, int dpi)
    {
        int P(int value) => ListenerVision.Scale(value, dpi);
        var end = Math.Min(frame.Height - P(3), tabBottom + P(60));
        var probe = left + P(58);
        var filters = new List<Rectangle>();
        foreach (var (top, bottom) in PixelBands(tabBottom + P(15), end, y => Fill(frame.GetPixel(probe, y))))
        {
            var height = bottom - top;
            if (top > tabBottom + P(44) || bottom == end || height < P(19) || height > P(29))
                continue;
            var coreY = top + P(4);
            var widths = PixelBands(left + P(7), left + P(70), x => Fill(frame.GetPixel(x, coreY)));
            foreach (var (x1, x2) in widths)
            {
                if (x1 - left < P(9) || x1 - left > P(20) || x2 - x1 < P(39) || x2 - x1 > P(56) ||
                    !Light(frame.GetPixel(x1 - P(2), coreY)) || !Light(frame.GetPixel(x2 + P(2), coreY)) ||
                    !Light(frame.GetPixel(probe, top - P(2))) || !Light(frame.GetPixel(probe, bottom + P(1))))
                    continue;
                var centerRows = Enumerable.Range(top + P(4), height - 2 * P(4));
                var textRows = centerRows.Count(y => Enumerable.Range(x1 + P(4), P(26))
                    .Count(x => Ink(frame.GetPixel(x, y))) >= P(3));
                // The right-aligned caret has a wider top and a narrower bottom.
                var arrow = centerRows.Select(y => Enumerable.Range(x2 - P(18), P(13))
                    .Count(x => Ink(frame.GetPixel(x, y)))).ToArray();
                var caret = PixelBands(0, arrow.Length, i => arrow[i] > 0);
                if (textRows >= P(5) && caret is [{ From: var first, To: var last }] &&
                    last - first >= P(3) && last - first <= P(8) && arrow[first] >= P(4) && arrow[last - 1] <= P(3) &&
                    Enumerable.Range(first, last - first - 1).All(i => arrow[i + 1] <= arrow[i]))
                    filters.Add(Rectangle.FromLTRB(x1, top, x2, bottom));
            }
        }
        return filters.ToArray();

        static bool Fill(Color pixel) => pixel.R is >= 234 and <= 248 &&
            Math.Abs(pixel.R - pixel.G) <= 3 && Math.Abs(pixel.R - pixel.B) <= 3;
    }

    private static (int From, int To)[] PixelBands(int first, int end, Func<int, bool> matches)
    {
        var bands = new List<(int From, int To)>();
        var start = -1;
        for (var at = first; at < end; at++)
        {
            if (matches(at))
            {
                if (start < 0)
                    start = at;
            }
            else if (start >= 0)
            {
                bands.Add((start, at));
                start = -1;
            }
        }
        if (start >= 0)
            bands.Add((start, end));
        return bands.ToArray();
    }

    private static bool Light(Color pixel) => Math.Min(pixel.R, Math.Min(pixel.G, pixel.B)) >= 251;
    private static bool Ink(Color pixel) => Math.Max(pixel.R, Math.Max(pixel.G, pixel.B)) <= 205;

    public bool HasRowBoundary(Bitmap frame, int y, int dpi)
    {
        int P(int value) => ListenerVision.Scale(value, dpi);
        if (y <= RowsTop || y + P(2) >= Region.Bottom)
            return false;
        return Support(DividerX - P(111), DividerX - P(71), P(3), x =>
        {
            var line = frame.GetPixel(x, y);
            var above = frame.GetPixel(x, y - P(2));
            var below = frame.GetPixel(x, y + P(2));
            return Math.Abs(above.R - below.R) >= 10 ||
                (above.R - line.R >= 9 && below.R - line.R >= 9);
        }) >= 0.75;
    }

    private static bool IsStroke(Color c) => c.R is >= 185 and <= 240 &&
        Math.Abs(c.R - c.G) <= 8 && Math.Abs(c.R - c.B) <= 8;

    private static bool IsSelectedOutline(Color c) =>
        c.B >= 155 && c.B - c.R >= 58 && c.B - c.G >= 34;

    private static QueueRow MeasureQueueEdge(Bitmap frame, int y, int first, int last, int step, int near, int far)
    {
        const int minimumLowDrop = 3;
        const int strongDrop = 8;
        var samples = (last - first) / step + 1;
        Span<bool> strong = stackalloc bool[samples];
        Span<byte> lowDrops = stackalloc byte[samples];
        Span<int> histogram = stackalloc int[strongDrop];
        histogram.Clear();
        var legacyHits = 0;
        var grayHits = 0;
        for (var i = 0; i < samples; i++)
        {
            var x = first + i * step;
            var pixel = frame.GetPixel(x, y);
            var nearAbove = frame.GetPixel(x, y - near);
            if (IsStroke(pixel))
            {
                grayHits++;
                if (nearAbove.R - pixel.R >= 6)
                    legacyHits++;
            }

            var edge = Luminance(pixel);
            var above = Luminance(frame.GetPixel(x, y - 1));
            var drop = above - edge;
            strong[i] = false;
            lowDrops[i] = 0;
            if (drop < minimumLowDrop)
                continue;

            var upperVariation = Spread(above, Luminance(nearAbove), Luminance(frame.GetPixel(x, y - far)));
            var below = Luminance(frame.GetPixel(x, y + 1));
            var nearBelow = Luminance(frame.GetPixel(x, y + near));
            var farBelow = Luminance(frame.GetPixel(x, y + far));
            var lowerVariation = Spread(below, nearBelow, farBelow);
            var minBelow = Math.Min(below, Math.Min(nearBelow, farBelow));
            if (drop >= strongDrop)
            {
                // A narrow stroke can rebound, while a panel edge can stay on the new background.
                strong[i] = upperVariation <= 3 && lowerVariation <= 3 && minBelow >= edge - 2;
            }
            else if (upperVariation <= 1 && lowerVariation <= 1 && Math.Abs(below - edge) <= 1 &&
                Math.Abs(nearBelow - edge) <= 1 && Math.Abs(farBelow - edge) <= 1)
            {
                lowDrops[i] = (byte)drop;
                histogram[drop]++;
            }
        }

        var lowContrastDrop = minimumLowDrop;
        var lowCount = 0;
        for (var drop = minimumLowDrop; drop < strongDrop; drop++)
        {
            var matches = histogram[drop] + (drop > minimumLowDrop ? histogram[drop - 1] : 0)
                + (drop + 1 < strongDrop ? histogram[drop + 1] : 0);
            if (matches < lowCount || (matches == lowCount && histogram[drop] <= histogram[lowContrastDrop]))
                continue;
            lowCount = matches;
            lowContrastDrop = drop;
        }

        Span<bool> low = stackalloc bool[samples];
        for (var i = 0; i < samples; i++)
            low[i] = lowDrops[i] != 0 && Math.Abs(lowDrops[i] - lowContrastDrop) <= 1;
        var strongSupport = MeasureEdgeSupport(strong);
        var lowSupport = MeasureEdgeSupport(low);
        var strongEdge = strongSupport.Score >= QueueThreshold && strongSupport.MinimumSectionSupport >= QueueThreshold &&
            strongSupport.LongestGap <= Math.Max(1, samples / 12);
        var lowEdge = lowSupport.Score >= 0.94 && lowSupport.MinimumSectionSupport >= 0.90 &&
            lowSupport.LongestGap <= Math.Max(1, samples / 24);
        var qualifiedAs = strongEdge ? "strong_edge" : lowEdge ? "low_contrast_edge" : null;
        var support = strongEdge || (!lowEdge && strongSupport.Hits >= lowSupport.Hits) ? strongSupport : lowSupport;
        return new QueueRow(y, support.Hits, samples, grayHits, support.Score)
        {
            Edge = new QueueEdge(strongSupport, lowSupport, lowCount > 0 ? lowContrastDrop : null, legacyHits, qualifiedAs)
        };

        static int Luminance(Color color) => (54 * color.R + 183 * color.G + 19 * color.B + 128) / 256;
        static int Spread(int a, int b, int c) => Math.Max(a, Math.Max(b, c)) - Math.Min(a, Math.Min(b, c));
    }

    private static EdgeSupport MeasureEdgeSupport(ReadOnlySpan<bool> hits)
    {
        var total = 0;
        var gap = 0;
        var longestGap = 0;
        var minimumSupport = 1.0;
        for (var section = 0; section < 3; section++)
        {
            var first = section * hits.Length / 3;
            var end = (section + 1) * hits.Length / 3;
            var count = 0;
            foreach (var hit in hits[first..end])
            {
                if (hit)
                    count++;
                gap = hit ? 0 : gap + 1;
                longestGap = Math.Max(longestGap, gap);
            }
            total += count;
            minimumSupport = Math.Min(minimumSupport, count / (double)(end - first));
        }
        return new EdgeSupport(total, total / (double)hits.Length, minimumSupport, longestGap);
    }

    internal static QueueRow MeasureQueueRow(Bitmap frame, int y, int first, int last, int step, int compareDy)
    {
        var grayHits = 0;
        var score = Support(first, last, step, x =>
        {
            var line = frame.GetPixel(x, y);
            if (!IsStroke(line))
                return false;
            grayHits++;
            return frame.GetPixel(x, y - compareDy).R - line.R >= 6;
        }, out var hits, out var count);
        return new QueueRow(y, hits, count, grayHits, score);
    }

    private static double Support(int first, int last, int step, Func<int, bool> matches) =>
        Support(first, last, step, matches, out _, out _);

    private static double Support(int first, int last, int step, Func<int, bool> matches, out int hits, out int count)
    {
        hits = 0;
        count = 0;
        for (var at = first; at <= last; at += Math.Max(1, step))
        {
            if (matches(at))
                hits++;
            count++;
        }
        return count == 0 ? 0 : hits / (double)count;
    }
}
