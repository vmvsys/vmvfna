using System.Reflection;

namespace FieldNetworkAssistant.Core;

/// <summary>Product name and version. The version is the build time as DDMMYYHHmm.</summary>
public static class BuildInfo
{
    /// <summary>Used for the window title, data folders and every name registered with Windows.</summary>
    public const string ProductName = "VMVFNA";

    /// <summary>The name people read.</summary>
    public const string Title = "Field Network Assistant";

    /// <summary>Owner, author and publisher.</summary>
    public const string Publisher = "VMV Systems";

    public const string Website = "https://vmvsys.net";

    public const string Contact = "max@vmvsys.net";

    public const string DevelopmentBuild = "dev";

    public static string Version { get; } =
        typeof(BuildInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? DevelopmentBuild;

    public static string Display => $"{Title} ({ProductName}) {Version}";
}
