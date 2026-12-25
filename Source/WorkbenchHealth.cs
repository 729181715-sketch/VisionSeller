using System.Security.Cryptography;
using System.Text;

namespace PddP014Capture;

// One supervisor launch can have several workers. Only a completed dispatch step
// may declare the current worker ready. Ordinary log writes are not health checks.
internal sealed class WorkbenchHealth(string root, bool auto, string group)
{
    internal const int LostWindow = 42, CaptureFailure = 43;
    private readonly string path = Path.Combine(root, $"latest-stage6-{(auto ? "autosend" : "draftonly")}-health.txt");
    private string last = "";
    private int failures;
    internal int Failures => failures;

    internal static string Probe(IReadOnlyList<WindowCandidate> windows, WindowCandidate? target = null)
    {
        if (windows.Count == 0) return "missing";
        if (windows.Count != 1) return "ambiguous";
        var w = windows[0];
        return target == null || (w.Hwnd == target.Hwnd && w.ProcessId == target.ProcessId)
            ? "bound" : "replaced";
    }

    internal static bool Readable(WorkbenchScreenState state) =>
        state.StoreTabs.Count(t => t.IsActive) == 1 && state.ActiveLeftTab != "unknown" &&
        !string.IsNullOrWhiteSpace(state.StoreName) && state.StoreName != "unknown_store";

    internal void Publish(string state, int tabs = 0)
    {
        var line = $"{state} workerPid={Environment.ProcessId} group={group} tabs={tabs}";
        if (line != last) Console.WriteLine($"[WorkbenchHealth] {line}");
        last = line;
        var tmp = path + "." + Environment.ProcessId + ".tmp";
        // Readers may temporarily deny file replacement on Windows. A second
        // exception in Fail() used to terminate the entire customer-service loop.
        for (int attempt=0; attempt<4; attempt++)
        {
            try
            {
                File.WriteAllText(tmp, line + $" at={DateTimeOffset.Now:O}");
                File.Move(tmp, path, true);
                return;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                if (attempt<3) Thread.Sleep(25 << attempt);
                else Console.WriteLine($"[WorkbenchHealth] write_deferred error={ex.GetType().Name}");
            }
        }
    }

    internal void Complete(bool yielded, int tabs)
    {
        if (!yielded) failures = 0;
        Publish(yielded ? "human" : "ready", tabs);
    }

    internal int Fail(Exception ex)
    {
        failures++;
        bool lost = ex.Message is "pdd_window_closed" or "pdd_window_unavailable" or
            "window_missing_or_replaced" or "pdd_window_not_unique";
        Publish(lost ? "disconnected" : ex.Message == "pdd_layout_unreadable" ? "layout" : "fault");
        return lost ? LostWindow : failures >= 3 ? CaptureFailure : 0;
    }

    // A click can succeed even if its acknowledgement is lost during an update.
    // Preserve only a digest for this supervisor launch. Never restore a draft or action.
    internal bool AllowClick(string store, string customer, string anchor, bool reserve)
    {
        if (!Guid.TryParseExact(group, "N", out _)) return false;
        string dir = Path.Combine(root, "send-guards", group);
        Directory.CreateDirectory(dir);
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            store + "\n" + customer + "\n" + anchor)));
        string file = Path.Combine(dir, digest);
        if (!reserve) return !File.Exists(file);
        try
        {
            using var marker = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            return true;
        }
        catch (IOException) when (File.Exists(file)) { return false; }
    }
}
