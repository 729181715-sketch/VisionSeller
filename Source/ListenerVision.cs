
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace PddP014Capture;

internal sealed record VisibleWord(string Text, Rectangle Bounds);
internal sealed record VisibleLine(string Text, Rectangle Bounds, IReadOnlyList<VisibleWord> Words);
internal sealed record CustomerRow(string Key, string Name, string PreviewKey, int? BadgeCount, Rectangle? Badge,
    bool Highlight, Rectangle Bounds, Point ClickPoint, string Preview = "", string? Avatar = null, string? RowTime = null);
internal sealed record CustomerList(IReadOnlyList<CustomerRow> Rows, string Scope, Rectangle Header, Rectangle Messages, int Dpi, CustomerPaneLayout? Layout = null)
{
    internal Bitmap? IdentityFrame { get; init; }
    internal IReadOnlyList<IdentityPortraitCandidate> IdentityPortraits { get; init; } = [];
}
internal sealed record PortraitGeometry(Point NominalCenter, Rectangle AvatarBounds, Point Center, Rectangle Crop);
internal sealed record PortraitSample(PortraitGeometry Geometry, string Fingerprint);
internal sealed record IdentityPortraitCandidate(CustomerRow Row, PortraitSample Sample, string Source);
internal sealed record IdentityCandidateSampling(Rectangle Row, string Source, PortraitGeometry Geometry);
internal sealed record IdentitySamplingEvidence(PortraitGeometry? Header, IReadOnlyList<IdentityCandidateSampling> Candidates);
internal sealed record ActiveIdentityEvidence(string HeaderPixels, string? TitleNameHash, string AvatarHash,
    bool DetailedAvatar, int VisibleRows, int NameMatches, int CloseAvatarMatches, int CandidateCount,
    string? SoleCandidate, bool TitleSupportsMatch, double? BestAvatarDistance, double? RunnerUpAvatarDistance)
{
    public IdentitySamplingEvidence? Sampling { get; init; }
}
internal sealed record IdentityMatch(CustomerRow? Row, string Basis, string Confidence, double? AvatarDistance = null,
    ActiveIdentityEvidence? Evidence = null);
internal sealed record RecognizedMessage(string Text, string Direction, Rectangle Bounds, DateTimeOffset? UiTime = null, string? UiMessageId = null);
internal sealed record ChatRead(string Status, RecognizedMessage? Message, IReadOnlyList<RecognizedMessage>? Timeline = null, IdentityMatch? Identity = null);
internal sealed record SidebarRowSnapshot(string AvatarFingerprint, bool IsDistinctAvatar, string Name, string RowTime,
    string PreviewText, string PreviewPixels, bool InPendingReplySection, bool HasRedBadge, Rectangle Bounds);
internal sealed record HeaderIdentitySnapshot(bool HasOpenChat, string? AvatarFingerprint, bool IsDistinctAvatar, string Name);

internal sealed class ListenerOcr
{
    private readonly OcrEngine _engine;

    public ListenerOcr()
    {
        var language = OcrEngine.AvailableRecognizerLanguages.FirstOrDefault(item =>
            item.LanguageTag.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase) ||
            item.LanguageTag.Equals("zh-CN", StringComparison.OrdinalIgnoreCase));
        _engine = language is null ? null! : OcrEngine.TryCreateFromLanguage(language);
        if (_engine is null)
            throw new InvalidOperationException("windows_ocr_zh_hans_unavailable");
        Language = language!.LanguageTag;
    }

    public string Language { get; }

    public Task<IReadOnlyList<VisibleLine>> Read(Bitmap image, Rectangle bounds, int requestedScale = 2) =>
        Read(image, bounds, requestedScale, prepared: null);

    internal async Task<IReadOnlyList<VisibleLine>> Read(Bitmap image, Rectangle bounds, int requestedScale,
        Action<Bitmap, int>? prepared)
    {
        if (bounds.IsEmpty || !new Rectangle(Point.Empty, image.Size).Contains(bounds))
            throw new ArgumentOutOfRangeException(nameof(bounds));

        int scale = Math.Min(requestedScale, checked((int)OcrEngine.MaxImageDimension) / Math.Max(bounds.Width, bounds.Height));
        if (scale < 1)
            throw new InvalidOperationException("ocr_crop_exceeds_max_dimensions");

        using var crop = new Bitmap(bounds.Width * scale, bounds.Height * scale, PixelFormat.Format32bppArgb);
        using (var painter = Graphics.FromImage(crop))
        {
            painter.InterpolationMode = InterpolationMode.HighQualityBicubic;
            painter.DrawImage(image, new Rectangle(Point.Empty, crop.Size), bounds, GraphicsUnit.Pixel);
        }
        prepared?.Invoke(crop, scale);
        using var png = new MemoryStream();
        crop.Save(png, ImageFormat.Png);
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(png.ToArray());
            await writer.StoreAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        var result = await _engine.RecognizeAsync(softwareBitmap);
        return result.Lines.Where(line => line.Words.Count != 0).Select(line =>
        {
            var words = line.Words.Select(word =>
            {
                var box = word.BoundingRect;
                return new VisibleWord(word.Text, Rectangle.FromLTRB(
                    bounds.X + (int)Math.Floor(box.X / scale),
                    bounds.Y + (int)Math.Floor(box.Y / scale),
                    bounds.X + (int)Math.Ceiling(box.Right / scale),
                    bounds.Y + (int)Math.Ceiling(box.Bottom / scale)));
            }).ToArray();
            return new VisibleLine(line.Text, words.Select(w => w.Bounds).Aggregate(Rectangle.Union), words);
        }).ToArray();
    }
}

internal sealed class ListenerVision(ListenerOcr ocr, byte[]? identityKey = null)
{
    private static readonly Regex Time = new(@"\A(?:\d{1,2}[:：]\d{2}|昨天|前天|\d{1,2}[-/月]\d{1,2}日?)\z", RegexOptions.CultureInvariant);
    private static readonly Regex Digits = new(@"\A[1-9]\d{0,2}\+?\z", RegexOptions.CultureInvariant);
    private static readonly Regex NameTag = new(@"(?:下单数|已收藏商品数|待复核|未读).*$", RegexOptions.CultureInvariant);
    private static readonly Regex TimeText = new(@"\A(?:\d{1,4}[-/年]\d{1,2}[-/月]\d{1,2}日?\s*)?\d{1,2}:\d{2}(?::\d{2})?\z", RegexOptions.CultureInvariant);
    private static readonly byte[] IdSalt = RandomNumberGenerator.GetBytes(16);

    // Dragging the input splitter moves the toolbar, even at unchanged window size and DPI.
    // Check the full divider, white toolbar padding and blue icon groups, not the draft ink.
    internal static int? EditorDivider(Bitmap image, int dpi)
    {
        int P(int px) => Scale(px, dpi);
        int left = P(370), right = image.Width - P(398);
        if (right - left < P(300)) return null;
        int? found = null;
        for (int y = image.Height - P(130); y >= P(200); y--)
        {
            static bool Divider(Color c) => c.R is >= 225 and <= 240 && c.R == c.G && c.G == c.B;
            if (!Divider(image.GetPixel(left, y)) || image.GetPixel(left, y + 1).R < 250) continue;
            int hits = 0;
            for (int i = 0; i < 24; i++)
            {
                int x = left + i * (right - left) / 24;
                var pad = image.GetPixel(x, y + P(4));
                if (Divider(image.GetPixel(x, y)) && pad.R >= 250 && pad.G >= 250 && pad.B >= 250)
                    hits++;
            }
            if (hits < 22) continue;
            int groups = 0;
            for (int x = left; x < left + P(270); x += Math.Max(1, P(2)))
            for (int row = y + P(12); row <= y + P(31); row += Math.Max(1, P(2)))
            {
                var c = image.GetPixel(x, row);
                if (c.B > c.R + 50 && c.B > c.G + 28)
                    groups |= 1 << Math.Min(2, (x - left) / P(90));
            }
            if (groups != 7) continue;
            if (found.HasValue) return null;
            found = y;
        }
        return found;
    }

    internal static (Rectangle List, Rectangle Header, Rectangle Messages) Regions(ListenerFrame frame)
    {
        int P(int value) => Scale(value, frame.Dpi);
        if (frame.Image.Width < P(1200) || frame.Image.Height < P(590))
            throw new InvalidOperationException("layout_window_too_small");
        return (Rectangle.FromLTRB(P(52), P(109), P(350), frame.Image.Height - P(30)),
            Rectangle.FromLTRB(P(416), P(113), P(714), P(154)),
            Rectangle.FromLTRB(P(362), P(159), frame.Image.Width - P(386),
                EditorDivider(frame.Image, frame.Dpi) ?? frame.Image.Height - P(245)));
    }

    public async Task<CustomerList> Scan(ListenerFrame frame)
    {
        var bitmap = frame.Image;
        int P(int value) => Scale(value, frame.Dpi);
        var (_, header, messages) = Regions(frame);
        var layout = CustomerPaneLayout.Locate(frame.Image, frame.Dpi);
        int X(int value) => layout.Region.Left - 1 + P(value - 50);
        var section = Rectangle.FromLTRB(layout.Region.Left + 1, layout.Region.Top,
            layout.DividerX - P(11), layout.Region.Bottom);
        var lines = await ocr.Read(bitmap, section);
        var words = lines.SelectMany(line => line.Words).ToArray();
        string[] controls = ["今日接待", "全部会话", "待办", "聊天记录", "在线接待"];
        bool HasControl(IEnumerable<VisibleLine> text) => text.Any(line =>
            CenterY(line.Bounds) < layout.RowsTop - P(10) &&
            controls.Any(Normalize(line.Text).Contains));
        var headerMatch = HasControl(lines);
        if (!headerMatch)
        {
            var tabCrop = Rectangle.FromLTRB(layout.Region.Left + P(10), layout.HeaderStart - P(7),
                layout.DividerX - P(12), layout.HeaderStart + P(40));
            headerMatch = HasControl(await ocr.Read(bitmap, tabCrop, 3));
        }

        var structuralRows = new List<VisibleCustomerRow>();
        var rows = new List<CustomerRow>();
        var right = words.Where(word => word.Bounds.Left >= layout.DividerX - P(67) && CenterY(word.Bounds) > layout.RowsTop + P(13))
            .OrderBy(word => CenterY(word.Bounds)).ToArray();
        var anchors = new List<(int Center, string Label)>();
        var start = 0;
        while (start < right.Length)
        {
            var y = CenterY(right[start].Bounds);
            var end = start + 1;
            while (end < right.Length && CenterY(right[end].Bounds) - y <= P(4))
                end++;
            var band = right[start..end];
            var label = Normalize(string.Concat(band.OrderBy(word => word.Bounds.Left).Select(word => word.Text)));
            if (Time.IsMatch(label))
                anchors.Add(((int)Math.Round(band.Average(word => CenterY(word.Bounds))), label));
            start = end;
        }

        Rectangle RowBounds(int y) =>
            Rectangle.FromLTRB(X(53), y - P(15), layout.DividerX - P(14), y - P(15) + P(50));

        async Task AddRow(int y, string? rowTime)
        {
            var top = y - P(15);
            var row = RowBounds(y);
            if (row.Top < layout.RowsTop - P(3) || row.Bottom > section.Bottom ||
                structuralRows.Any(previous => Math.Abs(previous.Bounds.Top - top) < P(36)))
                return;

            var preview = TextWithin(words, Rectangle.FromLTRB(X(101), y + P(11),
                layout.DividerX - P(76), y + P(32)));
            var avatar = new Rectangle(X(68), top + P(15), P(19), P(19));
            if (preview.Length == 0 || !HasAvatar(bitmap, avatar))
                return;

            var badges = FindBadges(bitmap, new Rectangle(X(85), top + P(1), P(20), P(20)), frame.Dpi)
                .Where(badge => badge.Right >= X(95)).Concat(FindBadges(bitmap, new Rectangle(layout.DividerX - P(68), top + P(21), P(53), P(27)), frame.Dpi)).ToArray();
            Rectangle? badge = badges.Length == 1 ? badges[0] : null;
            var count = badge is Rectangle b && b.Width >= P(11) ? await ReadBadgeNumber(bitmap, b, frame.Dpi) : null;

            structuralRows.Add(new VisibleCustomerRow(row, rowTime, badge, count, rowTime is null ? "row_edges_avatar_preview" : "time_column_avatar_preview"));

            // The name field begins next to the avatar. An order-tag token further right
            // cannot stand in for a name which the OCR did not read.
            var nameWords = words.Where(word => word.Bounds.Left >= X(101) && word.Bounds.Left < X(249) &&
                CenterY(word.Bounds) >= y - P(9) && CenterY(word.Bounds) < y + P(9))
                .OrderBy(word => word.Bounds.Left).ToArray();
            var name = "";
            if (nameWords.Length > 0 && nameWords[0].Bounds.Left <= X(118))
            {
                var nameTokens = new List<string> { nameWords[0].Text };
                var previousWord = nameWords[0];
                foreach (var word in nameWords.Skip(1))
                {
                    if (word.Bounds.Left - previousWord.Bounds.Right > P(6))
                        break;
                    nameTokens.Add(word.Text);
                    previousWord = word;
                }
                var candidateName = NameTag.Replace(Normalize(string.Concat(nameTokens)), "");
                if (candidateName.Any(char.IsLetter))
                    name = candidateName;
            }

            var background = bitmap.GetPixel(X(271), top + P(34));
            var highlighted = background.R >= 227 && background.G >= 210 && background.R >= background.B + 13;
            var fingerprint = Portrait(bitmap, X(78), top + P(25), frame.Dpi);
            if (name.Length == 0 && !DetailedPortrait(fingerprint))
                return;
            var key = Hash(name + ":" + fingerprint);

            // A detailed portrait can still be matched to the active conversation header.
            // A row without a readable name must not become an automatic-click candidate.
            rows.Add(new CustomerRow(key, name, Hash(preview), name.Length == 0 || rowTime is null ? null : count,
                name.Length == 0 || rowTime is null ? null : badge, highlighted, row, new Point(X(187), top + P(34)), preview, fingerprint, rowTime));
        }

        foreach (var (y, rowTime) in anchors)
            await AddRow(y, rowTime);

        // An adjacent 51-pixel row can have an unreadable time label. Recover it only when
        // both screen edges, the portrait and preview support the row. Do not chain guesses.
        var otherTops = structuralRows.SelectMany(known =>
            new[] { known.Bounds.Top - P(51), known.Bounds.Top + P(51) }).Distinct().ToArray();
        foreach (var top in otherTops)
        {
            if (layout.HasRowBoundary(bitmap, top, frame.Dpi) &&
                layout.HasRowBoundary(bitmap, top + P(51), frame.Dpi))
                await AddRow(top + P(15), null);
        }
        rows.Sort((left, right) => left.Bounds.Top.CompareTo(right.Bounds.Top));
        structuralRows.Sort((left, right) => left.Bounds.Top.CompareTo(right.Bounds.Top));

        // A unique detailed portrait can survive OCR changes in a masked customer name.
        // Shared portraits retain separate name-based keys and cannot serve as sole identity evidence.
        var portraitCounts = rows.Where(item => item.Avatar is not null).GroupBy(item => item.Avatar!)
            .ToDictionary(group => group.Key, group => group.Count());
        for (var idx = 0; idx < rows.Count; idx++)
        {
            var item = rows[idx];
            if (item.Avatar is string portrait && DetailedPortrait(portrait) && portraitCounts[portrait] == 1)
                rows[idx] = item with { Key = Hash("portrait:" + portrait) };
        }
        var scope = AccountScope(frame);
        if (!headerMatch && structuralRows.Count < 2)
            throw new InvalidOperationException("layout_customer_sidebar_without_text_or_row_evidence");
        var basis = headerMatch ? "dividers_tab_outline_queue_separator_and_control_text"
            : "dividers_tab_outline_queue_separator_and_verified_row_geometry";
        layout = layout with { Basis = basis, VisibleRows = structuralRows };
        return new CustomerList(rows, scope, header, messages, frame.Dpi, layout)
        {
            IdentityFrame = bitmap,
            IdentityPortraits = BuildIdentityPortraits(frame, layout, rows)
        };
    }

    private IReadOnlyList<IdentityPortraitCandidate> BuildIdentityPortraits(ListenerFrame frame, CustomerPaneLayout layout,
        IReadOnlyList<CustomerRow> rows)
    {
        int P(int value) => Scale(value, frame.Dpi);
        var bitmap = frame.Image;
        int X(int value) => layout.Region.Left - 1 + P(value - 50);
        var result = new List<IdentityPortraitCandidate>();
        var known = rows.ToDictionary(row => row.Bounds);
        foreach (var structural in layout.VisibleRows)
        {
            var box = structural.Bounds;
            var sample = SamplePortrait(bitmap, new Point(X(78), box.Top + P(25)), box, frame.Dpi);
            if (sample is null)
                continue;
            if (known.TryGetValue(box, out var row))
                result.Add(new(row, sample, "tracked_row"));
            else if (DetailedPortrait(sample.Fingerprint))
                result.Add(IdentityOnly(box, sample, "verified_structure"));
        }

        // Find isolated visible rows whose right-hand timestamp did not yield an OCR anchor.
        var first = layout.RowsTop + 1;
        var last = layout.Region.Bottom - P(51) - P(2) - 1;
        var length = Math.Max(0, last - first + 1);
        if (length == 0)
            return result;
        var edges = Enumerable.Range(first, length + P(51))
            .Select(y => layout.HasRowBoundary(bitmap, y, frame.Dpi)).ToArray();
        var proposals = new List<(Rectangle Box, PortraitSample Sample)>();
        for (var i = 0; i < length; i++)
        {
            var top = first + i;
            if (!edges[i] || !edges[i + P(51)])
                continue;
            var box = Rectangle.FromLTRB(X(53), top, layout.DividerX - P(14), top + P(50));
            if (layout.VisibleRows.Any(row => Math.Abs(row.Bounds.Top - top) < P(36)))
                continue;
            var sample = SamplePortrait(bitmap, new Point(X(78), top + P(25)), box, frame.Dpi);
            if (sample is not null && DetailedPortrait(sample.Fingerprint))
                proposals.Add((box, sample));
        }

        // Adjacent edge pixels can describe the same row. Keep only unambiguous avatar/row geometry.
        var separateRows = proposals.GroupBy(item => item.Sample.Geometry.AvatarBounds)
            .Select(group => group.OrderBy(item => Math.Abs(item.Sample.Geometry.Center.Y - item.Sample.Geometry.NominalCenter.Y)).First())
            .OrderBy(item => item.Box.Top).ToArray();
        foreach (var item in separateRows)
        {
            if (!separateRows.Any(other => other.Box != item.Box && Math.Abs(other.Box.Top - item.Box.Top) < P(36)))
                result.Add(IdentityOnly(item.Box, item.Sample, "paired_row_boundaries"));
        }
        return result.OrderBy(item => item.Row.Bounds.Top).ToArray();

        IdentityPortraitCandidate IdentityOnly(Rectangle box, PortraitSample sample, string source) =>
            new(new CustomerRow(Hash("portrait:" + sample.Fingerprint), "", "", null, null, false, box, Point.Empty,
                Avatar: sample.Fingerprint), sample, source);
    }

    internal string AccountScope(ListenerFrame frame) => Hash(AvatarSignature(frame.Image, AccountAvatarRegion(frame.Dpi)));

    internal static Rectangle AccountAvatarRegion(int dpi) =>
        new(Scale(71, dpi), Scale(60, dpi), Scale(23, dpi), Scale(24, dpi));

    internal static Rectangle ActiveHeaderRegion(Rectangle header, int dpi) =>
        Rectangle.FromLTRB(Scale(379, dpi), header.Top, Scale(605, dpi), Scale(150, dpi));

    public async Task<CustomerRow?> ActiveRow(ListenerFrame frame, CustomerList list) =>
        (await MatchActive(frame, list)).Row;

    public async Task<IdentityMatch> MatchActive(ListenerFrame frame, CustomerList list, bool baselineEvidence = false)
    {
        int P(int value) => Scale(value, frame.Dpi);
        if (AccountScope(frame) != list.Scope)
            return new(null, "account_scope_changed", "unconfirmed");

        var header = await ocr.Read(frame.Image, list.Header, 3);
        var name = NameTag.Replace(TextWithin(header.SelectMany(line => line.Words),
            Rectangle.FromLTRB(list.Header.Left, list.Header.Top, P(605), P(137))), "");
        var sameImage = ReferenceEquals(frame.Image, list.IdentityFrame);
        var candidates = sameImage ? list.IdentityPortraits : list.IdentityPortraits.Where(item =>
            item.Source == "tracked_row" && SamplePortrait(frame.Image, item.Sample.Geometry.NominalCenter,
                item.Row.Bounds, frame.Dpi)?.Fingerprint == item.Sample.Fingerprint).ToArray();
        var visibleBounds = candidates.Select(item => item.Row.Bounds).ToHashSet();
        var named = list.Rows.Where(row => name.Length != 0 && row.Name == name &&
            (sameImage || list.IdentityFrame is null || visibleBounds.Contains(row.Bounds))).ToArray();
        var title = SamplePortrait(frame.Image, new Point(P(391), P(135)),
            Rectangle.FromLTRB(P(370), P(113), list.Header.Left, P(157)), frame.Dpi);
        var portrait = title?.Fingerprint ?? "";
        var ranked = title is null ? [] : candidates.Select(item => (item.Row, Distance: PortraitDistance(portrait, item.Sample.Fingerprint)))
            .OrderBy(hit => hit.Distance).ToArray();
        var detailed = title is not null && DetailedPortrait(portrait);
        var exactPortrait = detailed && ranked.Length != 0 && ranked[0].Distance <= 2 &&
            (ranked.Length == 1 || ranked[1].Distance - ranked[0].Distance >= 12);
        if (named.Length == 1 && exactPortrait && named[0].Key != ranked[0].Row.Key)
            return Result(null, "name_portrait_conflict", "unconfirmed", ranked[0].Distance);
        if (named.Length == 1 && exactPortrait)
            return Result(named[0], "unique_name_and_header_portrait", "high_visual", ranked[0].Distance);
        if (exactPortrait)
            return Result(ranked[0].Row, "unique_detailed_header_portrait", "high_visual", ranked[0].Distance);
        var titleWithoutDetail = title is null ? !DetailedPortrait(Portrait(frame.Image, P(391), P(135), frame.Dpi)) : !detailed;
        if (named.Length == 1 && (titleWithoutDetail ||
                ranked.Any(hit => hit.Row.Key == named[0].Key && hit.Distance <= 18)))
            return Result(named[0], "unique_visible_name", "moderate_visual");
        return Result(null, "active_row_ambiguous_or_not_visible", "unconfirmed",
            ranked.Length == 0 ? null : ranked[0].Distance);

        IdentityMatch Result(CustomerRow? row, string basis, string confidence, double? distance = null)
        {
            if (!baselineEvidence)
                return new(row, basis, confidence, distance);
            var near = detailed ? ranked.Where(hit => hit.Distance <= 2).Select(hit => hit.Row).ToArray() : [];
            var matchedCandidates = named.Concat(near).Distinct().ToArray();
            return new(row, basis, confidence, distance, new ActiveIdentityEvidence(
                MessageEvidence.Pixels(frame.Image, ActiveHeaderRegion(list.Header, frame.Dpi)),
                name.Length == 0 ? null : Hash("header-name:" + name), Hash("header-avatar:" + portrait),
                detailed, list.Rows.Count, named.Length, near.Length, matchedCandidates.Length,
                matchedCandidates.Length == 1 ? matchedCandidates[0].Key : null, named.Length == 1 && named[0].Key == row?.Key,
                ranked.Length > 0 ? ranked[0].Distance : null, ranked.Length > 1 ? ranked[1].Distance : null)
            {
                Sampling = new(title?.Geometry, candidates.Select(item => new IdentityCandidateSampling(item.Row.Bounds,
                    item.Source, item.Sample.Geometry)).ToArray())
            });
        }
    }

    public async Task<ChatRead> ReadAfterClick(ListenerFrame frame, CustomerList list, CustomerRow row)
    {
        var match = await MatchActive(frame, list);
        if (match.Row?.Key != row.Key)
            return new("conversation_header_mismatch", null, Identity: match);
        return (await ReadChat(frame, list)) with { Identity = match };
    }

    public Task<ChatRead> ReadChat(ListenerFrame frame, CustomerList list) =>
        ReadChatWithTrace(frame, list, trace: null);

    internal async Task<ChatRead> ReadChatWithTrace(ListenerFrame frame, CustomerList list, ChatReadTrace? trace,
        bool baselineOnly = false, ChatBaseline? historical = null)
    {
        var lines = await ocr.Read(frame.Image, list.Messages, 3, trace?.PreparedInput);
        lines = await RecoverCrossBoundaryLines(ocr, frame.Image, list.Messages, frame.Dpi, lines);
        return AnalyzeChat(frame.Image, list.Messages, frame.Dpi, lines, trace, baselineOnly, historical);
    }

    internal static Rectangle BubbleBand(Rectangle messages, int dpi) =>
        Rectangle.FromLTRB(messages.Left + Scale(46, dpi), messages.Top, messages.Right - Scale(44, dpi), messages.Bottom);

    internal static bool IsCrossAvatarBoundary(Rectangle messages, int dpi, Rectangle rect)
    {
        int P(int value) => Scale(value, dpi);
        if (rect.Bottom >= messages.Bottom - P(4))
            return false;
        var leftCross = rect.Top > messages.Top + P(28) &&
            rect.Left < messages.Left + P(50) && rect.Right >= messages.Left + P(56);
        var rightCross = rect.Top > messages.Top + P(80) &&
            rect.Right > messages.Right - P(48) && rect.Left <= messages.Right - P(78);
        return leftCross || rightCross;
    }

    internal static async Task<IReadOnlyList<VisibleLine>> RecoverCrossBoundaryLines(ListenerOcr ocr, Bitmap bitmap,
        Rectangle messages, int dpi, IReadOnlyList<VisibleLine> primaryLines)
    {
        if (!primaryLines.Any(line => IsCrossAvatarBoundary(messages, dpi, line.Bounds)))
            return primaryLines;

        int P(int value) => Scale(value, dpi);
        var band = BubbleBand(messages, dpi);
        if (band.Width <= P(80) || band.Height <= P(40))
            return primaryLines;

        var bandLines = await ocr.Read(bitmap, band, 3);
        var validBand = bandLines.Where(line =>
            line.Bounds.Top > messages.Top + P(4) && line.Bounds.Bottom < messages.Bottom - P(4) &&
            line.Bounds.Left >= messages.Left + P(50) && line.Bounds.Right <= messages.Right - P(48)).ToArray();

        var kept = primaryLines.Where(line => !IsCrossAvatarBoundary(messages, dpi, line.Bounds)).ToArray();
        var merged = new List<VisibleLine>(primaryLines.Count + validBand.Length);
        var added = new HashSet<VisibleLine>(ReferenceEqualityComparer.Instance);
        foreach (var line in primaryLines)
        {
            if (!IsCrossAvatarBoundary(messages, dpi, line.Bounds))
            {
                merged.Add(line);
                continue;
            }
            var replacements = validBand.Where(candidate =>
                candidate.Bounds.Bottom > line.Bounds.Top && candidate.Bounds.Top < line.Bounds.Bottom &&
                !kept.Any(existing => existing.Bounds.IntersectsWith(candidate.Bounds)) &&
                added.Add(candidate)).ToArray();
            if (replacements.Length > 0)
                merged.AddRange(replacements);
            else
                merged.Add(line);
        }
        return merged;
    }

    internal static ChatRead AnalyzeChat(Bitmap bitmap, Rectangle messages, int dpi, IReadOnlyList<VisibleLine> lines,
        ChatReadTrace? trace, bool baselineOnly, ChatBaseline? historical)
    {
        int P(int value) => Scale(value, dpi);
        var texts = new List<RecognizedMessage>();
        var dividers = new List<(int Bottom, DateTimeOffset Time)>();
        var unknown = baselineOnly ? new List<HistoricalChatRow>() : null;
        var historicalSeparators = baselineOnly || historical is not null ? new List<Rectangle>() : null;
        var controlSeparators = new List<Rectangle>();
        var suggestionCards = FindRobotSuggestionCards(bitmap, messages, dpi, lines);
        var serviceBounds = FindServiceLineBounds(bitmap, messages, dpi, lines, suggestionCards, historical);
        var unknownBelow = 0;
        foreach (var line in lines)
        {
            var content = line.Text.Trim();
            var label = Normalize(content);
            if (TimeText.IsMatch(label))
            {
                var recognizedTime = ReadExactUiTime(label);
                if (recognizedTime is { } uiTime)
                    dividers.Add((line.Bounds.Bottom, uiTime));
                RecordLine(line, "time_divider");
                continue;
            }
            if (content.Length == 0 ||
                label is "已读" or "未读" or "已撤回" || content.Contains("当前用户来自", StringComparison.Ordinal))
            {
                RecordLine(line, "ignored_status_or_banner");
                continue;
            }

            var rect = line.Bounds;
            if (rect.Bottom >= messages.Bottom - P(4))
            {
                unknownBelow = Math.Max(unknownBelow, rect.Bottom);
                historicalSeparators?.Add(rect);
                RecordLine(line, "touches_chat_bottom");
                continue;
            }
            if (rect.Top <= messages.Top + P(4) ||
                rect.Left < messages.Left + P(50) || rect.Right > messages.Right - P(48))
            {
                if (IsCrossAvatarBoundary(messages, dpi, rect))
                {
                    unknownBelow = Math.Max(unknownBelow, rect.Bottom);
                    historicalSeparators?.Add(rect);
                    RecordLine(line, "cross_boundary_uncertain");
                    if (unknown is not null)
                    {
                        var visualBounds = Rectangle.Intersect(messages, Rectangle.FromLTRB(
                            rect.Left - P(2), rect.Top - P(2), rect.Right + P(2), rect.Bottom + P(2)));
                        unknown.Add(new(line, visualBounds, MessageEvidence.Pixels(bitmap, visualBounds)));
                    }
                    continue;
                }
                RecordLine(line, "outside_bubble_bounds");
                continue;
            }
            if (IsInRobotSuggestionCard(bitmap, messages, dpi, rect, label, suggestionCards))
            {
                controlSeparators.Add(rect);
                historicalSeparators?.Add(rect);
                RecordLine(line, "ignored_robot_suggestion_card");
                continue;
            }
            var sampleAt = new Point(rect.Left - P(5), CenterY(rect));
            var sample = bitmap.GetPixel(sampleAt.X, sampleAt.Y);
            var rightBubble = sample.B >= 233 && sample.B - sample.R >= 17 && sample.G - sample.R >= 8 &&
                rect.Right > messages.Left + messages.Width / 2;
            var leftBubble = sample.R >= 249 && sample.G >= 249 && sample.B >= 249 &&
                rect.Left <= messages.Left + P(84);
            var previousUnknown = historical?.Region == messages ? historical.FindUnknown(line) : null;
            if ((leftBubble || rightBubble) && previousUnknown is null)
            {
                RecordLine(line, leftBubble ? "buyer" : "service", sampleAt, sample);
                texts.Add(new(content, leftBubble ? "buyer" : "service", rect));
                continue;
            }

            if (previousUnknown is not null && !leftBubble && !rightBubble &&
                MessageEvidence.Pixels(bitmap, previousUnknown.VisualBounds) == previousUnknown.Pixels)
            {
                historicalSeparators?.Add(rect);
                if (trace is not null)
                    trace.ReusedHistoricalRows++;
                RecordLine(line, "unchanged_historical_unknown", sampleAt, sample);
                continue;
            }

            if (previousUnknown is null &&
                IsSenderHeaderLabel(bitmap, messages, dpi, rect, label, sample, serviceBounds))
            {
                controlSeparators.Add(rect);
                historicalSeparators?.Add(rect);
                RecordLine(line, "ignored_sender_header_label", sampleAt, sample);
                continue;
            }

            if (previousUnknown is null &&
                IsCenteredRobotSystemNotice(bitmap, messages, dpi, rect, label, sample))
            {
                controlSeparators.Add(rect);
                historicalSeparators?.Add(rect);
                RecordLine(line, "ignored_system_notice", sampleAt, sample);
                continue;
            }

            unknownBelow = Math.Max(unknownBelow, rect.Bottom);
            var rejection = previousUnknown is not null && (leftBubble || rightBubble)
                ? "historical_line_direction_changed" : "unclassified_color_or_alignment";
            RecordLine(line, rejection, sampleAt, sample);
            if (unknown is not null)
            {
                historicalSeparators!.Add(rect);
                var visualBounds = Rectangle.Intersect(messages, Rectangle.FromLTRB(
                    sampleAt.X - P(2), rect.Top - P(2), rect.Right + P(2), rect.Bottom + P(2)));
                unknown.Add(new(line, visualBounds, MessageEvidence.Pixels(bitmap, visualBounds)));
            }
        }

        if (trace is not null)
        {
            trace.UnknownBottom = unknownBelow;
            trace.BottomAllowance = P(4);
        }
        if (!baselineOnly && texts.Count == 0)
            return new("no_confident_visible_text_bubble", null);

        var ordered = texts.OrderBy(line => line.Bounds.Top).ToArray();
        if (trace is not null && ordered.Length != 0)
            trace.LastRecognizedLine = ordered[^1].Bounds;
        if (!baselineOnly && unknownBelow > ordered[^1].Bounds.Bottom + P(4))
            return new("newer_visible_content_uncertain", null);

        var bubbles = new List<RecognizedMessage>();
        var previousBottom = baselineOnly ? messages.Top : Math.Max(messages.Top, unknownBelow);
        foreach (var line in ordered.Where(item => baselineOnly || item.Bounds.Bottom >= unknownBelow - P(4)))
        {
            var anchor = dividers.Where(item => item.Bottom > previousBottom && item.Bottom <= line.Bounds.Top &&
                line.Bounds.Top - item.Bottom <= P(96)).OrderBy(item => item.Bottom).LastOrDefault();
            var stamped = anchor == default ? line : line with { UiTime = anchor.Time };
            if (bubbles.LastOrDefault() is { } previous && stamped.UiTime is null &&
                previous.Direction == stamped.Direction && stamped.Bounds.Top - previous.Bounds.Bottom <= P(9) &&
                Math.Abs(stamped.Bounds.Left - previous.Bounds.Left) <= P(12) &&
                historicalSeparators?.Any(row => row.Top > previous.Bounds.Top && row.Top < stamped.Bounds.Top) != true &&
                !controlSeparators.Any(row => row.Top > previous.Bounds.Top && row.Top < stamped.Bounds.Top) &&
                SameBubble(bitmap, previous.Bounds, stamped.Bounds, P(5), previous.Direction))
            {
                bubbles[^1] = previous with { Text = previous.Text + "\n" + stamped.Text,
                    Bounds = Rectangle.Union(previous.Bounds, stamped.Bounds) };
            }
            else
            {
                bubbles.Add(stamped);
            }
            previousBottom = stamped.Bounds.Bottom;
        }

        if (baselineOnly)
        {
            if (trace is not null)
            {
                using var crop = bitmap.Clone(messages, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using var buffer = new MemoryStream();
                crop.Save(buffer, System.Drawing.Imaging.ImageFormat.Png);
                trace.Baseline = new(messages, buffer.ToArray(), trace.Lines.ToArray(), bubbles.ToArray(), unknown!.ToArray());
            }
            return new(bubbles.Count == 0 ? "historical_chat_baseline_no_known_bubbles" : "historical_chat_baseline",
                null, bubbles);
        }

        return bubbles.Count == 0 ? new("no_readable_tail", null)
            : new("latest_recognized_visible_text", bubbles[^1], bubbles);

        void RecordLine(VisibleLine line, string stage, Point? point = null, Color? color = null) =>
            trace?.Lines.Add(new(line, stage, point, color));
    }

    private static List<Rectangle> FindRobotSuggestionCards(Bitmap bitmap, Rectangle messages, int dpi,
        IReadOnlyList<VisibleLine> lines)
    {
        var cards = new List<Rectangle>();
        foreach (var line in lines)
        {
            var label = Normalize(line.Text.Trim());
            if (!IsRobotSuggestionPrompt(label))
                continue;
            if (!TryMeasureSuggestionCard(bitmap, messages, dpi, line, out var card))
                continue;
            if (!cards.Any(existing => existing.IntersectsWith(card)))
                cards.Add(card);
        }
        return cards;
    }

    private static bool TryMeasureSuggestionCard(Bitmap bitmap, Rectangle messages, int dpi, VisibleLine headerLine,
        out Rectangle card)
    {
        card = Rectangle.Empty;
        int P(int value) => Scale(value, dpi);
        var rect = headerLine.Bounds;
        if (rect.Top <= messages.Top + P(4) || rect.Bottom >= messages.Bottom - P(4) ||
            rect.Left < messages.Left + P(50) || rect.Right > messages.Right - P(48) ||
            rect.Right <= messages.Left + messages.Width / 2)
            return false;

        var scanY = CenterY(rect);
        var minStripeX = Math.Max(messages.Left + P(46), rect.Left - P(40));
        var stripeRight = -1;
        for (var x = rect.Left - 1; x >= minStripeX; x--)
        {
            if (IsSuggestionOrange(bitmap.GetPixel(x, scanY)))
            {
                stripeRight = x;
                break;
            }
        }
        if (stripeRight < 0)
            return false;

        var stripeLeft = stripeRight;
        var maxStripeLeft = Math.Max(messages.Left + P(44), stripeRight - P(10));
        while (stripeLeft > maxStripeLeft && IsSuggestionOrange(bitmap.GetPixel(stripeLeft - 1, scanY)))
            stripeLeft--;
        var stripeWidth = stripeRight - stripeLeft + 1;
        if (stripeWidth < Math.Max(2, P(2)) || stripeWidth > P(8))
            return false;

        var stripeMidX = (stripeLeft + stripeRight) / 2;
        var cardTop = scanY;
        var misses = 0;
        for (var y = scanY; y >= messages.Top + P(2); y--)
        {
            if (IsSuggestionOrange(bitmap.GetPixel(stripeMidX, y)))
            {
                cardTop = y;
                misses = 0;
            }
            else if (++misses > 1)
            {
                break;
            }
        }
        var cardBottom = scanY + 1;
        misses = 0;
        for (var y = scanY; y < messages.Bottom - P(2); y++)
        {
            if (IsSuggestionOrange(bitmap.GetPixel(stripeMidX, y)))
            {
                cardBottom = y + 1;
                misses = 0;
            }
            else if (++misses > 1)
            {
                break;
            }
        }

        var cardHeight = cardBottom - cardTop;
        if (cardHeight < P(48) || cardHeight > P(260) ||
            rect.Top < cardTop || rect.Top > cardTop + P(24) || rect.Bottom >= cardBottom - P(16))
            return false;

        var orangeCount = 0;
        for (var y = cardTop; y < cardBottom; y++)
            if (IsSuggestionOrange(bitmap.GetPixel(stripeMidX, y)))
                orangeCount++;
        if (orangeCount < cardHeight * 0.85)
            return false;

        var topMarginY = cardTop + Math.Max(2, P(3));
        var bottomMarginY = cardBottom - Math.Max(3, P(4));
        var interiorStart = stripeRight + Math.Max(2, P(2));
        var maxCardRight = messages.Right - P(36);
        if (interiorStart >= maxCardRight ||
            !IsWhiteCardPixel(bitmap.GetPixel(interiorStart, topMarginY)) ||
            !IsWhiteCardPixel(bitmap.GetPixel(interiorStart, bottomMarginY)))
            return false;

        var cardRight = interiorStart;
        for (var x = interiorStart; x < maxCardRight; x++)
        {
            var topWhite = IsWhiteCardPixel(bitmap.GetPixel(x, topMarginY));
            var bottomWhite = IsWhiteCardPixel(bitmap.GetPixel(x, bottomMarginY));
            if (topWhite || bottomWhite)
                cardRight = x + 1;
            else
                break;
        }

        var cardWidth = cardRight - stripeLeft;
        if (cardWidth < P(160) || cardRight <= messages.Left + messages.Width / 2 || rect.Right > cardRight + P(2))
            return false;

        var whiteSpan = cardRight - interiorStart;
        var whiteMatches = 0;
        for (var x = interiorStart; x < cardRight; x++)
        {
            if (IsWhiteCardPixel(bitmap.GetPixel(x, topMarginY)) &&
                IsWhiteCardPixel(bitmap.GetPixel(x, bottomMarginY)))
                whiteMatches++;
        }
        if (whiteSpan <= 0 || whiteMatches < whiteSpan * 0.85)
            return false;

        var outerProbes = new[]
        {
            new Point(stripeLeft - P(3), scanY),
            new Point(cardRight + P(3), scanY),
            new Point(stripeRight + P(20), cardTop - P(3)),
            new Point(stripeRight + P(20), cardBottom + P(3))
        };
        var validOuter = 0;
        var grayOuter = 0;
        foreach (var probe in outerProbes)
        {
            if (!messages.Contains(probe))
                continue;
            validOuter++;
            if (IsChatBackgroundGray(bitmap.GetPixel(probe.X, probe.Y)))
                grayOuter++;
        }
        if (validOuter < 3 || grayOuter < 3)
            return false;

        card = Rectangle.FromLTRB(stripeLeft, cardTop, cardRight, cardBottom);
        return true;
    }

    private static bool IsInRobotSuggestionCard(Bitmap bitmap, Rectangle messages, int dpi, Rectangle rect,
        string label, IReadOnlyList<Rectangle> cards)
    {
        if (cards.Count == 0)
            return false;
        int P(int value) => Scale(value, dpi);
        foreach (var card in cards)
        {
            if (rect.Left >= card.Left && rect.Right <= card.Right + P(2) &&
                rect.Top >= card.Top && rect.Bottom <= card.Bottom + P(2))
                return true;

            if (rect.Top >= card.Bottom + P(2) && rect.Bottom <= card.Bottom + P(38) &&
                rect.Left >= card.Left && rect.Right <= card.Right + P(4) &&
                IsSuggestionButtonText(label))
            {
                var sampleAt = new Point(rect.Left - P(5), CenterY(rect));
                if (!messages.Contains(sampleAt))
                    continue;
                var sample = bitmap.GetPixel(sampleAt.X, sampleAt.Y);
                var blueBubble = sample.B >= 233 && sample.B - sample.R >= 17 && sample.G - sample.R >= 8;
                if (!blueBubble)
                    return true;
            }
        }
        return false;
    }

    private static List<Rectangle> FindServiceLineBounds(Bitmap bitmap, Rectangle messages, int dpi,
        IReadOnlyList<VisibleLine> lines, IReadOnlyList<Rectangle> suggestionCards, ChatBaseline? historical)
    {
        int P(int value) => Scale(value, dpi);
        var result = new List<Rectangle>();
        foreach (var line in lines)
        {
            var content = line.Text.Trim();
            var label = Normalize(content);
            if (TimeText.IsMatch(label) || content.Length == 0 ||
                label is "已读" or "未读" or "已撤回" || content.Contains("当前用户来自", StringComparison.Ordinal))
                continue;
            var rect = line.Bounds;
            if (rect.Bottom >= messages.Bottom - P(4) ||
                rect.Top <= messages.Top + P(4) ||
                rect.Left < messages.Left + P(50) || rect.Right > messages.Right - P(48))
                continue;
            if (IsInRobotSuggestionCard(bitmap, messages, dpi, rect, label, suggestionCards))
                continue;
            var sampleAt = new Point(rect.Left - P(5), CenterY(rect));
            var sample = bitmap.GetPixel(sampleAt.X, sampleAt.Y);
            var rightBubble = sample.B >= 233 && sample.B - sample.R >= 17 && sample.G - sample.R >= 8 &&
                rect.Right > messages.Left + messages.Width / 2;
            var leftBubble = sample.R >= 249 && sample.G >= 249 && sample.B >= 249 &&
                rect.Left <= messages.Left + P(84);
            var previousUnknown = historical?.Region == messages ? historical.FindUnknown(line) : null;
            if (rightBubble && !leftBubble && previousUnknown is null)
                result.Add(rect);
        }
        return result;
    }

    private static bool IsSenderHeaderLabel(Bitmap bitmap, Rectangle messages, int dpi, Rectangle rect, string label,
        Color sample, IReadOnlyList<Rectangle> serviceBounds)
    {
        if (serviceBounds.Count == 0)
            return false;
        int P(int value) => Scale(value, dpi);
        if (rect.Height > P(20) || rect.Right <= messages.Left + messages.Width / 2 ||
            rect.Left < messages.Left + P(120) || !IsChatBackgroundGray(sample) || !IsSenderHeaderText(label))
            return false;

        var abovePoint = new Point(rect.Left + rect.Width / 2, Math.Max(messages.Top, rect.Top - P(3)));
        if (!IsChatBackgroundGray(bitmap.GetPixel(abovePoint.X, abovePoint.Y)))
            return false;

        foreach (var service in serviceBounds)
        {
            var gap = service.Top - rect.Bottom;
            if (gap >= P(4) && gap <= P(24) &&
                rect.Right >= service.Right - P(16) && rect.Right <= service.Right + P(36))
                return true;
        }
        return false;
    }

    private static bool IsSuggestionOrange(Color pixel) =>
        pixel.R >= 220 && pixel.G >= 130 && pixel.G <= 205 && pixel.B <= 60 && pixel.R - pixel.B >= 170;

    private static bool IsWhiteCardPixel(Color pixel) =>
        pixel.R >= 245 && pixel.G >= 245 && pixel.B >= 245;

    private static bool IsChatBackgroundGray(Color pixel) =>
        pixel.R is >= 218 and <= 248 && pixel.G is >= 218 and <= 248 && pixel.B is >= 218 and <= 248 &&
        Math.Max(pixel.R, Math.Max(pixel.G, pixel.B)) - Math.Min(pixel.R, Math.Min(pixel.G, pixel.B)) <= 8;

    private static bool IsCenteredRobotSystemNotice(Bitmap bitmap, Rectangle messages, int dpi, Rectangle rect,
        string label, Color sample)
    {
        int P(int value) => Scale(value, dpi);
        if (rect.Height > P(20) || !IsChatBackgroundGray(sample))
            return false;
        var centerOffset = Math.Abs((rect.Left + rect.Right) / 2 - (messages.Left + messages.Width / 2));
        if (centerOffset > P(48))
            return false;
        var abovePoint = new Point(rect.Left + rect.Width / 2, Math.Max(messages.Top, rect.Top - P(3)));
        if (!IsChatBackgroundGray(bitmap.GetPixel(abovePoint.X, abovePoint.Y)))
            return false;
        if (!label.Contains("机器人", StringComparison.Ordinal))
            return false;
        return (label.Contains("多次", StringComparison.Ordinal) && label.Contains("相同", StringComparison.Ordinal)) ||
               label.Contains("不重复回答", StringComparison.Ordinal) ||
               label.Contains("机器人不复回", StringComparison.Ordinal) ||
               (label.Contains("找到对应", StringComparison.Ordinal) &&
                (label.Contains("回复", StringComparison.Ordinal) || label.Contains("添加", StringComparison.Ordinal))) ||
               (label.Contains("点此", StringComparison.Ordinal) && label.Contains("恢复", StringComparison.Ordinal)) ||
               (label.Contains("立即恢复", StringComparison.Ordinal) && label.Contains("待", StringComparison.Ordinal)) ||
               (label.Contains("不再回复", StringComparison.Ordinal) && label.Contains("会话", StringComparison.Ordinal));
    }

    private static bool IsRobotSuggestionPrompt(string label) =>
        label.Contains("机器人可回", StringComparison.Ordinal) ||
        (label.Contains("机器人", StringComparison.Ordinal) &&
            (label.Contains("确认是否需要", StringComparison.Ordinal) ||
             label.Contains("是否需要机器人", StringComparison.Ordinal) ||
             ((label.Contains("回复", StringComparison.Ordinal) || label.Contains("接待", StringComparison.Ordinal)) &&
              (label.Contains("确认", StringComparison.Ordinal) || label.Contains("需要", StringComparison.Ordinal)))));

    private static bool IsSuggestionButtonText(string label) =>
        label is "仅发送" or "修改" ||
        label.Contains("仅发送", StringComparison.Ordinal) ||
        label.Contains("恢复接待", StringComparison.Ordinal) ||
        (label.Contains("恢复", StringComparison.Ordinal) &&
            (label.Contains("F1", StringComparison.OrdinalIgnoreCase) ||
             label.Contains("FI", StringComparison.OrdinalIgnoreCase) ||
             label.Contains("发送", StringComparison.Ordinal) ||
             label.Contains("接", StringComparison.Ordinal))) ||
        (label.Contains("发送", StringComparison.Ordinal) &&
            (label.Contains("F1", StringComparison.OrdinalIgnoreCase) ||
             label.Contains("FI", StringComparison.OrdinalIgnoreCase)));

    private static bool IsSenderHeaderText(string label)
    {
        if (label.Length is < 2 or > 32)
            return false;
        if (label.IndexOfAny(['，', '。', '？', '！', '?', '!', ',', '¥', '￥']) >= 0)
            return false;
        if (label.Contains("机器人", StringComparison.Ordinal) ||
            label.Contains("自动回复", StringComparison.Ordinal) ||
            label.Contains("纠错", StringComparison.Ordinal))
            return true;
        return label.Length <= 24 &&
            !label.Contains("订单", StringComparison.Ordinal) &&
            !label.Contains("退款", StringComparison.Ordinal) &&
            !label.Contains("商品", StringComparison.Ordinal) &&
            !label.Contains("点击", StringComparison.Ordinal);
    }

    private static DateTimeOffset? ReadExactUiTime(string label)
    {
        string[] formats = ["yyyy年M月d日H:mm:ss", "yyyy-M-dH:mm:ss", "yyyy/M/dH:mm:ss"];
        return DateTime.TryParseExact(label, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? new DateTimeOffset(time, TimeZoneInfo.Local.GetUtcOffset(time))
            : null;
    }

    private async Task<int?> ReadBadgeNumber(Bitmap bitmap, Rectangle badge, int dpi)
    {
        var inset = Scale(2, dpi);
        var multiplier = Math.Clamp(48 / badge.Height, 2, 6);
        using var patch = new Bitmap(144 + badge.Width * multiplier, 64);
        using (var painter = Graphics.FromImage(patch))
        {
            painter.Clear(Color.White);
            using var labelFont = new Font("Arial", 29, GraphicsUnit.Pixel);
            painter.DrawString("ID", labelFont, Brushes.Black, 4, 14);
            painter.DrawString("END", labelFont, Brushes.Black, 67 + badge.Width * multiplier, 14);

            for (var y = badge.Top + inset; y < badge.Bottom - inset; y++)
            {
                var left = badge.Right;
                var right = badge.Left;
                for (var x = badge.Left; x < badge.Right; x++)
                {
                    if (!IsBadgeRed(bitmap.GetPixel(x, y)))
                        continue;
                    left = Math.Min(left, x);
                    right = Math.Max(right, x);
                }
                for (var x = left + inset; x <= right - inset; x++)
                {
                    var pixel = bitmap.GetPixel(x, y);
                    if (pixel.R >= 223 && pixel.G >= 166 && pixel.B >= 166)
                        painter.FillRectangle(Brushes.Black, 54 + (x - badge.Left) * multiplier,
                            (64 - badge.Height * multiplier) / 2 + (y - badge.Top) * multiplier, multiplier, multiplier);
                }
            }
        }

        var result = await ocr.Read(patch, new Rectangle(Point.Empty, patch.Size), 1);
        var labels = result.SelectMany(line => line.Words).Where(word => word.Bounds.Left >= 47 &&
            word.Bounds.Right <= 64 + badge.Width * multiplier).Select(word => Normalize(word.Text)).ToArray();
        var text = string.Concat(labels);
        return Digits.IsMatch(text) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static bool IsBadgeRed(Color pixel) =>
        pixel.R >= 182 && pixel.R - pixel.G >= 72 && pixel.R - pixel.B >= 56 && pixel.G <= 153;

    private static bool SameBubble(Bitmap bitmap, Rectangle upper, Rectangle lower, int padding, string direction)
    {
        var pixel = bitmap.GetPixel(Math.Min(upper.Left, lower.Left) - padding, (upper.Bottom + lower.Top) / 2);
        return direction == "buyer" ? pixel.R >= 249 && pixel.G >= 249 && pixel.B >= 249
            : pixel.B >= 233 && pixel.B - pixel.R >= 17 && pixel.G - pixel.R >= 8;
    }

    internal static List<Rectangle> FindBadges(Bitmap bitmap, Rectangle search, int dpi)
    {
        var result = new List<Rectangle>();
        var red = new bool[search.Width, search.Height];
        for (var y = 0; y < search.Height; y++)
        for (var x = 0; x < search.Width; x++)
        {
            var c = bitmap.GetPixel(search.X + x, search.Y + y);
            red[x, y] = IsBadgeRed(c);
        }

        var neighbors = new Point[] { new(-1, 0), new(1, 0), new(0, -1), new(0, 1) };
        for (var y = 0; y < search.Height; y++)
        for (var x = 0; x < search.Width; x++)
        {
            if (!red[x, y])
                continue;
            var queue = new Queue<Point>();
            queue.Enqueue(new(x, y));
            red[x, y] = false;
            var bounds = new Rectangle(x, y, 1, 1);
            var area = 0;
            while (queue.TryDequeue(out var p))
            {
                area++;
                bounds = Rectangle.Union(bounds, new Rectangle(p.X, p.Y, 1, 1));
                foreach (var delta in neighbors)
                {
                    var nx = p.X + delta.X;
                    var ny = p.Y + delta.Y;
                    if ((uint)nx < search.Width && (uint)ny < search.Height && red[nx, ny])
                    {
                        red[nx, ny] = false;
                        queue.Enqueue(new(nx, ny));
                    }
                }
            }

            if (bounds.Width >= Scale(5, dpi) && bounds.Width <= Scale(30, dpi) &&
                bounds.Height >= Scale(5, dpi) && bounds.Height <= Scale(20, dpi) &&
                area >= bounds.Width * bounds.Height * 0.40 &&
                bounds.Top > 0 && bounds.Bottom < search.Height)
            {
                bounds.Offset(search.Location);
                result.Add(bounds);
            }
        }
        return result;
    }

    private static PortraitSample? SamplePortrait(Bitmap bitmap, Point nominal, Rectangle region, int dpi)
    {
        int P(int pixels) => Scale(pixels, dpi);
        var outer = P(21);
        var limit = P(18);
        var context = Rectangle.FromLTRB(nominal.X - outer, nominal.Y - limit, nominal.X + outer + 1, nominal.Y + limit + 1);
        if (!new Rectangle(Point.Empty, bitmap.Size).Contains(context))
            return null;

        bool Foreground(int x, int y)
        {
            var pixel = bitmap.GetPixel(x, y);
            return Contrast(pixel, bitmap.GetPixel(nominal.X - outer, y)) >= 20 &&
                Contrast(pixel, bitmap.GetPixel(nominal.X + outer, y)) >= 20;
        }

        (int Begin, int End)? Measure(int center, Func<int, int, bool> foreground)
        {
            var spans = new List<(int Begin, int End)>();
            foreach (var offset in new[] { -4, -2, 0, 2, 4 })
            {
                var occupied = Enumerable.Range(center - limit, 2 * limit + 1).Where(at => foreground(at, P(offset))).ToArray();
                if (occupied.Length < P(15))
                    continue;
                var begin = occupied[0];
                var end = occupied[^1] + 1;
                if (end - begin >= P(20) && end - begin <= P(36))
                    spans.Add((begin, end));
            }
            if (spans.Count < 3)
                return null;
            var low = spans.Select(span => span.Begin).Order().ElementAt(spans.Count / 2);
            var high = spans.Select(span => span.End).Order().ElementAt(spans.Count / 2);
            return spans.Count(span => Math.Abs(span.Begin - low) <= P(3) && Math.Abs(span.End - high) <= P(3)) >= 3
                ? (low, high) : null;
        }

        if (Measure(nominal.X, (x, dy) => Foreground(x, nominal.Y + dy)) is not { } horizontal ||
            Measure(nominal.Y, (y, dx) => Foreground(nominal.X + dx, y)) is not { } vertical)
            return null;
        var avatar = Rectangle.FromLTRB(horizontal.Begin, vertical.Begin, horizontal.End, vertical.End);
        var center = new Point(avatar.Left + avatar.Width / 2, avatar.Top + avatar.Height / 2);
        var radius = P(8);
        var crop = new Rectangle(center.X - radius, center.Y - radius, 2 * radius + 1, 2 * radius + 1);
        if (!region.Contains(avatar) || !avatar.Contains(crop) || Math.Abs(avatar.Width - avatar.Height) > P(5) ||
            Math.Abs(center.X - nominal.X) > P(5) || Math.Abs(center.Y - nominal.Y) > P(5))
            return null;
        var corners = new[] { new Point(avatar.Left + P(2), avatar.Top + P(2)), new Point(avatar.Right - P(3), avatar.Top + P(2)),
            new Point(avatar.Left + P(2), avatar.Bottom - P(3)), new Point(avatar.Right - P(3), avatar.Bottom - P(3)) };
        if (corners.Count(point => !Foreground(point.X, point.Y)) < 2)
            return null;

        return new(new(nominal, avatar, center, crop), Portrait(bitmap, center.X, center.Y, dpi));

        static int Contrast(Color a, Color b) => Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));
    }

    private static string Portrait(Bitmap bitmap, int x, int y, int dpi)
    {
        int[] offsets = [-8, -3, 3, 8];
        var samples = new byte[48];
        var index = 0;
        foreach (var dy in offsets)
        foreach (var dx in offsets)
        {
            var pixel = bitmap.GetPixel(x + Scale(dx, dpi), y + Scale(dy, dpi));
            samples[index++] = pixel.R;
            samples[index++] = pixel.G;
            samples[index++] = pixel.B;
        }
        return Convert.ToHexString(samples);
    }

    internal static async Task<IReadOnlyList<SidebarRowSnapshot>?> InspectPendingSidebar(Bitmap bitmap, int dpi, ListenerOcr ocr)
    {
        try
        {
            int P(int value) => Scale(value, dpi);
            var layout = CustomerPaneLayout.Locate(bitmap, dpi);
            int X(int value) => layout.Region.Left - 1 + P(value - 50);
            var section = Rectangle.FromLTRB(layout.Region.Left + 1, layout.Region.Top,
                layout.DividerX - P(11), layout.Region.Bottom);
            var lines = await ocr.Read(bitmap, section, 2);
            var words = lines.SelectMany(line => line.Words).ToArray();

            // Detect "待回复" section vertical span when visible.
            int? pendingTop = null;
            int? pendingBottom = null;
            foreach (var line in lines.OrderBy(item => item.Bounds.Top))
            {
                var label = Normalize(line.Text);
                if (line.Bounds.Top < layout.RowsTop - P(6))
                    continue;
                if (pendingTop is null && label.Contains("待回复", StringComparison.Ordinal) &&
                    !label.Contains("已超时", StringComparison.Ordinal) && !label.Contains("48", StringComparison.Ordinal))
                {
                    pendingTop = line.Bounds.Bottom;
                    continue;
                }
                if (pendingTop is not null && line.Bounds.Top > pendingTop.Value + P(4) &&
                    (label.Contains("已超时", StringComparison.Ordinal) || label.Contains("夜间", StringComparison.Ordinal) ||
                     label.Contains("自动回复", StringComparison.Ordinal) || label.Contains("已回复", StringComparison.Ordinal) ||
                     label.Contains("48", StringComparison.Ordinal)))
                {
                    pendingBottom = line.Bounds.Top;
                    break;
                }
            }

            var right = words.Where(word => word.Bounds.Left >= layout.DividerX - P(67) && CenterY(word.Bounds) > layout.RowsTop + P(13))
                .OrderBy(word => CenterY(word.Bounds)).ToArray();
            var anchors = new List<(int Center, string Label)>();
            var start = 0;
            while (start < right.Length)
            {
                var y = CenterY(right[start].Bounds);
                var end = start + 1;
                while (end < right.Length && CenterY(right[end].Bounds) - y <= P(4))
                    end++;
                var band = right[start..end];
                var label = Normalize(string.Concat(band.OrderBy(word => word.Bounds.Left).Select(word => word.Text)));
                if (Time.IsMatch(label))
                    anchors.Add(((int)Math.Round(band.Average(word => CenterY(word.Bounds))), label));
                start = end;
            }

            var result = new List<SidebarRowSnapshot>();
            var seenTops = new List<int>();
            foreach (var (y, rowTime) in anchors)
            {
                var top = y - P(15);
                var row = Rectangle.FromLTRB(X(53), top, layout.DividerX - P(14), top + P(50));
                if (row.Top < layout.RowsTop - P(3) || row.Bottom > section.Bottom ||
                    seenTops.Any(previous => Math.Abs(previous - top) < P(36)))
                    continue;
                var avatarCheck = new Rectangle(X(68), top + P(15), P(19), P(19));
                if (!HasAvatar(bitmap, avatarCheck))
                    continue;
                seenTops.Add(top);

                var sampled = SamplePortrait(bitmap, new Point(X(78), top + P(25)), row, dpi);
                var fingerprint = sampled?.Fingerprint ?? Portrait(bitmap, X(78), top + P(25), dpi);
                var distinct = HasDistinctAvatar(fingerprint);

                var nameWords = words.Where(word => word.Bounds.Left >= X(101) && word.Bounds.Left < X(249) &&
                    CenterY(word.Bounds) >= y - P(9) && CenterY(word.Bounds) < y + P(9))
                    .OrderBy(word => word.Bounds.Left).ToArray();
                var name = "";
                if (nameWords.Length > 0 && nameWords[0].Bounds.Left <= X(118))
                {
                    var nameTokens = new List<string> { nameWords[0].Text };
                    var previousWord = nameWords[0];
                    foreach (var word in nameWords.Skip(1))
                    {
                        if (word.Bounds.Left - previousWord.Bounds.Right > P(6))
                            break;
                        nameTokens.Add(word.Text);
                        previousWord = word;
                    }
                    var candidateName = NameTag.Replace(Normalize(string.Concat(nameTokens)), "");
                    if (candidateName.Any(char.IsLetter))
                        name = candidateName;
                }

                // Keep preview strictly left of the right-hand countdown column so "179秒后超时" is excluded.
                var previewRect = Rectangle.FromLTRB(X(101), top + P(25), Math.Min(X(255), layout.DividerX - P(92)), top + P(46));
                var previewText = previewRect.Width > P(10) && previewRect.Height > P(6)
                    ? TextWithin(words, previewRect) : "";
                var previewPixels = previewRect.Width > P(10) && previewRect.Height > P(6) &&
                    new Rectangle(Point.Empty, bitmap.Size).Contains(previewRect)
                    ? MessageEvidence.Pixels(bitmap, previewRect) : "";

                var badges = FindBadges(bitmap, new Rectangle(X(85), top + P(1), P(20), P(20)), dpi)
                    .Where(badge => badge.Right >= X(95))
                    .Concat(FindBadges(bitmap, new Rectangle(layout.DividerX - P(68), top + P(21), P(53), P(27)), dpi))
                    .Any();
                var hasCountdownRed = HasCountdownRedText(bitmap,
                    Rectangle.Intersect(new Rectangle(Point.Empty, bitmap.Size),
                        new Rectangle(layout.DividerX - P(85), top + P(24), P(72), P(22))), dpi);
                var inPending = hasCountdownRed ||
                    (pendingTop is int pTop && row.Top >= pTop - P(4) && (pendingBottom is null || row.Bottom <= pendingBottom.Value + P(4)));

                result.Add(new SidebarRowSnapshot(fingerprint, distinct, name, rowTime, previewText, previewPixels,
                    inPending, badges, row));
            }
            return result;
        }
        catch
        {
            return null;
        }
    }

    internal static async Task<HeaderIdentitySnapshot> InspectChatHeader(Bitmap bitmap, int dpi, ListenerOcr ocr)
    {
        int P(int value) => Scale(value, dpi);
        var full = new Rectangle(Point.Empty, bitmap.Size);
        var headerAvatarBox = Rectangle.FromLTRB(P(370), P(113), P(416), P(157));
        var headerTextBox = Rectangle.FromLTRB(P(416), P(113), P(605), P(138));
        if (!full.Contains(headerAvatarBox) || !full.Contains(headerTextBox))
            return new(false, null, false, "");

        var sampled = SamplePortrait(bitmap, new Point(P(391), P(135)), headerAvatarBox, dpi);
        if (sampled is null)
            return new(false, null, false, "");

        var lines = await ocr.Read(bitmap, headerTextBox, 3);
        var name = NameTag.Replace(TextWithin(lines.SelectMany(line => line.Words), headerTextBox), "");
        return new(true, sampled.Fingerprint, HasDistinctAvatar(sampled.Fingerprint), name);
    }

    private static bool HasCountdownRedText(Bitmap bitmap, Rectangle area, int dpi)
    {
        if (area.Width < 4 || area.Height < 4)
            return false;
        var redPixels = 0;
        var threshold = Math.Max(8, Scale(12, dpi));
        for (var y = area.Top; y < area.Bottom; y++)
        for (var x = area.Left; x < area.Right; x++)
        {
            var c = bitmap.GetPixel(x, y);
            if (c.R >= 200 && c.R - c.G >= 60 && c.R - c.B >= 60 && c.G <= 145)
            {
                if (++redPixels >= threshold)
                    return true;
            }
        }
        return false;
    }

    internal static bool HasDistinctAvatar(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length != 96)
            return false;
        if (DetailedPortrait(text))
            return true;
        var pixels = Convert.FromHexString(text);
        var buckets4 = Enumerable.Range(0, 16).Select(index =>
            (pixels[index * 3] >> 4, pixels[index * 3 + 1] >> 4, pixels[index * 3 + 2] >> 4))
            .Distinct().Count();
        var minLuma = 255;
        var maxLuma = 0;
        for (var i = 0; i < 16; i++)
        {
            var luma = (pixels[i * 3] + pixels[i * 3 + 1] + pixels[i * 3 + 2]) / 3;
            if (luma < minLuma) minLuma = luma;
            if (luma > maxLuma) maxLuma = luma;
        }
        return buckets4 >= 8 && maxLuma - minLuma >= 50;
    }

    internal static double AvatarDistance(string left, string right) => PortraitDistance(left, right);

    private static bool DetailedPortrait(string text)
    {
        var pixels = Convert.FromHexString(text);
        return Enumerable.Range(0, 16).Select(index =>
            (pixels[index * 3] >> 5, pixels[index * 3 + 1] >> 5, pixels[index * 3 + 2] >> 5))
            .Distinct().Count() >= 6;
    }

    private static double PortraitDistance(string left, string right)
    {
        var first = Convert.FromHexString(left);
        var second = Convert.FromHexString(right);
        return Math.Round(first.Select((value, index) => Math.Abs(value - second[index])).Average(), 2);
    }

    private static bool HasAvatar(Bitmap bitmap, Rectangle avatar)
    {
        var colors = new HashSet<int>();
        for (var y = avatar.Top; y < avatar.Bottom; y += 3)
        for (var x = avatar.Left; x < avatar.Right; x += 3)
            colors.Add(bitmap.GetPixel(x, y).ToArgb() & unchecked((int)0xFFF0F0F0));
        return colors.Count >= 4;
    }

    private static string AvatarSignature(Bitmap bitmap, Rectangle avatar)
    {
        var value = new StringBuilder(32);
        for (var y = 0; y < 4; y++)
        for (var x = 0; x < 4; x++)
        {
            var pixel = bitmap.GetPixel(avatar.Left + (2 * x + 1) * avatar.Width / 8,
                avatar.Top + (2 * y + 1) * avatar.Height / 8);
            value.Append((char)('A' + pixel.R / 64 * 16 + pixel.G / 64 * 4 + pixel.B / 64));
        }
        return value.ToString();
    }

    private static string TextWithin(IEnumerable<VisibleWord> words, Rectangle bounds) =>
        Normalize(string.Concat(words.Where(word => bounds.Contains(word.Bounds.Left, CenterY(word.Bounds)))
            .OrderBy(word => word.Bounds.Left).Select(word => word.Text)));

    private static int CenterY(Rectangle bounds) => bounds.Top + bounds.Height / 2;

    private static string Normalize(string text) =>
        string.Concat(text.Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c)));

    private string Hash(string text) =>
        Convert.ToHexString(HMACSHA256.HashData(identityKey ?? IdSalt, Encoding.UTF8.GetBytes(text)))[..24];

    internal static int Scale(int pixels, int dpi) => (int)Math.Round(pixels * dpi / 96.0);
}
