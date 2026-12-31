using System.Diagnostics.CodeAnalysis;
using System.Windows;

namespace NotiRelay;

// The icon in the notification area: where NotiRelay lives while its window is closed.
public partial class MainWindow
{
    private System.Drawing.Icon _trayImage;
    private System.Windows.Forms.NotifyIcon _trayIcon;
    private System.Windows.Forms.ToolStripMenuItem _traySendingItem;
    private bool _trayHintShown;

    [MemberNotNull(nameof(_trayImage), nameof(_trayIcon), nameof(_traySendingItem))]
    private void CreateTrayIcon()
    {
        System.Windows.Forms.ContextMenuStrip menu = TrayMenuRenderer.CreateMenu();
        TrayMenuRenderer.AddItem(menu, "Open NotiRelay", RestoreFromTray);
        TrayMenuRenderer.AddItem(menu, "Delivery", ShowDeliveryPage);
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        // Posted, so the menu has closed before a question can open.
        _traySendingItem = TrayMenuRenderer.AddItem(menu, "Stop sending",
            () => OnWindowThread(() => _ = ToggleSendingAsync()));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        TrayMenuRenderer.AddItem(menu, "Quit NotiRelay", ExitApplication);

        _trayImage = LoadTrayImage();
        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = _trayImage,
            Text = "NotiRelay",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();

        // Nothing refreshes the state while the window is closed, so it is read when someone looks.
        _trayIcon.MouseMove += (_, _) =>
        {
            if (!IsVisible)
                _ = RefreshDeliveryAsync();
        };
    }

    private static System.Drawing.Icon LoadTrayImage()
    {
        try
        {
            if (Environment.ProcessPath is { Length: > 0 } executable &&
                System.Drawing.Icon.ExtractAssociatedIcon(executable) is { } icon)
            {
                return icon;
            }
        }
        catch (Exception ex)
        {
            DebugTrace.Detail("Could not read the application icon", ex);
        }

        return (System.Drawing.Icon)System.Drawing.SystemIcons.Application.Clone();
    }

    private void RestoreFromTray()
    {
        if (_isShuttingDown || _allowExit)
            return;

        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        Activate();
    }

    private void ShowDeliveryPage()
    {
        Navigation.SelectedIndex = DeliveryIndex;
        RestoreFromTray();
    }

    private void ShowTrayHintOnce()
    {
        if (_trayHintShown || _isShuttingDown)
            return;

        _trayHintShown = true;
        _trayIcon.ShowBalloonTip(
            4000,
            "NotiRelay is still running",
            "Double-click its icon here to open it again. Right-click it to quit.",
            System.Windows.Forms.ToolTipIcon.Info);
    }
}
