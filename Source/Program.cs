namespace PddP014Capture;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length == 0 || args[0] == "--demo")
        {
            Environment.ExitCode = OfflineDemo.Run();
            return;
        }
        if (args.Length > 0 && args[0] is "--patrol-only" or "--patrol-and-listen")
        {
            Environment.ExitCode = ThreeStorePatrolRunner.Command(args);
            return;
        }
        if (args.Length > 0 && args[0] == "--dispatch-listen")
        {
            Environment.ExitCode = SessionDispatcherRunner.Command(args);
            return;
        }
        if (args.Length > 0 && args[0] == "--listener-store-bound")
        {
            Environment.ExitCode = LiveBuyerCapture.Command(args);
            return;
        }
        if (args.Length > 0 && args[0] == "--pending-buyers")
        {
            if (args.Length != 2) { Environment.ExitCode = 2; return; }
            try { PendingBuyers.ListPending(args[1]); }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); Environment.ExitCode = 1; }
            return;
        }
        if (args.Length > 0 && args[0] == "--store-bound-replay")
        {
            try { StoreBoundBuyer.Replay(args).GetAwaiter().GetResult(); }
            catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
            return;
        }

        Console.Error.WriteLine("VisionSeller | --demo (offline) | --dispatch-listen <output-root> <seconds> <session> [--auto-send]");
        Console.Error.WriteLine("  --listener-store-bound <private-output-root> <1-300-seconds> <expected-session>");
        Console.Error.WriteLine("  --pending-buyers <run-directory>");
        Console.Error.WriteLine("  --store-bound-replay <run-directory> <new-output-directory>");
        Environment.ExitCode = 2;
    }
}
