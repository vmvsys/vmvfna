using System.ComponentModel;
using System.Runtime.InteropServices;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;

namespace FieldNetworkAssistant.Windows;

/// <summary>
/// ICMP echo through IcmpSendEcho2Ex. Unlike System.Net.NetworkInformation.Ping it lets the probe be sent from the
/// selected adapter's address. Completion is event based, so waiting does not block threads.
/// </summary>
public sealed class WindowsPingService : IPingService
{
    private const int PayloadSize = 32;
    private const int ReplySize = 512;

    public async Task<PingReply> PingAsync(Ipv4Address target, Ipv4Address? source, int timeoutMs, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The send owns its native buffers until Windows signals completion, even if the caller stops waiting.
        return await SendAsync(target, source, Math.Clamp(timeoutMs, 1, 60000)).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<PingReply> SendAsync(Ipv4Address target, Ipv4Address? source, int timeoutMs)
    {
        using var handle = Native.IcmpCreateFile();
        if (handle.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        using var completed = new ManualResetEvent(false);
        var request = Marshal.AllocHGlobal(PayloadSize);
        var reply = Marshal.AllocHGlobal(ReplySize);
        try
        {
            for (var i = 0; i < PayloadSize; i++)
            {
                Marshal.WriteByte(request, i, (byte)('a' + (i % 23)));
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
                IntPtr.Zero,
                reply,
                ReplySize,
                (uint)timeoutMs);
            var error = Marshal.GetLastPInvokeError();
            if (count == 0)
            {
                if (error != Native.ErrorIoPending)
                {
                    return new PingReply(false, 0, Describe(error));
                }

                await WaitAsync(completed).ConfigureAwait(false);
                count = Native.IcmpParseReplies(reply, ReplySize);
                error = Marshal.GetLastPInvokeError();
                if (count == 0)
                {
                    return new PingReply(false, 0, Describe(error));
                }
            }

            // ICMP_ECHO_REPLY: Address, Status, RoundTripTime. A "destination unreachable" from a router also arrives
            // here, so success requires status 0 from the target itself.
            var responder = Native.FromNative((uint)Marshal.ReadInt32(reply, 0));
            var status = Marshal.ReadInt32(reply, 4);
            var roundTrip = (uint)Marshal.ReadInt32(reply, 8);
            return status == 0 && responder == target
                ? new PingReply(true, roundTrip)
                : new PingReply(false, 0, Describe(status));
        }
        finally
        {
            Marshal.FreeHGlobal(request);
            Marshal.FreeHGlobal(reply);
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
        11002 => "Network unreachable",
        11003 => "Host unreachable",
        11010 => "Timed out",
        11013 => "TTL expired",
        0 => "Reply from another address",
        _ => $"ICMP error {status}",
    };
}
