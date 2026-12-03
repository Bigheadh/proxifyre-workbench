using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using ProxiFyreWorkbench.App.Infrastructure;
using ProxiFyreWorkbench.App.ViewModels;

namespace ProxiFyreWorkbench.App;

/// <summary>
/// 工作台主窗口交互逻辑：负责窗口控制、DWM 外观同步、系统托盘驻留及彻底退出流程。
/// </summary>
public partial class MainWindow : Window
{
    private readonly NativeTrayIcon _trayIcon = new();
    private readonly bool _enableTray;
    private bool _allowRealClose;
    private bool _logAutoScrollPending;

    public MainWindow(MainViewModel viewModel, bool enableTray = true)
    {
        InitializeComponent();
        DataContext = viewModel;
        _enableTray = enableTray;

        viewModel.FilteredLogs.CollectionChanged += OnFilteredLogsChanged;
    }

    private void MainWindow_OnSourceInitialized(object? sender, EventArgs e)
    {
        ThemeManager.ApplyWindowDwmAttributes(this, ThemeManager.IsDarkApplied);

        if (_enableTray)
        {
            _trayIcon.RestoreRequested += RestoreFromTray;
            _trayIcon.ContextMenuRequested += ShowTrayContextMenu;
            _trayIcon.Attach(this, "ProxiFyre 分流工作台");
        }
    }

    private void MainWindow_OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_allowRealClose && _enableTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _trayIcon.Dispose();
        if (DataContext is MainViewModel vm)
        {
            vm.Dispose();
        }
    }

    private void MinimizeButton_OnClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void MaximizeRestoreButton_OnClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void CloseButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_enableTray)
        {
            Hide();
        }
        else
        {
            ExitApplicationCompletely();
        }
    }

    public void ExitApplicationCompletely()
    {
        _allowRealClose = true;
        Close();
        Application.Current?.Shutdown();
    }

    private void RestoreFromTray()
    {
        Dispatcher.InvokeAsync(() =>
        {
            Show();
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }
            Activate();
        });
    }

    private void ShowTrayContextMenu()
    {
        Dispatcher.InvokeAsync(() =>
        {
            var menu = new ContextMenu
            {
                Placement = PlacementMode.MousePoint
            };

            var showItem = new MenuItem { Header = "显示分流工作台" };
            showItem.Click += (_, _) => RestoreFromTray();
            menu.Items.Add(showItem);

            if (DataContext is MainViewModel vm)
            {
                var chromeItem = new MenuItem { Header = "打开专用 Chrome 窗口" };
                chromeItem.Click += (_, _) => vm.ChromeCard.OpenDedicatedBrowserCommand.Execute(null);
                menu.Items.Add(chromeItem);
            }

            menu.Items.Add(new Separator());

            var exitItem = new MenuItem { Header = "退出工作台" };
            exitItem.Click += (_, _) => ExitApplicationCompletely();
            menu.Items.Add(exitItem);

            menu.IsOpen = true;
        });
    }

    private void OnFilteredLogsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || DiagnosticLogListBox.Items.Count == 0 || _logAutoScrollPending)
        {
            return;
        }

        _logAutoScrollPending = true;
        Dispatcher.BeginInvoke(() =>
        {
            if (DiagnosticLogListBox.Items.Count > 0)
            {
                DiagnosticLogListBox.ScrollIntoView(DiagnosticLogListBox.Items[^1]);
            }
            _logAutoScrollPending = false;
        }, DispatcherPriority.Background);
    }
}
