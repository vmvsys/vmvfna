using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;

namespace FieldNetworkAssistant.Windows;

/// <summary>
/// ICMP echo through IcmpSendEcho2Ex. Unlike System.Net.NetworkInformation.Ping it lets the probe be sent from the
/// selected adapter's address. Completion is event based, so waiting does not block threads.
/// </summary>
public sealed class WindowsPingService : IPingService, ITtlProbe
{
    private const int PayloadSize = 32;
    private const int ReplySize = 512;
    private const int NetworkUnreachable = 11002;
    private const int HostUnreachable = 11003;
    private const int RequestTimedOut = 11010;
    private const int TtlExpiredInTransit = 11013;

    public async Task<PingReply> PingAsync(Ipv4Address target, Ipv4Address? source, int timeoutMs, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The send owns its native buffers until Windows signals completion, even if the caller stops waiting.
        return await SendAsync(target, source, Math.Clamp(timeoutMs, 1, 60000)).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<HopReply> ProbeAsync(Ipv4Address target, Ipv4Address? source, int ttl, int timeoutMs, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var clock = Stopwatch.StartNew();
        var echo = await EchoAsync(target, source, Math.Clamp(timeoutMs, 1, 60000), (byte)Math.Clamp(ttl, 1, 255)).WaitAsync(cancellationToken).ConfigureAwait(false);
        var elapsed = clock.ElapsedMilliseconds;
        return echo.Status switch
        {
            0 => new HopReply(HopStatus.Destination, echo.Responder, echo.RoundTripMs),

            // Windows does not always fill in a time for replies from routers, so the elapsed time is used.
            TtlExpiredInTransit => new HopReply(HopStatus.Intermediate, echo.Responder, echo.RoundTripMs > 0 ? echo.RoundTripMs : elapsed),
            NetworkUnreachable or HostUnreachable => new HopReply(
                echo.Responder is null ? HopStatus.Error : HopStatus.Unreachable, echo.Responder, elapsed, Describe(echo.Status)),
            RequestTimedOut => new HopReply(HopStatus.TimedOut, null, 0),
            _ => new HopReply(HopStatus.Error, echo.Responder, 0, Describe(echo.Status)),
        };
    }

    private static async Task<PingReply> SendAsync(Ipv4Address target, Ipv4Address? source, int timeoutMs)
    {
        var echo = await EchoAsync(target, source, timeoutMs, ttl: null).ConfigureAwait(false);

        // A "destination unreachable" from a router also arrives as a reply, so success requires status 0 from the
        // target itself.
        return echo.Status == 0 && echo.Responder == target
            ? new PingReply(true, echo.RoundTripMs)
            : new PingReply(false, 0, Describe(echo.Status));
    }

    private readonly record struct Echo(int Status, Ipv4Address? Responder, long RoundTripMs);

    private static async Task<Echo> EchoAsync(Ipv4Address target, Ipv4Address? source, int timeoutMs, byte? ttl)
    {
        using var handle = Native.IcmpCreateFile();
        if (handle.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        using var completed = new ManualResetEvent(false);
        var request = Marshal.AllocHGlobal(PayloadSize);
        var reply = Marshal.AllocHGlobal(ReplySize);
        var options = ttl is null ? IntPtr.Zero : Marshal.AllocHGlobal(Marshal.SizeOf<Native.IpOptions>());
        try
        {
            for (var i = 0; i < PayloadSize; i++)
            {
                Marshal.WriteByte(request, i, (byte)('a' + (i % 23)));
            }

            for (var i = 0; i < ReplySize; i++)
            {
                Marshal.WriteByte(reply, i, 0);
            }

            if (ttl is { } hops)
            {
                Marshal.StructureToPtr(new Native.IpOptions { Ttl = hops }, options, fDeleteOld: false);
            }

            var count = Native.IcmpSendEcho2Ex(
                handle,
                completed.SafeWaitHandle,
                IntPtr.Zero,
                IntPtr.Zero,
                source is { } from ? Native.ToNative(from) : 0,
                Native.ToNative(target),
                request,
                PayloadSize,
                options,
                reply,
                ReplySize,
                (uint)timeoutMs);
            var error = Marshal.GetLastPInvokeError();
            if (count == 0)
            {
                if (error != Native.ErrorIoPending)
                {
                    return new Echo(error, null, 0);
                }

                await WaitAsync(completed).ConfigureAwait(false);
                count = Native.IcmpParseReplies(reply, ReplySize);
                error = Marshal.GetLastPInvokeError();
            }

            // ICMP_ECHO_REPLY: Address, Status, RoundTripTime.
            var address = Native.FromNative((uint)Marshal.ReadInt32(reply, 0));
            Ipv4Address? responder = address == Ipv4Address.Any ? null : address;
            if (count == 0)
            {
                return new Echo(error == 0 ? RequestTimedOut : error, error == TtlExpiredInTransit ? responder : null, 0);
            }

            return new Echo(Marshal.ReadInt32(reply, 4), responder, (uint)Marshal.ReadInt32(reply, 8));
        }
        finally
        {
            Marshal.FreeHGlobal(request);
            Marshal.FreeHGlobal(reply);
            if (options != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(options);
            }
        }
    }

    private static Task WaitAsync(WaitHandle handle)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = ThreadPool.RegisterWaitForSingleObject(
            handle, (_, _) => completion.TrySetResult(), null, Timeout.Infinite, executeOnlyOnce: true);
        return completion.Task.ContinueWith(_ => registration.Unregister(null), TaskScheduler.Default);
    }

    private static string Describe(int status) => status switch
    {
        NetworkUnreachable => "Network unreachable",
        HostUnreachable => "Host unreachable",
        RequestTimedOut => "Timed out",
        TtlExpiredInTransit => "TTL expired",
        0 => "Reply from another address",
        _ => $"ICMP error {status}",
    };
}
