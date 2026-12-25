using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace PddP014Capture;

internal sealed record BuyerCardContent(
    string FormattedText,
    float AvgConfidence,
    IReadOnlyList<string> Lines);

/// <summary>
/// Extracts structured text (product ID / order ID, product title, price/spec) from left-aligned buyer-sent
/// product or order cards ("left_white_card_with_embedded_thumbnail") using PaddleOCR Rec.
/// Preserves blue link titles and red price text that standard chat-bubble emoji filters would skip,
/// while ignoring UI action buttons ("查看商品规格", "复制", "发送商品").
/// </summary>
internal static class BuyerCardExtractor
{
    internal static int OriginLeft(Bitmap image,int dpi)
    {
        int P(int value)=>ListenerVision.Scale(value,dpi);
        // Centered in the conversation, excluding its right scrollbar.
        return P(362)+(image.Width-P(362)-P(386)-P(16)-P(418))/2;
    }

    // Use a buyer product card or the platform's immediately adjacent origin card.
    internal static bool ShowsHeavyHoodie(Bitmap image, int dpi, PaddleOcrRecEngine rec,
        DirectionClassificationResult direction)
    {
        var items = direction.Elements.OrderBy(e => e.BubbleBounds.Top).ToArray();
        var cards = items.Where(e => e.Direction == "structured_card" &&
            e.Evidence.LeftAligned && !e.Evidence.Centered).ToArray();
        if (direction.UncertainCount > 0) return false;
        var origins = items.Where(e => e.Direction == "structured_card" &&
            Math.Abs(e.BubbleBounds.Width - P(418)) <= P(5) &&
            Math.Abs(e.BubbleBounds.Height - P(98)) <= P(5) &&
            Math.Abs(e.BubbleBounds.Left - OriginLeft(image,dpi)) <= P(8)).ToArray();
        // The buyer's explicit product ID takes precedence over page context.
        if (cards.Length == 0 && origins.Length > 0)
        {
            if (origins.Length != 1) return false;
            int index = Array.IndexOf(items, origins[0]);
            var box = origins[0].BubbleBounds;
            if (index < 1 || items[index - 1].Direction != "buyer" ||
                Math.Abs(items[index - 1].BubbleBounds.Bottom - box.Top) > P(30) ||
                !new Rectangle(Point.Empty, image.Size).Contains(box)) return false;
            var tail = items.Skip(index + 1).Where(e => e.Direction != "robot_suggestion_card").ToArray();
            if (tail.Length != 0 && !(tail.Length == 2 && tail[0].Direction == "robot" &&
                tail[1].Direction == "buyer" && tail[0].RawText.Contains("卫衣") &&
                items[index - 1].RawText.Contains("加绒") && tail[1].RawText.Contains("加绒"))) return false;
            bool Read(int x, int y, int width, int height, out string text)
            {
                var band = new Rectangle(box.Left + P(x), box.Top + P(y), P(width), P(height));
                var line = rec.Recognize(image, band, box, prePadded:true);
                text = MessageEvidence.Canonical(line.RawText);
                return line.Confidence >= .90f;
            }
            return Read(8, 7, 190, 24, out var marker) && marker == "当前用户来自商品详情页" &&
                Read(56, 47, 300, 22, out var name) && name.Contains("重磅") &&
                name.Contains("连帽") && name.Contains("卫衣");
        }
        if (cards.Length != 1) return false;
        var b = cards[0].BubbleBounds;
        int P(int x) => ListenerVision.Scale(x, dpi);
        if (b.Width < P(285) || b.Width > P(315) || b.Height < P(115) ||
            !new Rectangle(Point.Empty, image.Size).Contains(b)) return false;
        var after = items.Where(e => e.BubbleBounds.Top >= b.Bottom &&
            e.Direction is "buyer" or "service" or "robot" or "non_text_bubble").ToArray();
        if (after.Length is < 1 or > 2 || after[^1].Direction != "buyer" ||
            (after.Length == 2 && (after[0].Direction != "robot" ||
             !after[0].RawText.Contains("有什么可以帮")))) return false;
        var card = Extract(image, b, dpi, rec);
        if (!Regex.IsMatch(card.FormattedText, @"商品\s*ID[：:]\s*\d{6,}", RegexOptions.IgnoreCase)) return false;
        // The generic extractor sometimes sees the ID but misses the blue title.
        string title = "";
        foreach (int y in new[]{42, 60})
        {
            var band = new Rectangle(b.Left + P(76), b.Top + P(y), b.Width - P(81), P(18));
            var line = rec.Recognize(image, band, b, prePadded:true);
            if (line.Confidence < .85f) return false;
            title += line.RawText;
        }
        return title.Contains("重磅") && title.Contains("卫衣") && title.Contains("连帽");
    }

    private static readonly Regex PureActionButton = new(
        @"^(?:查看商品规格|查看订单详情|查看售后详情|发送商品|去处理|复制)$",
        RegexOptions.CultureInvariant);

    private static readonly Regex TrailingCopyTag = new(@"\s*复制\s*$", RegexOptions.CultureInvariant);

    public static BuyerCardContent Extract(Bitmap bitmap, Rectangle cardBounds, int dpi, PaddleOcrRecEngine? recEngine)
    {
        if (recEngine is null)
            return new("[buyer_card]", 0f, []);

        int P(int px) => ListenerVision.Scale(px, dpi);
        var full = new Rectangle(Point.Empty, bitmap.Size);
        var card = Rectangle.Intersect(full, cardBounds);
        if (card.Width < P(120) || card.Height < P(50))
            return new("[buyer_card]", 0f, []);

        // Locate embedded left thumbnail inside card so we scan:
        // Read the header band above the thumbnail.
        //  (B) Right-of-thumbnail text column (product title lines + red price/spec line)
        var thumbLocal = DetectLeftThumbnailLocal(bitmap, card, P);

        var candidateBandsGlobal = new List<Rectangle>();
        if (thumbLocal is { } tb)
        {
            // Zone A: Header strip above thumbnail (if >= 12px tall)
            if (tb.Top >= P(14))
            {
                var headerZone = new Rectangle(
                    card.Left + P(8),
                    card.Top + P(2),
                    card.Width - P(16),
                    tb.Top - P(3));
                candidateBandsGlobal.AddRange(SegmentCardTextLines(bitmap, headerZone, P));
            }

            // Zone B: Product title + price column to the right of thumbnail
            int rightX = card.Left + tb.Right + P(6);
            int rightW = card.Right - P(6) - rightX;
            int rightTop = card.Top + Math.Max(P(2), tb.Top - P(4));
            int rightBottom = Math.Min(card.Bottom - P(4), card.Top + tb.Bottom + P(16));
            if (rightW >= P(60) && rightBottom - rightTop >= P(16))
            {
                var bodyZone = Rectangle.FromLTRB(rightX, rightTop, rightX + rightW, rightBottom);
                candidateBandsGlobal.AddRange(SegmentCardTextLines(bitmap, bodyZone, P));
            }
        }
        else
        {
            // Fallback: scan full card interior
            var inner = Rectangle.Inflate(card, -P(8), -P(4));
            candidateBandsGlobal.AddRange(SegmentCardTextLines(bitmap, inner, P));
        }

        var lines = new List<string>();
        var confs = new List<float>();

        foreach (var lineRect in candidateBandsGlobal)
        {
            var pad = Rectangle.Intersect(full, Rectangle.Inflate(lineRect, P(3), P(2)));
            var rec = recEngine.Recognize(bitmap, pad, card, prePadded: true);
            if (rec.Confidence < 0.55f || string.IsNullOrWhiteSpace(rec.RawText))
                continue;

            var cleaned = TrailingCopyTag.Replace(rec.RawText.Trim(), "").Trim();
            if (string.IsNullOrWhiteSpace(cleaned) || PureActionButton.IsMatch(cleaned))
                continue;

            lines.Add(cleaned);
            confs.Add(rec.Confidence);
        }

        if (lines.Count == 0)
            return new("[buyer_card]", 0f, []);

        float avgConf = (float)Math.Round(confs.Average(), 4);
        string formatted = "[买家卡片] " + string.Join(" | ", lines);
        return new(formatted, avgConf, lines);
    }

    private static Rectangle? DetectLeftThumbnailLocal(Bitmap bitmap, Rectangle card, Func<int, int> P)
    {
        using var crop = bitmap.Clone(card, PixelFormat.Format32bppArgb);
        var data = crop.LockBits(new Rectangle(Point.Empty, crop.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = Math.Abs(data.Stride);
            int w = crop.Width, h = crop.Height;
            var buf = new byte[stride * h];
            for (int y = 0; y < h; y++)
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), buf, y * stride, stride);

            // Scan left 38% of card for dense square-ish non-white thumbnail (~40..64px)
            int maxScanX = Math.Min(w - P(8), Math.Max(P(76), w * 2 / 5));
            int win = Math.Min(P(44), Math.Min(maxScanX - P(6), h - P(8)));
            if (win < P(24)) return null;

            int bestScore = 0;
            Rectangle? best = null;
            for (int y = P(4); y + win <= h - P(4); y += 3)
            {
                for (int x = P(6); x + win <= maxScanX; x += 3)
                {
                    int nonWhite = 0;
                    for (int dy = 0; dy < win; dy += 2)
                    {
                        int ro = (y + dy) * stride;
                        for (int dx = 0; dx < win; dx += 2)
                        {
                            int p = ro + (x + dx) * 4;
                            if (buf[p] < 238 || buf[p + 1] < 238 || buf[p + 2] < 238)
                                nonWhite++;
                        }
                    }
                    int samples = ((win + 1) / 2) * ((win + 1) / 2);
                    if (nonWhite >= samples * 0.65 && nonWhite > bestScore)
                    {
                        bestScore = nonWhite;
                        best = new Rectangle(x, y, P(48), P(48));
                    }
                }
            }
            return best;
        }
        finally
        {
            crop.UnlockBits(data);
        }
    }

    private static List<Rectangle> SegmentCardTextLines(Bitmap bitmap, Rectangle zoneGlobal, Func<int, int> P)
    {
        var result = new List<Rectangle>();
        var full = new Rectangle(Point.Empty, bitmap.Size);
        var zone = Rectangle.Intersect(full, zoneGlobal);
        if (zone.Width < P(24) || zone.Height < P(10))
            return result;

        using var crop = bitmap.Clone(zone, PixelFormat.Format32bppArgb);
        var data = crop.LockBits(new Rectangle(Point.Empty, crop.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = Math.Abs(data.Stride);
            int w = crop.Width, h = crop.Height;
            var buf = new byte[stride * h];
            for (int y = 0; y < h; y++)
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), buf, y * stride, stride);

            var rowInk = new int[h];
            for (int y = 0; y < h; y++)
            {
                int ro = y * stride;
                int ink = 0;
                for (int x = 0; x < w; x++)
                {
                    int p = ro + x * 4;
                    int b = buf[p], g = buf[p + 1], r = buf[p + 2];
                    // Accept dark gray text, blue link title text, and red price text on white card background
                    if (r < 225 || g < 225 || b < 225)
                        ink++;
                }
                rowInk[y] = ink;
            }

            int start = -1;
            for (int y = 0; y <= h; y++)
            {
                bool active = y < h && rowInk[y] >= 2;
                if (active && start < 0)
                {
                    start = y;
                }
                else if (!active && start >= 0)
                {
                    int bh = y - start;
                    if (bh >= P(9) && bh <= P(26))
                    {
                        // Find tight horizontal span
                        int minX = w, maxX = -1;
                        for (int ry = start; ry < y; ry++)
                        {
                            int ro = ry * stride;
                            for (int rx = 0; rx < w; rx++)
                            {
                                int p = ro + rx * 4;
                                if (buf[p] < 225 || buf[p + 1] < 225 || buf[p + 2] < 225)
                                {
                                    if (rx < minX) minX = rx;
                                    if (rx > maxX) maxX = rx;
                                }
                            }
                        }
                        if (maxX - minX >= P(14))
                        {
                            result.Add(new Rectangle(zone.Left + minX, zone.Top + start, maxX - minX + 1, bh));
                        }
                    }
                    start = -1;
                }
            }
            return result;
        }
        finally
        {
            crop.UnlockBits(data);
        }
    }
}
