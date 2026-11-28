using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace FieldNetworkAssistant.App.Views;

public sealed partial class OnvifView : UserControl
{
    public OnvifView() => AvaloniaXamlLoader.Load(this);
}
