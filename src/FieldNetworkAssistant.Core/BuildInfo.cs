using System.Reflection;

namespace FieldNetworkAssistant.Core;

/// <summary>Product name and version. The version is the build time as DDMMYYHHmm.</summary>
public static class BuildInfo
{
    /// <summary>Used for the window title, data folders and every name registered with Windows.</summary>
    public const string ProductName = "VMVFNA";

    public const string DevelopmentBuild = "dev";

    public static string Version { get; } =
        typeof(BuildInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? DevelopmentBuild;

    public static string Display => $"{ProductName} {Version}";
}
