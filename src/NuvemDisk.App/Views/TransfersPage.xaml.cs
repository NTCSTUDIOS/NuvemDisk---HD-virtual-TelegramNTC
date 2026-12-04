using System.Windows.Controls;
using NuvemDisk.App.ViewModels;

namespace NuvemDisk.App.Views;

public partial class TransfersPage : Page
{
    public TransfersPage(MainViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
    }
}
