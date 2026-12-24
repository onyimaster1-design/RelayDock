using System.Windows;
using System.Windows.Threading;
using RelayDock.Core.Util;

namespace RelayDock;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            AppPaths.EnsureDirectories();
        }
        catch (Exception ex)
        {
            AppLog.Warn("Couldn't create the RelayDock data folders.", ex);
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            AppLog.Error("Unhandled AppDomain exception.", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Warn("Unobserved task exception.", args.Exception);
            args.SetObserved();
        };

        AppLog.Info("RelayDock started.");
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Error("Unhandled UI exception.", e.Exception);
        e.Handled = true;
        try
        {
            if (MainWindow is MainWindow window && window.DataContext is ViewModels.MainViewModel vm)
                vm.ShowToast("Something went wrong. Details were written to the RelayDock log.", error: true);
        }
        catch
        {
            // Reporting must never crash the app.
        }
    }
}
