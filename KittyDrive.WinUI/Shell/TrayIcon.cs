using System.Runtime.InteropServices;
using Microsoft.Win32;
using static KittyDrive.WinUI.Words;

namespace KittyDrive.WinUI.Desktop;

internal enum TrayAction { Show = 1, Folder, Sync, Pause, Settings, Exit }

internal sealed class TrayIcon : IDisposable
{
    private const uint Callback = 0x8000 + 330;
    private const uint Id = 1;
    private readonly IntPtr window;
    private readonly Func<string, string> translate;
    private readonly nint receiver;
    private DateTimeOffset retry;
    private bool subscribed;
    private readonly uint restart = RegisterWindowMessageW("TaskbarCreated");
    private readonly Action<TrayAction> action;
    private readonly Subclass callback;
    private IntPtr icon;
    private string label = "Kitty Drive";
    private string detail = "";
    private bool linked;
    private bool running;
    private bool busy;
    private bool disposed;
    internal bool Active { get; private set; }
    internal string? Diagnostic { get; private set; }

    public TrayIcon(IntPtr window, Action<TrayAction> click, Func<string, string>? localize = null)
    {
        translate = localize ?? (key => T(key));
        action = click;
        callback = OnWindow;
        icon = LoadImageW(0, Path.Combine(AppContext.BaseDirectory, "Assets", "Kitty.ico"), 1, 20, 20, 0x10);
        if (icon == IntPtr.Zero) { Diagnostic = "LoadImage " + Marshal.GetLastWin32Error(); return; }
        receiver = CreateWindowExW(0x80, "Static", "Kitty Drive notifications", 0x80000000, 0, 0, 0, 0, 0, 0, 0, 0);
        this.window = window == 0 ? receiver : window;
        if (receiver == 0 || !SetWindowSubclass(receiver, callback, Id, 0)) { Diagnostic = "Subclass " + Marshal.GetLastWin32Error(); return; }
        subscribed = true;
        Register();
    }

    internal void Check()
    {
        if (disposed || !subscribed || DateTimeOffset.Now < retry) return;
        if (!Active) Register();
        else if (!Ready()) Active = false;
        retry = DateTimeOffset.Now.AddSeconds(10);
    }

    private static bool Ready()
    {
        var taskbar = FindWindowW("Shell_TrayWnd", null);
        return taskbar != 0 && !IsHungAppWindow(taskbar);
    }

    internal void Update(string status, string space, bool connected, bool online, bool operation)
    {
        Check();
        var tip = "Kitty Drive · " + status + (space.Length == 0 ? "" : "\n" + space);
        linked = connected;
        running = online;
        busy = operation;
        detail = space;
        if (label == tip) return;
        label = tip;
        if (Active && !Notify(1)) Active = false;
    }

    private bool Notify(uint op)
    {
        if (!Ready()) return false;
        var data = new IconData
        {
            cbSize = (uint)Marshal.SizeOf<IconData>(), hWnd = receiver, uID = Id,
            uFlags = 1 | 2 | 4, uCallbackMessage = Callback, hIcon = icon,
            szTip = label.Length > 127 ? label[..127] : label, szInfo = "", szInfoTitle = ""
        };
        return Shell_NotifyIconW(op, ref data);
    }

    private void Register()
    {
        retry = DateTimeOffset.Now.AddSeconds(10);
        Active = Notify(0) || Notify(1);
        Diagnostic = Active ? null : Ready() ? "Notification unavailable" : "Windows taskbar unavailable";
    }

    private nint OnWindow(nint hwnd, uint message, nuint w, nint l, nuint id, nuint reference)
    {
        if (message == restart && !disposed) Register();
        if (message == Callback && !disposed)
        {
            if ((uint)l == 0x0202) action(TrayAction.Show);
            if ((uint)l is 0x0205 or 0x007B) Menu();
            return 0;
        }
        return DefSubclassProc(hwnd, message, w, l);
    }

    private void Populate(nint menu)
    {
        void Line(string text, int id = 0, bool disabled = false) =>
            AppendMenuW(menu, disabled ? 1u : 0, (nuint)id, text.Replace("&", "&&"));
        void Add(TrayAction id, string key, bool disabled = false) => Line(translate(key), (int)id, disabled);
        void Divide() => AppendMenuW(menu, 0x0800, 0, "");
        Line(label.Split('\n')[0], disabled: true);
        if (!string.IsNullOrEmpty(detail)) Line(detail, disabled: true);
        Divide();
        Add(TrayAction.Show, "Show");
        if (linked)
        {
            Add(TrayAction.Folder, "OpenFolder");
            Add(TrayAction.Sync, "SyncNow", !running || busy);
            Add(TrayAction.Pause, running ? "Pause" : "Resume", busy);
        }
        Add(TrayAction.Settings, "Settings");
        Divide();
        Add(TrayAction.Exit, "Quit");
    }

#if DEBUG
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetMenuStringW(nint menu, uint command, System.Text.StringBuilder buffer, int size, uint flags);
    [DllImport("user32.dll")] private static extern uint GetMenuState(nint menu, uint command, uint flags);

    internal bool PostClickForTest() => subscribed && PostMessageW(receiver, Callback, Id, 0x0202);

    internal bool CheckMenuForTest(bool paused)
    {
        nint menu = CreatePopupMenu();
        if (menu == 0) return false;
        try
        {
            Populate(menu);
            var caption = new System.Text.StringBuilder(90);
            int length = GetMenuStringW(menu, (uint)TrayAction.Pause, caption, 90, 0);
            uint state = GetMenuState(menu, (uint)TrayAction.Sync, 0);
            return length > 0 && caption.ToString() == T(paused ? "Resume" : "Pause") &&
                state != uint.MaxValue && ((state & 3) != 0) == paused;
        }
        finally { DestroyMenu(menu); }
    }
#endif

    private void Menu()
    {
        var menu = CreatePopupMenu();
        if (menu == 0) return;
        try
        {
            Populate(menu);
            GetCursorPos(out var point);
            SetForegroundWindow(window);
            var selected = TrackPopupMenuEx(menu, 0x0102, point.X, point.Y, window, 0);
            PostMessageW(window, 0, 0, 0);
            if (selected is > 0 and <= 6) action((TrayAction)selected);
        }
        finally { DestroyMenu(menu); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (receiver != 0)
        {
            Notify(2);
            RemoveWindowSubclass(receiver, callback, Id);
            DestroyWindow(receiver);
        }
        if (icon != 0) DestroyIcon(icon);
        Active = false;
        icon = 0;
    }

    private delegate nint Subclass(nint hwnd, uint msg, nuint w, nint l, nuint id, nuint data);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct IconData
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID, uFlags, uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(nint handle);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern nint FindWindowW(string type, string? name);
    [DllImport("user32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern nint CreateWindowExW(uint exStyle, string name, string caption, uint style,
        int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint handle);
    [DllImport("shell32.dll", ExactSpelling=true, SetLastError=true)] private static extern bool Shell_NotifyIconW(uint operation, ref IconData data);
    [DllImport("comctl32.dll",SetLastError=true)] private static extern bool SetWindowSubclass(nint hwnd, Subclass function, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint hwnd, Subclass function, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint h, uint msg, nuint wp, nint lp);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string value);
    [DllImport("user32.dll", CharSet=CharSet.Unicode, SetLastError=true)] private static extern nint LoadImageW(nint instance, string file, uint type, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern bool AppendMenuW(nint menu, uint flags, nuint id, string label);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint hwnd, nint options);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint hwnd, uint message, nuint w, nint l);
    [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(nint hwnd);
}

internal static class Startup
{
    private const string PathKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "Kitty Drive";
    private static string Command => "\"" + Environment.ProcessPath + "\" --background";
    internal static bool Enabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(PathKey);
        return string.Equals(key?.GetValue(Name) as string, Command, StringComparison.OrdinalIgnoreCase);
    }
    internal static void Set(bool enable)
    {
        using var key = Registry.CurrentUser.CreateSubKey(PathKey, true);
        if (enable) key.SetValue(Name, Command, RegistryValueKind.String);
        else if (key.GetValue(Name) as string == Command) key.DeleteValue(Name, false);
    }
}
