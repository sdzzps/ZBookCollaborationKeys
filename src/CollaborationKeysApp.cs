using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Windows.Media.Control;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;
using MediaSession = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using MediaManager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using Timer = System.Windows.Forms.Timer;

internal sealed class CollaborationKeysApp : IDisposable
{
    private sealed class InputWindow : NativeWindow
    {
        private readonly CollaborationKeysApp app;

        public InputWindow(CollaborationKeysApp app)
        {
            this.app = app;
            CreateHandle(new CreateParams { Caption = "ZBookCollaborationKeys.Input" });
        }

        protected override void WndProc(ref Message message)
        {
            app.HandleMessage(ref message);
            base.WndProc(ref message);
        }
    }

    private enum MediaLamp { Off, Green, Red }
    private enum WhiteLamp { Off, Steady, Blink }
    private const int FlashInterval = 500;
    private const int ClipboardUpdateMessage = 0x031D;
    private const string WindowTitle = "ZBook 会议键";
    private const string LogName = "ZBookCollaborationKeys.log";
    private DesktopEvents events;
    private ConferenceMonitor conferences;
    private ConferenceMonitor.CallLamp conferenceLamp;
    private bool sharing;
    private int mediaRefreshQueued;
    private bool userSessionLocked;
    private WhiteLamp whiteOutput;
    private bool softwareWhiteBlink;
    private const string ExitEventName = @"Local\ZBook.CollaborationKeys.Exit";
    private EventWaitHandle exitSignal;
    private RegisteredWaitHandle exitWatch;

    private readonly WindowsFormsSynchronizationContext dispatcher;
    private InputWindow inputWindow;
    private ExitTrayIcon trayIcon;
    private string lastStatus;
    private int exitCode;
    private readonly Timer timer = new Timer { Interval = 100 };
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly DesktopWindows windows = new DesktopWindows();
    private readonly string logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, LogName);
    private readonly object logLock = new object();
    private readonly bool loggingEnabled;
    private MeetingKeys keys;
    private HpLamps lamps;
    private MediaManager manager;
    private MediaSession session;
    private int sessionChanged = 1;
    private int currentSessionVersion;
    private int pausedSessionVersion;
    private string pausedByHangUp;
    private int playbackChanged = 1;
    private PlaybackStatus playback;
    private MediaLamp mediaLamp;
    private int sessionCount;
    private long nextSessionCount;
    private long nextMetadata;
    private bool readingMetadata;
    private bool sendingMediaCommand;
    private string source = "";
    private string mediaTitle = "";
    private long awaitingSnipUntil;
    private string snipForeground;
    private IntPtr beforeSnip;
    private List<IntPtr> beforeSnipOverlays;
    private IntPtr overlay;
    private IntPtr closingSnipOverlay;
    private long fullScreenSnipDeadline;
    private int snipGeneration;
    private uint clipboardBeforeSnip;
    private bool watchingSnipClipboard;
    private bool whiteLit;
    private long nextWhiteFlash;
    private MediaLamp lit;
    private MediaLamp flashing;
    private bool flashingFast;
    private bool nativeMediaBlink;
    private long nextFlash;
    private volatile bool stopping;

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] private static extern bool AddClipboardFormatListener(IntPtr window);
    [DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 1 && (args[0] == "--stop" || args[0] == "--exit"))
        {
            try
            {
                using (var signal = EventWaitHandle.OpenExisting(ExitEventName)) signal.Set();
            }
            catch (WaitHandleCannotBeOpenedException) { }
            return 0;
        }
        bool loggingEnabled = args.Length == 1 && args[0] == "--log";
        if (args.Length != 0 && !loggingEnabled) return 2;
        using (var mutex = new Mutex(false, @"Local\ZBook.MeetingKeyTest"))
        {
            bool acquired;
            try { acquired = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) return 0;
            try
            {
                SetProcessDpiAwarenessContext(new IntPtr(-4));
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
                using (var app = new CollaborationKeysApp(loggingEnabled))
                {
                    try
                    {
                        app.Start();
                        Application.Run();
                        return app.exitCode;
                    }
                    catch (Exception error)
                    {
                        app.Log("后台程序启动或运行失败。 " + error);
                        return 1;
                    }
                }
            }
            finally { mutex.ReleaseMutex(); }
        }
    }

    private CollaborationKeysApp(bool loggingEnabled)
    {
        this.loggingEnabled = loggingEnabled;
        dispatcher = new WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(dispatcher);
        timer.Tick += Tick;
    }

    private void Start()
    {
        Log("启动 " + WindowTitle + "后台程序。");
        exitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);
        exitWatch = ThreadPool.RegisterWaitForSingleObject(exitSignal, (state, timeout) => Post(Exit),
            null, Timeout.Infinite, true);
        lamps = new HpLamps();
        lamps.White(false);
        lamps.Green(false);
        lamps.Red(false);
        inputWindow = new InputWindow(this);
        keys = new MeetingKeys(inputWindow.Handle);
        conferences = new ConferenceMonitor(DesktopKey, ConferenceLamps, Log);
        events = new DesktopEvents(WindowEvent);
        Microsoft.Win32.SystemEvents.SessionSwitch += SessionSwitch;
        trayIcon = new ExitTrayIcon(inputWindow.Handle, Exit);
        Log("CASL 三盏灯已清零，后台 Raw Input 已注册。");
        ConnectMedia();
    }

    private async void ConnectMedia()
    {
        try
        {
            var result = await MediaManager.RequestAsync();
            if (stopping) return;
            manager = result;
            manager.CurrentSessionChanged += CurrentSessionChanged;
            manager.SessionsChanged += SessionsChanged;
            RequestMediaRefresh();
            Log("Windows 系统媒体会话已连接。");
        }
        catch (Exception error)
        {
            Log("连接系统媒体会话失败。 " + error);
        }
    }

    private void CurrentSessionChanged(MediaManager sender, CurrentSessionChangedEventArgs args)
    {
        Interlocked.Increment(ref currentSessionVersion);
        Interlocked.Exchange(ref sessionChanged, 1);
        RequestMediaRefresh();
    }

    private void HandleMessage(ref Message message)
    {
        if (message.Msg == 0x0016 && message.WParam != IntPtr.Zero) // WM_ENDSESSION
            Exit();
        if (keys != null && !stopping)
        {
            if (message.Msg == ClipboardUpdateMessage && TryCompleteFullScreenSnip())
                RequestMediaRefresh();
            if (message.Msg == MeetingKeys.DeviceChangeMessage && message.WParam.ToInt64() == 2)
                keys.Forget(message.LParam);
            if (message.Msg == MeetingKeys.InputMessage)
            {
                MeetingKey key = keys.Read(message.LParam);
                if (key != MeetingKey.None && !userSessionLocked && conferences != null)
                {
                    if (key == MeetingKey.Share && fullScreenSnipDeadline != 0)
                        Log("全屏截图进行中，已忽略共享键。");
                    else conferences.QueueKey(key, snipGeneration);
                }
            }
        }
    }

    private async void HandleKey(MeetingKey key)
    {
        if (stopping) return;
        Log("实体按键 " + key);
        if (key == MeetingKey.Share)
        {
            windows.Refresh();
            UpdateSnipping(clock.ElapsedMilliseconds);
            try
            {
                if (overlay != IntPtr.Zero)
                {
                    if (!DesktopWindows.TryDismissSnipping(overlay)) return;
                    // Invalidate share presses already queued by the conference worker.
                    snipGeneration++;
                    keys.CancelPendingShare();
                    closingSnipOverlay = overlay;
                    fullScreenSnipDeadline = clock.ElapsedMilliseconds + 1500;
                    Log("已请求关闭截图控件，等待全屏截图。");
                }
                else
                {
                    if (awaitingSnipUntil != 0) return;
                    beforeSnip = windows.Foreground;
                    beforeSnipOverlays = DesktopWindows.VisibleSnippingOverlays();
                    DesktopWindows.OpenSnipping();
                    snipForeground = null;
                    awaitingSnipUntil = clock.ElapsedMilliseconds + 6000;
                }
                RequestMediaRefresh();
            }
            catch (Exception error) { Log("截图键操作失败。 " + error); }
            return;
        }
        if (manager == null || sendingMediaCommand) return;

        sendingMediaCommand = true;
        try
        {
            int version = Volatile.Read(ref currentSessionVersion);
            string previousPause = pausedByHangUp;
            pausedByHangUp = null;
            var target = manager.GetCurrentSession();
            if (target == null)
            {
                Log("当前没有系统媒体会话。");
                return;
            }
            var info = target.GetPlaybackInfo();
            bool play = key == MeetingKey.Answer;
            if (play && info.PlaybackStatus == PlaybackStatus.Playing)
            {
                await BringMediaForward(target);
                return;
            }
            if (!play && (info.PlaybackStatus == PlaybackStatus.Paused || info.PlaybackStatus == PlaybackStatus.Stopped))
            {
                if (info.PlaybackStatus == PlaybackStatus.Paused && version == pausedSessionVersion &&
                    previousPause == target.SourceAppUserModelId)
                    await MinimizePausedMedia(target, version);
                else
                    Log(target.SourceAppUserModelId + " 已处于请求的播放状态。");
                return;
            }
            if (play ? !info.Controls.IsPlayEnabled : !info.Controls.IsPauseEnabled)
            {
                Log(target.SourceAppUserModelId + " 未提供对应的独立媒体命令。");
                return;
            }
            string targetSource = target.SourceAppUserModelId;
            bool accepted = play ? await target.TryPlayAsync() : await target.TryPauseAsync();
            if (!play && accepted && !userSessionLocked && info.PlaybackStatus == PlaybackStatus.Playing &&
                version == Volatile.Read(ref currentSessionVersion))
            {
                pausedByHangUp = targetSource;
                pausedSessionVersion = version;
            }
            Log(targetSource + " " + (play ? "Play" : "Pause") + " 返回 " + accepted);
        }
        catch (Exception error) { Log("媒体命令失败。 " + error); }
        finally { sendingMediaCommand = false; }
    }

    private async Task MinimizePausedMedia(MediaSession target, int version)
    {
        string app = target.SourceAppUserModelId;
        string title = await ReadMediaKeyTitle(target);

        if (stopping || userSessionLocked || overlay != IntPtr.Zero || awaitingSnipUntil != 0 ||
            fullScreenSnipDeadline != 0) return;
        var current = manager.GetCurrentSession();
        if (current == null || current.SourceAppUserModelId != app ||
            current.GetPlaybackInfo().PlaybackStatus != PlaybackStatus.Paused) return;

        IntPtr window = DesktopWindows.FindMediaWindow(app, title, requireBrowserTitle: true);
        if (version == Volatile.Read(ref currentSessionVersion) && DesktopWindows.TryMinimizeMediaWindow(window))
        {
            Log(app + " 已请求最小化播放窗口。");
            RefreshAfterMinimize(window);
        }
    }

    private async void RefreshAfterMinimize(IntPtr window)
    {
        // ShowWindowAsync posts the request to the target window's thread.
        await Task.Delay(100);
        if (!stopping && !userSessionLocked && windows.NeedsRefreshAfterMinimize(window))
            RequestMediaRefresh();
    }

    private async Task BringMediaForward(MediaSession target)
    {
        string app = target.SourceAppUserModelId;
        string title = await ReadMediaKeyTitle(target);
        if (stopping || overlay != IntPtr.Zero || awaitingSnipUntil != 0 || fullScreenSnipDeadline != 0) return;
        if (userSessionLocked) return;

        IntPtr window = DesktopWindows.FindMediaWindow(app, title);
        if (window == IntPtr.Zero)
        {
            Log(app + " 无法唯一确定播放窗口。");
            return;
        }
        windows.Refresh();
        if (windows.HasFocus(window))
        {
            Log(app + " 播放窗口已在前台。");
            return;
        }
        DesktopWindows.ActivateMediaWindow(window);
        await Task.Delay(200);
        if (stopping) return;
        RequestMediaRefresh();
        windows.Refresh();
        Log(app + (windows.HasFocus(window) ? " 播放窗口已切到前台。" : " 播放窗口未取得前台焦点。"));
    }

    private async Task<string> ReadMediaKeyTitle(MediaSession target)
    {
        try
        {
            var properties = await target.TryGetMediaPropertiesAsync();
            return properties == null ? "" : properties.Title;
        }
        catch (Exception error)
        {
            Log("读取媒体标题失败。 " + error.Message);
            return "";
        }
    }

    private void Tick(object sender, EventArgs args)
    {
        timer.Stop();
        if (stopping) return;
        long now = clock.ElapsedMilliseconds;
        if (fullScreenSnipDeadline != 0 && now >= fullScreenSnipDeadline)
        {
            RefreshState();
            return;
        }
        if (awaitingSnipUntil != 0 || overlay != IntPtr.Zero || closingSnipOverlay != IntPtr.Zero)
        {
            windows.Refresh();
            UpdateSnipping(now);
        }
        ApplyLamps(now);
    }

    private void RefreshState()
    {
        timer.Stop();
        long now = clock.ElapsedMilliseconds;
        windows.Refresh();
        UpdateSnipping(now);
        try { mediaLamp = ReadMedia(now); }
        catch (Exception error)
        {
            mediaLamp = MediaLamp.Off;
            Interlocked.Exchange(ref sessionChanged, 1);
            Report("读不到系统媒体状态。 " + error.Message);
        }
        events.WatchTitle(session != null && windows.ForegroundIsBrowser && !userSessionLocked ?
            windows.Foreground : IntPtr.Zero);
        events.WatchForeground(!userSessionLocked &&
            (session != null || awaitingSnipUntil != 0 || overlay != IntPtr.Zero || closingSnipOverlay != IntPtr.Zero));
        ApplyLamps(now);
    }

    private void ApplyLamps(long now)
    {
        MediaLamp wanted = mediaLamp;
        if (userSessionLocked) wanted = MediaLamp.Off;
        else if (conferenceLamp == ConferenceMonitor.CallLamp.Connected) wanted = MediaLamp.Green;
        else if (conferenceLamp == ConferenceMonitor.CallLamp.Ringing) wanted = MediaLamp.Green;
        else if (conferenceLamp == ConferenceMonitor.CallLamp.Ended) wanted = MediaLamp.Red;
        else if (conferenceLamp == ConferenceMonitor.CallLamp.Reserved) wanted = MediaLamp.Off;
        try
        {
            ApplyWhite();
            if (!userSessionLocked && (conferenceLamp == ConferenceMonitor.CallLamp.Connected ||
                conferenceLamp == ConferenceMonitor.CallLamp.Ended))
            {
                flashing = MediaLamp.Off;
                SetMediaLamp(wanted);
            }
            else
            {
                Flash(wanted, conferenceLamp == ConferenceMonitor.CallLamp.Ringing, now);
                if (wanted == MediaLamp.Off) SetMediaLamp(MediaLamp.Off);
            }
            ArmTimer(now);
        }
        catch (Exception error)
        {
            Log("媒体灯写入失败。 " + error);
            timer.Stop();
            exitCode = 1;
            Exit();
        }
    }

    private void UpdateSnipping(long now)
    {
        if (closingSnipOverlay != IntPtr.Zero)
        {
            if (now >= fullScreenSnipDeadline)
            {
                ResetFullScreenSnip();
                Log("等待截图控件关闭超时，已取消全屏截图。");
            }
            else if (windows.Foreground != closingSnipOverlay &&
                !DesktopWindows.IsShown(closingSnipOverlay) && !windows.IsLegacySnipping &&
                DesktopWindows.VisibleSnippingOverlays().Count == 0)
            {
                closingSnipOverlay = IntPtr.Zero;
                try
                {
                    watchingSnipClipboard = AddClipboardFormatListener(inputWindow.Handle);
                    if (!watchingSnipClipboard) Log("无法订阅剪贴板更新，将在截止时检查截图。");
                    clipboardBeforeSnip = GetClipboardSequenceNumber();
                    DesktopWindows.CaptureFullScreen();
                    fullScreenSnipDeadline = clock.ElapsedMilliseconds + 2000;
                    Log("已发送全屏截图快捷键。");
                    TryCompleteFullScreenSnip();
                }
                catch (Exception error)
                {
                    ResetFullScreenSnip();
                    Log("触发全屏截图失败。 " + error);
                }
            }
        }
        else if (fullScreenSnipDeadline != 0 && now >= fullScreenSnipDeadline && !TryCompleteFullScreenSnip())
        {
            ResetFullScreenSnip();
            Log("等待全屏截图写入剪贴板超时。");
        }
        if (awaitingSnipUntil == 0 && overlay == IntPtr.Zero) return;
        string foreground = windows.ProcessName + "/" + windows.WindowClass +
            " hwnd=0x" + windows.Foreground.ToInt64().ToString("X");
        if (foreground != snipForeground)
        {
            snipForeground = foreground;
            Log("截图期间前台窗口 " + foreground);
        }
        if (awaitingSnipUntil != 0)
        {
            IntPtr visible = FindNewSnippingOverlay();
            if (visible != IntPtr.Zero)
            {
                overlay = visible;
                awaitingSnipUntil = 0;
                beforeSnipOverlays = null;
                softwareWhiteBlink = false;
                whiteLit = true;
                nextWhiteFlash = now + FlashInterval;
                Log("截图控件已显示，hwnd=0x" + visible.ToInt64().ToString("X") +
                    (windows.Foreground == visible ? "，已取得焦点。" : "，未取得焦点。"));
            }
            else if (now >= awaitingSnipUntil)
            {
                awaitingSnipUntil = 0;
                beforeSnipOverlays = null;
                Log("未观察到可唯一识别的截图控件。");
            }
        }
        else if (overlay != IntPtr.Zero && !DesktopWindows.IsShown(overlay))
        {
            whiteLit = false;
            overlay = IntPtr.Zero;
            Log("截图控件已退出，白灯关闭。");
        }
        else if (overlay != IntPtr.Zero && softwareWhiteBlink && now >= nextWhiteFlash)
        {
            whiteLit = !whiteLit;
            nextWhiteFlash = now + FlashInterval;
        }
    }

    private IntPtr FindNewSnippingOverlay()
    {
        IntPtr found = IntPtr.Zero;
        int count = 0;
        foreach (IntPtr window in DesktopWindows.VisibleSnippingOverlays())
        {
            if (beforeSnipOverlays.Contains(window)) continue;
            if (window == windows.Foreground) return window;
            found = window;
            count++;
        }
        if (count != 0) return count == 1 ? found : IntPtr.Zero;
        return windows.Foreground != beforeSnip && windows.IsLegacySnipping && DesktopWindows.IsShown(windows.Foreground)
            ? windows.Foreground : IntPtr.Zero;
    }

    private bool TryCompleteFullScreenSnip()
    {
        const uint bitmap = 2, dib = 8, dibV5 = 17;
        if (fullScreenSnipDeadline == 0 || closingSnipOverlay != IntPtr.Zero ||
            GetClipboardSequenceNumber() == clipboardBeforeSnip ||
            !(IsClipboardFormatAvailable(bitmap) || IsClipboardFormatAvailable(dib) || IsClipboardFormatAvailable(dibV5)))
            return false;

        ResetFullScreenSnip();
        Log("剪贴板已更新为图像，全屏截图等待结束。");
        return true;
    }

    private void ResetFullScreenSnip()
    {
        if (fullScreenSnipDeadline != 0) keys.CancelPendingShare();
        fullScreenSnipDeadline = 0;
        closingSnipOverlay = IntPtr.Zero;
        if (!watchingSnipClipboard) return;
        RemoveClipboardFormatListener(inputWindow.Handle);
        watchingSnipClipboard = false;
    }

    private MediaLamp ReadMedia(long now)
    {
        if (manager == null)
        {
            Report("截图键就绪。尚未连接系统媒体会话。");
            return MediaLamp.Off;
        }
        if (Interlocked.Exchange(ref sessionChanged, 0) != 0)
        {
            UnsubscribeMedia();
            session = manager.GetCurrentSession();
            if (session != null)
            {
                session.PlaybackInfoChanged += PlaybackChanged;
                session.MediaPropertiesChanged += MetadataChanged;
            }
            Interlocked.Exchange(ref playbackChanged, 1);
            source = session == null ? "" : session.SourceAppUserModelId;
            mediaTitle = "";
            nextMetadata = 0;
            nextSessionCount = 0;
        }
        if (now >= nextSessionCount)
        {
            sessionCount = manager.GetSessions().Count;
            nextSessionCount = long.MaxValue;
        }
        if (session == null)
        {
            Report("没有当前系统媒体会话。");
            return MediaLamp.Off;
        }
        if (!readingMetadata && now >= nextMetadata)
        {
            nextMetadata = long.MaxValue;
            ReadMediaTitle(session);
        }
        if (Interlocked.Exchange(ref playbackChanged, 0) != 0)
            playback = session.GetPlaybackInfo().PlaybackStatus;
        bool focused = windows.IsMediaForeground(source, mediaTitle);
        Report(string.Format("系统媒体会话 {0} 个 · 当前 {1} · {2} · {3}", sessionCount, source,
            playback, focused ? "前台" : "后台"));
        if (focused) return MediaLamp.Off;
        if (playback == PlaybackStatus.Playing) return MediaLamp.Green;
        if (playback == PlaybackStatus.Paused || playback == PlaybackStatus.Stopped) return MediaLamp.Red;
        return MediaLamp.Off;
    }

    private async void ReadMediaTitle(MediaSession target)
    {
        readingMetadata = true;
        try
        {
            var properties = await target.TryGetMediaPropertiesAsync();
            if (ReferenceEquals(target, session)) mediaTitle = properties == null ? "" : properties.Title;
        }
        catch (Exception)
        {
            if (ReferenceEquals(target, session)) mediaTitle = "";
        }
        finally
        {
            readingMetadata = false;
            RequestMediaRefresh();
        }
    }

    private void Flash(MediaLamp wanted, bool ringing, long now)
    {
        if (wanted != flashing || (wanted != MediaLamp.Off && ringing != flashingFast))
        {
            if (wanted == MediaLamp.Off)
                SetMediaLamp(MediaLamp.Off);
            else
            {
                if (lit != wanted) SetMediaLamp(MediaLamp.Off);
                if (lamps.TryBlinkCallLamp(wanted == MediaLamp.Green, ringing))
                {
                    lit = wanted;
                    nativeMediaBlink = true;
                }
                else SetMediaLamp(wanted);
            }
            flashing = wanted;
            flashingFast = ringing;
            nextFlash = now + (ringing ? 100 : FlashInterval);
            Log((ringing ? "来电绿灯 " : "媒体灯 ") + wanted +
                (wanted == MediaLamp.Off ? "" : nativeMediaBlink ? " · CASL 原生闪烁" : " · 软件闪烁"));
        }
        else if (wanted != MediaLamp.Off && !nativeMediaBlink && now >= nextFlash)
        {
            SetMediaLamp(lit == MediaLamp.Off ? wanted : MediaLamp.Off);
            nextFlash = now + (ringing ? 100 : FlashInterval);
        }
    }

    private void SetMediaLamp(MediaLamp wanted)
    {
        if (wanted == lit && !nativeMediaBlink) return;
        if (wanted != lit)
        {
            if (lit == MediaLamp.Green) lamps.Green(false);
            if (lit == MediaLamp.Red) lamps.Red(false);
            lit = MediaLamp.Off;
        }
        if (wanted == MediaLamp.Green) lamps.Green(true);
        if (wanted == MediaLamp.Red) lamps.Red(true);
        lit = wanted;
        nativeMediaBlink = false;
    }

    private void Report(string message)
    {
        if (lastStatus == message) return;
        lastStatus = message;
        Log(message);
    }

    private void Log(string message)
    {
        if (!loggingEnabled) return;
        try
        {
            lock (logLock)
            {
                var file = new FileInfo(logPath);
                if (file.Exists && file.Length >= 1024 * 1024)
                {
                    string previous = logPath + ".previous";
                    if (File.Exists(previous)) File.Delete(previous);
                    File.Move(logPath, previous);
                }
                File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff ") + message + Environment.NewLine);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        stopping = true;
        ResetFullScreenSnip();
        timer.Dispose();
        if (manager != null) manager.CurrentSessionChanged -= CurrentSessionChanged;
        if (manager != null) manager.SessionsChanged -= SessionsChanged;
        UnsubscribeMedia();
        Microsoft.Win32.SystemEvents.SessionSwitch -= SessionSwitch;
        if (events != null) events.Dispose();
        if (conferences != null) conferences.Dispose();
        if (exitWatch != null) exitWatch.Unregister(null);
        if (exitSignal != null) exitSignal.Dispose();
        if (trayIcon != null) trayIcon.Dispose();
        if (inputWindow != null) inputWindow.DestroyHandle();
        if (lamps != null)
        {
            ClearLamp(lamps.White);
            ClearLamp(lamps.Green);
            ClearLamp(lamps.Red);
            lamps.Dispose();
        }
        Log(WindowTitle + " 已退出。");
        dispatcher.Dispose();
    }

    private void ClearLamp(Action<bool> setter)
    {
        try { setter(false); }
        catch (Exception error) { Log("退出时清灯失败。 " + error); }
    }

    private void Exit()
    {
        if (trayIcon != null) trayIcon.DismissMenu();
        Application.ExitThread();
    }

    private void DesktopKey(MeetingKey key, int generation)
    {
        Post(delegate
        {
            if (userSessionLocked) return;
            if (key == MeetingKey.Share && (fullScreenSnipDeadline != 0 || generation != snipGeneration))
            {
                Log("已忽略排队中的共享键。");
                return;
            }
            HandleKey(key);
        });
    }

    private void ConferenceLamps(ConferenceMonitor.CallLamp lamp, bool localShare)
    {
        Post(delegate
        {
            conferenceLamp = lamp;
            sharing = localShare;
            Log("会议灯 " + lamp + " · 本机共享 " + localShare);
            RequestMediaRefresh();
        });
    }

    private void WindowEvent(uint kind, IntPtr window)
    {
        if (kind == DesktopEvents.Foreground || kind == DesktopEvents.NameChange)
        {
            if (session != null || awaitingSnipUntil != 0 || overlay != IntPtr.Zero || closingSnipOverlay != IntPtr.Zero)
                RequestMediaRefresh();
        }
        else
        {
            if ((window == overlay || window == closingSnipOverlay) &&
                (kind == DesktopEvents.Hide || kind == DesktopEvents.Destroy))
                RequestMediaRefresh();
            else if (awaitingSnipUntil != 0 && kind == DesktopEvents.Show && DesktopWindows.IsSnippingWindowClass(window))
                RequestMediaRefresh();
            conferences.Observe(kind, window);
        }
    }

    private void SessionSwitch(object sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        if (e.Reason != Microsoft.Win32.SessionSwitchReason.SessionLock &&
            e.Reason != Microsoft.Win32.SessionSwitchReason.SessionUnlock) return;
        Post(delegate
        {
            userSessionLocked = e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLock;
            if (userSessionLocked)
            {
                pausedByHangUp = null;
                awaitingSnipUntil = 0;
                beforeSnipOverlays = null;
                overlay = IntPtr.Zero;
                ResetFullScreenSnip();
                whiteLit = false;
            }
            else conferences.Recheck();
            RequestMediaRefresh();
        });
    }

    private void SessionsChanged(MediaManager sender, SessionsChangedEventArgs args)
    {
        Post(delegate { nextSessionCount = 0; RequestMediaRefresh(); });
    }

    private void PlaybackChanged(MediaSession sender, PlaybackInfoChangedEventArgs args)
    {
        Interlocked.Exchange(ref playbackChanged, 1);
        RequestMediaRefresh();
    }

    private void MetadataChanged(MediaSession sender, MediaPropertiesChangedEventArgs args)
    {
        Post(delegate { nextMetadata = 0; RequestMediaRefresh(); });
    }

    private void UnsubscribeMedia()
    {
        if (session == null) return;
        session.PlaybackInfoChanged -= PlaybackChanged;
        session.MediaPropertiesChanged -= MetadataChanged;
    }

    private void Post(Action callback)
    {
        if (stopping) return;
        try { dispatcher.Post(_ => { if (!stopping) callback(); }, null); }
        catch (InvalidOperationException) { }
    }

    private void RequestMediaRefresh()
    {
        if (Interlocked.Exchange(ref mediaRefreshQueued, 1) != 0) return;
        Post(delegate
        {
            Interlocked.Exchange(ref mediaRefreshQueued, 0);
            RefreshState();
        });
    }

    private void ApplyWhite()
    {
        WhiteLamp wanted = WhiteLamp.Off;
        if (!userSessionLocked)
        {
            if (sharing) wanted = WhiteLamp.Steady;
            else if (overlay != IntPtr.Zero)
                wanted = !softwareWhiteBlink ? WhiteLamp.Blink : whiteLit ? WhiteLamp.Steady : WhiteLamp.Off;
        }
        if (wanted == whiteOutput) return;
        if (wanted == WhiteLamp.Blink)
        {
            if (lamps.TryBlinkWhite())
            {
                whiteOutput = WhiteLamp.Blink;
                Log("截图白灯 · CASL 原生闪烁");
                return;
            }
            softwareWhiteBlink = true;
            whiteLit = true;
            nextWhiteFlash = clock.ElapsedMilliseconds + FlashInterval;
            wanted = WhiteLamp.Steady;
            Log("截图白灯 · 软件闪烁");
        }
        if (whiteOutput == wanted) return;
        lamps.White(wanted == WhiteLamp.Steady);
        whiteOutput = wanted;
    }

    private void ArmTimer(long now)
    {
        long next = long.MaxValue;
        if (awaitingSnipUntil != 0) next = Math.Min(awaitingSnipUntil, now + 100);
        if (fullScreenSnipDeadline != 0) next = Math.Min(next, fullScreenSnipDeadline);
        if (overlay != IntPtr.Zero && softwareWhiteBlink && !sharing) next = Math.Min(next, nextWhiteFlash);
        if (flashing != MediaLamp.Off && !nativeMediaBlink) next = Math.Min(next, nextFlash);
        if (next == long.MaxValue) return;
        timer.Interval = (int)Math.Max(1, next - clock.ElapsedMilliseconds);
        timer.Start();
    }
}
