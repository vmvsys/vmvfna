using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using FieldNetworkAssistant.App.ViewModels;

namespace FieldNetworkAssistant.App.Views;

public sealed partial class CaptureView : UserControl
{
    private readonly DataGrid _packets;
    private CaptureViewModel? _model;
    private PacketRow? _newest;

    public CaptureView()
    {
        AvaloniaXamlLoader.Load(this);
        _packets = this.FindControl<DataGrid>("Packets")!;
        DataContextChanged += (_, _) => Listen(DataContext as CaptureViewModel);
    }

    private void Listen(CaptureViewModel? model)
    {
        if (_model is not null)
        {
            _model.Follows -= Follow;
        }

        _model = model;
        if (_model is not null)
        {
            _model.Follows += Follow;
        }
    }

    // Rows arrive in batches; one move after the table has taken them in is enough.
    private void Follow(PacketRow newest)
    {
        var waiting = _newest is not null;
        _newest = newest;
        if (!waiting)
        {
            Dispatcher.UIThread.Post(
                () =>
                {
                    if (_newest is { } row && _model?.Rows.Contains(row) == true && _packets.IsEffectivelyVisible)
                    {
                        _packets.ScrollIntoView(row, null);
                    }

                    _newest = null;
                },
                DispatcherPriority.Background);
        }
    }
}
