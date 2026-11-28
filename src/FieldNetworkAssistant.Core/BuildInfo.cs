using System.Reflection;

namespace FieldNetworkAssistant.Core;

/// <summary>Product version and build number (DDMMYYHHmm) stamped in at build time.</summary>
public static class BuildInfo
{
    public const string DevelopmentBuild = "dev";

    private static readonly string Informational =
        typeof(BuildInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? string.Empty;

    public static string Version => Informational.Split('+')[0];

    public static string Number => Informational.Split('+') is [_, var build] ? build : DevelopmentBuild;

    public static string Display => $"{Version} (build {Number})";
}
