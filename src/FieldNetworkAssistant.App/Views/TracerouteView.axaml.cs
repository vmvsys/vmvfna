using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace FieldNetworkAssistant.App.Views;

public sealed partial class TracerouteView : UserControl
{
    /// <summary>Below this width of the hop table some columns give way to the graph.</summary>
    private const double CompactBelow = 780;

    public TracerouteView()
    {
        AvaloniaXamlLoader.Load(this);
        if (this.FindControl<ScrollViewer>("HopScroll") is { } table)
        {
            table.SizeChanged += (_, e) => Classes.Set("compact", e.NewSize.Width < CompactBelow);
        }
    }
}
