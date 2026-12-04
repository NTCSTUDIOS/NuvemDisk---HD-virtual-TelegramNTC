using System.Drawing;
using System.Windows;
using NuvemDisk.App.Services;
using NuvemDisk.App.ViewModels;
using Application = System.Windows.Application;

namespace NuvemDisk.App;

public partial class App : Application
{
    private AppController? _controller;
    private MainWindow? _mainWindow;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private Mutex? _singleInstanceMutex;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, "NuvemDisk_SingleInstance_Mutex", out bool createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show("O NuvemDisk já está em execução na bandeja do sistema.", "NuvemDisk",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _controller = new AppController();
        var vm = new MainViewModel(_controller);
        _mainWindow = new MainWindow(_controller, vm);

        SetupTrayIcon();

        bool startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
            _mainWindow.Show();

        await _controller.InitializeAsync();
    }

    private void SetupTrayIcon()
    {
        Icon? icon = null;
        try
        {
            var res = GetResourceStream(new Uri("pack://application:,,,/Assets/nuvemdisk.ico"));
            if (res != null)
                icon = new Icon(res.Stream);
        }
        catch { }

        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = icon ?? SystemIcons.Application,
            Text = "NuvemDisk — HD Virtual Telegram",
            Visible = true
        };

        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Abrir NuvemDisk", null, (_, _) => ShowMainWindow());
        menu.Items.Add("Abrir Unidade no Explorador", null, (_, _) =>
        {
            try { _controller?.OpenInExplorer(); } catch { }
        });
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Sair e Desmontar", null, async (_, _) => await ExitApplicationAsync());

        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => ShowMainWindow();
    }

    private void ShowMainWindow()
    {
        if (_mainWindow == null) return;
        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    private async Task ExitApplicationAsync()
    {
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }

        if (_mainWindow != null)
        {
            _mainWindow.AllowRealClose = true;
            _mainWindow.Close();
        }

        if (_controller != null)
            await _controller.DisposeAsync();

        _singleInstanceMutex?.Dispose();
        Shutdown();
    }
}
