using System.Windows;
using System.Windows.Controls;
using NuvemDisk.App.ViewModels;

namespace NuvemDisk.App.Views;

public partial class SettingsPage : Page
{
    private readonly MainViewModel _vm;

    public SettingsPage(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
    }

    private void BrowseCacheFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Selecione a pasta para o cache local do NuvemDisk",
            SelectedPath = _vm.CacheDirectoryInput,
            UseDescriptionForTitle = true
        };

        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            _vm.CacheDirectoryInput = dialog.SelectedPath;
        }
    }
}
