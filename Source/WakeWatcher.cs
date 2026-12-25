
using System.Diagnostics;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace PddP014Capture;

internal sealed class ListenerLog : IDisposable
{
    private readonly StreamWriter _writer;
    private readonly object _gate = new();
    private readonly string _run = Guid.NewGuid().ToString("N");
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public ListenerLog(string directory, string mode, bool savesScreenshots = false)
    {
        Directory.CreateDirectory(directory);
        Path = System.IO.Path.Combine(directory, $"listener-{mode}-{DateTime.Now:yyyyMMdd-HHmmss}-{_run[..8]}.jsonl");
        _writer = new StreamWriter(new FileStream(Path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            AutoFlush = true
        };
        Write("start", new { mode, pid = Environment.ProcessId, savesScreenshots });
    }

    public string Path { get; }

    public void Write(string kind, object data)
    {
        lock (_gate)
            _writer.WriteLine(JsonSerializer.Serialize(new { time = DateTimeOffset.Now, run = _run, kind, data }, Json));
    }

    public void Dispose() => _writer.Dispose();
}

internal sealed record FileSignal(string Path, string EventType, DateTimeOffset FirstTime,
    DateTimeOffset LastTime, int Count, string? OldPath);
internal sealed record SignalBatch(long Id, IReadOnlyList<FileSignal> Events, int Total, int Omitted, bool WatcherError);

internal sealed class WakeWatcher : IDisposable
{
    private static readonly string[] DbNames = ["message.db-wal", "session.db-wal", "search.db", "search.db-journal"];
    private static readonly Regex Account = new(@"\A[0-9a-f]{32}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PddLog = new(@"\APDD_LOG_(?<date>\d{4}_\d{2}_\d{2})\.dat\.\k<date>(?:\.\d+)?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly Channel<byte> _wake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite
    });
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly Dictionary<string, FileSignal> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private readonly ListenerLog _log;
    private readonly bool _logIndividualNotifications;
    private long _first;
    private long _last;
    private long _lastPass;
    private long _id;
    private int _total;
    private int _omitted;
    private bool _error;
    private bool _disposed;

    public WakeWatcher(string dbRoot, string? pddLogRoot, ListenerLog log, bool logIndividualNotifications = false)
    {
        _log = log;
        _logIndividualNotifications = logIndividualNotifications;
        dbRoot = Path.GetFullPath(dbRoot);
        try
        {
            var accountCount = Directory.EnumerateDirectories(dbRoot)
                .Count(path => Account.IsMatch(Path.GetFileName(path)));
            Attach(dbRoot, true, DbNames, path =>
            {
                var relative = Path.GetRelativePath(dbRoot, path);
                var separator = relative.IndexOf(Path.DirectorySeparatorChar);
                return separator > 0 && Account.IsMatch(relative[..separator]) &&
                    DbNames.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
            });
            _log.Write("watch_ready", new { source = "wbchat", root = dbRoot, accountCount, names = DbNames });
            if (pddLogRoot is not null)
            {
                try
                {
                    var logRoot = Path.GetFullPath(pddLogRoot);
                    Attach(logRoot, false, ["PDD_LOG_*"], path => PddLog.IsMatch(Path.GetFileName(path)));
                    _log.Write("watch_ready", new { source = "pdd_log", root = logRoot, pattern = PddLog.ToString() });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
                {
                    _log.Write("watch_unavailable", new { source = "pdd_log", root = pddLogRoot, error = ex.Message });
                }
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Attach(string root, bool recursive, string[] filters, Predicate<string> accepts)
    {
        var watcher = new FileSystemWatcher(root)
        {
            IncludeSubdirectories = recursive,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 32 * 1024
        };
        _watchers.Add(watcher);
        foreach (var filter in filters)
            watcher.Filters.Add(filter);
        watcher.Changed += (_, e) => Record(e.FullPath, "Changed", null, accepts);
        watcher.Created += (_, e) => Record(e.FullPath, "Created", null, accepts);
        watcher.Deleted += (_, e) => Record(e.FullPath, "Deleted", null, accepts);
        watcher.Renamed += (_, e) => Record(e.FullPath, "Renamed", e.OldFullPath, accepts);
        watcher.Error += (_, e) =>
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                _log.Write("watch_error", new { root, error = e.GetException().Message });
                _error = true;
                MarkPending();
            }
        };
        watcher.EnableRaisingEvents = true;
    }

    private void Record(string path, string operation, string? oldPath, Predicate<string> accepts)
    {
        if (!accepts(path) && (oldPath is null || !accepts(oldPath)))
            return;

        var now = DateTimeOffset.Now;
        lock (_gate)
        {
            if (_disposed)
                return;
            _total++;
            if (_logIndividualNotifications)
                _log.Write("file_notification", new { batchId = _id + 1, notificationInBatch = _total,
                    path, operation, oldPath, observedAt = now });
            var key = operation + "\0" + path;
            if (_pending.TryGetValue(key, out var current))
                _pending[key] = current with { LastTime = now, Count = current.Count + 1, OldPath = oldPath };
            else if (_pending.Count < 128)
                _pending.Add(key, new FileSignal(path, operation, now, now, 1, oldPath));
            else
                _omitted++;
            MarkPending();
        }
    }

    private void MarkPending()
    {
        _last = Stopwatch.GetTimestamp();
        if (_first == 0)
            _first = _last;
        _wake.Writer.TryWrite(0);
    }

    public async Task<SignalBatch> TakeAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            await _wake.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            while (true)
            {
                double delay;
                lock (_gate)
                {
                    if (_first == 0)
                        break;

                    var now = Stopwatch.GetTimestamp();
                    delay = Math.Max(
                        Math.Min(450 - Stopwatch.GetElapsedTime(_last, now).TotalMilliseconds,
                            1600 - Stopwatch.GetElapsedTime(_first, now).TotalMilliseconds),
                        _lastPass == 0 ? 0 : 1800 - Stopwatch.GetElapsedTime(_lastPass, now).TotalMilliseconds);
                    if (delay <= 0)
                    {
                        var batch = new SignalBatch(++_id, _pending.Values.ToArray(), _total, _omitted, _error);
                        _pending.Clear();
                        _first = _last = 0;
                        _total = _omitted = 0;
                        _error = false;
                        _lastPass = now;
                        return batch;
                    }
                }

                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(5, delay)), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        foreach (var watcher in _watchers)
            watcher.Dispose();
        _wake.Writer.TryComplete();
    }
}
