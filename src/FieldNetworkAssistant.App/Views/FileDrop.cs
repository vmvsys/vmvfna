using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;

namespace FieldNetworkAssistant.App.Views;

/// <summary>Lets files and folders be dragged from Explorer onto a control.</summary>
public static class FileDrop
{
    public static void Accept(Control target, Action<IReadOnlyList<string>> dropped)
    {
        DragDrop.SetAllowDrop(target, true);
        target.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        target.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            var paths = (e.DataTransfer.TryGetFiles() ?? [])
                .Select(f => f.TryGetLocalPath())
                .Where(p => p is not null)
                .Select(p => p!)
                .ToList();
            e.Handled = true;
            if (paths.Count > 0)
            {
                dropped(paths);
            }
        });
    }
}
