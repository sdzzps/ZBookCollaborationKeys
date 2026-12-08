using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;

internal static class WeChatCalls
{
    private const string WindowClass = "Qt51514QWindowIcon";
    private static readonly Regex TimerText = new Regex(@"^\d{1,3}:\d{2}(:\d{2})?$", RegexOptions.CultureInvariant);
    private static readonly string[] Accept = { "接听", "接受", "接聽", "接听语音通话", "接听视频通话", "接受通话", "Accept", "Answer" };
    private static readonly string[] Decline = { "拒绝", "拒接", "拒絕", "拒绝通话", "Decline", "Reject" };
    private static readonly string[] End = { "挂断", "掛斷", "结束通话", "挂断通话", "Hang Up", "End Call" };

    internal sealed class CallWindow
    {
        public IntPtr Handle;
        public uint ProcessId;
        public AutomationElement Answer, Decline, HangUp;
        public bool Incoming, Connected;

        public bool Exists
        {
            get
            {
                uint pid;
                GetWindowThreadProcessId(Handle, out pid);
                return pid == ProcessId && GetClass(Handle) == WindowClass;
            }
        }

        public bool Visible { get { return Exists && IsWindowVisible(Handle); } }
    }

    private delegate bool WindowCallback(IntPtr window, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public UIntPtr Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public MouseInput Mouse;
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int size);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] private static extern bool GetPhysicalCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetPhysicalCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPhysicalPoint(Point point);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, Input[] data, int size);

    internal static IEnumerable<CallWindow> FindWindows(ISet<uint> processes)
    {
        var windows = new List<CallWindow>();
        if (processes.Count == 0) return windows;

        EnumWindows(delegate (IntPtr hwnd, IntPtr ignored)
        {
            uint pid;
            GetWindowThreadProcessId(hwnd, out pid);
            if (processes.Contains(pid) && IsWindowVisible(hwnd) && !IsIconic(hwnd) && GetClass(hwnd) == WindowClass)
                windows.Add(new CallWindow { Handle = hwnd, ProcessId = pid });
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    public static CallWindow Inspect(CallWindow window)
    {
        window.Answer = window.Decline = window.HangUp = null;
        window.Incoming = window.Connected = false;
        if (!window.Exists || !IsWindowVisible(window.Handle) || IsIconic(window.Handle)) return window;

        try
        {
            var root = AutomationElement.FromHandle(window.Handle);
            if (root == null) return window;
            var cache = new CacheRequest();
            cache.Add(AutomationElement.NameProperty);
            cache.Add(AutomationElement.ControlTypeProperty);
            cache.Add(AutomationElement.IsOffscreenProperty);
            cache.Add(AutomationElement.IsEnabledProperty);
            var condition = new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
            bool incomingNotice = false, timer = false;
            using (cache.Activate())
            {
                foreach (AutomationElement element in root.FindAll(TreeScope.Subtree, condition))
                {
                    var item = element.Cached;
                    if (item.IsOffscreen) continue;
                    string name = CleanName(item.Name);
                    if (item.ControlType == ControlType.Text)
                    {
                        incomingNotice |= name.Contains("邀请你语音通话") || name.Contains("邀请你视频通话") ||
                            name.Contains("邀請你語音通話") || name.Contains("邀請你視訊通話") ||
                            name == "微信来电" || name == "语音来电" || name == "视频来电" ||
                            string.Equals(name, "Incoming call", StringComparison.OrdinalIgnoreCase);
                        timer |= TimerText.IsMatch(name);
                    }
                    else if (item.IsEnabled)
                    {
                        if (Accept.Contains(name, StringComparer.OrdinalIgnoreCase)) window.Answer = element;
                        if (Decline.Contains(name, StringComparer.OrdinalIgnoreCase)) window.Decline = element;
                        if (End.Contains(name, StringComparer.OrdinalIgnoreCase)) window.HangUp = element;
                    }
                }
            }
            window.Incoming = incomingNotice && window.Decline != null && window.Answer != null;
            window.Connected = !incomingNotice && timer && window.HangUp != null;
        }
        catch (ElementNotAvailableException) { }
        catch (InvalidOperationException) { }
        catch (COMException) { }

        return window;
    }

    public static bool Press(CallWindow window, MeetingKey action, Func<bool> stopping)
    {
        return Press(window, action, false, stopping);
    }

    internal static bool Press(CallWindow window, MeetingKey action, bool decline, Func<bool> stopping)
    {
        if (stopping() || !window.Visible) return false;
        Point original;
        bool restore = GetPhysicalCursorPos(out original);
        Point last = original;
        bool moved = false;

        try
        {
            if (IsIconic(window.Handle)) ShowWindowAsync(window.Handle, 9);
            SetForegroundWindow(window.Handle);
            Thread.Sleep(200);
            Inspect(window);
            if (action == MeetingKey.HangUp && !decline && window.HangUp == null)
            {
                Rect bounds;
                if (!GetWindowRect(window.Handle, out bounds)) return false;
                var inside = new Point {
                    X = bounds.Left + (bounds.Right - bounds.Left) * 55 / 100,
                    Y = bounds.Top + (bounds.Bottom - bounds.Top) * 65 / 100
                };
                if (stopping() || !Hits(window, inside) || !SetPhysicalCursorPos(inside.X, inside.Y)) return false;
                last = inside;
                moved = true;
                var reveal = Stopwatch.StartNew();
                do
                {
                    Thread.Sleep(150);
                    Inspect(window);
                } while (window.HangUp == null && !stopping() && reveal.ElapsedMilliseconds < 2000);
            }

            var button = window.Incoming && action == MeetingKey.Answer ? window.Answer :
                window.Incoming && decline ? window.Decline :
                window.Connected && !decline && action == MeetingKey.HangUp ? window.HangUp : null;
            if (button == null || stopping()) return false;
            var item = button.Current;
            var expected = action == MeetingKey.Answer ? Accept : decline ? Decline : End;
            if (!item.IsEnabled || item.IsOffscreen ||
                !expected.Contains(CleanName(item.Name), StringComparer.OrdinalIgnoreCase)) return false;
            var rect = item.BoundingRectangle;
            if (rect.IsEmpty || rect.Width <= 1 || rect.Height <= 1) return false;

            var point = new Point {
                X = (int)Math.Round(rect.Left + rect.Width / 2),
                Y = (int)Math.Round(rect.Top + rect.Height / 2)
            };
            if (!Hits(window, point) || !SetPhysicalCursorPos(point.X, point.Y)) return false;
            moved = true;
            last = point;
            if (stopping() || !Hits(window, point)) return false;
            var input = new[] {
                new Input { Mouse = new MouseInput { Flags = 0x0002 } },
                new Input { Mouse = new MouseInput { Flags = 0x0004 } }
            };
            if (SendInput(2, input, Marshal.SizeOf(typeof(Input))) != 2) return false;
            Thread.Sleep(100);
            return true;
        }
        catch (ElementNotAvailableException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (COMException) { return false; }
        finally
        {
            Point current;
            if (moved && restore && GetPhysicalCursorPos(out current) && current.X == last.X && current.Y == last.Y)
                SetPhysicalCursorPos(original.X, original.Y);
        }
    }

    private static bool Hits(CallWindow window, Point point)
    {
        IntPtr hit = WindowFromPhysicalPoint(point);
        return window.Exists && hit != IntPtr.Zero && GetAncestor(hit, 2) == window.Handle;
    }

    private static string GetClass(IntPtr window)
    {
        var name = new StringBuilder(128);
        return GetClassName(window, name, name.Capacity) == 0 ? "" : name.ToString();
    }

    private static string CleanName(string name)
    {
        return (name ?? "").Trim().TrimEnd('…', '.');
    }
}
