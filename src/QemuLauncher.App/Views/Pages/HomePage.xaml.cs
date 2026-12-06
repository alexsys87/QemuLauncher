using System.Windows;
using System.Windows.Controls;
using QemuLauncher.App.ViewModels;

namespace QemuLauncher.App.Views.Pages;

public partial class HomePage : Page
{
    private readonly HomePageViewModel _viewModel;

    public HomePage(HomePageViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }

    private static string? DroppedImage(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files && HomePageViewModel.IsSdImageFile(files[0]) ? files[0] : null;

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = _viewModel.CanRunZynqImages && DroppedImage(e) is not null && !_viewModel.IsImporting ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (_viewModel.CanRunZynqImages && DroppedImage(e) is { } path)
        {
            e.Handled = true;
            await _viewModel.RunSdImageFileAsync(path);
        }
    }
}
