using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Windows;

/// <summary>
/// Switches an interface between DHCP and manual IPv4 settings with netsh, the command Windows itself documents for
/// this; the IP Helper API has no way to turn DHCP on. Every argument is built from parsed numbers and addresses,
/// never from free text, and netsh is started from the System32 folder without a shell.
/// </summary>
public sealed class WindowsIpConfigurator(IAppLog? log = null) : IIpConfigurator
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly IAppLog _log = log ?? NullLog.Instance;

    /// <summary>The commands for the wanted settings, in the order they are run.</summary>
    public static IReadOnlyList<IReadOnlyList<string>> Commands(AdapterSnapshot adapter, Ipv4Configuration configuration)
    {
        var name = string.Create(CultureInfo.InvariantCulture, $"name={adapter.Index}");
        IReadOnlyList<string> Netsh(params string[] rest) => ["interface", "ipv4", .. rest];

        if (configuration.Dhcp)
        {
            // netsh refuses to enable what is enabled; the DNS servers may still have been set by hand.
            return adapter.DhcpEnabled
                ? [Netsh("set", "dnsservers", name, "source=dhcp")]
                : [Netsh("set", "address", name, "source=dhcp"), Netsh("set", "dnsservers", name, "source=dhcp")];
        }

        var mask = new Ipv4Subnet(configuration.Address, configuration.PrefixLength).Mask;
        var commands = new List<IReadOnlyList<string>>
        {
            Netsh("set", "address", name, "source=static", $"address={configuration.Address}", $"mask={mask}", $"gateway={configuration.Gateway?.ToString() ?? "none"}"),
        };
        if (configuration.DnsServers.Count == 0)
        {
            commands.Add(Netsh("set", "dnsservers", name, "source=static", "address=none", "validate=no"));
        }

        for (var i = 0; i < configuration.DnsServers.Count; i++)
        {
            commands.Add(i == 0
                ? Netsh("set", "dnsservers", name, "source=static", $"address={configuration.DnsServers[0]}", "validate=no")
                : Netsh("add", "dnsservers", name, $"address={configuration.DnsServers[i]}", string.Create(CultureInfo.InvariantCulture, $"index={i + 1}"), "validate=no"));
        }

        return commands;
    }

    public async Task<(int Code, string Detail)> ApplyAsync(AdapterSnapshot adapter, Ipv4Configuration configuration, CancellationToken cancellationToken)
    {
        foreach (var command in Commands(adapter, configuration))
        {
            var (code, output) = await RunAsync(command, cancellationToken).ConfigureAwait(false);
            if (code != 0)
            {
                _log.Warn("netsh failed", ("command", string.Join(' ', command)), ("code", code), ("output", output));
                return (code, output);
            }
        }

        return (Win32Error.Success, string.Empty);
    }

    private static async Task<(int Code, string Output)> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "netsh.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = ConsoleEncoding(),
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("netsh could not be started.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Limit);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var errors = process.StandardError.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            var text = (await output.ConfigureAwait(false) + " " + await errors.ConfigureAwait(false)).Trim();
            return (process.ExitCode, text.Length > 400 ? text[..400] : text);
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            cancellationToken.ThrowIfCancellationRequested();
            return (1460 /* ERROR_TIMEOUT */, string.Empty);
        }
    }

    // netsh writes in the OEM code page of the system, so that its messages stay readable in any Windows language.
    private static Encoding ConsoleEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding((int)GetOEMCP());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or DllNotFoundException)
        {
            return Encoding.UTF8;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();
}
