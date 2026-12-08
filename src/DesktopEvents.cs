using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

internal sealed class DesktopEvents : IDisposable
{
    public const uint Foreground = 3, Destroy = 0x8001, Show = 0x8002, Hide = 0x8003,
        NameChange = 0x800C;
    private delegate void WinEvent(IntPtr hook, uint kind, IntPtr window, int obj, int child, uint thread, uint time);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module, WinEvent callback,
        uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] internal static extern IntPtr GetAncestor(IntPtr hwnd, uint flag);
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int capacity);

    private readonly WinEvent callback;
    private readonly Action<uint, IntPtr> handler;
    private readonly List<IntPtr> hooks = new List<IntPtr>();
    private IntPtr titleHook, titleWindow;
    private IntPtr foregroundHook;
    private uint titlePid;
    [ThreadStatic] private static StringBuilder classBuffer;

    public DesktopEvents(Action<uint, IntPtr> handler)
    {
        this.handler = handler;
        callback = Dispatch;
        try
        {
            hooks.Add(Register(Destroy, Hide, 2));
        }
        catch { Dispose(); throw; }
    }

    private IntPtr Register(uint first, uint last, uint flags)
    {
        IntPtr hook = SetWinEventHook(first, last, IntPtr.Zero, callback, 0, 0, flags);
        if (hook == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "桌面事件订阅失败");
        return hook;
    }

    private void Dispatch(IntPtr hook, uint kind, IntPtr window, int obj, int child, uint thread, uint time)
    {
        if (window == IntPtr.Zero || obj != 0 || child != 0) return;
        if (kind == NameChange)
        {
            if (window == titleWindow) handler(kind, window);
            return;
        }
        if (kind != Foreground && kind != Destroy && GetAncestor(window, 2) != window) return; // GA_ROOT
        handler(kind, window);
    }

    public void WatchTitle(IntPtr window)
    {
        if (window == titleWindow) return;
        titleWindow = window;
        uint pid = 0;
        if (window != IntPtr.Zero) GetWindowThreadProcessId(window, out pid);
        if (pid == titlePid) return;
        if (titleHook != IntPtr.Zero) UnhookWinEvent(titleHook);
        titlePid = pid;
        titleHook = pid == 0 ? IntPtr.Zero :
            SetWinEventHook(NameChange, NameChange, IntPtr.Zero, callback, pid, 0, 0);
    }

    public void WatchForeground(bool needed)
    {
        if (needed && foregroundHook == IntPtr.Zero)
            foregroundHook = Register(Foreground, Foreground, 0);
        else if (!needed && foregroundHook != IntPtr.Zero)
        {
            UnhookWinEvent(foregroundHook);
            foregroundHook = IntPtr.Zero;
        }
    }

    public static string ClassName(IntPtr hwnd)
    {
        var buffer = classBuffer ?? (classBuffer = new StringBuilder(128));
        buffer.Clear();
        return GetClassName(hwnd, buffer, buffer.Capacity) == 0 ? "" : buffer.ToString();
    }

    public void Dispose()
    {
        WatchTitle(IntPtr.Zero);
        WatchForeground(false);
        foreach (IntPtr hook in hooks) UnhookWinEvent(hook);
        hooks.Clear();
        GC.KeepAlive(callback);
    }
}
