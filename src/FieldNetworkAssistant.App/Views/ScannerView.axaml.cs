using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using FieldNetworkAssistant.App.ViewModels;

namespace FieldNetworkAssistant.App.Views;

public sealed partial class ScannerView : UserControl
{
    private ScannerViewModel? _model;

    public ScannerView()
    {
        AvaloniaXamlLoader.Load(this);
        DataContextChanged += (_, _) => Follow(DataContext as ScannerViewModel);
        AttachedToVisualTree += (_, _) => Follow(DataContext as ScannerViewModel);
        DetachedFromVisualTree += (_, _) => Follow(null);
    }

    private void Follow(ScannerViewModel? model)
    {
        if (_model is not null)
        {
            _model.TileRequested -= BringIntoView;
        }

        _model = model;
        if (_model is not null)
        {
            _model.TileRequested += BringIntoView;
        }
    }

    // Posted: after a change of block the tiles are laid out first.
    private void BringIntoView(TileViewModel tile) => Dispatcher.UIThread.Post(
        () => this.FindControl<ItemsControl>("TileList")?.ContainerFromItem(tile)?.BringIntoView(),
        DispatcherPriority.Background);
}
