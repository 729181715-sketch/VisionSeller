using System.Drawing;
using System.Security.Cryptography;
using System.Text.Json;
using Frame = PddP014Capture.LiveBuyerCapture.FrameEvidence;

namespace PddP014Capture;

// Local visual bindings, not platform identifiers. Exact 96-DPI nameplates only.
// The active account line stays visible even when a tab is replaced by a countdown.
internal sealed class StoreBoundBuyer : IDisposable
{
    // Optional legacy replay bindings belong to the local session only.
    internal static string Target => Local("VISIONSELLER_STORE");
    internal static string Account => Local("VISIONSELLER_ACCOUNT");
    private static string Local(string name) => Environment.GetEnvironmentVariable(name)?.Trim() ?? "";
    internal static readonly Rectangle Nameplate = new(164, 78, 190, 24);
    internal static readonly Rectangle Header = new(370, 113, 300, 44);
    internal static string? Identify(string pixels)
    {
        var signature = Local("VISIONSELLER_NAMEPLATE_SHA256");
        return Target.Length > 0 && signature.Length == 64 &&
            string.Equals(pixels, signature, StringComparison.OrdinalIgnoreCase) ? Target : null;
    }

    internal static string? Reject(string? store, string[] accounts) =>
        string.IsNullOrEmpty(store) || Target.Length == 0 || Account.Length == 0 ? "unknown_store" : store != Target ? "other_store" :
        accounts.Length != 1 || accounts[0] != Account ? "account_missing_mixed_or_mismatched" : null;

    private static bool IsPddLogPath(string path)
    {
        var relative = Path.GetRelativePath(WorkbenchPaths.PddLogRoot, path).Split(Path.DirectorySeparatorChar);
        return relative.Length == 1 && relative[0].StartsWith("PDD_LOG_", StringComparison.OrdinalIgnoreCase);
    }

    internal static string[] ExtractAccounts(SignalBatch? batch) =>
        batch?.Events
            .SelectMany(e => e.OldPath is null ? new[] { e.Path } : new[] { e.Path, e.OldPath })
            .Where(path => !IsPddLogPath(path))
            .Select(AccountOf)
            .Distinct()
            .ToArray() ?? [];

    private static string AccountOf(string path)
    {
        var relative = Path.GetRelativePath(WorkbenchPaths.DbRoot, path).Split(Path.DirectorySeparatorChar);
        return relative.Length == 2 && relative[0].Length == 32 && relative[0].All(Uri.IsHexDigit) &&
            relative[1] is "message.db-wal" or "session.db-wal" or "search.db" or "search.db-journal"
            ? relative[0].ToLowerInvariant() : "unverified";
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static T Parse<T>(string row) => JsonSerializer.Deserialize<T>(row, Json) ?? throw new InvalidDataException();
    private static void Require(bool ok, string issue)
    {
        if (!ok) throw new InvalidDataException(issue);
    }

    private sealed record PendingPreviewEntry(string IdentityKey, string ConsumeKey, string AvatarFingerprint,
        bool IsDistinctAvatar, string Name, string RowTime, string PreviewText, string PreviewPixels,
        DateTimeOffset FirstObservedAt, long FirstObservedSequence, TrustedFrameReference FirstObservedFrame);

    private static readonly TimeSpan PreviewTtl = TimeSpan.FromSeconds(60);
    private readonly string _outputDir;
    private readonly StreamWriter _audit, _candidates;
    private StreamWriter? _uncertain;
    private readonly PendingBuyers _pending;
    private readonly Dictionary<string, SidebarRowSnapshot> _knownRows = new(StringComparer.Ordinal);
    private readonly List<PendingPreviewEntry> _pendingPreviews = [];
    private readonly HashSet<string> _consumedPreviews = new(StringComparer.Ordinal);
    private bool _sidebarInitialized;
    private long _last;
    private string? _header;

    internal StoreBoundBuyer(string output)
    {
        _outputDir = output;
        Directory.CreateDirectory(output);
        StreamWriter Open(string name) => new(new FileStream(Path.Combine(output, name), FileMode.CreateNew,
            FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        _audit = Open("binding.jsonl");
        _candidates = Open("candidates.jsonl");
        _pending = new PendingBuyers(_candidates);
    }

    public void Dispose() { _audit.Dispose(); _candidates.Dispose(); _uncertain?.Dispose(); }

    private void RecordUncertain(object record)
    {
        _uncertain ??= new StreamWriter(new FileStream(Path.Combine(_outputDir, "uncertain-reviews.jsonl"),
            FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        _uncertain.WriteLine(JsonSerializer.Serialize(record, Json));
    }

    internal async Task Observe(Frame f, string source, Bitmap image, ListenerOcr ocr,
        IReadOnlyList<VisibleLine> lines, ChatRead? read, ChatReadTrace? trace = null)
    {
        var batch = f.Signals;
        var accounts = ExtractAccounts(batch);
        var scaledNameplate = f.Dpi == 96
            ? Nameplate
            : new Rectangle(ListenerVision.Scale(Nameplate.X, f.Dpi), ListenerVision.Scale(Nameplate.Y, f.Dpi),
                ListenerVision.Scale(Nameplate.Width, f.Dpi), ListenerVision.Scale(Nameplate.Height, f.Dpi));
        var nameHash = MessageEvidence.Pixels(image, scaledNameplate);
        var nameOcr = await ocr.Read(image, scaledNameplate, 4);
        var storeBasis = f.Dpi == 96 ? "active_nameplate_exact_bgra_sha256_96dpi" : "active_nameplate_ocr_scaled_dpi";
        var store = f.Dpi == 96 ? Identify(nameHash) : IdentifyByOcr(nameOcr);
        var scaledHeader = f.Dpi == 96
            ? Header
            : new Rectangle(ListenerVision.Scale(Header.X, f.Dpi), ListenerVision.Scale(Header.Y, f.Dpi),
                ListenerVision.Scale(Header.Width, f.Dpi), ListenerVision.Scale(Header.Height, f.Dpi));
        var header = MessageEvidence.Pixels(image, scaledHeader);
        var chat = MessageEvidence.Pixels(image, f.ChatRegion.ToRectangle());
        var frame = new TrustedFrameReference(Path.Combine(source, f.Png), f.Sha256, f.Sequence, f.BatchId,
            f.WorkbenchPid, f.Hwnd, f.CapturedAt, f.Dpi, f.ChatRegion, f.CaptureDiscontinuity);
        var evidence = new { f.RunId, frame, f.SessionId, f.FirstFileNotification, f.LastFileNotification,
            accounts, store, storeBasis,
            nameplate = EvidenceBox.From(scaledNameplate), nameHash, nameOcr = nameOcr.Select(x => x.Text),
            headerRegion = EvidenceBox.From(scaledHeader), headerSha256 = header, chatSha256 = chat };
        var blocked = f.BatchId == 0 ? "baseline_only" :
            batch is null || batch.Id != f.BatchId || batch.WatcherError || batch.Omitted != 0 ||
            batch.Events.Count == 0 || batch.Total != batch.Events.Sum(x => x.Count) ||
            f.FirstFileNotification != batch.Events.Min(x => x.FirstTime) ||
            f.LastFileNotification != batch.Events.Max(x => x.LastTime) ||
            f.LastFileNotification > f.CaptureStartedAt || f.BaselinePrecedesBatch != true
                ? "unverified_notification" : Reject(store, accounts);
        if (read is null) blocked ??= "classification_failed";
        var headerChanged = _header is not null && header != _header;
        if (blocked is not null || _last + 1 != f.Sequence || header != _header || f.CaptureDiscontinuity)
        {
            _pending.Pause();
        }
        (_last, _header) = (f.Sequence, header);
        var observations = new List<object>();
        if (blocked is not null)
        {
            if (blocked == "baseline_only" && store == Target && read is not null)
            {
                var baselineHeader = await ListenerVision.InspectChatHeader(image, f.Dpi, ocr);
                var baselineSidebar = await ListenerVision.InspectPendingSidebar(image, f.Dpi, ocr);
                if (baselineSidebar is not null)
                    SeedSidebarBaseline(baselineSidebar);
                _pending.Observe(f.RunId, f.SessionId, header, frame, image, lines, read, evidence, observations,
                    hasOpenChat: baselineHeader.HasOpenChat);
            }
            _audit.WriteLine(JsonSerializer.Serialize(new { evidence, blocked }, Json));
            return;
        }

        var headerIdentity = await ListenerVision.InspectChatHeader(image, f.Dpi, ocr);
        var sidebarRows = await ListenerVision.InspectPendingSidebar(image, f.Dpi, ocr);
        PruneExpiredPreviews(f.CapturedAt);
        var previewEvents = sidebarRows is null ? 0 : UpdateSidebarPreviews(sidebarRows, frame);

        PendingBuyers.OpenedFromPreview? openedFromPreview = null;
        string? previewMatchStatus = null;
        if (headerChanged && headerIdentity.HasOpenChat && read is not null)
        {
            var matched = TryMatchPendingPreview(headerIdentity, frame, read, out previewMatchStatus);
            if (matched is not null)
            {
                openedFromPreview = new(matched.ConsumeKey, matched.FirstObservedFrame, matched.AvatarFingerprint,
                    matched.Name, matched.RowTime, matched.PreviewText);
                _consumedPreviews.Add(matched.ConsumeKey);
                _pendingPreviews.Remove(matched);
            }
        }

        var queue = _pending.Observe(f.RunId, f.SessionId, header, frame, image, lines, read!, evidence, observations,
            hasOpenChat: headerIdentity.HasOpenChat, openedFromPreview: openedFromPreview);

        var hasCrossBoundary = trace?.Lines.Any(item => item.Stage == "cross_boundary_uncertain") == true;
        if (read!.Status == "newer_visible_content_uncertain" || hasCrossBoundary)
        {
            var uncertainLines = trace?.Lines
                .Where(item => item.Stage is "unclassified_color_or_alignment" or "cross_boundary_uncertain" or "touches_chat_bottom")
                .Select(item => new { rawText = item.Line.Text, item.Stage, bounds = EvidenceBox.From(item.Line.Bounds) })
                .ToArray();
            RecordUncertain(new { status = "uncertain_review", evidence, readStatus = read.Status,
                unknownBottom = trace?.UnknownBottom, hasCrossBoundary, uncertainLines });
        }

        _audit.WriteLine(JsonSerializer.Serialize(new { evidence, observations, queue, previewEvents,
            previewMatchStatus, activePendingPreviews = _pendingPreviews.Count }, Json));
    }

    private static string? IdentifyByOcr(IReadOnlyList<VisibleLine> nameOcr)
    {
        var text = MessageEvidence.Canonical(string.Concat(nameOcr.Select(item => item.Text)));
        if (Target.Length > 0 && text.Contains(Target, StringComparison.Ordinal)) return Target;
        return null;
    }

    private static string RowIdentityKey(SidebarRowSnapshot row) =>
        row.IsDistinctAvatar ? "avatar:" + row.AvatarFingerprint :
        !string.IsNullOrEmpty(row.Name) ? "name:" + row.Name :
        "pos:" + row.Bounds.Top + ":" + row.AvatarFingerprint[..16];

    private static string RowConsumeKey(string identityKey, SidebarRowSnapshot row) =>
        $"{identityKey}|{row.RowTime}|{row.PreviewPixels}";

    private void SeedSidebarBaseline(IReadOnlyList<SidebarRowSnapshot> rows)
    {
        _knownRows.Clear();
        foreach (var row in rows)
            _knownRows[RowIdentityKey(row)] = row;
        _sidebarInitialized = true;
    }

    private void PruneExpiredPreviews(DateTimeOffset now) =>
        _pendingPreviews.RemoveAll(entry => now - entry.FirstObservedAt > PreviewTtl);

    private int UpdateSidebarPreviews(IReadOnlyList<SidebarRowSnapshot> rows, TrustedFrameReference frame)
    {
        if (!_sidebarInitialized)
        {
            SeedSidebarBaseline(rows);
            return 0;
        }
        var addedOrUpdated = 0;
        foreach (var row in rows)
        {
            var idKey = RowIdentityKey(row);
            var isNew = !_knownRows.TryGetValue(idKey, out var prior);
            var previewChanged = !isNew && prior is not null &&
                (row.PreviewPixels != prior.PreviewPixels || row.RowTime != prior.RowTime);
            var enteredPending = !isNew && prior is not null && !prior.InPendingReplySection && row.InPendingReplySection;
            var isSeller = !string.IsNullOrEmpty(row.PreviewText) && MessageEvidence.SellerPreview(row.PreviewText);
            if (!isSeller && ((isNew && (row.InPendingReplySection || row.HasRedBadge)) ||
                ((previewChanged || enteredPending) && (row.InPendingReplySection || row.HasRedBadge))))
            {
                var consumeKey = RowConsumeKey(idKey, row);
                if (!_consumedPreviews.Contains(consumeKey))
                {
                    var existingIndex = _pendingPreviews.FindIndex(entry => entry.IdentityKey == idKey);
                    if (existingIndex < 0)
                    {
                        _pendingPreviews.Add(new PendingPreviewEntry(idKey, consumeKey, row.AvatarFingerprint,
                            row.IsDistinctAvatar, row.Name, row.RowTime, row.PreviewText, row.PreviewPixels,
                            frame.CapturedAt, frame.Sequence, frame));
                        addedOrUpdated++;
                    }
                    else if (_pendingPreviews[existingIndex].ConsumeKey != consumeKey)
                    {
                        var previous = _pendingPreviews[existingIndex];
                        _pendingPreviews[existingIndex] = previous with
                        {
                            ConsumeKey = consumeKey,
                            RowTime = row.RowTime,
                            PreviewText = row.PreviewText,
                            PreviewPixels = row.PreviewPixels
                        };
                        addedOrUpdated++;
                    }
                }
            }
            _knownRows[idKey] = row;
        }
        return addedOrUpdated;
    }

    private PendingPreviewEntry? TryMatchPendingPreview(HeaderIdentitySnapshot header, TrustedFrameReference frame,
        ChatRead read, out string? status)
    {
        status = null;
        if (_pendingPreviews.Count == 0 || !header.HasOpenChat)
            return null;

        var eligible = _pendingPreviews
            .Where(entry => frame.CapturedAt > entry.FirstObservedAt && frame.Sequence > entry.FirstObservedSequence)
            .ToArray();
        if (eligible.Length == 0)
            return null;

        var matches = new List<(PendingPreviewEntry Entry, double Score)>();
        foreach (var entry in eligible)
        {
            if (header.IsDistinctAvatar && entry.IsDistinctAvatar && header.AvatarFingerprint is not null)
            {
                var distance = ListenerVision.AvatarDistance(header.AvatarFingerprint, entry.AvatarFingerprint);
                if (distance <= 4.0)
                    matches.Add((entry, distance));
            }
            else if (!string.IsNullOrEmpty(header.Name) && !string.IsNullOrEmpty(entry.Name) &&
                     string.Equals(header.Name, entry.Name, StringComparison.Ordinal))
            {
                matches.Add((entry, 0.0));
            }
        }

        if (matches.Count == 0)
            return null;

        matches.Sort((left, right) => left.Score.CompareTo(right.Score));
        if (matches.Count > 1 && matches[1].Score - matches[0].Score < 12.0)
        {
            status = "ambiguous_preview_match";
            return null;
        }

        var winner = matches[0].Entry;
        if (read.Status != "latest_recognized_visible_text" || read.Timeline is not { Count: > 0 } timeline ||
            timeline[^1].Direction != "buyer" || string.IsNullOrWhiteSpace(timeline[^1].Text))
        {
            status = "preview_matched_without_buyer_tail";
            return null;
        }

        if (!PreviewTextCompatible(winner.PreviewText, timeline[^1].Text))
        {
            status = "preview_text_mismatch";
            return null;
        }

        status = "opened_from_preview_matched";
        return winner;
    }

    private static bool PreviewTextCompatible(string previewText, string bubbleText)
    {
        var cleanPreview = string.Concat(MessageEvidence.Canonical(previewText).Where(char.IsLetterOrDigit));
        if (cleanPreview.Length < 2 || cleanPreview.All(char.IsDigit))
            return true; // Sidebar preview OCR was empty or countdown-only; rely on verified portrait + file signal.
        var cleanBubble = string.Concat(MessageEvidence.Canonical(bubbleText).Where(char.IsLetterOrDigit));
        if (cleanBubble.Length == 0)
            return false;
        if (cleanBubble.StartsWith(cleanPreview[..Math.Min(2, cleanPreview.Length)], StringComparison.Ordinal) ||
            cleanPreview.StartsWith(cleanBubble[..Math.Min(2, cleanBubble.Length)], StringComparison.Ordinal))
            return true;
        var common = cleanPreview.Count(c => cleanBubble.Contains(c));
        return common * 2 >= Math.Min(cleanPreview.Length, cleanBubble.Length);
    }

    private sealed record Notification(long BatchId, int NotificationInBatch, string Path, string Operation,
        string? OldPath, DateTimeOffset ObservedAt);
    private sealed record Log(string Run, string Kind, JsonElement Data);
    private sealed record SavedLine(string RawText, EvidenceBox Bounds);
    private sealed record SavedOcr(Frame Frame, SavedLine[] Lines, string Status, string? ClassificationError);
    private sealed record Summary(string RunId, int WorkbenchPid, long Hwnd, int WorkbenchSession, int CallerSession,
        int FileBatches, int FrameCount, string FileLog, string Status);

    internal static async Task Replay(string[] args)
    {
        Require(args.Length == 3, "--store-bound-replay <run> <new-output>");
        var dir = Path.GetFullPath(args[1]);
        string Read(string file) => File.ReadAllText(Path.Combine(dir, file));
        T[] Rows<T>(string file) => File.ReadLines(Path.Combine(dir, file)).Select(Parse<T>).ToArray();
        var s = Parse<Summary>(Read("summary.json"));
        Require(s.Status == "buyer_verification_required" && s.WorkbenchPid > 0 && s.Hwnd > 0 &&
            s.WorkbenchSession > 0 && s.CallerSession == s.WorkbenchSession && Guid.TryParseExact(s.RunId, "N", out _) &&
            s.FileLog == Path.GetFileName(s.FileLog), "incomplete_capture");
        var log = Rows<Log>(s.FileLog);
        Require(log.Select(x => x.Run).Distinct().Count() == 1 &&
            log.Single(x => x.Kind == "live_evidence_begin").Data.GetProperty("runId").GetString() == s.RunId &&
            log.Single(x => x.Kind == "live_evidence_summary").Data.Deserialize<Summary>(Json) == s &&
            !log.Any(x => x.Kind is "watch_error" or "frame_attempt_failed" or "live_evidence_error"), "mixed_run");
        var batches = log.Where(x => x.Kind == "file_batch").Select(x => x.Data.Deserialize<SignalBatch>(Json)!)
            .ToDictionary(x => x.Id);
        var notes = log.Where(x => x.Kind == "file_notification").Select(x => x.Data.Deserialize<Notification>(Json)!)
            .ToLookup(x => x.BatchId);
        Require(batches.Count == s.FileBatches && notes.Count == batches.Count, "missing_batch");
        foreach (var (id, batch) in batches)
        {
            var raw = notes[id].ToArray();
            Require(raw.Length == batch.Total && raw.Select((n, i) => n.NotificationInBatch == i + 1).All(x => x)
                && batch.Events.Select(e => (e.Path, e.EventType)).Distinct().Count() == batch.Events.Count,
                "notification_count_conflict");
            foreach (var e in batch.Events)
            {
                var group = raw.Where(n => n.Path == e.Path && n.Operation == e.EventType).ToArray();
                Require(group.Length == e.Count && group.All(n => n.OldPath == e.OldPath) &&
                    group.Min(n => n.ObservedAt) == e.FirstTime && group.Max(n => n.ObservedAt) == e.LastTime,
                    "notification_evidence_conflict");
            }
        }
        var frames = Rows<Frame>("frames.jsonl");
        var archive = Rows<SavedOcr>("ocr.jsonl");
        Require(frames.Length == s.FrameCount && archive.Length == frames.Length &&
            frames.Length > 1 && frames[0].BatchId == 0 && frames[^1].BatchId == batches.Count, "incomplete_frames");
        var ocr = new ListenerOcr();
        var prepared = new List<(Frame Frame, IReadOnlyList<VisibleLine> Lines)>();
        byte[] ReadPng(Frame f)
        {
            var bytes = File.ReadAllBytes(Path.Combine(dir, f.Png));
            Require(Convert.ToHexString(SHA256.HashData(bytes)) == f.Sha256, "png_hash_mismatch");
            return bytes;
        }
        for (int i = 0; i < frames.Length; i++)
        {
            var f = frames[i];
            Require(f == archive[i].Frame && f.RunId == s.RunId && f.Sequence == i + 1 &&
                f.WorkbenchPid == s.WorkbenchPid && f.SessionId == s.WorkbenchSession && f.Hwnd == s.Hwnd &&
                f.Png == $"{f.Sequence:D6}-wgc.png" && f.CaptureStartedAt <= f.CapturedAt &&
                (i == 0 ? f.Phase == "baseline" && f.PreviousSequence is null :
                    f.Phase == "file_trigger" && f.PreviousSequence == i && f.CaptureStartedAt > frames[i-1].CapturedAt &&
                    f.BatchId == 1 + (i-1)/3 && f.SampleInBatch == 1 + (i-1)%3 &&
                    f.FirstFileNotification >= frames[0].CapturedAt), "frame_chain_conflict");
            using var stream = new MemoryStream(ReadPng(f));
            using var image = new Bitmap(stream);
            Require(f.Width == image.Width && f.Height == image.Height && f.Dpi is >= 48 and <= 480 &&
                ListenerVision.Regions(new ListenerFrame(image, default, f.Dpi, false)).Messages == f.ChatRegion.ToRectangle(),
                "invalid_geometry");
            var lines = await ocr.Read(image, f.ChatRegion.ToRectangle(), 3);
            Require(archive[i].ClassificationError is null && lines.Select(l => new SavedLine(l.Text, EvidenceBox.From(l.Bounds)))
                .SequenceEqual(archive[i].Lines), $"ocr_evidence_conflict_{f.Sequence}");
            prepared.Add((f with { Signals = i == 0 ? null : batches[f.BatchId] }, lines));
        }
        using var sink = new StoreBoundBuyer(args[2]);
        foreach (var (f, lines) in prepared)
        {
            using var stream = new MemoryStream(ReadPng(f));
            using var image = new Bitmap(stream);
            var trace = new ChatReadTrace();
            var read = ListenerVision.AnalyzeChat(image, f.ChatRegion.ToRectangle(), f.Dpi, lines, trace,
                baselineOnly: false, historical: null);
            var archivedStatus = archive[f.Sequence - 1].Status;
            Require(read.Status == archivedStatus ||
                (archivedStatus == "newer_visible_content_uncertain" && read.Status == "latest_recognized_visible_text"),
                "classification_conflict");
            await sink.Observe(f, dir, image, ocr, lines, read, trace);
        }
        Console.WriteLine($"processed={frames.Length} batches={batches.Count} run={s.RunId}");
    }
}
