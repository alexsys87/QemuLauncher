using System.Windows.Controls;
using QemuLauncher.App.ViewModels;

namespace QemuLauncher.App.Views.Pages;

public partial class VmEditorPage : Page
{
    public VmEditorPage(VmEditorPageViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
