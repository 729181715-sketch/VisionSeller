using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace PddP014Capture;

internal sealed record LocatedElement(
    string Kind,
    Rectangle BubbleBounds,
    IReadOnlyList<Rectangle> TextLineBounds,
    bool HasLeftAvatar,
    bool HasRightAvatar);

internal sealed record BubbleLocatorResult(
    Rectangle ChatRegion,
    IReadOnlyList<LocatedElement> Elements,
    double LocateMs);

internal sealed record PaddleRecResult(string RawText, float Confidence);

internal sealed record AutoBubbleLine(
    string RawText,
    float Confidence,
    Rectangle LineBounds,
    Rectangle BubbleBounds,
    string ElementKind);

internal sealed record AutoBubbleOcrResult(
    string EngineName,
    BubbleLocatorResult Located,
    IReadOnlyList<AutoBubbleLine> BubbleLines,
    IReadOnlyList<VisibleLine> VisibleLines,
    double LocateMs,
    double OcrMs)
{
    public double TotalMs => LocateMs + OcrMs;
}

/// <summary>
/// Pure-pixel automatic chat bubble and UI element locator operating directly on original WGC PNG coordinates.
/// Isolates avatars, top alert banners, floating status pills, robot suggestion cards, structured product/refund cards,
/// non-text emoji bubbles, and centered system notices / timestamps without relying on hardcoded bubble coordinates.
/// </summary>
internal static class ChatBubbleLocator
{
    internal static BubbleLocatorResult Locate(Bitmap bitmap, Rectangle chatRegion, int dpi)
    {
        var sw = Stopwatch.StartNew();
        int P(int px) => ListenerVision.Scale(px, dpi);
        var full = new Rectangle(Point.Empty, bitmap.Size);
        var chat = Rectangle.Intersect(full, chatRegion);
        if (chat.Width < P(200) || chat.Height < P(100))
            return new(chat, [], sw.Elapsed.TotalMilliseconds);

        var (bgra, stride) = CopyBgra(bitmap, chat);
        int w = chat.Width;
        int h = chat.Height;

        // Detect top alert banner height (red/yellow full-width warning strip inside chat top)
        // AND bottom full-bleed white input toolbar top (when etiquette banner pushes input box higher into chat region!).
        int contentTopLocal = DetectTopBannerBottom(bgra, stride, w, h, P);
        int contentBottomLocal = DetectBottomInputTop(bgra, stride, w, h, P);

        // Build white, blue, and orange-stripe binary masks inside the bubble band (excluding left/right avatar columns).
        int bandLeft = Math.Clamp(P(46), 0, w - 1);
        int bandRight = Math.Clamp(w - P(44), bandLeft + 1, w);

        var whiteMask = new bool[w * h];
        var blueMask = new bool[w * h];
        var orangeMask = new bool[w * h];

        for (int y = contentTopLocal; y < contentBottomLocal; y++)
        {
            int rowOff = y * stride;
            int idxRow = y * w;
            for (int x = bandLeft; x < bandRight; x++)
            {
                int p = rowOff + x * 4;
                int b = bgra[p];
                int g = bgra[p + 1];
                int r = bgra[p + 2];
                if (r >= 248 && g >= 248 && b >= 248)
                    whiteMask[idxRow + x] = true;
                else if (r >= 190 && g >= 218 && b >= 240 && (b - r) >= 14 && (g - r) >= 6)
                    blueMask[idxRow + x] = true;
                else if (r >= 220 && g is >= 130 and <= 205 && b <= 60 && (r - b) >= 170)
                    orangeMask[idxRow + x] = true;
            }
        }

        // Separable morphological closing to fill interior text holes without merging separate vertical bubbles.
        var whiteClosed = MorphClose(whiteMask, w, h, rx: Math.Max(3, P(5)), ry: Math.Max(3, P(4)));
        var blueClosed = MorphClose(blueMask, w, h, rx: Math.Max(3, P(5)), ry: Math.Max(2, P(3)));

        var whiteBoxes = ExtractComponents(whiteClosed, w, h, minW: P(28), minH: P(24), minArea: P(520));
        var blueBoxes = ExtractComponents(blueClosed, w, h, minW: P(28), minH: P(24), minArea: P(520));

        var elements = new List<LocatedElement>();
        var suggestionCardsLocal = new List<Rectangle>();

        // 1. Classify white containers first (suggestion cards, structured cards, buyer text bubbles).
        foreach (var box in whiteBoxes)
        {
            // Skip top-right floating robot status pill ("暂停接待" / "接待中" / "已退出接待").
            if (box.Top <= contentTopLocal + P(44) && box.Left >= w - P(220) && box.Height <= P(36))
                continue;
            // Skip square merchant logo avatar in right column if partially inside band.
            if (box.Left >= w - P(74) && box.Width <= P(42))
                continue;

            var globalBox = new Rectangle(chat.X + box.X, chat.Y + box.Y, box.Width, box.Height);
            bool hasLeftAv = HasAvatarInColumn(bgra, stride, w, h, P(12), P(48), box.Top - P(4), box.Top + P(36));
            bool hasRightAv = HasAvatarInColumn(bgra, stride, w, h, w - P(68), w - P(30), box.Top - P(28), box.Top + P(34));

            // Signal A: Orange vertical stripe along left edge -> robot_suggestion_card
            if (HasOrangeStripe(orangeMask, w, h, box, P))
            {
                suggestionCardsLocal.Add(box);
                elements.Add(new("robot_suggestion_card", globalBox, [], hasLeftAv, hasRightAv));
                continue;
            }

            // Signal B: Centered wide white card (product source card / refund card / exchange card)
            double cx = box.Left + box.Width / 2.0;
            double midX = w / 2.0;
            if (Math.Abs(cx - midX) <= P(36) && box.Width >= P(260) && box.Height >= P(75))
            {
                elements.Add(new("structured_card", globalBox, [], hasLeftAv, hasRightAv));
                continue;
            }

            // Signal C: Left-aligned white container
            if (box.Left <= P(72))
            {
                // Buyer-sent product card has an embedded dense non-white product thumbnail (>=36x36)
                if (HasEmbeddedThumbnail(bgra, stride, w, h, box, P))
                {
                    elements.Add(new("structured_card", globalBox, [], hasLeftAv, hasRightAv));
                    continue;
                }

                // Skip severely top-clipped partial sliver (touches top with height < 26px)
                if (box.Top <= contentTopLocal + P(2) && box.Height < P(26))
                    continue;

                var lineBoxes = SegmentTextLinesInBubble(bgra, stride, w, h, box, chat.Location, isBlue: false, P);
                if (lineBoxes.Count == 0)
                {
                    elements.Add(new("non_text_bubble", globalBox, [], hasLeftAv, hasRightAv));
                }
                else
                {
                    elements.Add(new("white_text_bubble", globalBox, lineBoxes, hasLeftAv, hasRightAv));
                }
                continue;
            }

            // Right-side white container without orange stripe (e.g. quick-FAQ prompt box) -> structured_card
            if (box.Width >= P(140) && box.Height >= P(45))
                elements.Add(new("structured_card", globalBox, [], hasLeftAv, hasRightAv));
        }

        // 2. Classify blue containers (service / robot chat bubbles; exclude blue previews inside suggestion cards & card buttons).
        foreach (var box in blueBoxes)
        {
            if (suggestionCardsLocal.Any(card => card.IntersectsWith(box)))
                continue;

            // Real service/robot bubbles are strictly right-aligned near chat.Right - 73 (band right edge).
            if (box.Right < w - P(92))
                continue;

            var globalBox = new Rectangle(chat.X + box.X, chat.Y + box.Y, box.Width, box.Height);
            bool hasLeftAv = HasAvatarInColumn(bgra, stride, w, h, P(12), P(48), box.Top - P(4), box.Top + P(36));
            bool hasRightAv = HasAvatarInColumn(bgra, stride, w, h, w - P(68), w - P(30), box.Top - P(28), box.Top + P(34));

            var lineBoxes = SegmentTextLinesInBubble(bgra, stride, w, h, box, chat.Location, isBlue: true, P);
            if (lineBoxes.Count == 0)
            {
                elements.Add(new("non_text_bubble", globalBox, [], hasLeftAv, hasRightAv));
            }
            else
            {
                // Tighten bubble bounds tightly around actual blue fill excluding any merged top robot badge gap.
                var tightTop = Math.Max(box.Top, lineBoxes[0].Top - chat.Y - P(11));
                var tightenedGlobal = Rectangle.FromLTRB(globalBox.Left, chat.Y + tightTop, globalBox.Right, globalBox.Bottom);
                elements.Add(new("blue_text_bubble", tightenedGlobal, lineBoxes, hasLeftAv, hasRightAv));
            }
        }

        // 3. Detect centered unboxed system notices / timestamps / dark floating toasts outside all white/blue containers.
        var occupiedLocal = elements.Select(e =>
            new Rectangle(e.BubbleBounds.X - chat.X, e.BubbleBounds.Y - chat.Y, e.BubbleBounds.Width, e.BubbleBounds.Height)).ToList();
        var notices = DetectCenteredSystemOrTimeBands(bgra, stride, w, contentBottomLocal, contentTopLocal, occupiedLocal, chat.Location, P);
        elements.AddRange(notices);

        elements.Sort((a, b) => a.BubbleBounds.Top != b.BubbleBounds.Top
            ? a.BubbleBounds.Top.CompareTo(b.BubbleBounds.Top)
            : a.BubbleBounds.Left.CompareTo(b.BubbleBounds.Left));

        sw.Stop();
        return new(chat, elements, Math.Round(sw.Elapsed.TotalMilliseconds, 2));
    }

    private static (byte[] Data, int Stride) CopyBgra(Bitmap bitmap, Rectangle region)
    {
        using var crop = bitmap.Clone(region, PixelFormat.Format32bppArgb);
        var data = crop.LockBits(new Rectangle(Point.Empty, crop.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = Math.Abs(data.Stride);
            var buffer = new byte[stride * crop.Height];
            for (int y = 0; y < crop.Height; y++)
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), buffer, y * stride, stride);
            return (buffer, stride);
        }
        finally
        {
            crop.UnlockBits(data);
        }
    }

    private static int DetectTopBannerBottom(byte[] bgra, int stride, int w, int h, Func<int, int> P)
    {
        int maxScanY = Math.Min(h, P(48));
        int bannerBottom = 0;
        for (int y = 0; y < maxScanY; y++)
        {
            int rowOff = y * stride;
            int tinted = 0;
            int total = 0;
            for (int x = P(20); x < w - P(20); x += 4)
            {
                int p = rowOff + x * 4;
                int b = bgra[p], g = bgra[p + 1], r = bgra[p + 2];
                total++;
                // Red/pink alert banner (#FFF1F0 / #FEEFEF) or yellow warning banner (#FFFBE6 / #FFF7CC)
                bool pinkBanner = r >= 245 && g is >= 225 and <= 245 && b is >= 225 and <= 245 && (r - b) >= 6;
                bool yellowBanner = r >= 248 && g >= 238 && b <= 228 && (r - b) >= 20;
                if (pinkBanner || yellowBanner)
                    tinted++;
            }
            if (total > 0 && tinted >= total * 0.65)
                bannerBottom = y + 1;
        }
        return bannerBottom > P(12) ? Math.Min(h - 1, bannerBottom + P(2)) : 0;
    }

    private static int DetectBottomInputTop(byte[] bgra, int stride, int w, int h, Func<int, int> P)
    {
        // In the gray (#F3F3F3) chat viewport, left/right avatar margins (x=4..34 and x=w-36..w-14) are #F3F3F3.
        // When the bottom input box / toolbar intrudes into chatRegion (e.g. when etiquette banner expands),
        // it forms a full-bleed #FFFFFF band spanning left margin + interior + right margin simultaneously.
        int startScanY = Math.Max(P(120), h * 60 / 100);
        int consecutiveFullBleedWhite = 0;
        int firstWhiteY = -1;

        for (int y = startScanY; y < h; y++)
        {
            int rowOff = y * stride;
            bool leftMarginWhite = true;
            for (int x = P(4); x <= P(30) && x < w; x += 4)
            {
                int p = rowOff + x * 4;
                if (bgra[p] < 250 || bgra[p + 1] < 250 || bgra[p + 2] < 250) { leftMarginWhite = false; break; }
            }

            bool rightMarginWhite = true;
            for (int x = Math.Max(0, w - P(34)); x <= w - P(14) && x < w; x += 4)
            {
                int p = rowOff + x * 4;
                if (bgra[p] < 250 || bgra[p + 1] < 250 || bgra[p + 2] < 250) { rightMarginWhite = false; break; }
            }

            int whiteSpan = 0, samples = 0;
            if (leftMarginWhite && rightMarginWhite)
            {
                for (int x = P(6); x < w - P(14); x += 8)
                {
                    int p = rowOff + x * 4;
                    samples++;
                    if (bgra[p] >= 249 && bgra[p + 1] >= 249 && bgra[p + 2] >= 249)
                        whiteSpan++;
                }
            }

            if (leftMarginWhite && rightMarginWhite && samples > 0 && whiteSpan >= samples * 0.88)
            {
                if (consecutiveFullBleedWhite == 0) firstWhiteY = y;
                consecutiveFullBleedWhite++;
                if (consecutiveFullBleedWhite >= 3)
                    return Math.Max(P(80), firstWhiteY - P(2));
            }
            else
            {
                consecutiveFullBleedWhite = 0;
                firstWhiteY = -1;
            }
        }

        return h;
    }

    private static bool[] MorphClose(bool[] src, int w, int h, int rx, int ry)
    {
        // Dilate H -> Dilate V -> Erode H -> Erode V (O(W*H) via running prefix counts).
        var dH = DilateH(src, w, h, rx);
        var dHV = DilateV(dH, w, h, ry);
        var eH = ErodeH(dHV, w, h, rx);
        return ErodeV(eH, w, h, ry);
    }

    private static bool[] DilateH(bool[] src, int w, int h, int r)
    {
        var dst = new bool[w * h];
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            int count = 0;
            for (int x = 0; x <= Math.Min(w - 1, r); x++)
                if (src[row + x]) count++;
            for (int x = 0; x < w; x++)
            {
                dst[row + x] = count > 0;
                int remove = x - r;
                if (remove >= 0 && src[row + remove]) count--;
                int add = x + r + 1;
                if (add < w && src[row + add]) count++;
            }
        }
        return dst;
    }

    private static bool[] DilateV(bool[] src, int w, int h, int r)
    {
        var dst = new bool[w * h];
        for (int x = 0; x < w; x++)
        {
            int count = 0;
            for (int y = 0; y <= Math.Min(h - 1, r); y++)
                if (src[y * w + x]) count++;
            for (int y = 0; y < h; y++)
            {
                dst[y * w + x] = count > 0;
                int remove = y - r;
                if (remove >= 0 && src[remove * w + x]) count--;
                int add = y + r + 1;
                if (add < h && src[add * w + x]) count++;
            }
        }
        return dst;
    }

    private static bool[] ErodeH(bool[] src, int w, int h, int r)
    {
        var dst = new bool[w * h];
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            int zeros = 0;
            for (int x = 0; x <= Math.Min(w - 1, r); x++)
                if (!src[row + x]) zeros++;
            for (int x = 0; x < w; x++)
            {
                dst[row + x] = zeros == 0 && x >= r && x < w - r;
                int remove = x - r;
                if (remove >= 0 && !src[row + remove]) zeros--;
                int add = x + r + 1;
                if (add < w && !src[row + add]) zeros++;
            }
        }
        return dst;
    }

    private static bool[] ErodeV(bool[] src, int w, int h, int r)
    {
        var dst = new bool[w * h];
        for (int x = 0; x < w; x++)
        {
            int zeros = 0;
            for (int y = 0; y <= Math.Min(h - 1, r); y++)
                if (!src[y * w + x]) zeros++;
            for (int y = 0; y < h; y++)
            {
                dst[y * w + x] = zeros == 0 && y >= r && y < h - r;
                int remove = y - r;
                if (remove >= 0 && !src[remove * w + x]) zeros--;
                int add = y + r + 1;
                if (add < h && !src[add * w + x]) zeros++;
            }
        }
        return dst;
    }

    private static List<Rectangle> ExtractComponents(bool[] mask, int w, int h, int minW, int minH, int minArea)
    {
        var visited = new bool[w * h];
        var result = new List<Rectangle>();
        var queue = new Queue<int>();

        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                int start = row + x;
                if (!mask[start] || visited[start])
                    continue;
                visited[start] = true;
                queue.Enqueue(start);
                int minX = x, maxX = x, minY = y, maxY = y, area = 0;
                while (queue.TryDequeue(out int cur))
                {
                    area++;
                    int cx = cur % w;
                    int cy = cur / w;
                    if (cx < minX) minX = cx;
                    if (cx > maxX) maxX = cx;
                    if (cy < minY) minY = cy;
                    if (cy > maxY) maxY = cy;

                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int ny = cy + dy;
                        if ((uint)ny >= (uint)h) continue;
                        int nRow = ny * w;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = cx + dx;
                            if ((uint)nx >= (uint)w) continue;
                            int nIdx = nRow + nx;
                            if (mask[nIdx] && !visited[nIdx])
                            {
                                visited[nIdx] = true;
                                queue.Enqueue(nIdx);
                            }
                        }
                    }
                }
                int bw = maxX - minX + 1;
                int bh = maxY - minY + 1;
                if (bw >= minW && bh >= minH && area >= minArea)
                    result.Add(new Rectangle(minX, minY, bw, bh));
            }
        }
        return result;
    }

    private static bool HasOrangeStripe(bool[] orangeMask, int w, int h, Rectangle box, Func<int, int> P)
    {
        int x1 = Math.Max(0, box.Left - P(6));
        int x2 = Math.Min(w, box.Left + P(16));
        int y1 = Math.Max(0, box.Top);
        int y2 = Math.Min(h, box.Bottom);
        int minCol = P(40);
        for (int x = x1; x < x2; x++)
        {
            int count = 0;
            for (int y = y1; y < y2; y++)
                if (orangeMask[y * w + x]) count++;
            if (count >= minCol)
                return true;
        }
        return false;
    }

    private static bool HasAvatarInColumn(byte[] bgra, int stride, int w, int h, int x1, int x2, int y1, int y2)
    {
        x1 = Math.Clamp(x1, 0, w - 1);
        x2 = Math.Clamp(x2, x1 + 1, w);
        y1 = Math.Clamp(y1, 0, h - 1);
        y2 = Math.Clamp(y2, y1 + 1, h);
        if (x2 - x1 < 10 || y2 - y1 < 10) return false;
        int fg = 0, total = 0;
        for (int y = y1; y < y2; y++)
        {
            int rowOff = y * stride;
            for (int x = x1; x < x2; x++)
            {
                int p = rowOff + x * 4;
                int diff = Math.Max(Math.Abs(bgra[p] - 243), Math.Max(Math.Abs(bgra[p + 1] - 243), Math.Abs(bgra[p + 2] - 243)));
                if (diff >= 18) fg++;
                total++;
            }
        }
        return total > 0 && fg >= total * 0.22;
    }

    private static bool HasEmbeddedThumbnail(byte[] bgra, int stride, int w, int h, Rectangle box, Func<int, int> P)
    {
        if (box.Height < P(75) || box.Width < P(180))
            return false;
        int sx1 = Math.Clamp(box.Left + P(8), 0, w - 1);
        int sx2 = Math.Clamp(Math.Min(box.Right - P(8), box.Left + P(120)), sx1 + 1, w);
        int sy1 = Math.Clamp(box.Top + P(10), 0, h - 1);
        int sy2 = Math.Clamp(box.Bottom - P(10), sy1 + 1, h);
        int win = P(36);
        int sw = sx2 - sx1;
        int sh = sy2 - sy1;
        if (sw < win || sh < win)
            return false;

        // 2D prefix sum of non-white pixels for exact O(sw*sh) dense square check.
        var psum = new int[(sh + 1) * (sw + 1)];
        int pw = sw + 1;
        for (int y = 0; y < sh; y++)
        {
            int rowOff = (sy1 + y) * stride;
            for (int x = 0; x < sw; x++)
            {
                int p = rowOff + (sx1 + x) * 4;
                int nonWhite = (bgra[p] < 235 || bgra[p + 1] < 235 || bgra[p + 2] < 235) ? 1 : 0;
                psum[(y + 1) * pw + (x + 1)] = nonWhite
                    + psum[y * pw + (x + 1)]
                    + psum[(y + 1) * pw + x]
                    - psum[y * pw + x];
            }
        }

        double threshold = win * win * 0.72;
        for (int y = win; y <= sh; y++)
        {
            for (int x = win; x <= sw; x++)
            {
                int sum = psum[y * pw + x] - psum[(y - win) * pw + x] - psum[y * pw + (x - win)] + psum[(y - win) * pw + (x - win)];
                if (sum >= threshold)
                    return true;
            }
        }
        return false;
    }

    private static List<Rectangle> SegmentTextLinesInBubble(
        byte[] bgra, int stride, int w, int h, Rectangle box, Point chatOrigin, bool isBlue, Func<int, int> P)
    {
        int x1 = Math.Clamp(box.Left + P(5), 0, w - 1);
        int x2 = Math.Clamp(box.Right - P(5), x1 + 1, w);
        int y1 = Math.Clamp(box.Top + P(3), 0, h - 1);
        int y2 = Math.Clamp(box.Bottom - P(3), y1 + 1, h);
        if (x2 - x1 < P(6) || y2 - y1 < P(8))
            return [];

        // Distinguish real chat text (dark ink, including ClearType subpixel fringes whose mean RGB stays neutral)
        // from solid color emojis (rose/hand, whose non-background pixels have strongly biased mean RGB) & faint watermarks.
        int rowCount = y2 - y1;
        var rowInk = new int[rowCount];

        for (int y = y1; y < y2; y++)
        {
            int rowOff = y * stride;
            int ink = 0;
            for (int x = x1; x < x2; x++)
            {
                int p = rowOff + x * 4;
                int b = bgra[p], g = bgra[p + 1], r = bgra[p + 2];
                int luma = (r * 299 + g * 587 + b * 114) / 1000;
                // Exclude faint diagonal watermark (luma ~ 215..238) and bubble fill (white >=248, blue luma ~224)
                if (luma <= 195)
                    ink++;
            }
            rowInk[y - y1] = ink;
        }

        // Group contiguous active text rows (allow 2px internal vertical gap for characters like '=' or ':' or '?').
        var rawBands = new List<(int Top, int Bottom)>();
        int minRowInk = Math.Max(2, P(2));
        int inBandStart = -1;
        int lastActive = -1;
        int maxGap = Math.Max(2, P(2));

        for (int i = 0; i < rowCount; i++)
        {
            if (rowInk[i] >= minRowInk)
            {
                if (inBandStart < 0) inBandStart = i;
                lastActive = i;
            }
            else if (inBandStart >= 0 && i - lastActive > maxGap)
            {
                rawBands.Add((y1 + inBandStart, y1 + lastActive + 1));
                inBandStart = -1;
            }
        }
        if (inBandStart >= 0)
            rawBands.Add((y1 + inBandStart, y1 + lastActive + 1));

        // Closely stacked Chinese lines sometimes have only one blank scanline.
        // Re-segment over-height bands only, preserving the short-glyph rules.
        if (CurrentChat.Enabled && box.Width >= P(180) && box.Height <= P(130) && rawBands.Any(b => b.Item2 - b.Item1 > P(26)))
        {
            var split = new List<(int Top,int Bottom)>();
            foreach (var (a,b) in rawBands)
            {
                if (b-a <= P(26)) { split.Add((a,b)); continue; }
                int start = -1;
                for(int y=a;y<=b;y++)
                {
                    if (y < b && rowInk[y-y1] >= minRowInk) { if (start < 0) start=y; }
                    else if(start >= 0) { split.Add((start,y)); start=-1; }
                }
            }
            rawBands = split;
        }
        var lines = new List<Rectangle>();
        foreach (var (top, bottom) in rawBands)
        {
            int bh = bottom - top;
            if (bh < P(7) || bh > P(26))
                continue;

            int bandInk = 0;
            long sumR = 0, sumG = 0, sumB = 0;
            int minX = x2, maxX = x1 - 1;
            for (int y = top; y < bottom; y++)
            {
                int rowOff = y * stride;
                for (int x = x1; x < x2; x++)
                {
                    int p = rowOff + x * 4;
                    int b = bgra[p], g = bgra[p + 1], r = bgra[p + 2];
                    int luma = (r * 299 + g * 587 + b * 114) / 1000;
                    if (luma <= 195)
                    {
                        bandInk++;
                        sumR += r;
                        sumG += g;
                        sumB += b;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                    }
                }
            }

            if (bandInk < P(14) || maxX <= minX)
                continue;

            // Reject color-emoji-only bubbles (e.g. red rose / yellow hand): band-average RGB has strong color bias & narrow width.
            double meanR = (double)sumR / bandInk;
            double meanG = (double)sumG / bandInk;
            double meanB = (double)sumB / bandInk;
            double meanChroma = Math.Max(Math.Abs(meanR - meanG), Math.Max(Math.Abs(meanR - meanB), Math.Abs(meanG - meanB)));
            if (meanChroma >= 30.0 && (maxX - minX + 1) <= P(32))
                continue;

            // For blue bubbles, verify the band actually sits inside blue fill (rejects leaked top sender header on gray bg).
            if (isBlue && !IsOnBlueFill(bgra, stride, w, h, box, top, bottom, P))
                continue;

            int gx1 = chatOrigin.X + minX;
            int gy1 = chatOrigin.Y + top;
            int gx2 = chatOrigin.X + maxX + 1;
            int gy2 = chatOrigin.Y + bottom;
            lines.Add(Rectangle.FromLTRB(gx1, gy1, gx2, gy2));
        }

        return lines;
    }

    private static bool IsOnBlueFill(byte[] bgra, int stride, int w, int h, Rectangle box, int top, int bottom, Func<int, int> P)
    {
        int midY = Math.Clamp((top + bottom) / 2, 0, h - 1);
        int rowOff = midY * stride;
        int blueHits = 0;
        int samples = 0;
        for (int x = Math.Max(0, box.Left + P(3)); x < Math.Min(w, box.Right - P(3)); x += 3)
        {
            int p = rowOff + x * 4;
            int b = bgra[p], g = bgra[p + 1], r = bgra[p + 2];
            samples++;
            if (b >= 225 && (b - r) >= 12 && (g - r) >= 5)
                blueHits++;
        }
        return samples > 0 && blueHits >= samples * 0.45;
    }

    private static List<LocatedElement> DetectCenteredSystemOrTimeBands(
        byte[] bgra, int stride, int w, int h, int contentTopLocal, List<Rectangle> occupied, Point chatOrigin, Func<int, int> P)
    {
        var results = new List<LocatedElement>();
        int scanLeft = P(64);
        int scanRight = w - P(64);
        double midX = w / 2.0;

        // First detect dark floating toasts (e.g. "机器人已发送消息并恢复接待")
        var darkMask = new bool[w * h];
        for (int y = contentTopLocal; y < h; y++)
        {
            int rowOff = y * stride;
            int rowIdx = y * w;
            for (int x = scanLeft; x < scanRight; x++)
            {
                int p = rowOff + x * 4;
                if (bgra[p] <= 55 && bgra[p + 1] <= 55 && bgra[p + 2] <= 55)
                    darkMask[rowIdx + x] = true;
            }
        }
        var darkClosed = MorphClose(darkMask, w, h, rx: P(5), ry: P(3));
        var darkBoxes = ExtractComponents(darkClosed, w, h, minW: P(80), minH: P(20), minArea: P(1200));
        foreach (var box in darkBoxes)
        {
            double cx = box.Left + box.Width / 2.0;
            if (Math.Abs(cx - midX) <= P(60) && !occupied.Any(o => o.IntersectsWith(box)))
            {
                occupied.Add(box);
                var gBox = new Rectangle(chatOrigin.X + box.X, chatOrigin.Y + box.Y, box.Width, box.Height);
                var gLine = new Rectangle(gBox.X + P(24), gBox.Y + P(6), Math.Max(P(20), gBox.Width - P(32)), Math.Max(P(12), gBox.Height - P(12)));
                results.Add(new("system_notice", gBox, [gLine], false, false));
            }
        }

        // Next detect centered gray-text bands (system notices & time dividers) outside occupied containers.
        var rowActive = new bool[h];
        var rowMinX = new int[h];
        var rowMaxX = new int[h];
        for (int y = contentTopLocal + P(4); y < h - P(4); y++)
        {
            // Skip rows overlapping top-right floating status pill area? Only check outside occupied boxes!
            int rowOff = y * stride;
            int count = 0;
            int minX = scanRight, maxX = scanLeft - 1;
            for (int x = scanLeft; x < scanRight; x++)
            {
                bool inside = false;
                for (int k = 0; k < occupied.Count; k++)
                {
                    var o = occupied[k];
                    if (y >= o.Top - P(4) && y <= o.Bottom + P(4) && x >= o.Left - P(44) && x <= o.Right + P(8))
                    {
                        inside = true;
                        break;
                    }
                }
                if (inside) continue;

                int p = rowOff + x * 4;
                int b = bgra[p], g = bgra[p + 1], r = bgra[p + 2];
                int luma = (r * 299 + g * 587 + b * 114) / 1000;
                // Gray system notice text (~140..195) or blue link text inside system notice ("点击添加" / "立即恢复接待")
                bool grayText = luma <= 198 && Math.Abs(r - b) <= 22;
                bool blueLink = b >= 185 && (b - r) >= 45 && luma <= 200;
                if (grayText || blueLink)
                {
                    count++;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                }
            }
            if (count >= P(14) && maxX - minX >= P(90))
            {
                double cx = (minX + maxX) / 2.0;
                if (Math.Abs(cx - midX) <= P(52))
                {
                    rowActive[y] = true;
                    rowMinX[y] = minX;
                    rowMaxX[y] = maxX;
                }
            }
        }

        int startY = -1;
        int lastY = -1;
        for (int y = contentTopLocal; y < h; y++)
        {
            if (rowActive[y])
            {
                if (startY < 0) startY = y;
                lastY = y;
            }
            else if (startY >= 0 && y - lastY > P(3))
            {
                AddNoticeBand(startY, lastY + 1);
                startY = -1;
            }
        }
        if (startY >= 0) AddNoticeBand(startY, lastY + 1);

        void AddNoticeBand(int top, int bottom)
        {
            int bh = bottom - top;
            if (bh < P(8) || bh > P(22)) return;
            int minX = scanRight, maxX = scanLeft;
            for (int y = top; y < bottom; y++)
            {
                if (!rowActive[y]) continue;
                if (rowMinX[y] < minX) minX = rowMinX[y];
                if (rowMaxX[y] > maxX) maxX = rowMaxX[y];
            }
            if (maxX - minX < P(90)) return;
            var gLine = Rectangle.FromLTRB(chatOrigin.X + minX, chatOrigin.Y + top, chatOrigin.X + maxX + 1, chatOrigin.Y + bottom);
            var gBox = Rectangle.FromLTRB(gLine.Left - P(8), gLine.Top - P(5), gLine.Right + P(8), gLine.Bottom + P(5));
            results.Add(new("system_notice_or_time", gBox, [gLine], false, false));
        }

        return results;
    }
}

/// <summary>
/// Native C# PaddleOCR PP-OCRv4 recognition engine powered by Microsoft.ML.OnnxRuntime.
/// Reads the embedded character dictionary directly from ch_PP-OCRv4_rec_infer.onnx metadata.
/// Returns verbatim raw OCR output + confidence with zero contextual rewriting.
/// </summary>
internal sealed class PaddleOcrRecEngine : IDisposable
{
    private const int RecImgH = 48;
    private const int RecImgMinW = 320;

    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly string _outputName;
    private readonly string[] _dictionary;

    public PaddleOcrRecEngine(string modelPath, int intraOpThreads = 4)
    {
        if (!File.Exists(modelPath))
            throw new FileNotFoundException("paddle_ocr_rec_model_missing", modelPath);

        var opts = new SessionOptions
        {
            IntraOpNumThreads = Math.Clamp(intraOpThreads, 1, Environment.ProcessorCount),
            InterOpNumThreads = 1,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };
        _session = new InferenceSession(modelPath, opts);
        _inputName = _session.InputMetadata.Keys.First();
        _outputName = _session.OutputMetadata.Keys.First();
        ModelPath = modelPath;

        if (!_session.ModelMetadata.CustomMetadataMap.TryGetValue("character", out var rawChars) ||
            string.IsNullOrEmpty(rawChars))
            throw new InvalidOperationException("paddle_ocr_rec_model_missing_character_metadata");

        var lines = rawChars.Replace("\r\n", "\n").Split('\n');
        // Exact CTCLabelDecode layout: [0]="blank", [1..N]=character lines, [N+1]=" "
        var dict = new List<string>(lines.Length + 2) { "blank" };
        foreach (var line in lines)
        {
            if (line.Length > 0)
                dict.Add(line);
        }
        dict.Add(" ");
        _dictionary = dict.ToArray();
    }

    public string ModelPath { get; }
    public int DictionarySize => _dictionary.Length;

    public static string? ResolveDefaultModelPath()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, "Models", "ch_PP-OCRv4_rec_infer.onnx"),
            Path.Combine(baseDir, "ch_PP-OCRv4_rec_infer.onnx"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "Models", "ch_PP-OCRv4_rec_infer.onnx"))
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public PaddleRecResult Recognize(Bitmap image, Rectangle lineBounds, Rectangle clampBounds, bool prePadded = false)
    {
        // Tight single-line crop with clean horizontal/vertical margin inside bubble bounds.
        var padded = prePadded
            ? lineBounds
            : Rectangle.FromLTRB(
                lineBounds.Left - 6,
                lineBounds.Top - 5,
                lineBounds.Right + 6,
                lineBounds.Bottom + 5);
        var cropRect = Rectangle.Intersect(clampBounds, padded);
        cropRect = Rectangle.Intersect(new Rectangle(Point.Empty, image.Size), cropRect);
        if (cropRect.Width < 4 || cropRect.Height < 4)
            return new("", 0f);

        float whRatio = Math.Max((float)RecImgMinW / RecImgH, (float)cropRect.Width / cropRect.Height);
        int imgW = Math.Max(RecImgMinW, (int)(RecImgH * whRatio));
        int resizedW = Math.Min(imgW, (int)Math.Ceiling(RecImgH * ((double)cropRect.Width / cropRect.Height)));
        if (resizedW < 1) resizedW = 1;

        var tensor = new DenseTensor<float>([1, 3, RecImgH, imgW]);
        using (var resized = new Bitmap(resizedW, RecImgH, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(resized))
            using (var attrs = new ImageAttributes())
            {
                // Clamp edge replication so GDI+ bilinear scaling matches OpenCV INTER_LINEAR without black edge bleed.
                attrs.SetWrapMode(WrapMode.TileFlipXY);
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(image, new Rectangle(0, 0, resizedW, RecImgH),
                    cropRect.X, cropRect.Y, cropRect.Width, cropRect.Height, GraphicsUnit.Pixel, attrs);
            }

            var data = resized.LockBits(new Rectangle(0, 0, resizedW, RecImgH), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int stride = Math.Abs(data.Stride);
                var rowBytes = new byte[stride];
                int planeSize = RecImgH * imgW;
                var span = tensor.Buffer.Span;
                for (int y = 0; y < RecImgH; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), rowBytes, 0, stride);
                    int yOff = y * imgW;
                    for (int x = 0; x < resizedW; x++)
                    {
                        int p = x * 4;
                        // Format32bppArgb in memory on little-endian x64 is B, G, R, A — exact match for PaddleOCR BGR!
                        span[yOff + x] = (rowBytes[p] / 255.0f - 0.5f) / 0.5f;
                        span[planeSize + yOff + x] = (rowBytes[p + 1] / 255.0f - 0.5f) / 0.5f;
                        span[2 * planeSize + yOff + x] = (rowBytes[p + 2] / 255.0f - 0.5f) / 0.5f;
                    }
                }
            }
            finally
            {
                resized.UnlockBits(data);
            }
        }

        var inputs = new List<NamedOnnxValue>(1) { NamedOnnxValue.CreateFromTensor(_inputName, tensor) };
        using var outputs = _session.Run(inputs);
        var probs = outputs.First(o => o.Name == _outputName).AsTensor<float>();
        var dims = probs.Dimensions;
        int steps = dims[1];
        int classes = dims[2];

        var sb = new StringBuilder();
        double confSum = 0;
        int confCount = 0;
        int prevIdx = -1;

        for (int t = 0; t < steps; t++)
        {
            int bestIdx = 0;
            float bestProb = probs[0, t, 0];
            for (int c = 1; c < classes; c++)
            {
                float v = probs[0, t, c];
                if (v > bestProb)
                {
                    bestProb = v;
                    bestIdx = c;
                }
            }

            if (bestIdx != 0 && bestIdx != prevIdx && bestIdx < _dictionary.Length)
            {
                sb.Append(_dictionary[bestIdx]);
                confSum += bestProb;
                confCount++;
            }
            prevIdx = bestIdx;
        }

        float avgConf = confCount > 0 ? (float)Math.Round(confSum / confCount, 4) : 0f;
        return new(sb.ToString(), avgConf);
    }

    public void Dispose() => _session.Dispose();
}

/// <summary>
/// Integrated Item-1 pipeline: automatic chat bubble localization + PaddleOCR PP-OCRv4 Rec.
/// Preserves exact original WGC PNG coordinates (bubble + line) and verbatim raw OCR text without rewriting.
/// </summary>
internal sealed class AutoBubbleOcrPipeline : IDisposable
{
    private readonly PaddleOcrRecEngine _rec;

    public AutoBubbleOcrPipeline(string modelPath, int intraOpThreads = 4)
    {
        _rec = new PaddleOcrRecEngine(modelPath, intraOpThreads);
    }

    public static AutoBubbleOcrPipeline? TryCreateDefault(int intraOpThreads = 4)
    {
        var modelPath = PaddleOcrRecEngine.ResolveDefaultModelPath();
        return modelPath is null ? null : new AutoBubbleOcrPipeline(modelPath, intraOpThreads);
    }

    public string ModelPath => _rec.ModelPath;
    internal PaddleOcrRecEngine RecEngine => _rec;

    public AutoBubbleOcrResult ReadChatRegion(Bitmap bitmap, Rectangle chatRegion, int dpi, bool includeSystemAndTime = true)
    {
        var located = ChatBubbleLocator.Locate(bitmap, chatRegion, dpi);
        var swOcr = Stopwatch.StartNew();

        var bubbleLines = new List<AutoBubbleLine>();
        var visibleLines = new List<VisibleLine>();

        var timePattern = new System.Text.RegularExpressions.Regex(
            @"\A(?:\d{1,4}[-/年]\d{1,2}[-/月]\d{1,2}日?\s*)?\d{1,2}[:：]\d{2}(?:[:：]\d{2})?\z",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        foreach (var el in located.Elements)
        {
            bool isChatBubble = el.Kind is "white_text_bubble" or "blue_text_bubble";
            bool shouldRec = isChatBubble || (includeSystemAndTime && el.Kind is "system_notice_or_time" or "system_notice");
            if (!shouldRec || el.TextLineBounds.Count == 0)
                continue;

            // Clamp slightly inside bubble border (2px inset) for chat bubbles so rounded corners/avatars never leak.
            var clamp = isChatBubble
                ? Rectangle.FromLTRB(el.BubbleBounds.Left + 2, el.BubbleBounds.Top + 2, el.BubbleBounds.Right - 2, el.BubbleBounds.Bottom - 2)
                : el.BubbleBounds;

            bool singleLineChatBubble = isChatBubble && el.TextLineBounds.Count == 1 && el.BubbleBounds.Height <= ListenerVision.Scale(42, dpi);
            foreach (var lineBox in el.TextLineBounds)
            {
                // For single-line chat bubbles, preserve natural bubble vertical/horizontal typography padding
                // so lowercase-only text (e.g. "oooov") and baseline commas are never distorted by tight ink cropping.
                var recBox = singleLineChatBubble
                    ? Rectangle.FromLTRB(el.BubbleBounds.Left + 6, el.BubbleBounds.Top + 5, el.BubbleBounds.Right - 6, el.BubbleBounds.Bottom - 5)
                    : Rectangle.FromLTRB(lineBox.Left - 6, lineBox.Top - 4, lineBox.Right + 6, lineBox.Bottom + 4);
                var rec = _rec.Recognize(bitmap, recBox, clamp, prePadded: true);
                if (string.IsNullOrWhiteSpace(rec.RawText))
                    continue;
                var normalized = string.Concat(rec.RawText.Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c)));
                var effectiveKind = !isChatBubble && timePattern.IsMatch(normalized) ? "time_divider" : el.Kind;
                bubbleLines.Add(new AutoBubbleLine(rec.RawText, rec.Confidence, lineBox, el.BubbleBounds, effectiveKind));
                if (isChatBubble || effectiveKind == "time_divider")
                    visibleLines.Add(new VisibleLine(rec.RawText, lineBox, [new VisibleWord(rec.RawText, lineBox)]));
            }
        }

        swOcr.Stop();
        return new AutoBubbleOcrResult(
            "PaddleOCR_PP-OCRv4_AutoBubble",
            located,
            bubbleLines,
            visibleLines,
            located.LocateMs,
            Math.Round(swOcr.Elapsed.TotalMilliseconds, 2));
    }

    public void Dispose() => _rec.Dispose();
}
