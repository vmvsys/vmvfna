using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Persistence;

namespace FieldNetworkAssistant.App.Services;

/// <summary>
/// Where the main window was: its size and position when not maximized, and whether it was maximized. Kept in its
/// own file, so that it belongs to this computer and not to a site profile.
/// </summary>
public sealed record WindowPlacement
{
    /// <summary>Position of the top left corner in screen pixels; null before the window was ever placed.</summary>
    public int? X { get; init; }

    public int? Y { get; init; }

    /// <summary>Size in device-independent units.</summary>
    public double Width { get; init; }

    public double Height { get; init; }

    public bool Maximized { get; init; }
}

public sealed class WindowPlacementStore
{
    private const string FileName = "window.json";

    private readonly JsonStore<WindowPlacement> _store;
    private readonly IAppLog _log;

    public WindowPlacementStore(string dataDirectory, IAppLog log)
    {
        _log = log;
        _store = new JsonStore<WindowPlacement>(Path.Combine(dataDirectory, FileName), () => new WindowPlacement(), log);
    }

    /// <summary>The saved placement, or null when there is none that can be used.</summary>
    public WindowPlacement? Load()
    {
        var placement = _store.Load();
        return double.IsFinite(placement.Width) && double.IsFinite(placement.Height) && placement is { Width: > 0, Height: > 0 } ? placement : null;
    }

    public void Save(WindowPlacement placement)
    {
        try
        {
            _store.Save(placement);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not worth bothering the user while the program closes.
            _log.Warn("The window position could not be saved", ("reason", ex.Message));
        }
    }
}
