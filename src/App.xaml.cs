using System.IO;
using System.Windows;

namespace NotiRelay;

public partial class App : System.Windows.Application
{
    private const int SharingViolation = unchecked((int)0x80070020);
    private FileStream? _instanceLock;

    protected override void OnStartup(StartupEventArgs e)
    {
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

        StartupUri = new Uri("MainWindow.xaml", UriKind.Relative);
        base.OnStartup(e);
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
