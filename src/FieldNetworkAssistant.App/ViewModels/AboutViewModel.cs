using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core;
using FieldNetworkAssistant.Core.Localization;

namespace FieldNetworkAssistant.App.ViewModels;

/// <summary>Which program this is, who publishes it and what it is built with.</summary>
public sealed partial class AboutViewModel : PageViewModel
{
    private readonly AppServices _services;
    private readonly IUserInterface _ui;

    [ObservableProperty]
    private IReadOnlyList<Field> _facts = [];

    public AboutViewModel(AppServices services, IUserInterface ui)
    {
        _services = services;
        _ui = ui;
        Show();
    }

    public override string Title => L.T("About");

    public override string Icon => "M12,2A10,10 0 1,0 12.01,2Z M11,10H13V17H11Z M11,7H13V9H11Z";

    public string ProductTitle => BuildInfo.Title;

    public string Website => BuildInfo.Website;

    public string Contact => BuildInfo.Contact;

    public string Components => string.Join(Environment.NewLine,
        "Avalonia, Avalonia DataGrid - MIT",
        "CommunityToolkit.Mvvm - MIT",
        ".NET - MIT",
        "PDFsharp, MigraDoc - MIT",
        "Noto Sans - SIL Open Font License 1.1",
        "IEEE MA-L, MA-M, MA-S, IAB registries");

    public override void Relocalize()
    {
        base.Relocalize();
        Show();
        OnPropertyChanged(nameof(Components));
    }

    private void Show() => Facts =
    [
        new(L.T("Product"), $"{BuildInfo.Title} ({BuildInfo.ProductName})"),
        new(L.T("Version"), BuildInfo.Version),
        new(L.T("Publisher, author and owner"), BuildInfo.Publisher),
        new(L.T("Data folder"), _services.DataDirectory),
    ];

    [RelayCommand]
    private void OpenWebsite() => Fail(_ui.Open(BuildInfo.Website));

    [RelayCommand]
    private void WriteMessage() => Fail(_ui.Open("mailto:" + BuildInfo.Contact));

    [RelayCommand]
    private void OpenData() => Fail(_ui.Open(_services.DataDirectory));
}
