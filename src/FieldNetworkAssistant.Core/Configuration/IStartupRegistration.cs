namespace FieldNetworkAssistant.Core.Configuration;

/// <summary>Optional start of the application when the user signs in.</summary>
public interface IStartupRegistration
{
    /// <summary>Returns an error message when the setting cannot be changed.</summary>
    string? Set(bool enabled);
}
