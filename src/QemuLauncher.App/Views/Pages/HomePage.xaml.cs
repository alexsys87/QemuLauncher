using System.Windows.Controls;
using QemuLauncher.App.ViewModels;

namespace QemuLauncher.App.Views.Pages;

public partial class HomePage : Page
{
    public HomePage(HomePageViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
