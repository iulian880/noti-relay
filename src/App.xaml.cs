using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace NotiRelay;

public partial class App : System.Windows.Application
{
    private const int SharingViolation = unchecked((int)0x80070020);
    private FileStream? _instanceLock;

    protected override void OnStartup(StartupEventArgs e)
    {
        // A small, mostly hidden window: drawing it without the graphics card saves over 50 MB
        // and does not depend on the graphics driver.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        try
        {
            string directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NotiRelay");
            Directory.CreateDirectory(directory);

            // Hold the lock before the window loads the saved queue and settings.
            _instanceLock = new FileStream(
                Path.Combine(directory, "app.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when (ex.HResult == SharingViolation)
        {
            System.Windows.MessageBox.Show(
                "NotiRelay is already running. Check the Windows notification area.",
                "NotiRelay", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Windows.MessageBox.Show(
                "NotiRelay could not open its local data folder.\n\n" + ex.Message,
                "NotiRelay", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        base.OnStartup(e);

        // The theme first, so the window is never drawn in the wrong colours.
        AppSettings settings = AppSettings.Load();
        Appearance.Choose(settings.Theme);

        // Closing the window keeps the app in the tray; only Quit ends it.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var window = new MainWindow(settings);
        MainWindow = window;

        // Started with Windows: straight to the tray, without drawing a window nobody sees.
        if (!e.Args.Contains(StartupManager.AutostartArgument))
            window.Show();

        window.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            base.OnExit(e);
        }
        finally
        {
            _instanceLock?.Dispose();
        }
    }
}
