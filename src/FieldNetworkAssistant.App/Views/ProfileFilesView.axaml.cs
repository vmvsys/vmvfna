using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using FieldNetworkAssistant.App.ViewModels;

namespace FieldNetworkAssistant.App.Views;

public sealed partial class ProfileFilesView : UserControl
{
    public ProfileFilesView()
    {
        AvaloniaXamlLoader.Load(this);
        FileDrop.Accept(this, files => _ = (DataContext as ProfileFilesViewModel)?.AddAsync(files));
        this.FindControl<DataGrid>("Grid")!.DoubleTapped += OnDoubleTapped;
    }

    // Only a row opens something; a double click on a header sorts twice.
    private void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Control control && control.FindAncestorOfType<DataGridRow>(includeSelf: true) is not null)
        {
            (DataContext as ProfileFilesViewModel)?.OpenCommand.Execute(null);
        }
    }
}
