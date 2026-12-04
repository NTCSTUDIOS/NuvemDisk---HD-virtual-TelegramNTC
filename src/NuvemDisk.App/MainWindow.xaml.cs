using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using NuvemDisk.App.Services;
using NuvemDisk.App.ViewModels;
using NuvemDisk.App.Views;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace NuvemDisk.App;

public partial class MainWindow : FluentWindow
{
    private readonly AppController _controller;
    private readonly MainViewModel _vm;
    private readonly SnackbarService _snackbarService = new();
    private readonly DashboardPage _dashboardPage;
    private readonly TransfersPage _transfersPage;
    private readonly LoginPage _loginPage;
    private readonly SettingsPage _settingsPage;

    public bool AllowRealClose { get; set; }

    public MainWindow(AppController controller, MainViewModel vm)
    {
        InitializeComponent();
        _controller = controller;
        _vm = vm;
        DataContext = vm;

        _snackbarService.SetSnackbarPresenter(SnackbarHost);

        _dashboardPage = new DashboardPage(_controller, _vm);
        _transfersPage = new TransfersPage(_vm);
        _loginPage = new LoginPage(_vm);
        _settingsPage = new SettingsPage(_vm);

        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _controller.ToastRequested += (_, msg) => Dispatcher.BeginInvoke(() => ShowToast("NuvemDisk", msg));

        // Navigate initially to Login if not connected/configured, otherwise Dashboard
        if (_controller.Security.LoadTelegramCredentials() == null)
            NavigateTo(_loginPage, NavLoginBtn);
        else
            NavigateTo(_dashboardPage, NavDashboardBtn);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.StatusBannerMessage) &&
            !string.IsNullOrWhiteSpace(_vm.StatusBannerMessage))
        {
            ShowToast("Status", _vm.StatusBannerMessage);
        }
    }

    private void ShowToast(string title, string message)
    {
        _snackbarService.Show(
            title,
            message,
            ControlAppearance.Secondary,
            new SymbolIcon(SymbolRegular.Info24),
            TimeSpan.FromSeconds(4));
    }

    private void NavigateTo(Page page, Wpf.Ui.Controls.Button activeBtn)
    {
        NavDashboardBtn.Appearance = ControlAppearance.Transparent;
        NavTransfersBtn.Appearance = ControlAppearance.Transparent;
        NavLoginBtn.Appearance = ControlAppearance.Transparent;
        NavSettingsBtn.Appearance = ControlAppearance.Transparent;
        activeBtn.Appearance = ControlAppearance.Secondary;

        page.Opacity = 0;
        ContentFrame.Navigate(page);

        var anim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        page.BeginAnimation(OpacityProperty, anim);
    }

    private void NavDashboard_Click(object sender, RoutedEventArgs e) => NavigateTo(_dashboardPage, NavDashboardBtn);
    private void NavTransfers_Click(object sender, RoutedEventArgs e) => NavigateTo(_transfersPage, NavTransfersBtn);
    private void NavLogin_Click(object sender, RoutedEventArgs e) => NavigateTo(_loginPage, NavLoginBtn);
    private void NavSettings_Click(object sender, RoutedEventArgs e) => NavigateTo(_settingsPage, NavSettingsBtn);

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowRealClose)
        {
            e.Cancel = true;
            Hide();
            ShowToast("NuvemDisk", "Executando em segundo plano na bandeja do sistema.");
            return;
        }
        base.OnClosing(e);
    }
}
