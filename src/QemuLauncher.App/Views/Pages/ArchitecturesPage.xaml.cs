using System.Windows.Controls;
using QemuLauncher.App.ViewModels;

namespace QemuLauncher.App.Views.Pages;

public partial class ArchitecturesPage : Page
{
    public ArchitecturesPage(ArchitecturesPageViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
