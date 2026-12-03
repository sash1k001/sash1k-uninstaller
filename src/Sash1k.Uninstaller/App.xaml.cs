using System.Security.Principal;
using System.Threading;
using System.Windows;

namespace Sash1k.Uninstaller;

public partial class App : Application
{
    private Mutex? instanceMutex;
    private bool ownsMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        using var identity = WindowsIdentity.GetCurrent();
        instanceMutex = new Mutex(false, $@"Local\sash1k-uninstaller-{identity.User?.Value}");
        try
        {
            ownsMutex = instanceMutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            ownsMutex = true;
        }

        if (!ownsMutex)
        {
            MessageBox.Show("Утилита уже запущена.", "sash1k uninstaller", MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (ownsMutex)
            instanceMutex?.ReleaseMutex();
        instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
