using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

internal sealed class ConferenceMonitor : IDisposable
{
    internal enum CallLamp { Off, Ringing, Connected, Ended, Reserved }

    private static readonly string[] ZoomNames = { "Zoom", "ZoomHost", "CptHost" };
    private static readonly string[] WeChatNames = { "Weixin", "WeChat" };
    private static readonly int[] RetryMs = { 230, 650, 1300, 2700, 5200, 10500, 30000 };
    private static readonly HashSet<string> ZoomClasses = new HashSet<string>(StringComparer.Ordinal)
    {
        "ZPToasterWndHelper", "ConfMultiTabContentWndClass", "ZPFloatToolbarClass", "ZoomAnnoWindowWndClass",
        "zLeaveWndClass", "ZPToolBarParentWndClass", "ZPShareEntranceClass", "zWaitingMeetingIDWndClass",
        "VideoPreviewWndClass", "ZPPTMainFrmWndClassEx"
    };

    private sealed class WeChatCandidate
    {
        public WeChatCalls.CallWindow Window;
        public bool Incoming, Connected;
        public int Attempt;
        public long Started, Next;
    }

    private struct KeyPress
    {
        public MeetingKey Key;
        public int SnipGeneration;
    }

    private readonly Action<MeetingKey, int> desktop;
    private readonly Action<CallLamp, bool> lamps;
    private readonly Action<string> log;
    private readonly AutoResetEvent wake = new AutoResetEvent(false);
    private readonly ConcurrentQueue<KeyPress> keys = new ConcurrentQueue<KeyPress>();
    private readonly ConcurrentDictionary<IntPtr, byte> windows = new ConcurrentDictionary<IntPtr, byte>();
    private readonly ConcurrentDictionary<uint, string> processes = new ConcurrentDictionary<uint, string>();
    private readonly Dictionary<IntPtr, WeChatCandidate> weChat = new Dictionary<IntPtr, WeChatCandidate>();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Thread thread;
    private volatile bool stopping;
    private IntPtr zoomInvite;
    private bool zoomInviteConfirmed;
    private bool zoomConnected, zoomSharing;
    private long inviteRetryUntil, zoomLostAt, shareLostAt, zoomJoinUntil, weChatJoinUntil, leaveUntil, endedUntil;
    private IntPtr weChatEnding;
    private long weChatEndUntil;
    private CallLamp lastLamp;
    private bool lastSharing;
    private int rescan;
    private int weChatChanged;
    private IntPtr handledLeave;

    public ConferenceMonitor(Action<MeetingKey, int> desktop, Action<CallLamp, bool> lamps, Action<string> log)
    {
        this.desktop = desktop;
        this.lamps = lamps;
        this.log = log;
        thread = new Thread(Run) { IsBackground = true, Name = "Conference state and actions" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    public void Observe(uint kind, IntPtr hwnd)
    {
        if (stopping || kind == DesktopEvents.Foreground) return;
        if (kind == DesktopEvents.Destroy)
        {
            byte removed;
            if (windows.TryRemove(hwnd, out removed))
            {
                if (removed == 1) Interlocked.Exchange(ref weChatChanged, 1);
                wake.Set();
            }
            return;
        }

        string name = DesktopEvents.ClassName(hwnd);
        bool isWeChat = name == "Qt51514QWindowIcon";
        if (!isWeChat && !ZoomClasses.Contains(name)) return;
        uint pid;
        DesktopEvents.GetWindowThreadProcessId(hwnd, out pid);
        string process = DesktopWindows.ReadProcessName(pid);
        if (!(isWeChat ? WeChatNames : ZoomNames).Contains(process, StringComparer.OrdinalIgnoreCase)) return;
        processes[pid] = process;
        windows[hwnd] = isWeChat ? (byte)1 : (byte)2;
        if (isWeChat) Interlocked.Exchange(ref weChatChanged, 1);
        wake.Set();
    }

    public void QueueKey(MeetingKey key, int snipGeneration)
    {
        if (stopping) return;
        keys.Enqueue(new KeyPress { Key = key, SnipGeneration = snipGeneration });
        wake.Set();
    }

    public void Recheck()
    {
        if (stopping) return;
        Interlocked.Exchange(ref rescan, 1);
        wake.Set();
    }

    private void DiscoverRunningClients()
    {
        foreach (string name in ZoomNames.Concat(WeChatNames))
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process) processes[(uint)process.Id] = name;
            }
        }
        Interlocked.Exchange(ref weChatChanged, 1);
    }

    private HashSet<uint> Pids(string[] names)
    {
        var result = new HashSet<uint>();
        foreach (var entry in processes)
        {
            if (!names.Contains(entry.Value, StringComparer.OrdinalIgnoreCase)) continue;
            if (string.Equals(DesktopWindows.ReadProcessName(entry.Key), entry.Value, StringComparison.OrdinalIgnoreCase))
                result.Add(entry.Key);
            else
            {
                string removed;
                processes.TryRemove(entry.Key, out removed);
            }
        }
        return result;
    }

    private void Run()
    {
        log("会议监听已启动。使用 WinEvent 发现窗口，待机不定时枚举进程。");
        try
        {
            DiscoverRunningClients();
            while (!stopping)
            {
                int delay = Timeout.Infinite;
                try
                {
                    long now = Math.Max(1, clock.ElapsedMilliseconds);
                    if (Interlocked.Exchange(ref rescan, 0) != 0) DiscoverRunningClients();
                    KeyPress press;
                    keys.TryDequeue(out press);
                    MeetingKey key = press.Key;
                    var zoom = ZoomCalls.Read(Pids(ZoomNames));
                    TrackZoom(zoom, now);
                    if (Interlocked.Exchange(ref weChatChanged, 0) != 0 ||
                        (key == MeetingKey.Answer || key == MeetingKey.HangUp) ||
                        (weChatJoinUntil != 0 && now >= weChatJoinUntil) ||
                        (weChatEndUntil != 0 && now >= weChatEndUntil) ||
                        weChat.Values.Any(item => item.Next != 0 && now >= item.Next))
                        TrackWeChat(now);

                    var ringing = weChat.Values.Where(item => item.Incoming).ToArray();
                    var connected = weChat.Values.Where(item => item.Connected).ToArray();
                    bool activeZoom = zoomConnected || zoom.Joining || now < zoomJoinUntil;
                    bool activeWeChat = connected.Length != 0 || now < weChatJoinUntil;
                    int calls = ringing.Length + connected.Length + (zoomInviteConfirmed ? 1 : 0) + (activeZoom ? 1 : 0);
                    if (now >= endedUntil) endedUntil = 0;
                    var lamp = zoomInviteConfirmed || ringing.Length != 0 ? CallLamp.Ringing :
                        zoomConnected || connected.Length != 0 ? CallLamp.Connected :
                        activeZoom || activeWeChat ? CallLamp.Reserved : endedUntil != 0 ? CallLamp.Ended : CallLamp.Off;
                    if (lamp != lastLamp || zoomSharing != lastSharing)
                    {
                        lastLamp = lamp;
                        lastSharing = zoomSharing;
                        lamps(lamp, zoomSharing);
                    }
                    if (key != MeetingKey.None)
                        Dispatch(press, zoom, activeZoom, activeWeChat, ringing, connected, calls, now);

                    if (!keys.IsEmpty) continue;
                    now = clock.ElapsedMilliseconds;
                    var deadlines = weChat.Values.Select(item => item.Next).Concat(new[] {
                        inviteRetryUntil == 0 ? 0 : Math.Min(inviteRetryUntil, now + 450),
                        zoomLostAt, shareLostAt, zoomJoinUntil, weChatJoinUntil, leaveUntil, weChatEndUntil, endedUntil
                    }).Where(at => at != 0).ToArray();
                    if (deadlines.Length != 0) delay = (int)Math.Max(1, deadlines.Min() - now);
                }
                catch (Exception error)
                {
                    log("会议状态读取失败，本次按键已跳过。 " + error.Message);
                    delay = 1000;
                }
                wake.WaitOne(delay);
            }
        }
        finally { wake.Dispose(); }
    }

    private void TrackZoom(ZoomCalls.State state, long now)
    {
        foreach (var window in new[] { state.Invite, state.Meeting, state.SharingToolbar, state.LeaveDialog, state.SharePicker })
            if (window != null) windows[window.Handle] = 2;

        IntPtr invite = state.Invite == null ? IntPtr.Zero : state.Invite.Handle;
        if (invite != zoomInvite)
        {
            zoomInvite = invite;
            zoomInviteConfirmed = false;
            inviteRetryUntil = invite == IntPtr.Zero ? 0 : now + 2300;
        }
        if (inviteRetryUntil != 0)
        {
            zoomInviteConfirmed = ZoomCalls.IsInvite(state.Invite);
            if (zoomInviteConfirmed || now >= inviteRetryUntil) inviteRetryUntil = 0;
        }

        if (state.InMeeting)
        {
            zoomConnected = true;
            zoomLostAt = zoomJoinUntil = 0;
        }
        else if (zoomConnected)
        {
            if (zoomLostAt == 0) zoomLostAt = now + 1500;
            if (now >= zoomLostAt)
            {
                zoomConnected = false;
                zoomLostAt = 0;
                if (leaveUntil != 0) endedUntil = now + 3000;
                leaveUntil = 0;
            }
        }
        if (state.SharingToolbar != null)
        {
            zoomSharing = true;
            shareLostAt = 0;
        }
        else if (zoomSharing)
        {
            if (shareLostAt == 0) shareLostAt = now + 750;
            if (now >= shareLostAt) { zoomSharing = false; shareLostAt = 0; }
        }
        if (leaveUntil != 0 && now >= leaveUntil && zoomLostAt == 0) leaveUntil = 0;
        if (zoomJoinUntil != 0 && now >= zoomJoinUntil) zoomJoinUntil = 0;
        if (leaveUntil != 0 && state.LeaveDialog != null && state.LeaveDialog.Handle != handledLeave)
        {
            handledLeave = state.LeaveDialog.Handle;
            log("Zoom 离会菜单 " + ZoomCalls.ConfirmParticipantLeave(state.LeaveDialog, () => stopping));
            leaveUntil = clock.ElapsedMilliseconds + 3500;
        }
    }

    private void TrackWeChat(long now)
    {
        foreach (var window in WeChatCalls.FindWindows(Pids(WeChatNames)))
        {
            windows[window.Handle] = 1;
            WeChatCandidate item;
            if (!weChat.TryGetValue(window.Handle, out item))
            {
                item = new WeChatCandidate { Window = window, Started = now, Next = now };
                weChat.Add(window.Handle, item);
            }
            if (!item.Connected && item.Next != 0 && now >= item.Next)
            {
                WeChatCalls.Inspect(item.Window);
                item.Incoming = item.Window.Incoming;
                item.Connected = item.Window.Connected;
                if (item.Connected) weChatJoinUntil = 0;
                item.Next = item.Incoming || item.Connected || item.Attempt >= RetryMs.Length ? 0 :
                    item.Started + RetryMs[item.Attempt++];
            }
        }
        foreach (var pair in weChat.ToArray())
        {
            if (pair.Value.Window.Visible) continue;
            weChat.Remove(pair.Key);
            if (pair.Key == weChatEnding)
            {
                endedUntil = now + 3000;
                weChatEnding = IntPtr.Zero;
                weChatEndUntil = 0;
            }
        }
        if (weChatJoinUntil != 0 && now >= weChatJoinUntil) weChatJoinUntil = 0;
        if (weChatEndUntil != 0 && now >= weChatEndUntil)
        {
            weChatEnding = IntPtr.Zero;
            weChatEndUntil = 0;
        }
    }

    private void Dispatch(KeyPress press, ZoomCalls.State zoom, bool activeZoom, bool activeWeChat,
        WeChatCandidate[] ringing, WeChatCandidate[] connected, int calls, long now)
    {
        MeetingKey key = press.Key;
        if (key == MeetingKey.Share)
        {
            if (!activeZoom) desktop(key, press.SnipGeneration);
            else if (calls == 1 && zoom.InMeeting && !zoom.AmbiguousMeeting && zoom.LeaveDialog == null &&
                zoomSharing == (zoom.SharingToolbar != null))
                log("Zoom 共享键 " + ZoomCalls.RequestShare(zoom, () => stopping));
            return;
        }
        if (calls > 1 || zoom.AmbiguousMeeting || (zoom.HasInvite && zoom.Invite == null) || inviteRetryUntil != 0)
        {
            log("会议目标尚不能唯一确认，已跳过 " + key);
            return;
        }
        if (zoomInviteConfirmed)
        {
            bool answer = key == MeetingKey.Answer;
            bool sent = answer ? ZoomCalls.Join(zoom.Invite, () => stopping) : ZoomCalls.Decline(zoom.Invite, () => stopping);
            log("Zoom 邀请 " + key + " " + sent);
            if (sent && answer) zoomJoinUntil = clock.ElapsedMilliseconds + 10000;
        }
        else if (ringing.Length == 1)
        {
            bool answer = key == MeetingKey.Answer;
            bool sent = WeChatCalls.Press(ringing[0].Window, key, !answer, () => stopping);
            log("微信来电 " + key + " " + sent);
            if (answer && sent) weChatJoinUntil = clock.ElapsedMilliseconds + 10000;
        }
        else if (activeZoom)
        {
            if (key == MeetingKey.HangUp && zoom.InMeeting && zoom.LeaveDialog == null && leaveUntil == 0)
            {
                var window = zoom.Meeting ?? zoom.SharingToolbar;
                if (window != null && ZoomCalls.RequestLeave(window, () => stopping))
                {
                    handledLeave = IntPtr.Zero;
                    leaveUntil = clock.ElapsedMilliseconds + 5000;
                    log("已请求打开 Zoom 离会菜单。");
                }
            }
        }
        else if (activeWeChat)
        {
            if (key == MeetingKey.HangUp && connected.Length == 1 &&
                WeChatCalls.Press(connected[0].Window, key, () => stopping))
            {
                weChatEnding = connected[0].Window.Handle;
                weChatEndUntil = clock.ElapsedMilliseconds + 7000;
                log("已请求挂断微信通话。");
            }
        }
        else desktop(key, press.SnipGeneration);
    }

    public void Dispose()
    {
        stopping = true;
        wake.Set();
    }
}
