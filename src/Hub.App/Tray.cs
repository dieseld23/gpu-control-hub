using Hub.Core;
using System.Runtime.InteropServices;

namespace Hub.App;

/// <summary>
/// The icon in the notification area (lower right of the taskbar), there while the app runs, so the hub can keep running
/// out of the way. Minimize and the X hide the window to it (Quit hub in the window ends it); a click on it opens the window again;
/// right-click offers Open and Quit. Hooks the window's own messages (comctl32 subclass): minimize, the icon's clicks, and
/// Explorer restarting (the icon is added again).
/// </summary>
internal sealed class Tray : IDisposable
{
    private const uint WM_TRAY = 0x8000 + 1;   // WM_APP + 1
    private const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
    private const uint NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;
    private const uint WM_SIZE = 0x0005, WM_SYSCOMMAND = 0x0112, WM_NULL = 0;
    private const int WM_LBUTTONUP = 0x0202, WM_LBUTTONDBLCLK = 0x0203, WM_RBUTTONUP = 0x0205;
    private const int SC_MINIMIZE = 0xF020, SIZE_MINIMIZED = 1;
    private const uint MF_STRING = 0, MF_SEPARATOR = 0x800, TPM_RETURNCMD = 0x100, TPM_RIGHTBUTTON = 2;
    private const uint IMAGE_ICON = 1, LR_LOADFROMFILE = 0x10;
    private const int CmdOpen = 1, CmdQuit = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize; public nint hWnd; public uint uID; public uint uFlags; public uint uCallbackMessage; public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState; public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags; public Guid guidItem; public nint hBalloonIcon;
    }
    private struct POINT { public int X, Y; }
    private delegate nint SubclassProc(nint hWnd, uint msg, nint wParam, nint lParam, nuint id, nuint refData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIconW(uint msg, ref NOTIFYICONDATAW data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hWnd, SubclassProc proc, nuint id, nuint refData);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint hWnd, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hWnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint LoadImageW(nint hInst, string name, uint type, int cx, int cy, uint load);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint h);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenuW(nint menu, uint flags, nuint id, string? text);
    [DllImport("user32.dll")] private static extern int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint hWnd, nint rect);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint h);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint h, uint msg, nint w, nint l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string s);

    private readonly nint hwnd;
    private readonly SubclassProc proc;   // kept: the native side holds only a pointer to it
    private readonly nint[] icons;   // by TrayLook: plain, amber dot, red dot (a missing one shows the plain icon)
    private TrayLook look = TrayLook.Free;
    private readonly uint taskbarCreated;
    private readonly Action open, hide, quit;
    private string tip;
    private bool disposed;

    public Tray(nint hwnd, string iconPath, string tip, Action open, Action hide, Action quit)
    {
        this.hwnd = hwnd; this.tip = tip; this.open = open; this.hide = hide; this.quit = quit;
        var dir = Path.GetDirectoryName(iconPath) ?? "";
        icons = new[] { iconPath, Path.Combine(dir, "hub-inuse.ico"), Path.Combine(dir, "hub-game.ico") }.Select(Load).ToArray();
        taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        proc = WndProc;
        SetWindowSubclass(hwnd, proc, 1, 0);
        Add();
    }

    private NOTIFYICONDATAW Data() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(), hWnd = hwnd, uID = 1, uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
        uCallbackMessage = WM_TRAY, hIcon = icons[(int)look] != 0 ? icons[(int)look] : icons[0], szTip = tip.Length > 127 ? tip[..127] : tip, szInfo = "", szInfoTitle = "",
    };

    /// <summary>The icon is in the notification area. False when adding it failed (at sign-in the taskbar may not be there
    /// yet, and a hub started hidden would be left with no icon and no window): SetTip and SetLook, called every second,
    /// then try again - every RetryMs at most, as a try can wait seconds on a taskbar that doesn't answer.</summary>
    private bool added;
    private long triedAt;
    private const int RetryMs = 5000;

    /// <summary>Adds the icon with the current look and words. An add can fail and still land (it timed out), and a second
    /// add then fails for good: a modify that succeeds says the icon is there.</summary>
    private void Add()
    {
        triedAt = Environment.TickCount64;
        var d = Data();
        added = Shell_NotifyIconW(NIM_ADD, ref d) || Shell_NotifyIconW(NIM_MODIFY, ref d);
    }

    /// <summary>Shows the current look and words on the icon, adding the icon first when it isn't there yet.</summary>
    private void Show(bool changed)
    {
        if (!added)
        {
            if (Environment.TickCount64 - triedAt >= RetryMs) Add();
            return;
        }
        if (!changed) return;
        var d = Data();
        Shell_NotifyIconW(NIM_MODIFY, ref d);
    }

    private static nint Load(string path) =>
        File.Exists(path) ? LoadImageW(0, path, IMAGE_ICON, GetSystemMetrics(49), GetSystemMetrics(50), LR_LOADFROMFILE) : 0;   // SM_CXSMICON / SM_CYSMICON

    /// <summary>The icon's dot: none while all is free, amber while a machine is in use, red in PC Game mode.</summary>
    public void SetLook(TrayLook value)
    {
        if (disposed) return;
        var changed = value != look;
        look = value;
        Show(changed);
    }

    /// <summary>The words shown when the mouse rests on the icon.</summary>
    public void SetTip(string text)
    {
        if (disposed) return;
        var changed = text != tip;
        tip = text;
        Show(changed);
    }

    private nint WndProc(nint h, uint msg, nint wParam, nint lParam, nuint id, nuint refData)
    {
        if (msg == WM_SYSCOMMAND && ((int)wParam & 0xFFF0) == SC_MINIMIZE) { hide(); return 0; }   // minimize -> the tray
        if (msg == WM_SIZE && (int)wParam == SIZE_MINIMIZED) hide();   // minimized some other way (Win+Down, the taskbar)
        if (msg == WM_TRAY)
        {
            var what = (int)(lParam & 0xFFFF);
            if (what is WM_LBUTTONUP or WM_LBUTTONDBLCLK) open();
            else if (what == WM_RBUTTONUP) Menu();
            return 0;
        }
        if (msg == taskbarCreated && taskbarCreated != 0) Add();   // Explorer restarted: the icon is gone, add it again
        return DefSubclassProc(h, msg, wParam, lParam);
    }

    private void Menu()
    {
        var m = CreatePopupMenu();
        AppendMenuW(m, MF_STRING, CmdOpen, "Open AI Control Hub");
        AppendMenuW(m, MF_SEPARATOR, 0, null);
        AppendMenuW(m, MF_STRING, CmdQuit, "Quit");
        GetCursorPos(out var p);
        SetForegroundWindow(hwnd);   // so the menu closes when clicked away
        var cmd = TrackPopupMenu(m, TPM_RETURNCMD | TPM_RIGHTBUTTON, p.X, p.Y, 0, hwnd, 0);
        PostMessageW(hwnd, WM_NULL, 0, 0);
        DestroyMenu(m);
        if (cmd == CmdOpen) open();
        else if (cmd == CmdQuit) quit();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        var d = Data();
        Shell_NotifyIconW(NIM_DELETE, ref d);
        RemoveWindowSubclass(hwnd, proc, 1);
        foreach (var i in icons) if (i != 0) DestroyIcon(i);
    }
}
