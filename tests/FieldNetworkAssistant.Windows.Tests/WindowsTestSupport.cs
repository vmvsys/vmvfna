using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;

[assembly: SupportedOSPlatform("windows")]

// These tests share the network configuration of one machine.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace FieldNetworkAssistant.Windows.Tests;

internal static class Require
{
    public static void Windows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows.");

    /// <summary>Tests that change the network configuration run only when explicitly enabled (as administrator).</summary>
    public static void NetworkChanges()
    {
        Windows();
        Assert.SkipUnless(Environment.GetEnvironmentVariable("FNA_IT") == "1", "Set FNA_IT=1 (elevated, disposable test machine) to run.");
    }

    public static string Variable(string name)
    {
        NetworkChanges();
        var value = Environment.GetEnvironmentVariable(name);
        Assert.SkipUnless(!string.IsNullOrEmpty(value), $"{name} is not set; this environment is not available.");
        return value!;
    }
}

/// <summary>Windows' own tools, used as an independent witness for what the application reports and changes.</summary>
internal static class PowerShell
{
    public static string Run(string script)
    {
        var start = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", "$ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'; " + script })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(120_000), "PowerShell did not finish.");
        Assert.True(process.ExitCode == 0, $"PowerShell failed: {error.Result}\nScript: {script}");
        return output.Trim();
    }

    public static List<string> Lines(string script) =>
        Run(script).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}

/// <summary>Everything about an interface that adding a secondary address must not change.</summary>
internal sealed record WitnessState(string Dhcp, string Addresses, string Gateways, string Dns, string RegistryDhcp, string RegistryStaticAddress, string Metric, string OtherInterfaces)
{
    public static WitnessState Read(AdapterSnapshot adapter, params Ipv4Address[] ignore)
    {
        var i = adapter.Index;
        var excluded = string.Join(',', ignore.Select(a => $"'{a}'").DefaultIfEmpty("''"));
        var key = $@"HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{adapter.Id}";
        return new WitnessState(
            PowerShell.Run($"(Get-NetIPInterface -InterfaceIndex {i} -AddressFamily IPv4).Dhcp.ToString()"),
            PowerShell.Run($"(Get-NetIPAddress -InterfaceIndex {i} -AddressFamily IPv4 | Where-Object {{ @({excluded}) -notcontains $_.IPAddress }} | Sort-Object IPAddress | ForEach-Object {{ \"$($_.IPAddress)/$($_.PrefixLength) $($_.PrefixOrigin)\" }}) -join '; '"),
            PowerShell.Run($"(Get-NetRoute -InterfaceIndex {i} -AddressFamily IPv4 | Where-Object DestinationPrefix -eq '0.0.0.0/0' | Sort-Object NextHop | ForEach-Object NextHop) -join ','"),
            PowerShell.Run($"(Get-DnsClientServerAddress -InterfaceIndex {i} -AddressFamily IPv4).ServerAddresses -join ','"),
            PowerShell.Run($"[string](Get-ItemProperty -Path '{key}').EnableDHCP"),
            PowerShell.Run($"[string]((Get-ItemProperty -Path '{key}').IPAddress -join ',')"),
            PowerShell.Run($"$x = Get-NetIPInterface -InterfaceIndex {i} -AddressFamily IPv4; \"$($x.InterfaceMetric) $($x.AutomaticMetric)\""),
            PowerShell.Run($"(Get-NetIPAddress -AddressFamily IPv4 | Where-Object InterfaceIndex -ne {i} | Sort-Object InterfaceIndex, IPAddress | ForEach-Object {{ \"$($_.InterfaceIndex):$($_.IPAddress)/$($_.PrefixLength)\" }}) -join '; '"));
    }
}

internal sealed class OutputLog(ITestOutputHelper output) : IAppLog
{
    public void Write(LogLevel level, string message, Exception? exception = null, params (string Key, object? Value)[] properties) =>
        output.WriteLine($"{level}: {message} {string.Join(' ', properties.Select(p => $"{p.Key}={p.Value}"))} {exception?.Message}");
}

internal sealed class TestStore : IOwnedAddressStore, IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("fna-it-").FullName;
    private readonly FileOwnedAddressStore _store;

    public TestStore() => _store = new FileOwnedAddressStore(Path.Combine(_directory, "owned.json"));

    public IReadOnlyList<OwnedAddress> Load() => _store.Load();

    public void Save(IReadOnlyList<OwnedAddress> addresses) => _store.Save(addresses);

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
