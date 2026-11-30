using CommunityToolkit.Mvvm.ComponentModel;

namespace FieldNetworkAssistant.App.ViewModels;

/// <summary>One part of a page that shows its own messages.</summary>
public abstract partial class PanelViewModel : ObservableObject
{
    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    private bool _isError;

    /// <summary>Re-reads every text after the language changed.</summary>
    public virtual void Relocalize() => Fail(null);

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
}
