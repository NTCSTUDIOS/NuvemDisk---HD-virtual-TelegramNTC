using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using NuvemDisk.App.ViewModels;

namespace NuvemDisk.App.Views;

public partial class LoginPage : Page
{
    private readonly MainViewModel _vm;

    public LoginPage(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
    }

    private void OpenMyTelegram_Click(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "https://my.telegram.org",
            UseShellExecute = true
        });
    }

    private async void SubmitTwoFactor_Click(object sender, RoutedEventArgs e)
    {
        var pwd = TwoFactorBox.Password;
        TwoFactorBox.Clear();
        if (!string.IsNullOrEmpty(pwd))
            await _vm.SubmitTwoFactorPasswordAsync(pwd);
    }
}
