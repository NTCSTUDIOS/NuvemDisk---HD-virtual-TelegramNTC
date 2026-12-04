using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using NuvemDisk.App.Services;
using NuvemDisk.App.ViewModels;
using NuvemDisk.Core.Utilities;

namespace NuvemDisk.App.Views;

public partial class DashboardPage : Page
{
    private readonly AppController _controller;
    private readonly MainViewModel _vm;

    public DashboardPage(AppController controller, MainViewModel vm)
    {
        InitializeComponent();
        _controller = controller;
        _vm = vm;
        DataContext = vm;
    }

    private void UploadFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Selecionar arquivos para enviar ao NuvemDisk",
            Multiselect = true
        };
        if (dlg.ShowDialog() != true)
            return;

        var root = _controller.Repository.EnsureRootAsync().GetAwaiter().GetResult();
        foreach (var file in dlg.FileNames)
        {
            var fi = new System.IO.FileInfo(file);
            var remotePath = PathHelper.CombineVirtualPath("/", fi.Name);
            _controller.Transfers.EnqueueUpload(root.Id, remotePath, file, fi.Length);
        }
        _vm.StatusBannerMessage = $"{dlg.FileNames.Length} arquivo(s) adicionado(s) à fila de envio.";
    }

    private void DownloadRecent_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: RecentFileRowViewModel row })
            return;

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Salvar arquivo do NuvemDisk",
            FileName = row.Name
        };
        if (dlg.ShowDialog() != true)
            return;

        _controller.Transfers.EnqueueDownload(row.Node, dlg.FileName);
        _vm.StatusBannerMessage = $"Download de '{row.Name}' iniciado.";
    }

    private async void VerifyRecent_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RecentFileRowViewModel row })
            await _vm.VerifyFileIntegrityCommand.ExecuteAsync(row);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        _vm.RefreshWinFspStatus();
        await _vm.RefreshStatsAndRecentAsync();
    }
}
