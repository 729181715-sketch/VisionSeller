using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PddP014Capture;

internal sealed record CustomerMessageRecord(
    string MessageRecordId,
    long SequencePosition,
    string RunId,
    long FrameSequence,
    DateTimeOffset CapturedAt,
    string StoreName,
    string? VisualCustomerKey,
    string? ConversationId,          // ALWAYS null for visual-only tracking
    string CustomerNicknameRaw,
    string CustomerFirstChar,
    string? CustomerAvatarHash,
    string IdentityStatus,
    string Direction,                // "buyer" | "service" | "robot"
    string RawText,
    float AvgConfidence,
    EvidenceBox BubbleBounds,
    DateTimeOffset? UiTime,
    string AdmissionBasis,
    string ScreenshotPng,
    string ScreenshotSha256);

internal sealed record CustomerTailAnchor(
    string AnchorId,
    string VisualCustomerKey,
    long BuyerOrdinal,
    string Direction,
    string RawText,
    EvidenceBox BubbleBounds,
    string GreenSampleSha256,
    int UnansweredTrailingBuyerCount,
    bool TailIsBuyer,
    long ObservedFrameSequence,
    DateTimeOffset ObservedAt);

internal sealed record ContinuityStepResult(
    string Decision,                 // "emitted" | "repeat_suppressed" | "baseline_seeded" | "anchor_preserved_on_reject" | "no_new_message"
    string? RejectionReason,
    string? ActiveCustomerKey,
    int OverlapCount,
    int EmittedCount,
    bool AnchorUpdated,
    IReadOnlyList<CustomerMessageRecord> EmittedRecords,
    CustomerTailAnchor? LastBuyerAnchor = null,
    bool? ActiveChatTailIsBuyer = null);

/// <summary>
/// Stage 2 Item 4: Per-customer message continuity, sliding-window deduplication, and append-only message recorder.
/// Solves all 7 continuity guarantees:
///  1. First-open conversation new buyer message (from pending preview or highlighted pending-reply row or empty chat)
///  2. Consecutive frame deduplication via geometry+pixel+text overlap (zero duplicate writes)
///  3. Same customer sending two consecutive identical messages -> preserved as TWO distinct independent records
///  4. Different customers sending identical text -> isolated per-customer anchors, BOTH preserved
///  5. Customer & store switching -> independent anchor cache per verified visual customer key (no cross-customer mixup)
///  6. Recovery after temporary OCR failure -> preserves last valid anchor without dropping messages
///  7. Rejected/uncertain/unverified frames -> NEVER advance or overwrite historical anchor
/// </summary>
internal sealed class SessionMessageContinuity : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal sealed record BubbleSnapshot(
        string Direction,
        string RawText,
        float Confidence,
        Rectangle Bounds,
        DateTimeOffset? UiTime,
        byte[] GreenSample,
        long BuyerOrdinal = 0);

    private sealed class CustomerAnchor
    {
        public required string CustomerKey { get; init; }
        public BubbleSnapshot[] Bubbles { get; set; } = [];
        public bool WasEmptyOpenChat { get; set; }
        public long NextBuyerOrdinal { get; set; }
        public CustomerTailAnchor? LastBuyerAnchor { get; set; }
        public long LastValidFrameSequence { get; set; }
        public DateTimeOffset LastUpdatedAt { get; set; }
        public Rectangle LastChatRegion { get; set; }
    }

    private readonly StreamWriter? _writer;
    private readonly StreamWriter? _anchorWriter;
    private readonly Dictionary<string, CustomerAnchor> _anchors = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenPendingAvatarKeys = new(StringComparer.Ordinal);
    private readonly List<CustomerMessageRecord> _allEmitted = [];
    private long _position;

    public SessionMessageContinuity(string? outputFilePath = null, string? anchorOutputFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(outputFilePath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputFilePath))!);
            _writer = new StreamWriter(new FileStream(outputFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                AutoFlush = true
            };
        }
        if (!string.IsNullOrWhiteSpace(anchorOutputFilePath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(anchorOutputFilePath))!);
            _anchorWriter = new StreamWriter(new FileStream(anchorOutputFilePath, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                AutoFlush = true
            };
        }
    }

    public IReadOnlyList<CustomerMessageRecord> EmittedRecords => _allEmitted;

    public CustomerTailAnchor? GetLastBuyerAnchor(string? visualCustomerKey) =>
        !string.IsNullOrEmpty(visualCustomerKey) && _anchors.TryGetValue(visualCustomerKey, out var a)
            ? a.LastBuyerAnchor
            : null;

    /// <summary>
    /// Observe pending-reply sidebar rows from any frame so switching into a newly-arrived customer can admit
    /// its first visible buyer message without dropping it.
    /// </summary>
    public void ObservePendingSidebarRows(string storeName, IReadOnlyList<VisualSidebarCustomer> rows)
    {
        foreach (var row in rows)
        {
            if (row.InPendingSection)
            {
                var k = $"pending:{storeName}:{row.Avatar.ShortHash}";
                _seenPendingAvatarKeys.Add(k);
            }
        }
    }

    /// <summary>
    /// Process one frame. Guaranteed: if ocrFailed, chatStatus != latest_recognized_visible_text,
    /// or identity is unknown_identity, the verified customer's anchor is NEVER modified or advanced.
    /// </summary>
    public ContinuityStepResult ObserveFrame(
        string runId,
        long frameSequence,
        DateTimeOffset capturedAt,
        string screenshotPng,
        string screenshotSha256,
        Rectangle chatRegion,
        Bitmap? bitmap,
        VisualCustomerIdentity? identity,
        DirectionClassificationResult? directionResult,
        bool ocrFailed = false,
        bool captureDiscontinuity = false,
        bool emitBuyerOnly = true,
        int dpi = 96,
        PaddleOcrRecEngine? recEngine = null,
        bool verifiedRobotSupplement = false)
    {
        // Rule 6 & 7: OCR failure or discontinuity -> preserve ALL anchors untouched!
        if (ocrFailed || bitmap is null || directionResult is null)
        {
            return new("anchor_preserved_on_reject", ocrFailed ? "temporary_ocr_failure" : "missing_frame_data",
                identity?.VisualCustomerKey, 0, 0, AnchorUpdated: false, []);
        }

        if (captureDiscontinuity)
        {
            return new("anchor_preserved_on_reject", "capture_discontinuity",
                identity?.VisualCustomerKey, 0, 0, AnchorUpdated: false, []);
        }

        // Rule 5 & 7: Unknown/rejected customer identity -> NEVER guess previous customer & NEVER advance any anchor!
        if (identity is null || identity.Status != "resolved_visual_customer" || string.IsNullOrEmpty(identity.VisualCustomerKey))
        {
            return new("anchor_preserved_on_reject", identity?.RejectionReason ?? "unknown_identity",
                null, 0, 0, AnchorUpdated: false, []);
        }

        var customerKey = identity.VisualCustomerKey;
        // The wide blue notification overlays an older conversation position.
        // Neither a card nor a service reply above it can settle the current turn.
        if (HasNewMessagesBelow(bitmap, chatRegion, dpi))
            return new("anchor_preserved_on_reject", "new_messages_below_viewport",
                customerKey, 0, 0, false, []);
        var chatRead = directionResult.ChatRead;

        // Track pending sidebar rows seen in this frame
        if (identity.MatchedSidebarRow is { InPendingSection: true } matchedRow)
            _seenPendingAvatarKeys.Add($"pending:{identity.StoreName}:{matchedRow.Avatar.ShortHash}");

        // Rule 7: Uncertain / rejected chat frame -> NEVER advance anchor!
        if (chatRead.Status == "newer_visible_content_uncertain")
        {
            return new("anchor_preserved_on_reject", "newer_visible_content_uncertain",
                customerKey, 0, 0, AnchorUpdated: false, []);
        }

        // Build current bubble snapshots:
        //  - verified text bubbles ("buyer", "service", "robot")
        //  - non-text bubbles ("buyer_non_text", "service_non_text")
        //  - left-aligned buyer-sent product/order cards ("buyer_card" extracted via BuyerCardExtractor)
        int minFullCardHeight = ListenerVision.Scale(70, dpi);
        var current = directionResult.Elements
            .Where(e =>
                (e.Direction is "buyer" or "service" or "robot" && !string.IsNullOrWhiteSpace(e.RawText)) ||
                e.Direction == "non_text_bubble" ||
                (e.Direction == "structured_card" && e.Evidence.LeftAligned && !e.Evidence.Centered &&
                 !(e.BubbleBounds.Top <= chatRegion.Top + 4 && e.BubbleBounds.Height < minFullCardHeight)))
            .OrderBy(e => e.BubbleBounds.Top)
            .ThenBy(e => e.BubbleBounds.Left)
            .Select(e =>
            {
                if (e.Direction == "structured_card")
                {
                    var card = BuyerCardExtractor.Extract(bitmap, e.BubbleBounds, dpi, recEngine);
                    return new BubbleSnapshot("buyer_card", card.FormattedText, card.AvgConfidence, e.BubbleBounds,
                        e.UiTime, SampleGreenChannel(bitmap, e.BubbleBounds));
                }
                string dir = e.Direction == "non_text_bubble"
                    ? ((e.Evidence.RightAligned || e.Basis.StartsWith("right_", StringComparison.Ordinal))
                        ? "service_non_text"
                        : "buyer_non_text")
                    : e.Direction;
                string text = e.Direction == "non_text_bubble" ? "[non_text_bubble]" : e.RawText;
                return new BubbleSnapshot(dir, text, e.AvgConfidence, e.BubbleBounds, e.UiTime,
                    SampleGreenChannel(bitmap, e.BubbleBounds));
            })
            .ToArray();

        bool hasSuggestionCard = directionResult.Elements.Any(e => e.Direction == "robot_suggestion_card");

        // Empty open chat (e.g. brand-new conversation before first buyer message arrives)
        if (current.Length == 0)
        {
            if (!_anchors.TryGetValue(customerKey, out var existingEmpty))
            {
                _anchors[customerKey] = new CustomerAnchor
                {
                    CustomerKey = customerKey,
                    Bubbles = [],
                    WasEmptyOpenChat = true,
                    LastValidFrameSequence = frameSequence,
                    LastUpdatedAt = capturedAt,
                    LastChatRegion = chatRegion
                };
            }
            else if (existingEmpty.Bubbles.Length == 0)
            {
                existingEmpty.WasEmptyOpenChat = true;
                existingEmpty.LastValidFrameSequence = frameSequence;
                existingEmpty.LastUpdatedAt = capturedAt;
            }
            return new("baseline_seeded", null, customerKey, 0, 0, AnchorUpdated: true, [],
                GetLastBuyerAnchor(customerKey), ActiveChatTailIsBuyer: null);
        }

        // First time seeing this customer in this run
        if (!_anchors.TryGetValue(customerKey, out var anchor))
        {
            var newAnchor = new CustomerAnchor
            {
                CustomerKey = customerKey,
                WasEmptyOpenChat = false,
                LastValidFrameSequence = frameSequence,
                LastUpdatedAt = capturedAt,
                LastChatRegion = chatRegion
            };
            AssignBuyerOrdinals(newAnchor, current, overlap: 0);

            var emitted = new List<CustomerMessageRecord>();
            // Only a currently owned live turn can retain its pending status
            // when the generic platform reply both scrolls and clears the row.
            bool isPendingOpen = (verifiedRobotSupplement && CurrentChat.Turn(customerKey)) ||
                (identity.MatchedSidebarRow?.InPendingSection == true) ||
                (identity.HeaderAvatar is not null &&
                 _seenPendingAvatarKeys.Contains($"pending:{identity.StoreName}:{identity.HeaderAvatar.ShortHash}"));

            // Rule 1: First open on a customer waiting in "待回复" (countdown or unread red dot) ->
            // emit ALL trailing consecutive unread buyer messages after the last non-buyer reply (chronological order)!
            if (isPendingOpen && current.Length > 0 && IsBuyerDirection(current[^1].Direction))
            {
                int firstUnreadBuyerIdx = current.Length - 1;
                while (firstUnreadBuyerIdx > 0 && IsBuyerDirection(current[firstUnreadBuyerIdx - 1].Direction))
                    firstUnreadBuyerIdx--;
                for (int i = firstUnreadBuyerIdx; i < current.Length; i++)
                {
                    var rec = CreateAndWriteRecord(runId, frameSequence, capturedAt, screenshotPng, screenshotSha256,
                        identity, current[i], i, "first_open_pending_reply");
                    emitted.Add(rec);
                }
                if (identity.HeaderAvatar is not null)
                    _seenPendingAvatarKeys.Remove($"pending:{identity.StoreName}:{identity.HeaderAvatar.ShortHash}");
            }

            newAnchor.Bubbles = current;
            var tailAnchor = UpdateTailBuyerAnchor(newAnchor, frameSequence, capturedAt);
            _anchors[customerKey] = newAnchor;

            bool tailIsBuyer = IsBuyerDirection(current[^1].Direction);
            return new(emitted.Count > 0 ? "emitted" : "baseline_seeded", null, customerKey, 0, emitted.Count,
                AnchorUpdated: true, emitted, tailAnchor, tailIsBuyer);
        }

        // Existing customer anchor exists
        var emittedList = new List<CustomerMessageRecord>();

        // Rule 1b: Previously open empty chat now received its very first message(s)!
        if (anchor.WasEmptyOpenChat && anchor.Bubbles.Length == 0)
        {
            AssignBuyerOrdinals(anchor, current, overlap: 0);
            for (int i = 0; i < current.Length; i++)
            {
                if (IsEmittable(current[i], emitBuyerOnly))
                {
                    emittedList.Add(CreateAndWriteRecord(runId, frameSequence, capturedAt, screenshotPng, screenshotSha256,
                        identity, current[i], i, "first_message_in_empty_chat"));
                }
            }
            anchor.Bubbles = current;
            anchor.WasEmptyOpenChat = false;
            anchor.LastValidFrameSequence = frameSequence;
            anchor.LastUpdatedAt = capturedAt;
            anchor.LastChatRegion = chatRegion;
            var tail1b = UpdateTailBuyerAnchor(anchor, frameSequence, capturedAt);
            return new(emittedList.Count > 0 ? "emitted" : "no_new_message", null, customerKey, 0, emittedList.Count,
                AnchorUpdated: true, emittedList, tail1b, IsBuyerDirection(current[^1].Direction));
        }

        // Rule 2, 3, 4, 5, 6: Compute strict positional+content/pixel sliding-window overlap (never text-hash-only!)
        int overlap = ComputeOverlap(anchor.Bubbles, current, allowCardCollapseDownShift: true);
        // A product panel can push the top of a card behind the workbench banner.
        // Preserve ordinals only if its bottom and the entire remaining conversation
        // moved together, including a reply and the same unanswered buyer question.
        if (overlap == 0 && frameSequence > anchor.LastValidFrameSequence &&
            frameSequence - anchor.LastValidFrameSequence <= 6 &&
            SameTurnWithClippedCard(anchor.Bubbles, current))
            overlap = current.Length;

        // If overlap == 0 (e.g. tall suggestion card pushed all old bubbles off top of screen in consecutive frames
        // of the SAME verified customer, or user returned to a pending row):
        if (overlap == 0)
        {
            bool isPendingReturn = (identity.MatchedSidebarRow?.InPendingSection == true) ||
                (identity.HeaderAvatar is not null &&
                 _seenPendingAvatarKeys.Contains($"pending:{identity.StoreName}:{identity.HeaderAvatar.ShortHash}"));
            bool consecutiveSameCustomer = frameSequence > anchor.LastValidFrameSequence &&
                (frameSequence - anchor.LastValidFrameSequence) <= 6;
            var lastMsgIdx = current.Length - 1;
            var prevLastIdx = anchor.Bubbles.Length - 1;
            bool sameAsPrevTail = prevLastIdx >= 0 && lastMsgIdx >= 0 &&
                anchor.Bubbles[prevLastIdx].Direction == current[lastMsgIdx].Direction &&
                string.Equals(anchor.Bubbles[prevLastIdx].RawText, current[lastMsgIdx].RawText, StringComparison.Ordinal) &&
                Math.Abs(anchor.Bubbles[prevLastIdx].Bounds.Top - current[lastMsgIdx].Bounds.Top) <= 8;

            AssignBuyerOrdinalsAfterFullScroll(anchor, current, sameAsPrevTail);

            if (consecutiveSameCustomer && !sameAsPrevTail)
            {
                // Same verified customer in consecutive frames where tall cards/replies scrolled old bubbles off the top:
                // find the last bubble in current that already existed in prior anchor (or skip top-clipped remnant at index 0)
                // and emit all genuinely new bubbles below it!
                int emitStart = 0;
                for (int i = current.Length - 1; i >= 0; i--)
                {
                    if (anchor.Bubbles.Any(p => p.Direction == current[i].Direction &&
                                                string.Equals(p.RawText, current[i].RawText, StringComparison.Ordinal)))
                    {
                        emitStart = i + 1;
                        break;
                    }
                }
                if (emitStart == 0 && current.Length > 0 && current[0].Bounds.Top <= chatRegion.Top + 10 &&
                    current[0].RawText == "查看商品规格")
                {
                    emitStart = 1; // Top-clipped bottom button of previous frame's tall product card
                }
                for (int i = emitStart; i < current.Length; i++)
                {
                    if (IsEmittable(current[i], emitBuyerOnly))
                    {
                        emittedList.Add(CreateAndWriteRecord(runId, frameSequence, capturedAt, screenshotPng, screenshotSha256,
                            identity, current[i], i, "continuous_append_after_card_scroll"));
                    }
                }
            }
            else if (isPendingReturn && lastMsgIdx >= 0 && IsEmittable(current[lastMsgIdx], emitBuyerOnly) && !sameAsPrevTail)
            {
                emittedList.Add(CreateAndWriteRecord(runId, frameSequence, capturedAt, screenshotPng, screenshotSha256,
                    identity, current[lastMsgIdx], lastMsgIdx, "customer_return_pending_tail"));
            }

            anchor.Bubbles = current;
            anchor.LastValidFrameSequence = frameSequence;
            anchor.LastUpdatedAt = capturedAt;
            anchor.LastChatRegion = chatRegion;
            var tailScroll = UpdateTailBuyerAnchor(anchor, frameSequence, capturedAt);
            return new(emittedList.Count > 0 ? "emitted" : "baseline_seeded",
                emittedList.Count > 0 ? null : "rebaselined_after_full_scroll", customerKey, 0, emittedList.Count,
                AnchorUpdated: true, emittedList, tailScroll, IsBuyerDirection(current[^1].Direction));
        }

        // Preserve exact BuyerOrdinal on overlapping prefix and assign monotonically increasing ordinals to new buyer bubbles!
        AssignBuyerOrdinals(anchor, current, overlap);

        // Everything at index >= overlap is strictly NEW (even if its text equals an earlier bubble at index < overlap!)
        for (int i = overlap; i < current.Length; i++)
        {
            var b = current[i];
            if (i > 0 && b.Bounds.Top < current[i - 1].Bounds.Bottom - 2)
                continue;
            if (IsEmittable(b, emitBuyerOnly))
            {
                emittedList.Add(CreateAndWriteRecord(runId, frameSequence, capturedAt, screenshotPng, screenshotSha256,
                    identity, b, i, "continuous_append"));
            }
        }

        // Advance anchor ONLY after successful observation!
        anchor.Bubbles = current;
        anchor.LastValidFrameSequence = frameSequence;
        anchor.LastUpdatedAt = capturedAt;
        anchor.LastChatRegion = chatRegion;
        var updatedTail = UpdateTailBuyerAnchor(anchor, frameSequence, capturedAt);

        string decision = emittedList.Count > 0 ? "emitted"
            : overlap == current.Length ? "repeat_suppressed"
            : "no_new_message";
        return new(decision, null, customerKey, overlap, emittedList.Count, AnchorUpdated: true, emittedList,
            updatedTail, IsBuyerDirection(current[^1].Direction));
    }

    // The full-width new-message strip means the visible tail is stale.
    internal static bool HasNewMessagesBelow(Bitmap image, Rectangle chat, int dpi)
    {
        int P(int n) => ListenerVision.Scale(n, dpi);
        if (chat.Width < P(300) || chat.Height < P(100) ||
            !new Rectangle(Point.Empty, image.Size).Contains(chat)) return false;
        // A normal outgoing bubble does not extend to both chat margins.
        int blueBands = 0;
        for (int k = 0; k < 5; k++)
        {
            int y = chat.Bottom - P(5 + 5*k);
            int blue = 0;
            for (int i = 0; i < 25; i++)
            {
                int x = chat.Left + P(6) + (chat.Width - P(12)) * i / 24;
                var c = image.GetPixel(x,y);
                if (c.B >= 238 && c.G >= 195 && c.R is >= 145 and <= 211 &&
                    c.B - c.R >= 43 && c.G - c.R >= 15) blue++;
            }
            if (blue >= 20) blueBands++;
        }
        if (blueBands >= 3) return true;

        // The history tool can leave the viewport above the latest reply even
        // without an unread banner. Look for the white double-chevron button
        // and the exposed scrollbar track next to it.
        int cx = chat.Right - P(47), cy = chat.Bottom - P(30);
        if (image.GetPixel(chat.Right - P(10), cy).R < 225) return false;
        int wings = 0, white = 0;
        for (int dy = -P(9); dy <= P(9); dy++)
        {
            if (image.GetPixel(cx - P(9), cy + dy).R >= 250 &&
                image.GetPixel(cx + P(9), cy + dy).R >= 250) white++;
            if (image.GetPixel(cx - P(3), cy + dy).R < 213 &&
                image.GetPixel(cx + P(3), cy + dy).R < 213) wings++;
        }
        return white >= P(15) && wings >= P(2) &&
            Enumerable.Range(0, 2).All(i => Enumerable.Range(-P(1), 2*P(1)+1)
                .Any(d => image.GetPixel(cx, cy + P(6*i) - P(1) + d).R < 213));
    }

    private static bool IsBuyerDirection(string dir) =>
        dir is "buyer" or "buyer_non_text" or "buyer_card";

    private static bool IsEmittable(BubbleSnapshot b, bool emitBuyerOnly) =>
        emitBuyerOnly
            ? IsBuyerDirection(b.Direction)
            : b.Direction is "buyer" or "service" or "robot" or "buyer_non_text" or "service_non_text" or "buyer_card";

    private static void AssignBuyerOrdinals(CustomerAnchor anchor, BubbleSnapshot[] current, int overlap)
    {
        int priorStart = anchor.Bubbles.Length - overlap;
        for (int i = 0; i < overlap; i++)
            current[i] = current[i] with { BuyerOrdinal = anchor.Bubbles[priorStart + i].BuyerOrdinal };
        for (int i = overlap; i < current.Length; i++)
        {
            if (IsBuyerDirection(current[i].Direction))
                current[i] = current[i] with { BuyerOrdinal = ++anchor.NextBuyerOrdinal };
        }
    }

    private static void AssignBuyerOrdinalsAfterFullScroll(CustomerAnchor anchor, BubbleSnapshot[] current, bool sameAsPrevTail)
    {
        if (sameAsPrevTail && current.Length > 0 && anchor.Bubbles.Length > 0)
        {
            current[^1] = current[^1] with { BuyerOrdinal = anchor.Bubbles[^1].BuyerOrdinal };
            return;
        }
        for (int i = 0; i < current.Length; i++)
        {
            if (IsBuyerDirection(current[i].Direction))
                current[i] = current[i] with { BuyerOrdinal = ++anchor.NextBuyerOrdinal };
        }
    }

    private CustomerTailAnchor? UpdateTailBuyerAnchor(CustomerAnchor anchor, long frameSeq, DateTimeOffset observedAt)
    {
        int lastBuyerIdx = Array.FindLastIndex(anchor.Bubbles, b => IsBuyerDirection(b.Direction));
        if (lastBuyerIdx < 0)
            return anchor.LastBuyerAnchor;

        var b = anchor.Bubbles[lastBuyerIdx];
        bool tailIsBuyer = lastBuyerIdx == anchor.Bubbles.Length - 1;
        int unansweredCount = 0;
        if (tailIsBuyer)
        {
            int k = anchor.Bubbles.Length - 1;
            while (k >= 0 && IsBuyerDirection(anchor.Bubbles[k].Direction))
            {
                unansweredCount++;
                k--;
            }
        }

        var greenSha = b.GreenSample.Length > 0
            ? Convert.ToHexString(SHA256.HashData(b.GreenSample))[..16]
            : "EMPTY";
        var anchorId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{anchor.CustomerKey}|ord:{b.BuyerOrdinal}|{b.Direction}|{b.RawText}")))[..24];

        var prev = anchor.LastBuyerAnchor;
        var next = new CustomerTailAnchor(
            anchorId,
            anchor.CustomerKey,
            b.BuyerOrdinal,
            b.Direction,
            b.RawText,
            EvidenceBox.From(b.Bounds),
            greenSha,
            unansweredCount,
            tailIsBuyer,
            frameSeq,
            observedAt);

        anchor.LastBuyerAnchor = next;
        if (prev is null || prev.AnchorId != next.AnchorId || prev.TailIsBuyer != next.TailIsBuyer)
            _anchorWriter?.WriteLine(JsonSerializer.Serialize(next, Json));

        return next;
    }

    internal static bool SameTurnWithClippedCard(BubbleSnapshot[] prior, BubbleSnapshot[] current)
    {
        if (current.Length < 3 || prior.Length != current.Length ||
            prior[0].Direction != "buyer_card" || current[0].Direction != "buyer_card" ||
            current[^1].Direction != "buyer" || current[1].Direction is not ("robot" or "service"))
            return false;
        var a = prior[0].Bounds;
        var b = current[0].Bounds;
        int dy = current[^1].Bounds.Top - prior[^1].Bounds.Top;
        if (dy >= 0 || a.Height <= b.Height || Math.Abs(a.Bottom + dy - b.Bottom) > 4 ||
            Math.Abs(a.Left - b.Left) > 4 || Math.Abs(a.Width - b.Width) > 4)
            return false;
        for (int i = 1; i < current.Length; i++)
            if (current[i].Direction is not ("buyer" or "service" or "robot") ||
                current[i].RawText != prior[i].RawText || !BubblesMatch(prior[i], current[i], dy))
                return false;
        return true;
    }

    /// <summary>
    /// Find longest suffix of prior bubbles matching a prefix of current bubbles under a uniform upward/zero scroll shift.
    /// Because matching is ordered and position-consistent, two consecutive identical messages ("你好", "你好")
    /// map to prior[k] == current[0] while current[1] sits at index >= overlap and is preserved as a SECOND distinct message!
    /// </summary>
    internal static int ComputeOverlap(BubbleSnapshot[] prior, BubbleSnapshot[] current, bool allowCardCollapseDownShift = false)
    {
        if (prior.Length == 0 || current.Length == 0)
            return 0;

        int maxPositiveShift = allowCardCollapseDownShift ? 72 : 2;
        for (int n = Math.Min(prior.Length, current.Length); n > 0; n--)
        {
            int start = prior.Length - n;
            int shiftY = current[0].Bounds.Top - prior[start].Bounds.Top;
            // Allow stationary (shiftY == 0), upward scroll (shiftY < 0), or bounded downward shift when a suggestion card collapses.
            if (shiftY > maxPositiveShift) continue;
            if (start > 0 && shiftY > -2) continue;

            bool allMatch = true;
            for (int i = 0; i < n; i++)
            {
                if (!BubblesMatch(prior[start + i], current[i], shiftY))
                {
                    allMatch = false;
                    break;
                }
            }
            if (allMatch)
                return n;
        }
        return 0;
    }

    private static bool BubblesMatch(BubbleSnapshot a, BubbleSnapshot b, int shiftY)
    {
        if (a.Direction != b.Direction)
            return false;
        if (Math.Abs((a.Bounds.Top + shiftY) - b.Bounds.Top) > 4 ||
            Math.Abs(a.Bounds.Left - b.Bounds.Left) > 4 ||
            Math.Abs(a.Bounds.Width - b.Bounds.Width) > 6 ||
            Math.Abs(a.Bounds.Height - b.Bounds.Height) > 6)
            return false;
        if (string.Equals(a.RawText, b.RawText, StringComparison.Ordinal))
            return true;
        // Fallback pixel similarity (tolerates minor 1-char OCR jitter across consecutive frames)
        if (a.GreenSample.Length > 0 && a.GreenSample.Length == b.GreenSample.Length)
        {
            long diff = 0;
            for (int i = 0; i < a.GreenSample.Length; i++)
                diff += Math.Abs(a.GreenSample[i] - b.GreenSample[i]);
            if (diff <= 4L * a.GreenSample.Length)
                return true;
        }
        return false;
    }

    // Read only the trailing unanswered turn in this exact capture. Never replay a
    // previous screen's text and never append duplicate messages to the history.
    internal IReadOnlyList<CustomerMessageRecord> ReadCurrentTurn(string run, DispatchFrameObservation frame)
    {
        var id = frame.ScreenState.CustomerIdentity;
        if (id.VisualCustomerKey is not { } key || !_anchors.TryGetValue(key, out var state) ||
            state.LastValidFrameSequence != frame.FrameSequence ||
            state.LastBuyerAnchor is not { TailIsBuyer:true } tail ||
            tail.AnchorId != frame.Continuity.LastBuyerAnchor?.AnchorId ||
            tail.ObservedFrameSequence != frame.FrameSequence ||
            tail.UnansweredTrailingBuyerCount <= 0) return [];
        var result = new List<CustomerMessageRecord>();
        for (int i = state.Bubbles.Length - tail.UnansweredTrailingBuyerCount; i < state.Bubbles.Length; i++)
        {
            var b = state.Bubbles[i];
            if (!IsBuyerDirection(b.Direction)) return [];
            result.Add(new CustomerMessageRecord($"reread-{frame.FrameSequence}-{i}", 0, run,
                frame.FrameSequence, frame.CapturedAt, id.StoreName, key, null, id.HeaderNicknameRaw,
                id.HeaderFirstChar, id.HeaderAvatar?.ShortHash, id.Status, b.Direction, b.RawText,
                b.Confidence, EvidenceBox.From(b.Bounds), b.UiTime, "reread_current_turn",
                frame.ScreenshotPng, frame.ScreenshotSha256));
        }
        return result;
    }

    private CustomerMessageRecord CreateAndWriteRecord(
        string runId, long frameSeq, DateTimeOffset capturedAt, string png, string sha256,
        VisualCustomerIdentity id, BubbleSnapshot bubble, int indexInFrame, string basis)
    {
        var pos = ++_position;
        var recordId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{runId}|{id.VisualCustomerKey}|{frameSeq}|{indexInFrame}|{pos}")));
        var rec = new CustomerMessageRecord(
            recordId,
            pos,
            runId,
            frameSeq,
            capturedAt,
            id.StoreName,
            id.VisualCustomerKey,
            ConversationId: null,
            id.HeaderNicknameRaw,
            id.HeaderFirstChar,
            id.HeaderAvatar?.ShortHash,
            id.Status,
            bubble.Direction,
            bubble.RawText,
            bubble.Confidence,
            EvidenceBox.From(bubble.Bounds),
            bubble.UiTime,
            basis,
            png,
            sha256);
        _allEmitted.Add(rec);
        _writer?.WriteLine(JsonSerializer.Serialize(rec, Json));
        return rec;
    }

    private static byte[] SampleGreenChannel(Bitmap bitmap, Rectangle bounds)
    {
        var rect = Rectangle.Intersect(new Rectangle(Point.Empty, bitmap.Size), bounds);
        if (rect.Width <= 0 || rect.Height <= 0) return [];
        using var crop = bitmap.Clone(rect, PixelFormat.Format32bppArgb);
        var data = crop.LockBits(new Rectangle(Point.Empty, crop.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = Math.Abs(data.Stride);
            var row = new byte[stride];
            // Subsample 2x2 for fast lightweight pixel signature
            int sw = (crop.Width + 1) / 2;
            int sh = (crop.Height + 1) / 2;
            var green = new byte[sw * sh];
            int k = 0;
            for (int y = 0; y < crop.Height; y += 2)
            {
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, stride);
                for (int x = 0; x < crop.Width; x += 2)
                    green[k++] = row[x * 4 + 1];
            }
            return green;
        }
        finally
        {
            crop.UnlockBits(data);
        }
    }

    public void Dispose()
    {
        _writer?.Dispose();
        _anchorWriter?.Dispose();
    }
}
