using System.Drawing;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PddP014Capture;

// Per-run, append-only inbox. A visual observation never grants a trusted event.
internal sealed class PendingBuyers(StreamWriter writer)
{
    internal sealed record OpenedFromPreview(string PreviewKey, TrustedFrameReference PreviewFrame,
        string? AvatarFingerprint, string Name, string RowTime, string PreviewText);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Seen(RecognizedMessage Bubble, byte[] Gray, string? Id = null);
    private Seen[] _prior = [];
    private TrustedFrameReference? _previous;
    private bool _previousWasOpenChat;
    private string? _header;
    private string? _run;
    private int _session;
    private long _position;
    internal void Pause() { _previous = null; _prior = []; _previousWasOpenChat = false; }

    private static Seen Sample(Bitmap image, RecognizedMessage message)
    {
        var r = message.Bounds;
        var pixels = new byte[checked(r.Width * r.Height)];
        int n = 0;
        for (var y = r.Top; y < r.Bottom; y++)
            for (var x = r.Left; x < r.Right; x++)
                pixels[n++] = image.GetPixel(x, y).G;
        return new(message, pixels);
    }

    // Compare only prior bubbles, never infer the new text or direction from a match.
    private static bool Matches(Seen a, Seen b, int shift)
    {
        var r = a.Bubble.Bounds;
        r.Offset(0, shift);
        if (r != b.Bubble.Bounds || a.Bubble.Direction != b.Bubble.Direction) return false;
        if (a.Bubble.Text == b.Bubble.Text) return true;
        long delta = 0;
        for (int i = 0; i < a.Gray.Length; i++) delta += Math.Abs(a.Gray[i] - b.Gray[i]);
        return a.Gray.Length > 0 && delta <= 3L * a.Gray.Length;
    }

    private static int Overlap(Seen[] prior, Seen[] current)
    {
        // Anchor the old tail to a visible prefix. Allow an upward scroll, never a downward jump.
        for (int n = Math.Min(prior.Length, current.Length); n > 0; n--)
        {
            var start = prior.Length - n;
            var shift = current[0].Bubble.Bounds.Y - prior[start].Bubble.Bounds.Y;
            if (shift > 0 || (start > 0 && shift == 0)) continue;
            if (Enumerable.Range(0, n).All(i => Matches(prior[start + i], current[i], shift))) return n;
        }
        return 0;
    }

    internal object Observe(string run, int session, string header, TrustedFrameReference frame,
        Bitmap image, IReadOnlyList<VisibleLine> lines, ChatRead read, object evidence, List<object> observations,
        bool hasOpenChat = false, OpenedFromPreview? openedFromPreview = null)
    {
        var previous = _previous;
        var continuous = previous != null && run == _run && session == _session && header == _header &&
            frame.Sequence == previous.Sequence + 1 && frame.CapturedAt > previous.CapturedAt &&
            frame.Batch >= previous.Batch && !frame.CaptureDiscontinuity && frame.Chat == previous.Chat &&
            frame.Dpi == previous.Dpi && frame.Hwnd == previous.Hwnd && frame.WorkbenchPid == previous.WorkbenchPid;
        // Include older visible anchors even if the ordinary tail guard rejected that frame.
        // Only the ordinary, guarded timeline is eligible for admission below.
        var history = ListenerVision.AnalyzeChat(image, frame.Chat.ToRectangle(), frame.Dpi, lines,
            null, baselineOnly: true, historical: null);
        var current = (history.Timeline ?? []).Select(b => Sample(image, b)).ToArray();
        var overlap = continuous ? Overlap(_prior, current) : 0;
        for (int i = 0; i < overlap; i++)
            current[i] = current[i] with { Id = _prior[_prior.Length - overlap + i].Id };
        var emptyOpenChatFirstMessage = continuous && _prior.Length == 0 && _previousWasOpenChat && hasOpenChat &&
            read.Timeline is { Count: > 0 };
        var reason = !continuous && openedFromPreview is null ? "baseline_only" :
            !continuous && openedFromPreview is not null ? (read.Timeline is { Count: > 0 } ? "preview_open_no_buyer_tail" : "unreadable_or_uncertain_tail") :
            overlap == 0 && !emptyOpenChatFirstMessage ? "no_continuous_anchor" :
            read.Timeline is not { Count: > 0 } ? "unreadable_or_uncertain_tail" : "no_new_buyer";

        if (!continuous && openedFromPreview is not null && read.Status == "latest_recognized_visible_text" &&
            read.Timeline is { Count: > 0 } openedTimeline && openedTimeline[^1].Direction == "buyer" &&
            !string.IsNullOrWhiteSpace(openedTimeline[^1].Text))
        {
            var latest = openedTimeline[^1];
            var matchIndex = -1;
            for (int i = current.Length - 1; i >= 0; i--)
            {
                var cb = current[i].Bubble;
                if (cb.Direction == latest.Direction && cb.Bounds == latest.Bounds && cb.Text == latest.Text)
                {
                    matchIndex = i;
                    break;
                }
            }
            if (matchIndex >= 0)
            {
                var b = current[matchIndex].Bubble;
                var bounds = EvidenceBox.From(b.Bounds);
                var candidateId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                    $"{run}|{StoreBoundBuyer.Account}|{frame.Sequence}|{matchIndex}")));
                current[matchIndex] = current[matchIndex] with { Id = candidateId };
                var rawLines = lines.Select((l, k) => new { lineIndex = k + 1, rawText = l.Text,
                    bounds = EvidenceBox.From(l.Bounds) }).Where(l => b.Bounds.Contains(l.bounds.ToRectangle())).ToArray();
                writer.WriteLine(JsonSerializer.Serialize(new { candidateId, position = ++_position,
                    status = "pending_review", kind = "visual_candidate_only", admissionBasis = "opened_from_preview",
                    previewOrigin = openedFromPreview.PreviewFrame, evidence, previousFrame = previous,
                    b.Direction, rawOcr = b.Text, rawLines, bounds, b.UiTime }, Json));
                reason = "enqueued_from_preview";
                observations.Add(new { candidateId, repeated = false, bounds, rawOcr = b.Text, admissionBasis = "opened_from_preview" });
            }
        }
        else if ((overlap > 0 || emptyOpenChatFirstMessage) && read.Timeline is { Count: > 0 } timeline)
        {
            for (int i = 0; i < current.Length; i++)
            {
                var b = current[i].Bubble;
                if (b.Direction != "buyer" || string.IsNullOrWhiteSpace(b.Text) ||
                    !timeline.Any(t => t.Direction == b.Direction && t.Bounds == b.Bounds && t.Text == b.Text)) continue;
                var bounds = EvidenceBox.From(b.Bounds);
                var candidateId = current[i].Id;
                bool repeated = i < overlap;
                if (repeated && candidateId is null) continue; // already visible before this run or after a reset
                if (!repeated)
                {
                    if (i > 0 && b.Bounds.Top < current[i-1].Bubble.Bounds.Bottom) continue;
                    candidateId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                        $"{run}|{StoreBoundBuyer.Account}|{frame.Sequence}|{i}")));
                    current[i] = current[i] with { Id = candidateId };
                    var rawLines = lines.Select((l,k) => new { lineIndex = k+1, rawText = l.Text,
                        bounds = EvidenceBox.From(l.Bounds) }).Where(l => b.Bounds.Contains(l.bounds.ToRectangle())).ToArray();
                    writer.WriteLine(JsonSerializer.Serialize(new { candidateId, position = ++_position,
                        status = "pending_review", kind = "visual_candidate_only", evidence, previousFrame = previous,
                        b.Direction, rawOcr = b.Text, rawLines, bounds, b.UiTime }, Json));
                    reason = "enqueued";
                }
                else if (reason != "enqueued") reason = "repeat";
                observations.Add(new { candidateId, repeated, bounds, rawOcr = b.Text });
            }
        }
        (_prior, _previous, _previousWasOpenChat, _run, _session, _header) = (current, frame, hasOpenChat, run, session, header);
        return new { reason, overlap, totalEnqueued = _position };
    }

    // Read-only FIFO view. No acknowledgement, trust promotion, or message sending.
    internal static void ListPending(string directory)
    {
        using var file = new FileStream(Path.Combine(directory, "candidates.jsonl"), FileMode.Open,
            FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(file);
        long position = 0;
        var ids = new HashSet<string>();
        while (reader.ReadLine() is { } row)
        {
            using var doc = JsonDocument.Parse(row);
            var item = doc.RootElement;
            var evidence = item.GetProperty("evidence");
            var frame = evidence.GetProperty("frame");
            if (item.GetProperty("status").GetString() != "pending_review" ||
                item.GetProperty("kind").GetString() != "visual_candidate_only" ||
                item.GetProperty("direction").GetString() != "buyer" ||
                evidence.GetProperty("store").GetString() != StoreBoundBuyer.Target ||
                item.GetProperty("position").GetInt64() != ++position ||
                !ids.Add(item.GetProperty("candidateId").GetString() ?? throw new InvalidDataException()))
                throw new InvalidDataException("invalid_pending_row");
            // Do not follow paths supplied by the queue. The source hash is checked at capture/replay.
            Console.WriteLine(JsonSerializer.Serialize(new { position, id = item.GetProperty("candidateId"),
                status = "pending_review", sequence = frame.GetProperty("sequence"),
                sha256 = frame.GetProperty("sha256"), rawOcr = item.GetProperty("rawOcr") }, Json));
        }
        Console.WriteLine(JsonSerializer.Serialize(new { pendingCount = position }, Json));
    }
}
