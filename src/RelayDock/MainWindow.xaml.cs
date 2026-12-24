using System.ComponentModel;
using System.Windows;
using RelayDock.Core.Util;
using RelayDock.ViewModels;

namespace RelayDock;

public partial class MainWindow : Window
{
    private static readonly TimeSpan CloseCleanupTimeout = TimeSpan.FromSeconds(6);

    private readonly MainViewModel _vm;
    private bool _closeApproved;
    private bool _closeInProgress;

    public MainWindow()
    {
        InitializeComponent();
        _vm = (MainViewModel)DataContext;
        Loaded += OnLoaded;
        StateChanged += (_, _) => UpdateMaxGlyph();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        try
        {
            await _vm.InitializeAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("RelayDock initialization failed.", ex);
            _vm.ShowToast("RelayDock couldn't finish starting up. Check the log for details.", error: true);
        }
    }

    private void UpdateMaxGlyph()
    {
        if (MaxGlyph is not null)
            MaxGlyph.Text = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_closeApproved)
        {
            base.OnClosing(e);
            return;
        }

        // A graceful close is already canceling the active transfer and cleaning up.
        if (_closeInProgress)
        {
            e.Cancel = true;
            base.OnClosing(e);
            return;
        }

        if (_vm.Jobs.Any(j => !j.IsTerminal))
        {
            MessageBoxResult result = MessageBox.Show(
                this,
                "A transfer is still running.\n\nIf you close RelayDock now, the transfer will be canceled and its temporary staging file deleted. Close anyway?",
                "RelayDock",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);

            if (result != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                base.OnClosing(e);
                return;
            }

            // Keep the window alive just long enough for the worker to cancel and delete its staging file.
            e.Cancel = true;
            _closeInProgress = true;
            _ = CloseGracefullyAsync();
            base.OnClosing(e);
            return;
        }

        _closeApproved = true;
        _vm.Shutdown();
        base.OnClosing(e);
    }

    private async Task CloseGracefullyAsync()
    {
        try
        {
            _vm.Shutdown();
            await _vm.WaitForWorkerAsync(CloseCleanupTimeout);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Graceful shutdown cleanup failed.", ex);
        }
        finally
        {
            _closeApproved = true;
            Close();
        }
    }
}
