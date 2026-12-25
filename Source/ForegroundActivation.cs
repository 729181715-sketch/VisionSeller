namespace PddP014Capture;

internal interface IForegroundActivationPort
{
    bool DesktopAvailable { get; }
    bool InputUnchanged(uint tick);
    bool IsForeground(IntPtr window);
    void Activate(IntPtr window);
    IDisposable AttachQueues(IntPtr window);
    bool ReleaseForegroundLock(uint tick);
    void Pause();
}
internal sealed record ForegroundActivationResult(bool Activated, string Detail);
internal static class ForegroundActivation
{
    internal static ForegroundActivationResult Acquire(IForegroundActivationPort port, IntPtr window, uint idleTick)
    {
        bool Safe() => port.DesktopAvailable && port.InputUnchanged(idleTick);
        bool WaitForActivation()
        {
            for (int i = 0; i < 5; i++)
            {
                if (!Safe()) return false;
                if (port.IsForeground(window)) return true;
                port.Pause();
            }
            return Safe() && port.IsForeground(window);
        }
        if (!Safe()) return new(false, "paste_desktop_locked_or_human_active");
        if (port.IsForeground(window)) return new(true, "foreground_already_target");
        port.Activate(window);
        if (WaitForActivation()) return new(true, "foreground_direct");
        if (!Safe()) return new(false, "paste_activation_interrupted_by_human");
        using (port.AttachQueues(window))
        {
            if (!Safe()) return new(false, "paste_activation_interrupted_by_human");
            port.Activate(window);
            if (WaitForActivation()) return new(true, "foreground_attached_queues");
        }
        if (!Safe() || !port.ReleaseForegroundLock(idleTick)) return new(false, "paste_foreground_unlock_unavailable");
        using (port.AttachQueues(window))
        {
            if (!Safe()) return new(false, "paste_activation_interrupted_by_human");
            port.Activate(window);
            if (WaitForActivation()) return new(true, "foreground_alt_release");
        }
        return new(false, "paste_foreground_unavailable_after_bounded_recovery");
    }
}
