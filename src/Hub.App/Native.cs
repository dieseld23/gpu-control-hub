using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Hub.App;

internal static partial class Native
{
    private delegate bool EnumProc(nint hWnd, nint lParam);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool EnumWindows(EnumProc cb, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint hWnd, StringBuilder s, int max);
    [LibraryImport("user32.dll")] private static partial uint GetWindowThreadProcessId(nint hWnd, out uint pid);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool ShowWindow(nint hWnd, int cmd);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int MessageBox(nint hWnd, string text, string caption, uint type);

    /// <summary>Restores and fronts another Hub.App window whose title starts with the prefix.</summary>
    public static void BringForward(string titlePrefix)
    {
        var me = Environment.ProcessId;
        EnumWindows((h, _) =>
        {
            var sb = new StringBuilder(256);
            GetWindowText(h, sb, sb.Capacity);
            if (!sb.ToString().StartsWith(titlePrefix)) return true;
            GetWindowThreadProcessId(h, out var pid);
            if (pid == me) return true;
            try { using var p = Process.GetProcessById((int)pid); if (p.ProcessName != "Hub.App") return true; } catch { return true; }
            ShowWindow(h, 9);   // SW_RESTORE
            SetForegroundWindow(h);
            return false;
        }, 0);
    }

    [LibraryImport("user32.dll")] private static partial uint GetDpiForWindow(nint hWnd);
    [LibraryImport("user32.dll")] private static partial short GetAsyncKeyState(int key);

    /// <summary>The left mouse button is down now (the user is dragging, e.g. a window edge).</summary>
    public static bool MouseDown() => (GetAsyncKeyState(0x01) & 0x8000) != 0;

    /// <summary>The window's display scale (1.0 at 100%).</summary>
    public static double Scale(Microsoft.UI.Xaml.Window w)
    {
        var dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(w));
        return dpi == 0 ? 1.0 : dpi / 96.0;
    }

    [LibraryImport("user32.dll")] private static partial nint GetForegroundWindow();
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsIconic(nint hWnd);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool AttachThreadInput(uint from, uint to, [MarshalAs(UnmanagedType.Bool)] bool attach);
    [LibraryImport("kernel32.dll")] private static partial uint GetCurrentThreadId();
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetWindowPos(nint hWnd, nint after, int x, int y, int cx, int cy, uint flags);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool BringWindowToTop(nint hWnd);
    [LibraryImport("user32.dll")] private static partial void keybd_event(byte vk, byte scan, uint flags, nuint extra);

    /// <summary>Restores the window and puts it in front of the others, even when it is already open behind them (Windows
    /// otherwise only flashes its taskbar button when another program has the keyboard).</summary>
    public static void Front(nint h)
    {
        if (IsIconic(h)) ShowWindow(h, 9);   // SW_RESTORE
        if (GetForegroundWindow() == h) return;
        var fg = GetForegroundWindow();
        var fgThread = fg == 0 ? 0 : GetWindowThreadProcessId(fg, out _);
        var me = GetCurrentThreadId();
        var attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
        try
        {
            const uint NoMoveSize = 0x0001 | 0x0002;   // SWP_NOSIZE | SWP_NOMOVE
            SetWindowPos(h, -1, 0, 0, 0, 0, NoMoveSize);   // HWND_TOPMOST, then back: lifts it above the others
            SetWindowPos(h, -2, 0, 0, 0, 0, NoMoveSize);   // HWND_NOTOPMOST
            BringWindowToTop(h);
            SetForegroundWindow(h);
        }
        finally { if (attached) AttachThreadInput(me, fgThread, false); }
        if (GetForegroundWindow() == h) return;
        // Still refused: a lone Alt tap counts as this program's own input, which Windows accepts as the right to come forward.
        keybd_event(0x12, 0, 0, 0);       // VK_MENU down
        keybd_event(0x12, 0, 0x0002, 0);  // KEYEVENTF_KEYUP
        SetForegroundWindow(h);
    }

    public static void Message(string text, string caption) => MessageBox(0, text, caption, 0x30);
}
