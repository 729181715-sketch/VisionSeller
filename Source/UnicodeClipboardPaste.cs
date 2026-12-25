using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace PddP014Capture;

internal sealed record ClipboardPasteResult(bool Touched, bool Pasted, string Detail, uint LastInputTick = 0);

// Reply characters never enter the keyboard/IME path. Ctrl+A is reserved for a verified AI draft, never a manual editor.
internal static class UnicodeClipboardPaste
{
    private static readonly object PasteLock = new();
    private const uint UnicodeTextFormat = 13; // CF_UNICODETEXT
    internal static string CleanText(string? text)
    {
        var result = new StringBuilder();
        foreach (var rune in (text ?? "").EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune)) { result.Append(' '); continue; }
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator || rune.Value == 0xFFFD)
                continue;
            result.Append(rune.ToString());
        }
        return result.ToString().Trim();
    }

    internal static byte[] UnicodePayload(string text) => new UnicodeEncoding(false, false, true).GetBytes(CleanText(text) + "\0");

    [StructLayout(LayoutKind.Sequential)] internal struct KeyboardInput
    { public ushort Key, Scan; public uint Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput
    { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Explicit)] internal struct InputUnion
    { [FieldOffset(0)] public KeyboardInput Keyboard; [FieldOffset(0)] private MouseInput Mouse; }
    [StructLayout(LayoutKind.Sequential)] internal struct Input
    { public uint Type; public InputUnion Data; }
    internal static Input[] PasteShortcut() => [Key(0x11, false), Key(0x56, false), Key(0x56, true), Key(0x11, true)];
    internal static Input[] ReplaceShortcut() => [Key(0x11,false),Key(0x41,false),Key(0x41,true),
        Key(0x56,false),Key(0x56,true),Key(0x11,true)];
    internal static Input[] ActivationShortcut(uint idleTick)
    {
        var keys = new[] { Key(0x12, false), Key(0x12, true) };
        // An activation aid is not human activity. Preserve the already-verified idle timestamp.
        for (int i = 0; i < keys.Length; i++) keys[i].Data.Keyboard.Time = idleTick;
        return keys;
    }
    private static Input Key(ushort key, bool up) => new() { Type = 1, Data = new InputUnion { Keyboard = new KeyboardInput { Key = key, Flags = up ? 2u : 0u } } };
    [StructLayout(LayoutKind.Sequential)] private struct LastInput { public uint Size, Tick; }
    [StructLayout(LayoutKind.Sequential)] private struct GuiThreadInfo
    {
        public uint Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    internal static uint LastInputTick()
    {
        var info = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        if (!GetLastInputInfo(ref info)) throw new InvalidOperationException("last_input_unavailable");
        return info.Tick;
    }
    private static bool ModifiersOrPasteKeyDown() => new[] { 0x11, 0x10, 0x12, 0x5B, 0x5C, 0x41, 0x56, 1, 2 }
        .Any(key => (GetAsyncKeyState(key) & 0x8000) != 0);
    private static bool FocusMatches(IntPtr main, IntPtr editor)
    {
        if (GetForegroundWindow() != main) return false;
        uint thread = GetWindowThreadProcessId(main, out _);
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        return GetGUIThreadInfo(thread, ref info) && (info.Focus == editor || IsChild(editor, info.Focus));
    }

    internal static string? PasteBlockReason(bool focused, uint expectedTick, uint inputTick,
        bool keysHeld, uint verifiedSequence, uint currentSequence)
    {
        if (!focused) return "paste_focus_lost";
        if (inputTick != expectedTick) return "paste_input_changed";
        if (keysHeld) return "paste_modifier_held";
        if (verifiedSequence == 0 || currentSequence != verifiedSequence) return "paste_clipboard_changed";
        return null;
    }

    internal static ClipboardPasteResult Paste(IntPtr main, IntPtr editor, IntPtr editorPoint, string text, Func<bool> finalGuard, bool replaceVerifiedDraft=false)
        => PasteCore(main,editor,editorPoint,text,finalGuard,replaceVerifiedDraft,null);

    internal static ClipboardPasteResult PasteFleece(IntPtr main,IntPtr editor,IntPtr point,Func<bool> guard) =>
        PasteCore(main,editor,point,"",guard,false,FleeceLining.Dib.Value);

    private static ClipboardPasteResult PasteCore(IntPtr main,IntPtr editor,IntPtr editorPoint,string text,
        Func<bool> finalGuard,bool replaceVerifiedDraft,byte[]? dib)
    {
        lock (PasteLock)
        {
            text = CleanText(text);
            if (text.Length == 0 && dib==null) return new(false, false, "clipboard_empty_text");
            if (main == IntPtr.Zero || editor == IntPtr.Zero || !IsWindow(main) || !IsWindow(editor) ||
                (editor != main && !IsChild(main, editor)))
                return new(false, false, "paste_invalid_target_window");
            uint idleTick = LastInputTick();
            if (unchecked((uint)Environment.TickCount - idleTick) < 4000 || ModifiersOrPasteKeyDown())
                return new(false, false, "yielded_to_human_before_paste");
            IntPtr previous = GetForegroundWindow();
            uint restoreTick = idleTick;
            bool touched = false;
            try
            {
                // Never paste into whichever application happens to have focus.
                var activation = ForegroundActivation.Acquire(new NativeActivationPort(), main, idleTick);
                Console.WriteLine($"  [UnicodePaste] activation={activation.Detail}");
                if (!activation.Activated) return new(false, false, activation.Detail);
                if (GetForegroundWindow() != main) return new(false, false, "paste_focus_lost");
                if (LastInputTick() != idleTick) return new(false, false, "paste_input_changed");
                if (!finalGuard()) return new(false, false, "paste_final_guard_rejected");
                bool down, up;
                using (var queues = new InputAttachmentScope(main))
                {
                    if (GetForegroundWindow() != main || LastInputTick() != idleTick || ModifiersOrPasteKeyDown())
                        return new(false, false, "paste_interrupted_before_focus");
                    SetFocus(editor);
                    down = PostMessage(editor, 0x0201, new IntPtr(1), editorPoint);
                    up = PostMessage(editor, 0x0202, IntPtr.Zero, editorPoint);
                }
                if (!down || !up) return new(false, false, "paste_editor_focus_failed");
                Thread.Sleep(80);
                if (!FocusMatches(main, editor)) return new(false, false, "paste_editor_focus_not_verified");
                if (LastInputTick() != idleTick) return new(false, false, "paste_input_changed");
                if (ModifiersOrPasteKeyDown()) return new(false, false, "paste_modifier_held");
                if (!finalGuard()) return new(false, false, "paste_final_guard_rejected");
                if (!FocusMatches(main, editor)) return new(false, false, "paste_focus_lost");
                if (LastInputTick() != idleTick) return new(false, false, "paste_input_changed");
                if (ModifiersOrPasteKeyDown()) return new(false, false, "paste_modifier_held");
                uint sequence = dib==null ? PublishUnicode(text) : PublishPayload(8,dib,null); // CF_DIB
                string? reason = PasteBlockReason(FocusMatches(main, editor), idleTick, LastInputTick(),
                    ModifiersOrPasteKeyDown(), sequence, GetClipboardSequenceNumber());
                if (reason is not null) return new(false, false, reason);
                var keys = replaceVerifiedDraft ? ReplaceShortcut() : PasteShortcut();
                uint shortcutTick = unchecked((uint)Environment.TickCount);
                for (int i = 0; i < keys.Length; i++) keys[i].Data.Keyboard.Time = shortcutTick;
                restoreTick = shortcutTick;
                uint sent = SendInput((uint)keys.Length, keys, Marshal.SizeOf<Input>());
                int error = sent == keys.Length ? 0 : Marshal.GetLastWin32Error();
                touched = sent != 0;
                Console.WriteLine($"  [UnicodePaste] ctrl_v_events={sent}/{keys.Length} win32={error}");
                if (sent != keys.Length)
                {
                    // Release our shortcut modifiers after partial injection; never retry the paste.
                    if (replaceVerifiedDraft && sent == 2) SendInput(1, [Key(0x41,true)], Marshal.SizeOf<Input>());
                    if (sent > 0) SendInput(2, [Key(0x56, true), Key(0x11, true)], Marshal.SizeOf<Input>());
                    restoreTick = LastInputTick();
                    return new(touched, false, "paste_shortcut_incomplete_no_retry", restoreTick);
                }
                Thread.Sleep(200);
                if (!FocusMatches(main, editor))
                    return new(true, false, "paste_focus_lost_after_shortcut_no_retry", shortcutTick);
                if (LastInputTick() != shortcutTick)
                    return new(true, false, "paste_input_changed_after_shortcut_no_retry", shortcutTick);
                return new(true, true, dib==null ? "unicode_clipboard_ctrl_v_dispatched" : "fleece_ctrl_v_dispatched", restoreTick);
            }
            catch (InvalidOperationException ex) when (!touched && ex.Message.StartsWith("clipboard_", StringComparison.Ordinal))
            { return new(false, false, ex.Message); }
            catch (Exception ex) { return new(touched, false, "clipboard_paste_failed:" + ex.GetType().Name); }
            finally
            {
                // Do not reclaim focus if the user has switched elsewhere or interacted since the paste.
                try
                {
                    if (previous != IntPtr.Zero && previous != main && GetForegroundWindow() == main && LastInputTick() == restoreTick)
                        SetForegroundWindow(previous);
                }
                catch { /* A focus restore failure must not retry or obscure the paste result. */ }
            }
        }
    }

    private sealed class NativeActivationPort : IForegroundActivationPort
    {
        public int LastUnlockError { get; private set; }
        public bool DesktopAvailable => IsInteractiveInputDesktop();
        public bool InputUnchanged(uint tick) => LastInputTick() == tick && !ModifiersOrPasteKeyDown();
        public bool IsForeground(IntPtr hwnd) => GetForegroundWindow() == hwnd;
        public void Activate(IntPtr hwnd)
        {
            if (!Responsive(hwnd)) return;
            if (IsIconic(hwnd)) ShowWindowAsync(hwnd, 9); // SW_RESTORE, never persistent TOPMOST.
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd); // Verify actual foreground state, not just the API return value.
        }
        public IDisposable AttachQueues(IntPtr hwnd) => new InputAttachmentScope(hwnd);
        public void Pause() => Thread.Sleep(40);
        public bool ReleaseForegroundLock(uint tick)
        {
            if (!DesktopAvailable || !InputUnchanged(tick)) return false;
            var keys = ActivationShortcut(tick);
            uint sent = SendInput(2, keys, Marshal.SizeOf<Input>());
            int error = sent == 2 ? 0 : Marshal.GetLastWin32Error();
            LastUnlockError = error;
            if (sent == 1) SendInput(1, [keys[1]], Marshal.SizeOf<Input>());
            Thread.Sleep(40);
            Console.WriteLine($"  [UnicodePaste] alt_release_events={sent}/2 win32={error} inputUnchanged={InputUnchanged(tick)}");
            return sent == 2 && InputUnchanged(tick);
        }
    }

    private sealed class InputAttachmentScope : IDisposable
    {
        private readonly uint _current = GetCurrentThreadId();
        private readonly List<uint> _attached = [];
        public InputAttachmentScope(IntPtr target)
        {
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0); // Ensure this worker has a message queue.
            var threads = new[] { GetWindowThreadProcessId(GetForegroundWindow(), out _), GetWindowThreadProcessId(target, out _) };
            foreach (uint thread in threads.Distinct())
                if (thread != 0 && thread != _current && AttachThreadInput(_current, thread, true)) _attached.Add(thread);
        }
        public void Dispose()
        {
            for (int i = _attached.Count - 1; i >= 0; i--) AttachThreadInput(_current, _attached[i], false);
            _attached.Clear();
        }
    }

    private static bool Responsive(IntPtr window) => window != IntPtr.Zero &&
        SendMessageTimeout(window, 0, IntPtr.Zero, IntPtr.Zero, 2, 200, out _) != IntPtr.Zero;

    private static bool IsInteractiveInputDesktop()
    {
        // Never attempt to unlock a session, switch desktops, or interact with the UAC/Winlogon desktop.
        if (!WTSQuerySessionInformation(IntPtr.Zero, -1, 8, out var state, out int bytes)) return false;
        try { if (bytes < 4 || Marshal.ReadInt32(state) != 0) return false; } // WTSActive
        finally { WTSFreeMemory(state); }
        IntPtr input = OpenInputDesktop(0, false, 1);
        if (input == IntPtr.Zero) return false;
        try
        {
            string? currentName = DesktopName(GetThreadDesktop(GetCurrentThreadId()));
            string? inputName = DesktopName(input);
            return currentName is not null && currentName == inputName && inputName.Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(input); }
    }
    private static string? DesktopName(IntPtr desktop)
    {
        var name = new StringBuilder(256);
        return GetUserObjectInformation(desktop, 2, name, name.Capacity * 2, out _) ? name.ToString() : null;
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativeMessage
    { public IntPtr Window; public uint Message; public UIntPtr WParam; public IntPtr LParam; public uint Time; public int X, Y; public uint Private; }
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out NativeMessage message, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int bytes, out int needed);
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode)] private static extern bool WTSQuerySessionInformation(IntPtr server, int session, int info, out IntPtr buffer, out int bytes);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(IntPtr memory);

    internal static uint PublishUnicode(string text) => PublishPayload(UnicodeTextFormat,UnicodePayload(text),CleanText(text));

    private static uint PublishPayload(uint format,byte[] payload,string? text)
    {
        IntPtr owner = CreateWindowEx(0, "STATIC", "P014ClipboardOwner", 0, 0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (owner == IntPtr.Zero) throw new InvalidOperationException("clipboard_owner_failed");
        IntPtr memory = IntPtr.Zero;
        bool opened = false;
        uint publishingSequence;
        try
        {
            for (int attempt = 0; attempt < 5 && !opened; attempt++)
            {
                opened = OpenClipboard(owner);
                if (!opened) Thread.Sleep(40);
            }
            if (!opened) throw new InvalidOperationException("clipboard_busy");
            memory = GlobalAlloc(0x0002, (UIntPtr)payload.Length); // GMEM_MOVEABLE
            if (memory == IntPtr.Zero) throw new OutOfMemoryException();
            IntPtr data = GlobalLock(memory);
            if (data == IntPtr.Zero) throw new InvalidOperationException("clipboard_lock_failed");
            try { Marshal.Copy(payload, 0, data, payload.Length); }
            finally { GlobalUnlock(memory); }
            if (!EmptyClipboard() || SetClipboardData(format, memory) == IntPtr.Zero)
                throw new InvalidOperationException("clipboard_publish_failed");
            memory = IntPtr.Zero; // Ownership transferred to Windows.
            publishingSequence = GetClipboardSequenceNumber(); // Diagnostic only. This is not a stable revision.
        }
        finally
        {
            if (memory != IntPtr.Zero) GlobalFree(memory);
            if (opened) CloseClipboard();
            DestroyWindow(owner);
        }

        // CloseClipboard and destruction of the temporary owner can finalize additional formats.
        // Reopen read-only. Bind the revision to the exact text we just checked, never to an arbitrary new revision.
        if(text==null)
        {
            for(int i=0;i<4;i++)
            {
                if(!OpenClipboard(IntPtr.Zero)){ Thread.Sleep(25); continue; }
                uint revision=GetClipboardSequenceNumber();
                try
                {
                    var h=GetClipboardData(8);
                    if(h==IntPtr.Zero || GlobalSize(h).ToUInt64()<(ulong)payload.Length ||
                        IsClipboardFormatAvailable(15) || IsClipboardFormatAvailable(UnicodeTextFormat))
                        throw new InvalidOperationException("clipboard_image_missing");
                    var ptr=GlobalLock(h);
                    if(ptr==IntPtr.Zero) throw new InvalidOperationException("clipboard_image_locked");
                    var read=new byte[payload.Length];
                    try { Marshal.Copy(ptr,read,0,read.Length); } finally { GlobalUnlock(h); }
                    if(!read.AsSpan().SequenceEqual(payload)) throw new InvalidOperationException("clipboard_image_mismatch");
                }
                finally { CloseClipboard(); }
                if(revision!=0 && revision==GetClipboardSequenceNumber()) return revision;
            }
            throw new InvalidOperationException("clipboard_image_unstable");
        }
        uint stable = VerifyPublishedUnicode(text, ReadClipboardSnapshot, () => Thread.Sleep(25));
        Console.WriteLine($"  [UnicodePaste] readback=verified revision_changed_on_close={publishingSequence != stable}");
        return stable;
    }

    internal readonly record struct ClipboardSnapshot(uint Before, string? Text, uint After);

    internal static uint VerifyPublishedUnicode(string expected, Func<ClipboardSnapshot?> read, Action pause)
    {
        for (int i = 0; i < 4; ++i)
        {
            if (read() is { } snapshot)
            {
                if (!string.Equals(snapshot.Text, expected, StringComparison.Ordinal))
                    throw new InvalidOperationException("clipboard_unicode_mismatch");
                if (snapshot.Before != 0 && snapshot.Before == snapshot.After) return snapshot.After;
            }
            if (i < 3) pause();
        }
        throw new InvalidOperationException("clipboard_unstable_or_busy");
    }

    private static ClipboardSnapshot? ReadClipboardSnapshot()
    {
        if (!OpenClipboard(IntPtr.Zero)) return null;
        uint before;
        string? actual;
        try
        {
            before = GetClipboardSequenceNumber();
            // Reject file, image and rich-text replacements, even if they expose the same plain text.
            if (IsClipboardFormatAvailable(15) || IsClipboardFormatAvailable(8) ||
                IsClipboardFormatAvailable(2) || IsClipboardFormatAvailable(17) ||
                IsClipboardFormatAvailable(RegisterClipboardFormat("HTML Format")) ||
                IsClipboardFormatAvailable(RegisterClipboardFormat("Rich Text Format")))
                throw new InvalidOperationException("clipboard_unexpected_format");
            IntPtr handle = GetClipboardData(UnicodeTextFormat);
            if (handle == IntPtr.Zero) throw new InvalidOperationException("clipboard_unicode_missing");
            ulong bytes = GlobalSize(handle).ToUInt64();
            if (bytes < 2 || bytes > 65536) throw new InvalidOperationException("clipboard_invalid_length");
            IntPtr data = GlobalLock(handle);
            if (data == IntPtr.Zero) throw new InvalidOperationException("clipboard_readback_failed");
            try
            {
                string buffer = Marshal.PtrToStringUni(data, (int)(bytes / 2))!;
                int end = buffer.IndexOf((char)0);
                actual = end < 0 ? null : buffer[..end];
            }
            finally { GlobalUnlock(handle); }
        }
        finally { if (!CloseClipboard()) throw new InvalidOperationException("clipboard_close_failed"); }
        return new(before, actual, GetClipboardSequenceNumber());
    }

    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr handle);

    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput info);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern bool IsChild(IntPtr parent, IntPtr child);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(uint extendedStyle, string className, string name, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr memory);
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr memory);
}
