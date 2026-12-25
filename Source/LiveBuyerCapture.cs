using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;

namespace PddP014Capture;

internal static class LiveBuyerCapture
{
    private static readonly TimeSpan[] FollowUpDelays = [TimeSpan.Zero, TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(600)];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Target(WindowCandidate Window, int SessionId);
    internal sealed record FrameEvidence(string RunId, long Sequence, long BatchId, string Phase, int SampleInBatch,
        DateTimeOffset CaptureStartedAt, DateTimeOffset CapturedAt, int WorkbenchPid, long Hwnd, int SessionId,
        int Width, int Height, int Dpi, EvidenceBox ChatRegion, string Png, string Sha256,
        DateTimeOffset? FirstFileNotification, DateTimeOffset? LastFileNotification, bool? BaselinePrecedesBatch,
        long? PreviousSequence,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        bool CaptureDiscontinuity = false)
    {
        [System.Text.Json.Serialization.JsonIgnore] internal SignalBatch? Signals { get; init; }
    }
    private sealed record OcrTotals(int FramesRead, int Errors, int FramesWithBuyerDirection);

    public static int Command(string[] args)
    {
        if (args is not ["--listener-store-bound", var output, var secondsText, var sessionText] ||
            !int.TryParse(secondsText, out var seconds) || seconds is < 0 or > 86400 ||
            !int.TryParse(sessionText, out var session) || session <= 0 || string.IsNullOrWhiteSpace(output))
        {
            Console.Error.WriteLine("Usage: --listener-store-bound <private-output-root> <0-continuous|1-86400-seconds> <expected-session>");
            return 1;
        }

        try { return Run(Path.GetFullPath(output), seconds == 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(seconds), session); }
        catch (Exception error)
        {
            Console.Error.WriteLine($"live_evidence_failed: {error.GetType().Name}: {error.Message}");
            return 1;
        }
    }

    private static int Run(string root, TimeSpan duration, int expectedSession)
    {
        var runId = Guid.NewGuid().ToString("N");
        var directory = Path.Combine(root, $"live-{DateTime.Now:yyyyMMdd-HHmmss}-{runId}");
        Directory.CreateDirectory(directory);
        using var log = new ListenerLog(directory, "live-buyer-evidence", savesScreenshots: true);
        using var frameLog = CreateLog(Path.Combine(directory, "frames.jsonl"));
        using var ocrLog = CreateLog(Path.Combine(directory, "ocr.jsonl"));
        var frames = Channel.CreateBounded<FrameEvidence>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait
        });
        var started = DateTimeOffset.Now;
        Target? target = null;
        FrameEvidence? baseline = null;
        FrameEvidence? previous = null;
        var discontinuityPending = false;
        var fileBatches = 0;
        var frameCount = 0;
        long sequence = 0;
        var wgcAttempted = false;
        string? failure = null;
        using var caller = Process.GetCurrentProcess();
        log.Write("live_evidence_begin", new { runId, expectedSession, callerSession = caller.SessionId, directory,
            durationSeconds = duration == Timeout.InfiniteTimeSpan ? 0 : duration.TotalSeconds, diagnosticOnly = true });

        using var binding = new StoreBoundBuyer(directory);
        var ocr = Task.Run(() => ReadOcr(frames.Reader, ocrLog, directory, binding));
        try
        {
            if (caller.SessionId != expectedSession)
                throw new InvalidOperationException($"expected_interactive_session_{expectedSession}_got_{caller.SessionId}");
            target = ReadTarget(expectedSession);
            log.Write("target_verified", new { runId, target.Window.ProcessId, target.Window.Hwnd, target.SessionId });
            // Retain session-local exclusivity without enumerating or auditing other processes.
            using var lease = WorkbenchLease.Acquire(WorkbenchLease.Names);
            using var watcher = new WakeWatcher(WorkbenchPaths.DbRoot, WorkbenchPaths.PddLogRoot, log,
                logIndividualNotifications: true);
            using var stop = duration == Timeout.InfiniteTimeSpan
                ? new CancellationTokenSource()
                : new CancellationTokenSource(duration);
            ConsoleCancelEventHandler cancelHandler = (_, args) =>
            {
                args.Cancel = true;
                stop.Cancel();
            };
            Console.CancelKeyPress += cancelHandler;
            try
            {
                Task.Run(() => CaptureLoop(watcher, stop.Token)).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                log.Write("collection_deadline", new { runId });
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
            }
        }
        catch (Exception error)
        {
            failure = error.Message;
            log.Write("live_evidence_error", new { runId, error = error.ToString() });
        }
        finally { frames.Writer.TryComplete(); }

        var totals = ocr.GetAwaiter().GetResult();
        var status = failure is not null ? "blocked_or_failed" :
            totals.Errors != 0 ? "ocr_evidence_incomplete" :
            fileBatches == 0 ? "no_file_activity" : "buyer_verification_required";
        var exitCode = failure is not null || totals.Errors != 0 ? 1 : 2;
        var result = new
        {
            runId, directory, startedAt = started, finishedAt = DateTimeOffset.Now,
            expectedSession, callerSession = caller.SessionId, workbenchPid = target?.Window.ProcessId,
            hwnd = target?.Window.Hwnd, workbenchSession = target?.SessionId,
            wgcAttempted, baselineSaved = baseline is not null, fileBatches, frameCount,
            ocr = totals, verifiedRealBuyerMessages = 0, status, failure, exitCode,
            frames = "frames.jsonl", ocrLog = "ocr.jsonl", fileLog = Path.GetFileName(log.Path)
        };
        log.Write("live_evidence_summary", result);
        var summary = JsonSerializer.Serialize(result, Json);
        using (var output = CreateLog(Path.Combine(directory, "summary.json")))
            output.WriteLine(summary);
        Console.WriteLine(summary);
        return exitCode;

        async Task CaptureLoop(WakeWatcher watcher, CancellationToken token)
        {
            baseline = Capture(0, "baseline", 0, null, null);
            log.Write("baseline_ready", new { runId, baseline.Sequence, baseline.CapturedAt, baseline.Png, baseline.Sha256 });
            Console.WriteLine(JsonSerializer.Serialize(new { kind = "baseline_ready", directory, baseline.Sequence,
                baseline.CapturedAt, baseline.Png, baseline.Sha256 }, Json));
            while (true)
            {
                var batch = await watcher.TakeAsync(token);
                log.Write("file_batch", batch);
                if (batch.WatcherError || batch.Omitted != 0)
                {
                    discontinuityPending = true;
                    log.Write("watch_continuity_warning", new { runId, batchId = batch.Id, batch.WatcherError, batch.Omitted });
                    continue;
                }
                if (batch.Events.Count == 0)
                    continue;
                fileBatches++;
                var first = batch.Events.Min(item => item.FirstTime);
                var last = batch.Events.Max(item => item.LastTime);
                for (var sample = 0; sample < FollowUpDelays.Length; sample++)
                {
                    await Task.Delay(FollowUpDelays[sample], token);
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        await CaptureAsync(batch.Id, "file_trigger", sample + 1, first, last, batch, token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // Single-frame failures (e.g., window temporarily minimized or resized) pause continuity safely.
                        discontinuityPending = true;
                        break;
                    }
                }
            }
        }

        FrameEvidence Capture(long batch, string phase, int sample, DateTimeOffset? first, DateTimeOffset? last, SignalBatch? signals = null) =>
            CaptureAsync(batch, phase, sample, first, last, signals, CancellationToken.None).GetAwaiter().GetResult();

        async Task<FrameEvidence> CaptureAsync(long batch, string phase, int sample, DateTimeOffset? first, DateTimeOffset? last,
            SignalBatch? signals, CancellationToken token)
        {
            var currentSequence = ++sequence;
            var captureStart = DateTimeOffset.Now;
            try
            {
                var verified = ReadPinnedTarget(target!);
                captureStart = DateTimeOffset.Now;
                wgcAttempted = true;
                using var frame = ListenerCapture.Capture(verified.Window);
                var capturedAt = DateTimeOffset.Now;
                ReadPinnedTarget(verified);
                var name = $"{currentSequence:D6}-wgc.png";
                var path = Path.Combine(directory, name);
                string digest;
                using (var png = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    frame.Image.Save(png, ImageFormat.Png);
                    png.Position = 0;
                    digest = Convert.ToHexString(SHA256.HashData(png));
                }
                var chat = ListenerVision.Regions(frame).Messages;
                var hadDiscontinuity = discontinuityPending;
                var evidence = new FrameEvidence(runId, currentSequence, batch, phase, sample, captureStart, capturedAt,
                    verified.Window.ProcessId, verified.Window.Hwnd, verified.SessionId, frame.Image.Width, frame.Image.Height,
                    frame.Dpi, EvidenceBox.From(chat), name, digest, first, last,
                    first is { } firstTime && baseline is { } baseFrame ? baseFrame.CapturedAt <= firstTime : null,
                    previous?.Sequence, hadDiscontinuity) { Signals = signals };
                frameLog.WriteLine(JsonSerializer.Serialize(evidence, Json));
                previous = evidence;
                discontinuityPending = false;
                frameCount++;
                await frames.Writer.WriteAsync(evidence, token);
                return evidence;
            }
            catch (Exception error)
            {
                log.Write("frame_attempt_failed", new { runId, sequence = currentSequence, batchId = batch, phase,
                    sampleInBatch = sample, captureStart, error = error.Message });
                throw;
            }
        }
    }

    private static async Task<OcrTotals> ReadOcr(ChannelReader<FrameEvidence> frames, StreamWriter output, string directory,
        StoreBoundBuyer? binding)
    {
        ListenerOcr? recognizer = null;
        using var autoBubbleOcr = AutoBubbleOcrPipeline.TryCreateDefault();
        using var continuity = new SessionMessageContinuity(
            Path.Combine(directory, "customer-messages.jsonl"),
            Path.Combine(directory, "customer-tail-anchors.jsonl"));
        using var inboundQueue = new InboundQueueTracker(Path.Combine(directory, "inbound-queue.jsonl"));
        using var inboundWhitelist = new InboundWhitelistGate(Path.Combine(directory, "inbound-whitelist.jsonl"));
        var succeeded = 0;
        var failed = 0;
        var withBuyer = 0;
        await foreach (var frame in frames.ReadAllAsync())
        {
            try
            {
                recognizer ??= new ListenerOcr();
                var bytes = File.ReadAllBytes(Path.Combine(directory, frame.Png));
                if (Convert.ToHexString(SHA256.HashData(bytes)) != frame.Sha256)
                    throw new InvalidDataException("wgc_png_hash_mismatch");
                using var data = new MemoryStream(bytes, writable: false);
                using var bitmap = new Bitmap(data);
                var region = frame.ChatRegion.ToRectangle();
                AutoBubbleOcrResult? autoResult = null;
                VisualCustomerIdentity? visualIdentity = null;
                ContinuityStepResult? continuityStep = null;
                InboundQueueStepResult? queueStep = null;
                InboundGateDecision? whitelistDecision = null;
                IReadOnlyList<VisibleLine> raw;
                if (autoBubbleOcr is not null)
                {
                    autoResult = autoBubbleOcr.ReadChatRegion(bitmap, region, frame.Dpi, includeSystemAndTime: true);
                    raw = autoResult.VisibleLines;
                    visualIdentity = CustomerIdentityResolver.Resolve(bitmap, frame.Dpi, autoBubbleOcr.RecEngine);
                }
                else
                {
                    raw = await recognizer.Read(bitmap, region, 3);
                    raw = await ListenerVision.RecoverCrossBoundaryLines(recognizer, bitmap, region, frame.Dpi, raw);
                }
                var trace = new ChatReadTrace();
                ChatRead? read = null;
                DirectionClassificationResult? directionResult = null;
                string? classificationError = null;
                try
                {
                    if (autoResult is not null)
                    {
                        directionResult = MessageDirectionClassifier.Classify(bitmap, autoResult, frame.Dpi);
                        read = directionResult.ChatRead;
                        var sRows = visualIdentity?.SidebarRows;
                        if (visualIdentity is not null && sRows is { Count: > 0 } &&
                            !string.IsNullOrWhiteSpace(visualIdentity.StoreName) &&
                            visualIdentity.StoreName != "unknown_store")
                        {
                            continuity.ObservePendingSidebarRows(visualIdentity.StoreName, sRows);
                        }
                        continuityStep = continuity.ObserveFrame(
                            frame.RunId, frame.Sequence, frame.CapturedAt, frame.Png, frame.Sha256,
                            region, bitmap, visualIdentity, directionResult,
                            ocrFailed: false, captureDiscontinuity: frame.CaptureDiscontinuity, emitBuyerOnly: false,
                            dpi: frame.Dpi, recEngine: autoBubbleOcr!.RecEngine);
                        queueStep = inboundQueue.ObserveFrame(
                            frame.RunId, frame.Sequence, frame.CapturedAt, bitmap, frame.Dpi,
                            autoBubbleOcr.RecEngine, visualIdentity, sRows,
                            continuityStep.ActiveChatTailIsBuyer, continuityStep.LastBuyerAnchor);
                        whitelistDecision = inboundWhitelist.EvaluateFrame(
                            frame.RunId, frame.Sequence, frame.CapturedAt, frame.Png, frame.Sha256,
                            visualIdentity, directionResult, continuityStep, queueStep);
                    }
                    else
                    {
                        read = ListenerVision.AnalyzeChat(bitmap, region, frame.Dpi, raw, trace,
                            baselineOnly: false, historical: null);
                    }
                }
                catch (Exception error) { classificationError = error.ToString(); }
                var stages = new Dictionary<VisibleLine, string>(ReferenceEqualityComparer.Instance);
                foreach (var item in trace.Lines)
                    stages.TryAdd(item.Line, item.Stage);
                var bubbles = read?.Timeline ?? [];
                if (bubbles.Any(bubble => bubble.Direction == "buyer"))
                    withBuyer++;
                output.WriteLine(JsonSerializer.Serialize(new
                {
                    frame,
                    ocrEngine = autoResult?.EngineName ?? "Windows.Media.Ocr",
                    ocrLanguage = autoResult is not null ? "zh-Hans-PP-OCRv4" : recognizer.Language,
                    coordinateBasis = "original_wgc_png_pixels",
                    locateMs = autoResult?.LocateMs,
                    ocrMs = autoResult?.OcrMs,
                    totalMs = autoResult?.TotalMs,
                    customerIdentity = visualIdentity is null ? null : new
                    {
                        visualIdentity.Status,
                        visualIdentity.RejectionReason,
                        visualIdentity.StoreName,
                        visualIdentity.StoreBasis,
                        visualIdentity.VisualCustomerKey,
                        visualIdentity.ConversationId,
                        visualIdentity.IsVisualIdentityOnly,
                        visualIdentity.HeaderNicknameRaw,
                        visualIdentity.HeaderFirstChar,
                        avatarHash = visualIdentity.HeaderAvatar?.ShortHash,
                        visualIdentity.BestAvatarDistance,
                        visualIdentity.RunnerUpAvatarDistance,
                        visualIdentity.HighlightedRowCount,
                        visualIdentity.VisibleSidebarRowCount,
                        visualIdentity.Basis
                    },
                    continuity = continuityStep is null ? null : new
                    {
                        continuityStep.Decision,
                        continuityStep.RejectionReason,
                        continuityStep.ActiveCustomerKey,
                        continuityStep.OverlapCount,
                        continuityStep.EmittedCount,
                        continuityStep.AnchorUpdated,
                        continuityStep.ActiveChatTailIsBuyer,
                        lastBuyerAnchor = continuityStep.LastBuyerAnchor
                    },
                    inboundQueue = queueStep is null ? null : new
                    {
                        queueStep.VisiblePendingRowCount,
                        queueStep.NewlyEnqueuedCount,
                        queueStep.ClearedCount,
                        queueStep.GlobalAlert,
                        activeQueue = queueStep.ActivePendingQueue.Select(q => new
                        {
                            q.QueueSeq,
                            q.Token.VisualCustomerKey,
                            q.Token.RawNickname,
                            q.Token.FirstVisibleChar,
                            q.Token.AvatarShortHash,
                            q.SignalKind,
                            q.InitialCountdownSeconds,
                            q.LatestCountdownSeconds,
                            q.LatestRowBounds,
                            q.IsCurrentlyOpenInHeader,
                            q.Status
                        })
                    },
                    inboundWhitelist = whitelistDecision is null ? null : new
                    {
                        whitelistDecision.Decision,
                        whitelistDecision.BlockReason,
                        whitelistDecision.RiskTags,
                        ticket = whitelistDecision.Ticket is null ? null : new
                        {
                            whitelistDecision.Ticket.TicketId,
                            whitelistDecision.Ticket.TicketSeq,
                            whitelistDecision.Ticket.InboundQueueSeq,
                            whitelistDecision.Ticket.SanitizedBuyerTranscript,
                            whitelistDecision.Ticket.ContainsBuyerCard,
                            whitelistDecision.Ticket.ContainsBuyerImage,
                            whitelistDecision.Ticket.RequiresImmediateHumanHandoff,
                            anchorId = whitelistDecision.Ticket.LastBuyerAnchor.AnchorId
                        }
                    },
                    locatedElements = autoResult?.Located.Elements.Select(el => new
                    {
                        el.Kind,
                        bubbleBounds = EvidenceBox.From(el.BubbleBounds),
                        textLineBounds = el.TextLineBounds.Select(EvidenceBox.From),
                        el.HasLeftAvatar,
                        el.HasRightAvatar
                    }),
                    directionDecisions = directionResult?.Elements.Select(d => new
                    {
                        d.Direction,
                        d.Basis,
                        d.RejectionReason,
                        d.RawText,
                        d.AvgConfidence,
                        d.UiTime,
                        bubbleBounds = EvidenceBox.From(d.BubbleBounds),
                        d.Evidence
                    }),
                    paddleBubbleLines = autoResult?.BubbleLines.Select(bl => new
                    {
                        bl.RawText,
                        bl.Confidence,
                        bl.ElementKind,
                        lineBounds = EvidenceBox.From(bl.LineBounds),
                        bubbleBounds = EvidenceBox.From(bl.BubbleBounds)
                    }),
                    status = read?.Status ?? "classification_failed", classificationError, rawLineCount = raw.Count,
                    lines = raw.Select((line, index) => new
                    {
                        lineIndex = index + 1, rawText = line.Text, bounds = EvidenceBox.From(line.Bounds),
                        stage = stages.GetValueOrDefault(line),
                        words = line.Words.Select(word => new { word.Text, bounds = EvidenceBox.From(word.Bounds) })
                    }),
                    trace.UnknownBottom, trace.BottomAllowance,
                    lastRecognizedLine = trace.LastRecognizedLine is { } lineBounds ? EvidenceBox.From(lineBounds) : null,
                    bubbles = bubbles.Select(bubble => new { bubble.Text, bubble.Direction, bubble.UiTime,
                        bounds = EvidenceBox.From(bubble.Bounds) }),
                    diagnosticOnly = true
                }, Json));
                if (binding is not null)
                    await binding.Observe(frame, directory, bitmap, recognizer, raw, read, trace);
                succeeded++;
                if (classificationError is not null)
                    failed++;
            }
            catch (Exception error)
            {
                failed++;
                continuity.ObserveFrame(frame.RunId, frame.Sequence, frame.CapturedAt, frame.Png, frame.Sha256,
                    frame.ChatRegion.ToRectangle(), null, null, null, ocrFailed: true);
                output.WriteLine(JsonSerializer.Serialize(new { frame, status = "ocr_failed", error = error.ToString() }, Json));
            }
        }
        return new(succeeded, failed, withBuyer);
    }

    private static Target ReadTarget(int expectedSession)
    {
        var windows = WindowFinder.FindPddMainWindows();
        if (windows.Count != 1)
            throw new InvalidOperationException(windows.Count == 0 ? "pdd_window_not_visible_in_current_desktop" : "pdd_window_not_unique");
        var window = windows[0];
        if (window.IsMinimized || window.Hwnd <= 0 || window.ProcessId <= 0)
            throw new InvalidOperationException("pdd_window_minimized_or_invalid");
        using var process = Process.GetProcessById(window.ProcessId);
        if (process.SessionId != expectedSession || !string.Equals(process.ProcessName, "PddWorkbench", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("pdd_window_session_or_process_mismatch");
        return new(window, expectedSession);
    }

    private static Target ReadPinnedTarget(Target expected)
    {
        var current = ReadTarget(expected.SessionId);
        if (current.Window.Hwnd != expected.Window.Hwnd || current.Window.ProcessId != expected.Window.ProcessId)
            throw new InvalidOperationException("pdd_window_or_pid_changed");
        return current;
    }

    private static StreamWriter CreateLog(string path) =>
        new(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
}
