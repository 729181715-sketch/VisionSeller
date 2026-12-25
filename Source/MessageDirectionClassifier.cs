using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace PddP014Capture;

internal sealed record DirectionEvidence(
    double WhiteAreaRatio,
    double BlueAreaRatio,
    double DarkAreaRatio,
    bool LeftAligned,
    bool RightAligned,
    bool Centered,
    bool HasLeftAvatar,
    bool HasRightAvatar,
    bool HasOrangeStripe,
    bool HasEmbeddedThumbnail,
    bool HasRobotBadgeAbove,
    int TextLineCount);

internal sealed record ClassifiedChatElement(
    string Direction,          // "buyer" | "service" | "robot" | "robot_suggestion_card" | "structured_card" | "system_notice" | "time_divider" | "non_text_bubble" | "uncertain"
    string Basis,
    string? RejectionReason,   // non-null when rejected from buyer/service/robot message stream or uncertain
    Rectangle BubbleBounds,
    IReadOnlyList<AutoBubbleLine> Lines,
    string RawText,
    float AvgConfidence,
    DateTimeOffset? UiTime,
    DirectionEvidence Evidence);

internal sealed record DirectionClassificationResult(
    IReadOnlyList<ClassifiedChatElement> Elements,
    ChatRead ChatRead,
    int UncertainCount);

/// <summary>
/// Stage 2 Item 2: Multi-signal joint visual direction classifier.
/// Never relies on a single pixel color. Combines:
///  1. Connected bubble container geometry & shape (not individual wrapped line right-edge)
///  2. Interior area RGB color ratios (white / light-blue / dark toast)
///  3. Horizontal chat layout alignment (left / right / centered)
///  4. Left & right avatar column co-occurrence
///  5. Structural non-message detectors (orange stripe suggestion card, embedded thumbnail card, emoji non-text)
///  6. Blue robot badge pill above right-side blue bubble (separates "robot" from human "service")
///  7. OCR text line mapping & verbatim preservation (zero text rewriting)
/// </summary>
internal static class MessageDirectionClassifier
{
    public static DirectionClassificationResult Classify(Bitmap bitmap, AutoBubbleOcrResult ocrResult, int dpi)
    {
        int P(int px) => ListenerVision.Scale(px, dpi);
        var chat = ocrResult.Located.ChatRegion;
        var full = new Rectangle(Point.Empty, bitmap.Size);
        var clippedChat = Rectangle.Intersect(full, chat);
        if (clippedChat.IsEmpty)
            return new([], new ChatRead("no_confident_visible_text_bubble", null), 0);

        var (bgra, stride) = CopyBgra(bitmap, clippedChat);
        int cw = clippedChat.Width;
        int ch = clippedChat.Height;
        double midX = cw / 2.0;

        // Index OCR lines by their parent bubble container.
        var linesByBubble = ocrResult.BubbleLines
            .GroupBy(l => l.BubbleBounds)
            .ToDictionary(g => g.Key, g => g.OrderBy(l => l.LineBounds.Top).ThenBy(l => l.LineBounds.Left).ToArray());

        var classified = new List<ClassifiedChatElement>();
        var timeDividers = new List<(int Bottom, DateTimeOffset Time)>();
        var messageTimeline = new List<RecognizedMessage>();
        int uncertainCount = 0;

        foreach (var el in ocrResult.Located.Elements)
        {
            var localBox = Rectangle.Intersect(
                new Rectangle(0, 0, cw, ch),
                new Rectangle(el.BubbleBounds.X - clippedChat.X, el.BubbleBounds.Y - clippedChat.Y,
                    el.BubbleBounds.Width, el.BubbleBounds.Height));
            if (localBox.Width <= 0 || localBox.Height <= 0)
                continue;

            var (whiteRatio, blueRatio, darkRatio) = MeasureAreaColors(bgra, stride, localBox);
            double boxCx = localBox.Left + localBox.Width / 2.0;
            bool leftAligned = localBox.Left <= P(72) && localBox.Right < cw - P(60);
            bool rightAligned = localBox.Right >= cw - P(92);
            bool centered = Math.Abs(boxCx - midX) <= P(60);
            bool hasOrange = el.Kind == "robot_suggestion_card";
            bool hasThumb = el.Kind == "structured_card" && leftAligned && localBox.Height >= P(75);
            bool hasRobotBadge = rightAligned && blueRatio >= 0.45 &&
                HasRobotBlueBadgeAbove(bgra, stride, cw, ch, localBox, P);

            var lines = linesByBubble.TryGetValue(el.BubbleBounds, out var matchedLines) ? matchedLines : [];
            var rawText = string.Join("\n", lines.Select(l => l.RawText));
            float avgConf = lines.Length > 0 ? (float)Math.Round(lines.Average(l => l.Confidence), 4) : 0f;

            var ev = new DirectionEvidence(
                Math.Round(whiteRatio, 3),
                Math.Round(blueRatio, 3),
                Math.Round(darkRatio, 3),
                leftAligned,
                rightAligned,
                centered,
                el.HasLeftAvatar,
                el.HasRightAvatar,
                hasOrange,
                hasThumb,
                hasRobotBadge,
                lines.Length);

            string direction;
            string basis;
            string? rejection = null;

            // Joint multi-signal decision tree (container-level, immune to wrapped-line short tails and single-pixel noise)
            if (el.Kind == "robot_suggestion_card")
            {
                direction = "robot_suggestion_card";
                basis = "orange_vertical_stripe+white_card_container";
                rejection = "unsent_robot_suggestion_card";
            }
            else if (el.Kind == "structured_card")
            {
                direction = "structured_card";
                basis = centered ? "centered_wide_white_card" : "left_white_card_with_embedded_thumbnail";
                rejection = "non_text_structured_card";
            }
            else if (el.Kind == "non_text_bubble")
            {
                direction = "non_text_bubble";
                basis = blueRatio >= 0.45 ? "right_blue_emoji_or_media_bubble" : "left_white_emoji_or_media_bubble";
                rejection = "no_text_ink_in_bubble";
            }
            else if (el.Kind is "system_notice_or_time" or "system_notice")
            {
                var parsedTime = TryParseUiTime(rawText);
                if (parsedTime is { } dt)
                {
                    direction = "time_divider";
                    basis = "centered_timestamp_band";
                    rejection = "ui_time_divider";
                    timeDividers.Add((el.BubbleBounds.Bottom, dt));
                }
                else
                {
                    direction = "system_notice";
                    basis = darkRatio >= 0.40 ? "centered_dark_toast" : "centered_gray_notice_no_avatar";
                    rejection = "system_notice_non_chat";
                }
            }
            else if (el.Kind == "white_text_bubble")
            {
                // Joint verification for buyer text bubble:
                // white area >= 0.45 + left-aligned + NOT centered wide card + has OCR text
                if (whiteRatio >= 0.45 && leftAligned && lines.Length > 0 && !string.IsNullOrWhiteSpace(rawText))
                {
                    direction = "buyer";
                    basis = el.HasLeftAvatar
                        ? "white_area+left_align+left_avatar+no_thumbnail+ocr_text"
                        : "white_area+left_align+no_thumbnail+ocr_text";
                }
                else
                {
                    direction = "uncertain";
                    basis = "white_container_failed_joint_buyer_checks";
                    rejection = whiteRatio < 0.45 ? "insufficient_white_area_ratio"
                        : !leftAligned ? "white_bubble_not_left_aligned"
                        : "empty_ocr_text_in_white_bubble";
                    uncertainCount++;
                }
            }
            else if (el.Kind == "blue_text_bubble")
            {
                // Joint verification for service/robot text bubble:
                // blue area >= 0.45 + container right-aligned (so multi-line short tails like "垂感好。" stay classified!)
                if (blueRatio >= 0.45 && rightAligned && lines.Length > 0 && !string.IsNullOrWhiteSpace(rawText))
                {
                    if (hasRobotBadge)
                    {
                        direction = "robot";
                        basis = el.HasRightAvatar
                            ? "blue_area+right_align+right_avatar+robot_badge_above+ocr_text"
                            : "blue_area+right_align+robot_badge_above+ocr_text";
                    }
                    else
                    {
                        direction = "service";
                        basis = el.HasRightAvatar
                            ? "blue_area+right_align+right_avatar+no_robot_badge+ocr_text"
                            : "blue_area+right_align+no_robot_badge+ocr_text";
                    }
                }
                else
                {
                    direction = "uncertain";
                    basis = "blue_container_failed_joint_service_checks";
                    rejection = blueRatio < 0.45 ? "insufficient_blue_area_ratio"
                        : !rightAligned ? "blue_bubble_not_right_aligned"
                        : "empty_ocr_text_in_blue_bubble";
                    uncertainCount++;
                }
            }
            else
            {
                direction = "uncertain";
                basis = "unknown_located_element_kind";
                rejection = "unsupported_element_kind:" + el.Kind;
                uncertainCount++;
            }

            DateTimeOffset? attachedTime = null;
            if (direction is "buyer" or "service" or "robot")
            {
                var anchor = timeDividers
                    .Where(t => t.Bottom <= el.BubbleBounds.Top && el.BubbleBounds.Top - t.Bottom <= P(120))
                    .OrderBy(t => t.Bottom)
                    .LastOrDefault();
                if (anchor != default)
                    attachedTime = anchor.Time;

                // Map "robot" to "service" in legacy ChatRead.Timeline direction ONLY?
                // Keep exact "buyer" / "service" / "robot" in ClassifiedChatElement;
                // In RecognizedMessage, "buyer" stays "buyer" and "service"/"robot" stay distinct ("service" / "robot")
                // — downstream buyer gates strictly check `Direction == "buyer"`, so "robot" is never mistaken for buyer!
                messageTimeline.Add(new RecognizedMessage(rawText, direction, el.BubbleBounds, attachedTime));
            }

            classified.Add(new ClassifiedChatElement(
                direction, basis, rejection, el.BubbleBounds, lines, rawText, avgConf, attachedTime, ev));
        }

        ChatRead chatRead;
        if (messageTimeline.Count == 0)
        {
            chatRead = new ChatRead("no_confident_visible_text_bubble", null);
        }
        else
        {
            var lastMsg = messageTimeline[^1];
            bool uncertainBelowTail = classified.Any(c =>
                c.Direction == "uncertain" && c.BubbleBounds.Bottom > lastMsg.Bounds.Bottom + P(4));
            chatRead = uncertainBelowTail
                ? new ChatRead("newer_visible_content_uncertain", null)
                : new ChatRead("latest_recognized_visible_text", lastMsg, messageTimeline);
        }

        return new DirectionClassificationResult(classified, chatRead, uncertainCount);
    }

    private static (double White, double Blue, double Dark) MeasureAreaColors(byte[] bgra, int stride, Rectangle box)
    {
        int white = 0, blue = 0, dark = 0, total = 0;
        for (int y = box.Top; y < box.Bottom; y++)
        {
            int rowOff = y * stride;
            for (int x = box.Left; x < box.Right; x++)
            {
                int p = rowOff + x * 4;
                int b = bgra[p], g = bgra[p + 1], r = bgra[p + 2];
                total++;
                if (r >= 246 && g >= 246 && b >= 246)
                    white++;
                else if (r >= 188 && g >= 216 && b >= 238 && (b - r) >= 14 && (g - r) >= 6)
                    blue++;
                else if (r <= 55 && g <= 55 && b <= 55)
                    dark++;
            }
        }
        if (total == 0) return (0, 0, 0);
        return ((double)white / total, (double)blue / total, (double)dark / total);
    }

    private static bool HasRobotBlueBadgeAbove(byte[] bgra, int stride, int cw, int ch, Rectangle localBox, Func<int, int> P)
    {
        int y1 = Math.Max(0, localBox.Top - P(30));
        int y2 = Math.Max(y1, localBox.Top - P(2));
        int x1 = Math.Max(0, localBox.Right - P(250));
        int x2 = Math.Min(cw, localBox.Right + P(4));
        if (x2 <= x1 || y2 <= y1) return false;

        int bluePixels = 0;
        int threshold = Math.Max(80, P(120));
        for (int y = y1; y < y2; y++)
        {
            int rowOff = y * stride;
            for (int x = x1; x < x2; x++)
            {
                int p = rowOff + x * 4;
                int b = bgra[p], g = bgra[p + 1], r = bgra[p + 2];
                bool badgePill = b >= 230 && (b - r) >= 22 && (g - r) >= 10;
                bool badgeText = b >= 180 && (b - r) >= 65;
                if (badgePill || badgeText)
                {
                    if (++bluePixels >= threshold)
                        return true;
                }
            }
        }
        return false;
    }

    private static DateTimeOffset? TryParseUiTime(string rawText)
    {
        var compact = string.Concat((rawText ?? "").Normalize(System.Text.NormalizationForm.FormKC)
            .Where(c => !char.IsWhiteSpace(c)))
            .Replace('：', ':');
        string[] formats = ["yyyy年M月d日H:mm:ss", "yyyy-M-dH:mm:ss", "yyyy/M/dH:mm:ss"];
        return DateTime.TryParseExact(compact, formats, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var dt)
            ? new DateTimeOffset(dt, TimeZoneInfo.Local.GetUtcOffset(dt))
            : null;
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
}
