using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace FieldNetworkAssistant.App.ViewModels;

public abstract partial class PageViewModel : ObservableObject
{
    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    private bool _isError;

    public abstract string Title { get; }

    /// <summary>Icon geometry shown in the navigation pane.</summary>
    public abstract string Icon { get; }

    /// <summary>Re-reads every text after the language changed. Messages already shown are dismissed.</summary>
    public virtual void Relocalize()
    {
        Fail(null);
        OnPropertyChanged(nameof(Title));
    }

    /// <summary>Called when the page becomes the visible one.</summary>
    public virtual void Activate()
    {
    }

    protected void Info(string? message)
    {
        IsError = false;
        Message = message;
    }

    protected void Fail(string? message)
    {
        IsError = message is not null;
        Message = message;
    }

    /// <summary>Runs on the user interface thread.</summary>
    protected static void OnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }
}
