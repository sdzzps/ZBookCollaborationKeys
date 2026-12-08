using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;

internal sealed class ZoomCalls
{
    internal enum LeaveConfirmation { HostChoice, ManualChoice, ParticipantConfirmed }

    internal sealed class Window
    {
        public IntPtr Handle;
        public uint Pid;
    }

    internal sealed class State
    {
        public Window Invite, Meeting, LeaveDialog, SharingToolbar, MeetingToolbar, SharePicker;
        public bool InMeeting, Joining, HasInvite, AmbiguousMeeting;
    }


    private static readonly string[] JoinNames = {
        "Join", "Join Meeting", "Accept", "加入", "加入会议", "加入會議", "接受", "接听", "接聽"
    };
    private static readonly string[] DeclineNames = {
        "Decline", "Decline with Message", "Reject", "拒绝", "拒絕", "拒绝并回复消息"
    };
    private static readonly string[] DirectDeclineNames = { "Decline", "Reject", "拒绝", "拒絕" };
    private static readonly string[] LeaveNames = {
        "Leave Meeting", "离开会议", "離開會議", "离开", "離開"
    };
    private static readonly string[] EndForAllNames = {
        "End Meeting for All", "End Meeting for All Participants", "End Meeting", "End for All",
        "结束所有人的会议", "为所有人结束会议", "結束所有人的會議", "為所有人結束會議", "结束会议", "結束會議"
    };
    private static readonly string[] DismissNames = {
        "Cancel", "Close", "取消", "关闭", "關閉"
    };
    private static readonly string[] ShareNames = {
        "Share", "Share Screen", "共享", "共享屏幕", "分享", "分享螢幕"
    };
    private static readonly string[] StopShareNames = {
        "Stop Share", "Stop Sharing", "停止共享", "停止共享屏幕", "停止分享", "停止分享螢幕"
    };

    private delegate bool WindowCallback(IntPtr window, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public UIntPtr Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort Key, Scan;
        public uint Flags, Time;
        public UIntPtr Extra;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputData Data;
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int size);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetPhysicalCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetPhysicalCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPhysicalPoint(Point point);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, Input[] data, int size);

    internal static State Read(ISet<uint> processes)
    {
        var state = new State();
        if (processes.Count == 0) return state;

        int inviteCount = 0, meetingCount = 0, leaveCount = 0, toolbarCount = 0, meetingToolbarCount = 0;
        bool annotation = false;
        var className = new StringBuilder(128);
        EnumWindows(delegate (IntPtr hwnd, IntPtr unused)
        {
            uint pid;
            GetWindowThreadProcessId(hwnd, out pid);
            if (!processes.Contains(pid) || !IsWindowVisible(hwnd) || GetClassName(hwnd, className, className.Capacity) == 0)
                return true;

            switch (className.ToString())
            {
                case "ZPToasterWndHelper":
                    state.Invite = new Window { Handle = hwnd, Pid = pid };
                    inviteCount++;
                    break;
                case "ConfMultiTabContentWndClass":
                    state.Meeting = new Window { Handle = hwnd, Pid = pid };
                    meetingCount++;
                    break;
                case "zLeaveWndClass":
                    state.LeaveDialog = new Window { Handle = hwnd, Pid = pid };
                    leaveCount++;
                    break;
                case "ZPToolBarParentWndClass":
                    state.MeetingToolbar = new Window { Handle = hwnd, Pid = pid };
                    meetingToolbarCount++;
                    break;
                case "ZPShareEntranceClass":
                    state.SharePicker = new Window { Handle = hwnd, Pid = pid };
                    break;
                case "ZPFloatToolbarClass":
                    state.SharingToolbar = new Window { Handle = hwnd, Pid = pid };
                    toolbarCount++;
                    break;
                case "ZoomAnnoWindowWndClass":
                    annotation = true;
                    break;
                case "zWaitingMeetingIDWndClass":
                case "VideoPreviewWndClass":
                    state.Joining = true;
                    break;
            }
            return true;
        }, IntPtr.Zero);

        state.HasInvite = inviteCount != 0;
        if (inviteCount != 1) state.Invite = null;
        if (leaveCount != 1) state.LeaveDialog = null;
        if (meetingToolbarCount != 1) state.MeetingToolbar = null;
        if (toolbarCount != 1 || !annotation) state.SharingToolbar = null;
        if (meetingCount != 1) state.Meeting = null;
        state.AmbiguousMeeting = meetingCount > 1 || toolbarCount > 1;
        state.InMeeting = meetingCount != 0 || state.SharingToolbar != null;
        return state;
    }

    public static bool IsInvite(Window window)
    {
        return FindButton(window, JoinNames, DeclineNames) != null;
    }

    public static bool Join(Window window, Func<bool> stopping)
    {
        return Click(window, FindButton(window, JoinNames, DeclineNames), stopping);
    }

    internal static bool Decline(Window window, Func<bool> stopping)
    {
        return Click(window, FindButton(window, DirectDeclineNames, JoinNames), stopping);
    }

    public static LeaveConfirmation ConfirmParticipantLeave(Window window, Func<bool> stopping)
    {
        if (!IsCurrent(window) || stopping()) return LeaveConfirmation.ManualChoice;
        try
        {
            var root = AutomationElement.FromHandle(window.Handle);
            if (root == null) return LeaveConfirmation.ManualChoice;
            var cache = new CacheRequest { TreeFilter = Automation.RawViewCondition };
            cache.Add(AutomationElement.NameProperty);
            cache.Add(AutomationElement.IsOffscreenProperty);
            cache.Add(AutomationElement.IsEnabledProperty);

            AutomationElement leave = null;
            bool ambiguous = false;
            using (cache.Activate())
            {
                var buttons = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
                foreach (AutomationElement element in root.FindAll(TreeScope.Subtree, buttons))
                {
                    var item = element.Cached;
                    if (item.IsOffscreen) continue;
                    string name = (item.Name ?? "").Trim().TrimEnd('…', '.');
                    if (EndForAllNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                        return LeaveConfirmation.HostChoice;
                    if (!item.IsEnabled || DismissNames.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                    if (leave == null && LeaveNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                        leave = element;
                    else
                        ambiguous = true;
                }
            }

            if (!ambiguous && Click(window, leave, stopping))
                return LeaveConfirmation.ParticipantConfirmed;
        }
        catch (ElementNotAvailableException) { }
        catch (InvalidOperationException) { }
        catch (COMException) { }
        return LeaveConfirmation.ManualChoice;
    }

    public static bool RequestLeave(Window window, Func<bool> stopping)
    {
        return Focus(window, stopping) && SendAltKey(0x51);
    }

    public static bool RequestShare(State state, Func<bool> stopping)
    {
        if (state.SharePicker != null || stopping()) return false;
        bool sharing = state.SharingToolbar != null;
        Window window = sharing ? state.SharingToolbar : state.Meeting;
        if (window == null || !IsCurrent(window)) return false;
        var toolbar = sharing ? window : state.MeetingToolbar;
        if (toolbar != null && toolbar.Pid != window.Pid) toolbar = null;

        string[] names = sharing ? StopShareNames : ShareNames;
        if (toolbar != null && Click(toolbar, FindButton(toolbar, names, null), stopping))
            return true;
        if (toolbar != window && Click(window, FindButton(window, names, null), stopping))
            return true;

        // Zoom's Ctrl+Alt+Shift shortcut transfers focus to the meeting controls.
        if (!Focus(window, stopping) && (toolbar == null || !Focus(toolbar, stopping))) return false;
        var focusKeys = new[] {
            Key(0x11, false), Key(0x12, false), Key(0x10, false),
            Key(0x10, true), Key(0x12, true), Key(0x11, true)
        };
        if (SendInput((uint)focusKeys.Length, focusKeys, Marshal.SizeOf(typeof(Input))) != focusKeys.Length)
            return false;
        Thread.Sleep(150);
        IntPtr foreground = GetForegroundWindow();
        if (stopping() || !ModifiersUp() || (foreground != window.Handle &&
            (toolbar == null || foreground != toolbar.Handle || !IsCurrent(toolbar)))) return false;
        return SendAltKey(0x53);
    }

    private static bool Focus(Window window, Func<bool> stopping)
    {
        if (!IsCurrent(window) || stopping()) return false;
        if (IsIconic(window.Handle)) ShowWindowAsync(window.Handle, 9);
        SetForegroundWindow(window.Handle);
        Thread.Sleep(150);
        return !stopping() && GetForegroundWindow() == window.Handle && ModifiersUp();
    }

    private static bool ModifiersUp()
    {
        return (GetAsyncKeyState(0x12) & 0x8000) == 0 && (GetAsyncKeyState(0x11) & 0x8000) == 0 &&
            (GetAsyncKeyState(0x10) & 0x8000) == 0 && (GetAsyncKeyState(0x5B) & 0x8000) == 0 &&
            (GetAsyncKeyState(0x5C) & 0x8000) == 0;
    }

    private static bool SendAltKey(ushort key)
    {
        var input = new[] {
            Key(0x12, false), Key(key, false), Key(key, true), Key(0x12, true)
        };
        return SendInput((uint)input.Length, input, Marshal.SizeOf(typeof(Input))) == input.Length;
    }

    private static Input Key(ushort key, bool released)
    {
        return new Input { Type = 1, Data = new InputData {
            Keyboard = new KeyboardInput { Key = key, Flags = released ? 2u : 0u }
        } };
    }

    private static AutomationElement FindButton(Window window, string[] labels, string[] required)
    {
        if (!IsCurrent(window)) return null;
        try
        {
            var root = AutomationElement.FromHandle(window.Handle);
            if (root == null) return null;
            var names = labels.Concat(required ?? new string[0])
                .Select(name => (Condition)new PropertyCondition(AutomationElement.NameProperty, name, PropertyConditionFlags.IgnoreCase))
                .ToArray();
            var condition = new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new OrCondition(names));
            var cache = new CacheRequest();
            cache.Add(AutomationElement.NameProperty);
            cache.Add(AutomationElement.IsOffscreenProperty);
            cache.Add(AutomationElement.IsEnabledProperty);

            AutomationElement target = null;
            bool foundRequired = required == null;
            using (cache.Activate())
            {
                foreach (AutomationElement element in root.FindAll(TreeScope.Subtree, condition))
                {
                    var item = element.Cached;
                    if (item.IsOffscreen) continue;
                    string name = item.Name.Trim();
                    if (!item.IsEnabled) continue;
                    if (required != null && required.Contains(name, StringComparer.OrdinalIgnoreCase)) foundRequired = true;
                    if (!labels.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                    if (target != null) return null;
                    target = element;
                }
            }
            return foundRequired ? target : null;
        }
        catch (ElementNotAvailableException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (COMException) { return null; }
    }

    private static bool Click(Window window, AutomationElement button, Func<bool> stopping)
    {
        if (button == null || stopping() || !IsCurrent(window)) return false;
        Point original;
        bool restore = GetPhysicalCursorPos(out original);
        Point click = new Point();
        bool moved = false;
        try
        {
            var item = button.Current;
            if (!item.IsEnabled || item.IsOffscreen || (uint)item.ProcessId != window.Pid) return false;
            var bounds = item.BoundingRectangle;
            if (bounds.IsEmpty || bounds.Width <= 1 || bounds.Height <= 1) return false;
            click.X = (int)Math.Round(bounds.Left + bounds.Width / 2);
            click.Y = (int)Math.Round(bounds.Top + bounds.Height / 2);
            if (!Hits(window, click))
            {
                SetForegroundWindow(window.Handle);
                Thread.Sleep(150);
            }
            if (!Hits(window, click) || stopping() || !SetPhysicalCursorPos(click.X, click.Y)) return false;
            moved = true;
            if (stopping() || !Hits(window, click)) return false;

            var input = new[] {
                new Input { Data = new InputData { Mouse = new MouseInput { Flags = 2 } } },
                new Input { Data = new InputData { Mouse = new MouseInput { Flags = 4 } } }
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
            if (moved && restore && GetPhysicalCursorPos(out current) && current.X == click.X && current.Y == click.Y)
                SetPhysicalCursorPos(original.X, original.Y);
        }
    }

    private static bool Hits(Window window, Point point)
    {
        IntPtr hit = WindowFromPhysicalPoint(point);
        return IsCurrent(window) && hit != IntPtr.Zero && GetAncestor(hit, 2) == window.Handle;
    }

    private static bool IsCurrent(Window window)
    {
        uint pid;
        GetWindowThreadProcessId(window.Handle, out pid);
        return pid == window.Pid && IsWindowVisible(window.Handle);
    }
}
