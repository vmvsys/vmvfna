using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using FieldNetworkAssistant.App.ViewModels;

namespace FieldNetworkAssistant.App.Views;

public sealed partial class ProfileNotesView : UserControl
{
    public ProfileNotesView()
    {
        AvaloniaXamlLoader.Load(this);
        FileDrop.Accept(this, files => (DataContext as ProfileNotesViewModel)?.Attach(files));
    }
}
