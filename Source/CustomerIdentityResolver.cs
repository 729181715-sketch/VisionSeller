using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PddP014Capture;

internal sealed record BlurryAvatarVector(
    byte[] Cells48,          // 4x4 spatial area-averaged RGB (48 bytes) — invariant to blur/subpixel jitter
    string ShortHash,
    int ColorBuckets4Bit,
    int LumaSpread,
    bool IsDistinct);

internal sealed record VisualSidebarCustomer(
    Rectangle RowBounds,
    Rectangle AvatarBounds,
    BlurryAvatarVector Avatar,
    string RawNickname,
    string FirstVisibleChar,
    bool IsHighlighted,
    bool InPendingSection,
    bool HasCountdown = false,
    bool HasAvatarRedDot = false,
    int? CountdownSeconds = null,
    ulong Preview = 0)
{
    // Scheduling evidence only. Never authorize a send from a sidebar row.
    internal ulong MessageStamp { get; init; }
}

internal sealed record VisualCustomerIdentity(
    string Status,                  // "resolved_visual_customer" | "unknown_identity"
    string? RejectionReason,        // null when resolved; explicit reason when rejected/unknown
    string StoreName,
    string StoreBasis,
    string? VisualCustomerKey,      // local visual tracking key ONLY (null when unknown)
    string? ConversationId,         // ALWAYS null: visual features are NEVER disguised as platform conversationId
    bool IsVisualIdentityOnly,      // ALWAYS true
    string HeaderNicknameRaw,
    string HeaderFirstChar,
    BlurryAvatarVector? HeaderAvatar,
    VisualSidebarCustomer? MatchedSidebarRow,
    double? BestAvatarDistance,
    double? RunnerUpAvatarDistance,
    int HighlightedRowCount,
    int VisibleSidebarRowCount,
    string Basis,
    IReadOnlyList<VisualSidebarCustomer>? SidebarRows = null);

/// <summary>
/// Resolve the current store and conversation independently of nickname OCR.
/// </summary>
internal static class CustomerIdentityResolver
{
    private static readonly Regex StripHeaderTags = new(@"(?:下单数|已收藏商品数|待复核|未读|点此添加备注).*$", RegexOptions.CultureInvariant);

    // Conservative distance thresholds for 4x4 blurred RGB vectors (0..255 per channel)
    internal const double MaxStrongAvatarDistance = 16.0;
    internal const double MaxSelectedAvatarDistance = 20.0;
    internal const double MinRunnerUpMargin = 10.0;
    internal const double SimilarAvatarCollisionThreshold = 16.0;

    public static VisualCustomerIdentity Resolve(Bitmap bitmap, int dpi, PaddleOcrRecEngine? recEngine)
    {
        int P(int px) => ListenerVision.Scale(px, dpi);
        var full = new Rectangle(Point.Empty, bitmap.Size);

        // 1. Store nameplate identification (exact 96-DPI hash first, PaddleOCR Rec fallback for any store/DPI)
        var (storeName, storeBasis) = ResolveStore(bitmap, dpi, recEngine);

        // 2. Always scan visible sidebar rows first (even if no chat header is open yet, InboundQueue still sees sidebar!)
        var sidebarRows = ScanSidebarRows(bitmap, dpi, recEngine);

        // 3. Header avatar + header nickname first visible char
        var headerAvatarBox = new Rectangle(P(376), P(119), P(32), P(32));
        var headerNickBox = Rectangle.FromLTRB(P(414), P(114), P(590), P(136));
        if (!full.Contains(headerAvatarBox) || !full.Contains(headerNickBox))
        {
            return Unknown("header_region_out_of_bounds", storeName, storeBasis, "", "", null, null, null, 0, sidebarRows.Count, "bounds_check")
                with { SidebarRows = sidebarRows };
        }

        string headerNickRaw = ReadNicknameMaskingBadges(bitmap, headerNickBox, recEngine, dpi);
        string headerFirstChar = ExtractFirstVisibleChar(headerNickRaw);

        if (CurrentChat.Enabled)
            return CurrentChat.Read(bitmap, dpi, storeName, storeBasis, headerNickRaw, headerFirstChar, sidebarRows);
        var headerAvatar = ComputeBlurryAvatar(bitmap, headerAvatarBox);
        if (headerAvatar is null || !HasForegroundAvatar(bitmap, headerAvatarBox))
        {
            return Unknown("no_open_chat_header", storeName, storeBasis, "", "", null, null, null, 0, sidebarRows.Count, "missing_header_avatar")
                with { SidebarRows = sidebarRows };
        }

        var resolved = ResolveFromFeatures(storeName, storeBasis, headerAvatar, headerNickRaw, headerFirstChar, sidebarRows);
        return resolved with { SidebarRows = sidebarRows };
    }

    internal static VisualCustomerIdentity ResolveFromFeatures(
        string storeName,
        string storeBasis,
        BlurryAvatarVector headerAvatar,
        string headerNickRaw,
        string headerFirstChar,
        IReadOnlyList<VisualSidebarCustomer> sidebarRows)
    {
        var highlighted = sidebarRows.Where(r => r.IsHighlighted).ToArray();

        // Hard Rule 1: Dual/multi highlight MUST reject auto-association!
        if (highlighted.Length > 1)
        {
            return Unknown("dual_highlight_rejected", storeName, storeBasis, headerNickRaw, headerFirstChar,
                headerAvatar, null, null, highlighted.Length, sidebarRows.Count, "multiple_highlighted_sidebar_rows");
        }

        // Rank all visible sidebar rows by blurred avatar distance
        var ranked = sidebarRows
            .Select(r => (Row: r, Dist: BlurryDistance(headerAvatar, r.Avatar)))
            .OrderBy(x => x.Dist)
            .ToArray();

        double? bestDist = ranked.Length > 0 ? ranked[0].Dist : null;
        double? runnerUpDist = ranked.Length > 1 ? ranked[1].Dist : null;

        // Case A: Exactly one highlighted sidebar row exists
        if (highlighted.Length == 1)
        {
            var sel = highlighted[0];
            double selDist = BlurryDistance(headerAvatar, sel.Avatar);
            var otherBest = ranked.Where(x => !ReferenceEquals(x.Row, sel)).FirstOrDefault();
            double? otherDist = otherBest.Row is not null ? otherBest.Dist : null;

            // Hard Rule 2: Header avatar MUST agree with highlighted sidebar avatar
            if (selDist > MaxSelectedAvatarDistance)
            {
                return Unknown("header_sidebar_avatar_mismatch", storeName, storeBasis, headerNickRaw, headerFirstChar,
                    headerAvatar, selDist, otherDist, highlighted.Length, sidebarRows.Count,
                    $"highlighted_avatar_dist={selDist:F2}_exceeds_{MaxSelectedAvatarDistance}");
            }

            // Never use display text to decide between similar rows.
            if (otherBest.Row is not null && otherBest.Dist <= SimilarAvatarCollisionThreshold &&
                otherBest.Dist - selDist < MinRunnerUpMargin)
                return Unknown("ambiguous_identical_or_similar_avatar", storeName, storeBasis, headerNickRaw, headerFirstChar,
                    headerAvatar, selDist, otherBest.Dist, highlighted.Length, sidebarRows.Count, "similar_sidebar_rows");
            if (!headerAvatar.IsDistinct && selDist > 5)
                return Unknown("ambiguous_default_avatar", storeName, storeBasis, headerNickRaw, headerFirstChar,
                    headerAvatar, selDist, otherDist, highlighted.Length, sidebarRows.Count, "weak_selected_row_match");
            // Display metadata only.
            if (string.IsNullOrWhiteSpace(headerNickRaw)) headerNickRaw = sel.RawNickname.Trim();
            if (string.IsNullOrWhiteSpace(headerFirstChar)) headerFirstChar = sel.FirstVisibleChar;
            var key = BuildVisualKey(storeName, headerAvatar.ShortHash);
            return new VisualCustomerIdentity(
                "resolved_visual_customer",
                null,
                storeName,
                storeBasis,
                key,
                ConversationId: null,
                IsVisualIdentityOnly: true,
                headerNickRaw,
                headerFirstChar,
                headerAvatar,
                sel,
                selDist,
                otherDist,
                highlighted.Length,
                sidebarRows.Count,
                "single_highlighted_row+blurry_avatar");
        }

        // Case B: No highlighted row visible in sidebar (e.g. customer scrolled below visible fold or sidebar highlight off)
        if (ranked.Length == 0)
        {
            return Unknown("no_visible_sidebar_rows", storeName, storeBasis, headerNickRaw, headerFirstChar,
                headerAvatar, null, null, 0, 0, "sidebar_empty_or_unlocated");
        }

        // Check if header avatar uniquely matches one visible sidebar row with clear margin
        var top = ranked[0];
        bool uniqueAvatarMatch = headerAvatar.IsDistinct && top.Dist <= MaxStrongAvatarDistance &&
            (ranked.Length == 1 || (ranked[1].Dist - top.Dist) >= MinRunnerUpMargin);

        if (!uniqueAvatarMatch)
        {
            // Check whether multiple similar/identical avatars caused the ambiguity
            bool collision = ranked.Length >= 2 && ranked[0].Dist <= SimilarAvatarCollisionThreshold &&
                (ranked[1].Dist - ranked[0].Dist) < MinRunnerUpMargin;
            var reason = collision ? "ambiguous_identical_or_similar_avatar"
                : !headerAvatar.IsDistinct ? "non_distinct_avatar_no_highlight"
                : "header_not_matched_in_visible_sidebar";
            return Unknown(reason, storeName, storeBasis, headerNickRaw, headerFirstChar,
                headerAvatar, bestDist, runnerUpDist, 0, sidebarRows.Count, $"top_dist={top.Dist:F2}");
        }

        if (string.IsNullOrWhiteSpace(headerNickRaw)) headerNickRaw = top.Row.RawNickname.Trim();
        if (string.IsNullOrWhiteSpace(headerFirstChar)) headerFirstChar = top.Row.FirstVisibleChar;
        var vKey = BuildVisualKey(storeName, headerAvatar.ShortHash);
        return new VisualCustomerIdentity(
            "resolved_visual_customer",
            null,
            storeName,
            storeBasis,
            vKey,
            ConversationId: null,
            IsVisualIdentityOnly: true,
            headerNickRaw,
            headerFirstChar,
            headerAvatar,
            top.Row,
            top.Dist,
            runnerUpDist,
            0,
            sidebarRows.Count,
            "unique_blurry_avatar_margin");
    }

    internal static (string StoreName, string Basis) ResolveStore(Bitmap bitmap, int dpi, PaddleOcrRecEngine? recEngine)
    {
        var rect = dpi == 96
            ? StoreBoundBuyer.Nameplate
            : new Rectangle(ListenerVision.Scale(StoreBoundBuyer.Nameplate.X, dpi),
                ListenerVision.Scale(StoreBoundBuyer.Nameplate.Y, dpi),
                ListenerVision.Scale(StoreBoundBuyer.Nameplate.Width, dpi),
                ListenerVision.Scale(StoreBoundBuyer.Nameplate.Height, dpi));
        var full = new Rectangle(Point.Empty, bitmap.Size);
        if (!full.Contains(rect))
            return ("unknown_store", "nameplate_out_of_bounds");

        if (dpi == 96)
        {
            var hash = MessageEvidence.Pixels(bitmap, rect);
            var exact = StoreBoundBuyer.Identify(hash);
            if (exact is not null)
                return (exact, "nameplate_96dpi_exact_sha256");
        }

        if (recEngine is not null)
        {
            var rec = recEngine.Recognize(bitmap, rect, rect, prePadded: true);
            var clean = rec.RawText.Trim();
            if (clean.Length >= 2)
                return (clean, "nameplate_paddle_ocr");
        }
        return ("unknown_store", "nameplate_unrecognized");
    }

    internal static List<VisualSidebarCustomer> ScanSidebarRows(Bitmap bitmap, int dpi, PaddleOcrRecEngine? recEngine)
    {
        int P(int px) => ListenerVision.Scale(px, dpi);
        var full = new Rectangle(Point.Empty, bitmap.Size);
        var rows = new List<VisualSidebarCustomer>();

        int regionLeft, dividerX, rowsTop, regionBottom;
        try
        {
            var layout = CustomerPaneLayout.Locate(bitmap, dpi);
            regionLeft = layout.Region.Left;
            dividerX = layout.DividerX;
            rowsTop = layout.RowsTop;
            regionBottom = layout.Region.Bottom;
        }
        catch
        {
            // Fallback when first row in "全部会话" is highlighted (#EAEAEA creates 2 horizontal edges in Locate)
            // or when collapsible headers shift queue edge: sidebar geometry in PddWorkbench is fixed at P(52)..P(352).
            regionLeft = P(50) + 1; // same divider + 1 convention as CustomerPaneLayout.Locate
            dividerX = P(352);
            rowsTop = P(292);
            regionBottom = bitmap.Height - P(30);
        }

        int X(int val) => regionLeft - 1 + P(val - 50);
        int avCenterX = X(79);
        int avLeft = avCenterX - P(16);
        int avSize = P(32);
        int rowLeft = X(53);
        int rowRight = dividerX - P(14);
        int scanTop = Math.Max(rowsTop, P(240));
        int scanBottom = Math.Min(bitmap.Height - P(42), regionBottom - P(18));

        if (avLeft < 0 || avLeft + avSize >= bitmap.Width || rowRight <= rowLeft + P(100))
            return rows;

        // A pale edge or a clipped portrait can shift the detected vertical span.
        // Use the unread dot only within a few pixels of that independent estimate.
        var strip = Rectangle.Intersect(full, Rectangle.FromLTRB(avLeft + P(20), scanTop, avLeft + P(38), scanBottom));
        var dots = strip.Width > 0 && strip.Height > 0
            ? ListenerVision.FindBadges(bitmap, strip, dpi)
                .Where(b => b.Width <= P(13) && b.Height <= P(13)).ToArray()
            : [];
        string SidebarName(int top)
        {
            // Keep the left radical and some blank margin. A wide, nearly empty crop
            // made the OCR split one masked character into two or lose its left half.
            var box = new Rectangle(X(97), top + P(3), P(68), P(22));
            if (full.Contains(box))
            {
                string shortName = ReadNicknameMaskingBadges(bitmap, box, recEngine, dpi);
                if (shortName.Contains('*') && ExtractFirstVisibleChar(shortName).Length > 0)
                    return shortName;
            }
            var wide = Rectangle.FromLTRB(X(101), top + P(5), Math.Min(X(225), rowRight - P(55)), top + P(26));
            return full.Contains(wide) ? ReadNicknameMaskingBadges(bitmap, wide, recEngine, dpi) : "";
        }

        // Scan vertical column at avatar X for distinct 32x32 circular avatar centers (pure visual, no WinOCR needed!).
        var rowFgScore = new double[bitmap.Height];
        for (int y = scanTop; y < scanBottom; y++)
        {
            // Compare avatar column pixels against sidebar white/gray background at avLeft - 4
            var bgPx = bitmap.GetPixel(Math.Max(0, avLeft - P(4)), y);
            int fg = 0;
            for (int dx = P(4); dx < avSize - P(4); dx += 2)
            {
                var c = bitmap.GetPixel(avLeft + dx, y);
                int diff = Math.Max(Math.Abs(c.R - bgPx.R), Math.Max(Math.Abs(c.G - bgPx.G), Math.Abs(c.B - bgPx.B)));
                if (diff >= 9) fg++;
            }
            rowFgScore[y] = (double)fg / Math.Max(1, (avSize - P(8)) / 2);
        }

        // Group contiguous avatar vertical spans of height ~20..36px
        int start = -1;
        for (int y = scanTop; y <= scanBottom; y++)
        {
            bool active = y < scanBottom && rowFgScore[y] >= 0.35;
            if (active && start < 0)
            {
                start = y;
            }
            else if (!active && start >= 0)
            {
                int spanH = y - start;
                if (spanH >= P(18) && spanH <= P(38))
                {
                    int cy = (start + y) / 2;
                    foreach (var dot in dots)
                    {
                        int center = dot.Top + dot.Height / 2 + P(12);
                        if (Math.Abs(center - cy) <= P(4)) { cy = center; break; }
                    }
                    int avTop = cy - avSize / 2;
                    int rowTop = cy - P(25);
                    var avRect = new Rectangle(avLeft, avTop, avSize, avSize);
                    var rowRect = Rectangle.FromLTRB(rowLeft, rowTop, rowRight, rowTop + P(50));

                    if (full.Contains(avRect) && full.Contains(rowRect) &&
                        !rows.Any(prev => Math.Abs(prev.RowBounds.Top - rowRect.Top) < P(38)))
                    {
                        var vec = ComputeBlurryAvatar(bitmap, avRect);
                        if (vec is not null)
                        {
                            bool highlighted = IsRowHighlighted(bitmap, rowRect, dpi);
                            var countdownRect = Rectangle.FromLTRB(rowRect.Right - P(96), rowRect.Top + P(22), rowRect.Right, rowRect.Bottom);
                            bool hasCountdown = HasCountdownRed(bitmap, countdownRect, dpi);
                            int? countdownSec = hasCountdown ? TryReadCountdownSeconds(bitmap, countdownRect, recEngine, dpi) : null;
                            // Also detect avatar-corner red unread dot/badge (used on "全部会话" tab where no right countdown is shown!)
                            var badgeArea = Rectangle.Intersect(full, new Rectangle(avRect.Right - P(10), avRect.Top - P(6), P(18), P(18)));
                            bool hasAvatarRedDot = badgeArea.Width >= P(6) && badgeArea.Height >= P(6) &&
                                ListenerVision.FindBadges(bitmap, badgeArea, dpi).Count > 0;
                            bool inPending = hasCountdown || hasAvatarRedDot;
                            string rawNick = SidebarName(rowRect.Top);
                            string firstChar = ExtractFirstVisibleChar(rawNick);
                            rows.Add(new VisualSidebarCustomer(rowRect, avRect, vec, rawNick, firstChar, highlighted, inPending,
                                hasCountdown, hasAvatarRedDot, countdownSec));
                        }
                    }
                }
                start = -1;
            }
        }

        // Pale/default portraits can disappear against the white background. Recover
        // only a plausible row with a real avatar-corner badge.
        foreach (var badge in dots)
        {
            int cy = badge.Top + badge.Height / 2 + P(12);
            int top = cy - P(25);
            var bounds = Rectangle.FromLTRB(rowLeft, top, rowRight, top + P(50));
            if (!full.Contains(bounds) || top < scanTop - P(4) ||
                rows.Any(r => Math.Abs(r.RowBounds.Top - top) < P(38))) continue;
            var avatar = new Rectangle(avLeft, cy - avSize/2, avSize, avSize);
            if (ComputeBlurryAvatar(bitmap, avatar) is not { } vector) continue;
            string name = SidebarName(top);
            var clock = Rectangle.FromLTRB(rowRight - P(96), top + P(22), rowRight, bounds.Bottom);
            bool timed = HasCountdownRed(bitmap, clock, dpi);
            rows.Add(new(bounds, avatar, vector, name, ExtractFirstVisibleChar(name), IsRowHighlighted(bitmap, bounds, dpi),
                true, timed, true, timed ? TryReadCountdownSeconds(bitmap, clock, recEngine, dpi) : null));
        }
        rows.Sort((a,b) => a.RowBounds.Top.CompareTo(b.RowBounds.Top));
        for (int i = 0; i < rows.Count; i++)
        {
            if (!rows[i].InPendingSection) continue;
            // Project only message ink, excluding avatar, time, badge, selection background and countdown.
            var box = rows[i].RowBounds;
            ulong signature = 0;
            for (int col = 0; col < 63; col++)
            {
                int x = box.Left + P(50 + 2 * col);
                if (x >= box.Right - P(96)) break;
                int ink = 0;
                for (int y = box.Top + P(27); y < box.Bottom - P(3); y++)
                    if (bitmap.GetPixel(x, y).G < 195) ink++;
                if (ink >= P(3)) signature |= 1UL << col;
            }
            // The second line alone cannot distinguish identical dispute notices.
            // Add the displayed message time, excluding the changing wait timer.
            // No nickname, portrait or order badge contributes to this stamp.
            ulong stamp=14695981039346656037UL;
            void Ink(int left,int top,int right,int bottom)
            {
                for(int y=box.Top+P(top);y<box.Top+P(bottom);y++)
                    for(int x=left;x<right;x++)
                        stamp=unchecked((stamp ^ (bitmap.GetPixel(x,y).G<189 ? 1UL:0UL))*1099511628211UL);
            }
            Ink(box.Left+P(48),26,box.Right-P(103),47);
            Ink(box.Right-P(49),5,box.Right-P(9),23);
            rows[i] = rows[i] with { Preview = signature | (1UL << 63), MessageStamp=stamp };
        }
        return rows;
    }

    internal static BlurryAvatarVector? ComputeBlurryAvatar(Bitmap bitmap, Rectangle avatarBox)
    {
        var full = new Rectangle(Point.Empty, bitmap.Size);
        var box = Rectangle.Intersect(full, avatarBox);
        if (box.Width < 16 || box.Height < 16)
            return null;

        // Crop inner 75% square to ignore circular corner background pixels, then downsample to 4x4 area averages.
        int insetX = Math.Max(2, box.Width / 8);
        int insetY = Math.Max(2, box.Height / 8);
        var inner = Rectangle.FromLTRB(box.Left + insetX, box.Top + insetY, box.Right - insetX, box.Bottom - insetY);
        if (inner.Width < 8 || inner.Height < 8)
            return null;

        var cells = new byte[48];
        var buckets = new HashSet<(int, int, int)>();
        int minLuma = 255, maxLuma = 0;

        using var crop = bitmap.Clone(inner, PixelFormat.Format32bppArgb);
        var data = crop.LockBits(new Rectangle(Point.Empty, crop.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = Math.Abs(data.Stride);
            var buf = new byte[stride * crop.Height];
            for (int y = 0; y < crop.Height; y++)
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), buf, y * stride, stride);

            int idx = 0;
            for (int gy = 0; gy < 4; gy++)
            {
                int y1 = gy * crop.Height / 4;
                int y2 = Math.Max(y1 + 1, (gy + 1) * crop.Height / 4);
                for (int gx = 0; gx < 4; gx++)
                {
                    int x1 = gx * crop.Width / 4;
                    int x2 = Math.Max(x1 + 1, (gx + 1) * crop.Width / 4);
                    long sr = 0, sg = 0, sb = 0, cnt = 0;
                    for (int y = y1; y < y2; y++)
                    {
                        int ro = y * stride;
                        for (int x = x1; x < x2; x++)
                        {
                            int p = ro + x * 4;
                            sb += buf[p];
                            sg += buf[p + 1];
                            sr += buf[p + 2];
                            cnt++;
                        }
                    }
                    byte mr = (byte)(sr / cnt);
                    byte mg = (byte)(sg / cnt);
                    byte mb = (byte)(sb / cnt);
                    cells[idx++] = mr;
                    cells[idx++] = mg;
                    cells[idx++] = mb;
                    buckets.Add((mr >> 4, mg >> 4, mb >> 4));
                    int luma = (mr * 299 + mg * 587 + mb * 114) / 1000;
                    if (luma < minLuma) minLuma = luma;
                    if (luma > maxLuma) maxLuma = luma;
                }
            }
        }
        finally
        {
            crop.UnlockBits(data);
        }

        var shortHash = Convert.ToHexString(SHA256.HashData(cells))[..12];
        int spread = maxLuma - minLuma;
        bool distinct = buckets.Count >= 5 && spread >= 32;
        return new BlurryAvatarVector(cells, shortHash, buckets.Count, spread, distinct);
    }

    internal static double BlurryDistance(BlurryAvatarVector a, BlurryAvatarVector b)
    {
        long sum = 0;
        for (int i = 0; i < 48; i++)
            sum += Math.Abs(a.Cells48[i] - b.Cells48[i]);
        return Math.Round(sum / 48.0, 2);
    }

    internal static string ExtractFirstVisibleChar(string rawNickname)
    {
        if (string.IsNullOrWhiteSpace(rawNickname))
            return "";
        var cleaned = StripHeaderTags.Replace(rawNickname.Normalize(NormalizationForm.FormKC).Trim(), "").Trim();
        foreach (var ch in cleaned)
        {
            if (char.IsWhiteSpace(ch) || ch == '*')
                continue;
            return ch.ToString();
        }
        return "";
    }


    private static bool HasForegroundAvatar(Bitmap bitmap, Rectangle box)
    {
        var bg = bitmap.GetPixel(Math.Max(0, box.Left - 4), box.Top + box.Height / 2);
        int fg = 0, total = 0;
        for (int y = box.Top + 4; y < box.Bottom - 4; y += 2)
        for (int x = box.Left + 4; x < box.Right - 4; x += 2)
        {
            var c = bitmap.GetPixel(x, y);
            int diff = Math.Max(Math.Abs(c.R - bg.R), Math.Max(Math.Abs(c.G - bg.G), Math.Abs(c.B - bg.B)));
            if (diff >= 8) fg++;
            total++;
        }
        return total > 0 && fg >= total * 0.25;
    }

    private static bool IsRowHighlighted(Bitmap bitmap, Rectangle rowRect, int dpi)
    {
        int P(int px) => ListenerVision.Scale(px, dpi);
        // Sample 5 background points across the right/bottom interior of the row (immune to text/tags).
        int hits = 0;
        int[] xs = [rowRect.Right - P(8), rowRect.Right - P(22), rowRect.Right - P(42), rowRect.Left + P(8), rowRect.Left + P(120)];
        int y = Math.Clamp(rowRect.Bottom - P(6), rowRect.Top + 2, rowRect.Bottom - 2);
        foreach (var x in xs)
        {
            if (x < rowRect.Left || x >= rowRect.Right) continue;
            var c = bitmap.GetPixel(x, y);
            // PDD Workbench active row highlight is either warm beige/cream (R>=227, G>=210, R-B>=10)
            // OR soft cool selection gray/blue (#E9EDF2 / #EDF2FA / #EBEBEB, clearly darker than #FFFFFF row bg).
            bool warmHighlight = c.R >= 225 && c.G is >= 208 and <= 241 && (c.R - c.B) >= 10;
            bool coolGrayHighlight = c.R is >= 218 and <= 242 && c.G is >= 222 and <= 244 && c.B is >= 226 and <= 248 &&
                (255 - c.R) >= 13;
            if (coolGrayHighlight || (!CurrentChat.Enabled && warmHighlight))
                hits++;
        }
        return hits >= 3;
    }

    internal static bool HasCountdownRed(Bitmap bitmap, Rectangle area, int dpi)
    {
        var clipped = Rectangle.Intersect(new Rectangle(Point.Empty, bitmap.Size), area);
        if (clipped.Width < 4 || clipped.Height < 4) return false;
        int red = 0;
        int need = Math.Max(8, ListenerVision.Scale(10, dpi));
        for (int y = clipped.Top; y < clipped.Bottom; y++)
        for (int x = clipped.Left; x < clipped.Right; x++)
        {
            var c = bitmap.GetPixel(x, y);
            if (c.R >= 200 && c.R - c.G >= 60 && c.R - c.B >= 60 && c.G <= 145)
                if (++red >= need) return true;
        }
        return false;
    }

    internal static int? TryReadCountdownSeconds(Bitmap bitmap, Rectangle area, PaddleOcrRecEngine? recEngine, int dpi)
    {
        if (recEngine is null) return null;
        var clipped = Rectangle.Intersect(new Rectangle(Point.Empty, bitmap.Size), area);
        if (clipped.Width < 12 || clipped.Height < 8) return null;
        var res = recEngine.Recognize(bitmap, clipped, clipped, prePadded: true);
        if (res.Confidence < 0.55f || string.IsNullOrWhiteSpace(res.RawText)) return null;
        return ParseCountdownSecondsText(res.RawText);
    }

    internal static int? ParseCountdownSecondsText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var mSec = Regex.Match(text, @"(?<sec>\d{1,4})\s*秒", RegexOptions.CultureInvariant);
        if (mSec.Success && int.TryParse(mSec.Groups["sec"].Value, out int s))
            return s;
        var mColon = Regex.Match(text, @"(?<mm>\d{1,2})\s*[:：]\s*(?<ss>\d{2})", RegexOptions.CultureInvariant);
        if (mColon.Success && int.TryParse(mColon.Groups["mm"].Value, out int mm) && int.TryParse(mColon.Groups["ss"].Value, out int ss))
            return mm * 60 + ss;
        return null;
    }

    /// <summary>
    /// Reads a single-line nickname while masking out trailing colored pill badges ([男], [女], [下单数(1)], [已收藏])
    /// with the row's own background color, preserving full horizontal width for CTC sequence recognition so short CJK
    /// Keep masked names separate from surrounding text.
    /// </summary>
    private static string ReadNicknameMaskingBadges(Bitmap bitmap, Rectangle rect, PaddleOcrRecEngine? recEngine, int dpi)
    {
        if (recEngine is null || rect.Width < 12 || rect.Height < 8) return "";
        int P(int px) => ListenerVision.Scale(px, dpi);
        int minBadgeHeight = Math.Max(12, P(14));
        int startX = P(10);

        using var clone = bitmap.Clone(rect, PixelFormat.Format32bppArgb);
        int cutX = -1;
        for (int x = startX; x < clone.Width; x++)
        {
            int chromaPixels = 0;
            for (int y = 0; y < clone.Height; y++)
            {
                var c = clone.GetPixel(x, y);
                int max = Math.Max(c.R, Math.Max(c.G, c.B));
                int min = Math.Min(c.R, Math.Min(c.G, c.B));
                if (max - min >= 45)
                    chromaPixels++;
            }
            if (chromaPixels >= minBadgeHeight)
            {
                cutX = Math.Max(P(8), x - P(1));
                break;
            }
        }

        int ocrWidth = clone.Width;
        if (cutX > 0)
        {
            var bg = clone.GetPixel(1, 1);
            using var g = Graphics.FromImage(clone);
            using var brush = new SolidBrush(bg);
            g.FillRectangle(brush, cutX, 0, clone.Width - cutX, clone.Height);
            ocrWidth = Math.Clamp(cutX + P(28), P(68), clone.Width);
        }

        var localBox = new Rectangle(0, 0, ocrWidth, clone.Height);
        var res = recEngine.Recognize(clone, localBox, localBox, prePadded: true);
        return res.Confidence >= 0.55f ? res.RawText.Trim() : "";
    }

    internal static string DisplayNickname(string? header, string? matchedSidebar, string? firstChar, string avatarHash)
    {
        if (!string.IsNullOrWhiteSpace(header)) return header.Trim();
        if (!string.IsNullOrWhiteSpace(matchedSidebar)) return matchedSidebar.Trim();
        if (!string.IsNullOrWhiteSpace(firstChar)) return firstChar.Trim() + "***";
        // This label is for display only; never use it as an identity/matching feature.
        return $"未识别昵称[{avatarHash}]";
    }

    internal static string BuildVisualKey(string store, string avatarShortHash) =>
        $"visual:{store}:_:{avatarShortHash}";

    private static VisualCustomerIdentity Unknown(
        string reason, string store, string storeBasis, string nickRaw, string firstChar,
        BlurryAvatarVector? avatar, double? bestDist, double? runnerUpDist, int hlCount, int visCount, string basis) =>
        new("unknown_identity", reason, store, storeBasis, null, null, true, nickRaw, firstChar,
            avatar, null, bestDist, runnerUpDist, hlCount, visCount, basis);
}
