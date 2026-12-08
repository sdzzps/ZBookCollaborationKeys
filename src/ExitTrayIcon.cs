using System;
using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal sealed class ExitTrayIcon : IDisposable
{
    private const uint ExitCommand = 1;
    private const uint MenuFlags = 0x0100 | 0x0080 | 0x0020 | 0x0002;
        // TPM_RETURNCMD | TPM_NONOTIFY | TPM_BOTTOMALIGN | TPM_RIGHTBUTTON

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, UIntPtr item, string text);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y,
        IntPtr owner, IntPtr parameters);
    [DllImport("user32.dll")] private static extern bool EndMenu();

    private readonly NotifyIcon notification;
    private readonly Icon icon;
    private readonly IntPtr owner;
    private readonly Action exit;
    private readonly string exitLabel;
    private bool menuOpen;

    public ExitTrayIcon(IntPtr owner, Action exit)
    {
        this.owner = owner;
        this.exit = exit;
        bool chinese = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";
        exitLabel = chinese ? "退出程序" : "Exit";
        using (var stream = typeof(ExitTrayIcon).Assembly.GetManifestResourceStream("ZBookCollaborationKeys.Tray.ico"))
            icon = new Icon(stream);
        notification = new NotifyIcon
        {
            Icon = icon,
            Text = chinese ? "ZBook 会议键" : "ZBook Collaboration Keys"
        };
        notification.MouseUp += ShowExitMenu;
        try { notification.Visible = true; }
        catch { Dispose(); throw; }
    }

    private void ShowExitMenu(object sender, MouseEventArgs e)
    {
        if (menuOpen || (e.Button != MouseButtons.Left && e.Button != MouseButtons.Right)) return;
        IntPtr menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        uint selected;
        menuOpen = true;
        try
        {
            if (!AppendMenu(menu, 0, new UIntPtr(ExitCommand), exitLabel))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            Point anchor = Cursor.Position;
            SetForegroundWindow(owner);
            selected = TrackPopupMenuEx(menu, MenuFlags, anchor.X, anchor.Y, owner, IntPtr.Zero);
            PostMessage(owner, 0, IntPtr.Zero, IntPtr.Zero); // WM_NULL lets a later click reopen the menu.
        }
        finally
        {
            menuOpen = false;
            DestroyMenu(menu);
        }
        if (selected == ExitCommand) exit();
    }

    public void DismissMenu()
    {
        if (menuOpen) EndMenu();
    }

    public void Dispose()
    {
        DismissMenu();
        notification.Dispose();
        icon.Dispose();
    }
}
