using System.Windows.Controls;
using QemuLauncher.App.ViewModels;

namespace QemuLauncher.App.Views.Pages;

public partial class QemuPage : Page
{
    public QemuPage(QemuPageViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
