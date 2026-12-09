using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

internal sealed class DesktopWindows
{
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder title, int capacity);
    private delegate bool WindowVisitor(IntPtr hwnd, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowVisitor visitor, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, WindowVisitor visitor, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint relation);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out WindowRect bounds);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, uint attribute, out uint value, uint size);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetApplicationUserModelId(IntPtr process, ref uint length, StringBuilder id);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref uint length);

    [ThreadStatic] private static StringBuilder imagePath;

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputData Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public MouseInput Mouse; // INPUT's union has the size and alignment of MOUSEINPUT.
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort Key, Scan;
        public uint Flags, Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    private IntPtr foreground;
    private uint foregroundPid;
    private string packageId;
    private string windowClass;

    public string ProcessName { get; private set; }
    public string WindowClass
    {
        get { return windowClass ?? (windowClass = DesktopEvents.ClassName(foreground)); }
    }
    public IntPtr Foreground { get { return foreground; } }
    public bool ForegroundIsBrowser
    {
        get { return Same(ProcessName, "chrome") || Same(ProcessName, "msedge") || Same(ProcessName, "firefox"); }
    }

    public void Refresh()
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == foreground) return;
        uint pid;
        GetWindowThreadProcessId(hwnd, out pid);
        foreground = hwnd;
        windowClass = null;
        if (pid == foregroundPid) return;
        foregroundPid = pid;
        ProcessName = ReadProcessName(pid);
        packageId = null;
    }

    internal static string ReadProcessName(uint pid)
    {
        if (pid == 0) return "";
        IntPtr process = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process == IntPtr.Zero) return "";
        try
        {
            var buffer = imagePath ?? (imagePath = new StringBuilder(1024));
            buffer.Clear();
            uint length = (uint)buffer.Capacity;
            if (!QueryFullProcessImageName(process, 0, buffer, ref length))
            {
                if (Marshal.GetLastWin32Error() != 122) return ""; // ERROR_INSUFFICIENT_BUFFER
                buffer.EnsureCapacity(32768);
                length = (uint)buffer.Capacity;
                if (!QueryFullProcessImageName(process, 0, buffer, ref length)) return "";
            }
            return Path.GetFileNameWithoutExtension(buffer.ToString());
        }
        finally { CloseHandle(process); }
    }

    public bool IsLegacySnipping
    {
        get { return Same(ProcessName, "ScreenClippingHost"); }
    }

    public static bool IsSnippingWindowClass(IntPtr window)
    {
        string name = DesktopEvents.ClassName(window);
        return name == "XamlWindow" || name == "SnipOverlayRootWindow";
    }

    public static List<IntPtr> VisibleSnippingOverlays()
    {
        var hosts = new List<Rectangle>();
        var candidates = new List<KeyValuePair<IntPtr, Rectangle>>();
        EnumWindows(delegate(IntPtr window, IntPtr unused)
        {
            string name = DesktopEvents.ClassName(window);
            if ((name != "XamlWindow" && name != "SnipOverlayRootWindow") || !IsWindowVisible(window)) return true;
            WindowRect rect;
            if (!GetWindowRect(window, out rect)) return true;
            var bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            if (!bounds.Contains(System.Windows.Forms.Screen.FromHandle(window).Bounds)) return true;
            uint pid;
            GetWindowThreadProcessId(window, out pid);
            string process = ReadProcessName(pid);
            if (name == "SnipOverlayRootWindow")
            {
                if (Same(process, "SnippingTool") || Same(process, "ScreenClippingHost")) hosts.Add(bounds);
            }
            else if (Same(process, "SnippingTool") && IsShown(window))
                candidates.Add(new KeyValuePair<IntPtr, Rectangle>(window, bounds));
            return true;
        }, IntPtr.Zero);

        // The root can be cloaked. Pair it with the visible XAML surface before treating it as an overlay.
        var overlays = new List<IntPtr>();
        foreach (var candidate in candidates)
            if (hosts.Contains(candidate.Value)) overlays.Add(candidate.Key);
        return overlays;
    }

    public bool IsMediaForeground(string source, string mediaTitle)
    {
        if (string.IsNullOrEmpty(source) || foreground == IntPtr.Zero || IsIconic(foreground)) return false;
        string id = source.IndexOf('!') < 0 ? "" : packageId ?? (packageId = PackageId(foregroundPid));
        string browser;
        return MatchesSource(foreground, foregroundPid, ProcessName, id, source, out browser) &&
            (browser == null || string.IsNullOrWhiteSpace(mediaTitle) || TitleMatches(WindowTitle(foreground), mediaTitle, browser));
    }

    public static IntPtr FindMediaWindow(string source, string mediaTitle, bool requireBrowserTitle = false)
    {
        if (string.IsNullOrEmpty(source)) return IntPtr.Zero;
        IntPtr onlyWindow = IntPtr.Zero, titleWindow = IntPtr.Zero;
        int windows = 0, titleMatches = 0;
        bool packaged = source.IndexOf('!') >= 0;
        EnumWindows(delegate(IntPtr hwnd, IntPtr unused)
        {
            if (!IsShown(hwnd) || GetWindow(hwnd, 4) != IntPtr.Zero) return true; // GW_OWNER
            uint pid;
            GetWindowThreadProcessId(hwnd, out pid);
            string browser;
            string id = packaged ? PackageId(pid) : "";
            if (!MatchesSource(hwnd, pid, ReadProcessName(pid), id, source, out browser)) return true;
            string title = WindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title)) return true;
            bool matchesTitle = browser != null && TitleMatches(title, mediaTitle, browser);
            if (requireBrowserTitle && browser != null && !matchesTitle) return true;
            onlyWindow = hwnd;
            windows++;
            if (matchesTitle)
            {
                titleWindow = hwnd;
                titleMatches++;
            }
            return true;
        }, IntPtr.Zero);
        if (titleMatches == 1) return titleWindow;
        return windows == 1 ? onlyWindow : IntPtr.Zero;
    }

    public static bool IsShown(IntPtr hwnd)
    {
        if (!IsWindowVisible(hwnd)) return false;
        uint cloaked;
        return DwmGetWindowAttribute(hwnd, 14, out cloaked, sizeof(uint)) != 0 || cloaked == 0;
    }

    public static bool TryMinimizeMediaWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsShown(hwnd) || IsIconic(hwnd)) return false;
        const int minimize = 6, showMinNoActive = 7;
        return ShowWindowAsync(hwnd, GetForegroundWindow() == hwnd ? minimize : showMinNoActive);
    }

    public bool HasFocus(IntPtr hwnd)
    {
        return hwnd != IntPtr.Zero && foreground == hwnd && !IsIconic(hwnd);
    }

    public bool NeedsRefreshAfterMinimize(IntPtr hwnd)
    {
        return IsIconic(hwnd) && (foreground == hwnd || foreground != GetForegroundWindow());
    }

    public static void ActivateMediaWindow(IntPtr hwnd)
    {
        if (IsIconic(hwnd)) ShowWindowAsync(hwnd, 9); // SW_RESTORE
        SetForegroundWindow(hwnd);
    }

    private static bool MatchesSource(IntPtr hwnd, uint pid, string process, string applicationId, string source,
        out string browser)
    {
        browser = null;
        if (Same(source, applicationId)) return true;
        if (Same(process, "ApplicationFrameHost") && source.IndexOf('!') >= 0)
        {
            bool matchingChild = false;
            EnumChildWindows(hwnd, delegate(IntPtr child, IntPtr unused)
            {
                uint childPid;
                GetWindowThreadProcessId(child, out childPid);
                matchingChild = childPid != pid && Same(source, PackageId(childPid));
                return !matchingChild;
            }, IntPtr.Zero);
            return matchingChild;
        }

        switch (process.ToLowerInvariant())
        {
            case "chrome":
                browser = "Google Chrome";
                return HasSourcePrefix(source, "Chrome");
            case "msedge":
                browser = "Microsoft Edge";
                return HasSourcePrefix(source, "MSEdge");
            case "firefox":
                browser = "Mozilla Firefox";
                return HasSourcePrefix(source, "Firefox") || source.StartsWith("Mozilla Firefox", StringComparison.OrdinalIgnoreCase);
            default: return Same(source, process) || Same(source, process + ".exe");
        }
    }

    private static string WindowTitle(IntPtr hwnd)
    {
        var buffer = new StringBuilder(1024);
        GetWindowText(hwnd, buffer, buffer.Capacity);
        return buffer.ToString();
    }

    private static bool TitleMatches(string title, string mediaTitle, string browserName)
    {
        // Windows reports the source app and media title, but no browser-tab identifier.
        if (string.IsNullOrWhiteSpace(mediaTitle)) return false;
        string suffix = " - " + browserName;
        if (title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            title = title.Substring(0, title.Length - suffix.Length);
        return title.IndexOf(mediaTitle.Trim(), StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool HasSourcePrefix(string source, string name)
    {
        return Same(source, name) || source.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase);
    }

    private static bool Same(string left, string right)
    {
        return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    private static string PackageId(uint pid)
    {
        IntPtr handle = pid == 0 ? IntPtr.Zero : OpenProcess(0x1000, false, pid);
        if (handle == IntPtr.Zero) return "";
        try
        {
            var id = new StringBuilder(256);
            uint length = (uint)id.Capacity;
            return GetApplicationUserModelId(handle, ref length, id) == 0 ? id.ToString() : "";
        }
        finally { CloseHandle(handle); }
    }

    public static void OpenSnipping()
    {
        SendShortcut(
            new[] { Key(0x5B, 1), Key(0xA0, 0), Key(0x53, 0), Key(0x53, 2), Key(0xA0, 2), Key(0x5B, 3) },
            new[] { Key(0x53, 2), Key(0xA0, 2), Key(0x5B, 3) });
    }

    public static bool TryDismissSnipping(IntPtr window)
    {
        if (!IsShown(window)) return false;
        if (GetForegroundWindow() != window)
        {
            // WM_CLOSE addresses the overlay directly even when another application has focus.
            if (!VisibleSnippingOverlays().Contains(window)) return false;
            if (!PostMessage(window, 0x0010, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "未能关闭后台截图浮窗");
            return true;
        }
        var escapeUp = Key(0x1B, 2);
        SendShortcut(new[] { Key(0x1B, 0), escapeUp }, new[] { escapeUp });
        return true;
    }

    public static void CaptureFullScreen()
    {
        SendShortcut(
            new[] { Key(0x5B, 1), Key(0x2C, 1), Key(0x2C, 3), Key(0x5B, 3) },
            new[] { Key(0x2C, 3), Key(0x5B, 3) });
    }

    private static void SendShortcut(Input[] inputs, Input[] releases)
    {
        int size = Marshal.SizeOf(typeof(Input));
        uint sent = SendInput((uint)inputs.Length, inputs, size);
        if (sent == inputs.Length) return;
        int error = Marshal.GetLastWin32Error();
        if (sent != 0)
            SendInput((uint)releases.Length, releases, size);
        throw new Win32Exception(error, "未能发送 Windows 截图快捷键");
    }

    private static Input Key(ushort key, uint flags)
    {
        return new Input { Type = 1, Data = new InputData { Keyboard = new KeyboardInput { Key = key, Flags = flags } } };
    }
}
