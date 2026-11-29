using System.Runtime.InteropServices;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Wireless;

namespace FieldNetworkAssistant.Windows.Wireless;

/// <summary>
/// Scanning, connecting, disconnecting and saved profiles with the Native Wifi API. Each call opens its own handle
/// and closes it again, so that nothing keeps listening between the requests of the user. Profile descriptions may
/// hold passwords and are therefore never written to the log. No request waits for Windows forever: a function that
/// does not return is given up, and the user gets a message.
/// </summary>
public sealed class WindowsWirelessScanner(IAppLog? log = null) : IWirelessScanner
{
    private const int ErrorAccessDenied = 5;
    private const int ErrorServiceNotActive = 1062;
    private const int BssTypeInfrastructure = 1;
    private const int BssTypeAny = 3;
    private const int ModeProfile = 0;
    private const uint AcmScanComplete = 7;
    private const uint AcmScanFail = 8;
    private const uint AcmConnectionComplete = 10;
    private const uint AcmConnectionAttemptFail = 11;
    private const int MaxListBytes = 8 * 1024 * 1024;
    private const int ErrorAlreadyExists = 183;
    private const int ErrorBadProfile = 1206;
    private const int ErrorNotFound = 1168;
    private const uint ProfileFlagUser = 2;
    private const uint ProfileFlagPlaintextKey = 4;
    private const int MaxProfileChars = 256 * 1024;

    /// <summary>Offset of the reason code in WLAN_CONNECTION_NOTIFICATION_DATA.</summary>
    private const int ReasonOffset = 560;

    // Windows requires drivers to finish a scan within four seconds.
    private static readonly TimeSpan ScanLimit = TimeSpan.FromSeconds(4.5);
    private static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(15);

    private readonly IAppLog _log = log ?? NullLog.Instance;

    /// <summary>Names each step before it is taken; for finding a call of Windows that does not return.</summary>
    public Action<string>? Trace { get; set; }

    private static string NoAnswer => L.T("Windows did not answer in time. The Wi-Fi service or the driver may be stuck.");

    public Task<WifiScanResult> ScanAsync(string adapterId, CancellationToken cancellationToken = default) =>
        Bounded(
            () => Scan(adapterId, cancellationToken),
            ScanLimit + AnswerLimit,
            () => new WifiScanResult { AdapterId = adapterId, Time = DateTimeOffset.Now, Problem = NoAnswer },
            cancellationToken);

    public Task<string?> ConnectAsync(string adapterId, string profileName, CancellationToken cancellationToken = default) =>
        Bounded(() => Connect(adapterId, profileName, cancellationToken), ConnectLimit + AnswerLimit, () => NoAnswer, cancellationToken);

    public Task<string?> DisconnectAsync(string adapterId, CancellationToken cancellationToken = default) =>
        Bounded<string?>(
            () =>
            {
                using var session = Session.Open(adapterId);
                if (session.Problem is { } problem)
                {
                    return problem;
                }

                var id = session.Id;
                var status = WlanNative.WlanDisconnect(session.Handle, in id, IntPtr.Zero);
                if (status == 0)
                {
                    _log.Info("Wi-Fi disconnected on request");
                    return null;
                }

                return Refused(status);
            },
            AnswerLimit,
            () => NoAnswer,
            cancellationToken);

    public Task<WifiProfileList> ListProfilesAsync(string adapterId, CancellationToken cancellationToken = default) =>
        Bounded(() => ListProfiles(adapterId, cancellationToken), AnswerLimit, () => new WifiProfileList([], NoAnswer), cancellationToken);

    public Task<WifiProfileRead> ReadProfileAsync(string adapterId, string name, bool withKey, CancellationToken cancellationToken = default) =>
        Bounded(
            () =>
            {
                using var session = Session.Open(adapterId);
                return session.Problem is { } problem
                    ? new WifiProfileRead(new(WifiProfileStatus.Failed, problem))
                    : Read(session, name, withKey);
            },
            AnswerLimit,
            () => new WifiProfileRead(new(WifiProfileStatus.Failed, NoAnswer)),
            cancellationToken);

    public Task<WifiProfileResult> SaveProfileAsync(string adapterId, string xml, WifiProfileScope scope, bool overwrite, CancellationToken cancellationToken = default) =>
        Bounded(
            () =>
            {
                if (scope == WifiProfileScope.GroupPolicy)
                {
                    return new WifiProfileResult(WifiProfileStatus.AccessDenied, L.T("This profile is set by your organisation and cannot be changed."));
                }

                using var session = Session.Open(adapterId);
                if (session.Problem is { } problem)
                {
                    return new WifiProfileResult(WifiProfileStatus.Failed, problem);
                }

                var id = session.Id;
                var flags = scope == WifiProfileScope.CurrentUser ? ProfileFlagUser : 0;
                var status = WlanNative.WlanSetProfile(session.Handle, in id, flags, xml, null, overwrite ? 1 : 0, IntPtr.Zero, out var reason);
                if (status == 0)
                {
                    _log.Info("A Wi-Fi profile was saved on request");
                    return WifiProfileResult.Done;
                }

                _log.Warn("Windows did not save a Wi-Fi profile", ("error", status), ("reason", reason));
                return status == ErrorBadProfile
                    ? new(WifiProfileStatus.Failed, L.F("Windows did not accept the profile: {0}", ReasonText(reason)))
                    : Failure(status);
            },
            AnswerLimit,
            () => new WifiProfileResult(WifiProfileStatus.Failed, NoAnswer),
            cancellationToken);

    public Task<WifiProfileResult> DeleteProfileAsync(string adapterId, string name, CancellationToken cancellationToken = default) =>
        Bounded(
            () =>
            {
                using var session = Session.Open(adapterId);
                if (session.Problem is { } problem)
                {
                    return new WifiProfileResult(WifiProfileStatus.Failed, problem);
                }

                var id = session.Id;
                var status = WlanNative.WlanDeleteProfile(session.Handle, in id, name, IntPtr.Zero);
                if (status == 0)
                {
                    _log.Info("A Wi-Fi profile was removed on request");
                    return WifiProfileResult.Done;
                }

                return Failure(status);
            },
            AnswerLimit,
            () => new WifiProfileResult(WifiProfileStatus.Failed, NoAnswer),
            cancellationToken);

    /// <summary>
    /// Runs calls of Windows on another thread and stops waiting after a limit, or at once when cancelled. A call
    /// that never returns keeps its thread, but not the user.
    /// </summary>
    private async Task<T> Bounded<T>(Func<T> work, TimeSpan limit, Func<T> late, CancellationToken cancellationToken)
    {
        try
        {
            return await Task.Run(work, cancellationToken).WaitAsync(limit, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _log.Warn("A Wi-Fi function of Windows did not return in time");
            return late();
        }
    }

    private WifiProfileList ListProfiles(string adapterId, CancellationToken cancellationToken)
    {
        using var session = Session.Open(adapterId);
        if (session.Problem is { } problem)
        {
            return new([], problem);
        }

        var id = session.Id;
        var status = WlanNative.WlanGetProfileList(session.Handle, in id, IntPtr.Zero, out var pointer);
        if (status != 0)
        {
            return new([], L.F("Windows did not return the saved networks (error {0}).", status));
        }

        try
        {
            var count = Math.Clamp(Marshal.ReadInt32(pointer), 0, 4096);
            var names = WlanData.ParseProfileList(Copy(pointer, 8 + (count * WlanData.ProfileEntrySize)));
            var profiles = new List<WifiProfile>(names.Count);
            foreach (var (name, scope) in names)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Without the key; a profile whose description cannot be read is still listed.
                var read = Read(session, name, withKey: false);
                var details = read.Xml is null ? null : WifiProfileXml.Parse(read.Xml);
                profiles.Add(new WifiProfile(name, scope, details?.Ssid, details?.Security, details?.AutoConnect));
            }

            return new(profiles);
        }
        catch (InvalidDataException ex)
        {
            _log.Error("The saved Wi-Fi profiles could not be decoded", ex);
            return new([], L.T("The wireless driver returned data that could not be read."));
        }
        finally
        {
            WlanNative.WlanFreeMemory(pointer);
        }
    }

    private static WifiProfileRead Read(Session session, string name, bool withKey)
    {
        var id = session.Id;
        var flags = withKey ? ProfileFlagPlaintextKey : 0;
        var status = WlanNative.WlanGetProfile(session.Handle, in id, name, IntPtr.Zero, out var pointer, ref flags, out _);
        if (status != 0)
        {
            return new(Failure(status));
        }

        try
        {
            var length = 0;
            while (length < MaxProfileChars && Marshal.ReadInt16(pointer, length * 2) != 0)
            {
                length++;
            }

            return new(WifiProfileResult.Done, Marshal.PtrToStringUni(pointer, length), WlanData.ProfileScope(flags));
        }
        finally
        {
            WlanNative.WlanFreeMemory(pointer);
        }
    }

    private static WifiProfileResult Failure(int status) => status switch
    {
        ErrorAccessDenied => new(WifiProfileStatus.AccessDenied, L.T("Windows did not allow this. Check Location access and the permissions of your account.")),
        ErrorAlreadyExists => new(WifiProfileStatus.AlreadyExists, L.T("A saved profile with this name exists.")),
        ErrorNotFound => new(WifiProfileStatus.NotFound, L.T("Windows has no saved profile with this name.")),
        _ => new(WifiProfileStatus.Failed, L.F("Windows refused the request (error {0}).", status)),
    };

    private static string ReasonText(uint reason)
    {
        var text = new char[512];
        var described = WlanNative.WlanReasonCodeToString(reason, (uint)text.Length, text, IntPtr.Zero) == 0
            ? new string(text).TrimEnd('\0').Trim()
            : string.Empty;
        return described.Length > 0 ? described : L.F("reason code {0}", reason);
    }

    private WifiScanResult Scan(string adapterId, CancellationToken cancellationToken)
    {
        var result = new WifiScanResult { AdapterId = adapterId, Time = DateTimeOffset.Now };
        Trace?.Invoke("open");
        using var session = Session.Open(adapterId);
        if (session.Problem is { } problem)
        {
            return result with { Problem = problem };
        }

        try
        {
            var id = session.Id;
            using var done = new ManualResetEventSlim();
            var completed = false;
            Trace?.Invoke("register");
            session.Listen(notification =>
            {
                if (notification.Code is AcmScanComplete or AcmScanFail)
                {
                    completed = notification.Code == AcmScanComplete;
                    done.Set();
                }
            });

            Trace?.Invoke("WlanScan");
            var status = WlanNative.WlanScan(session.Handle, in id, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            Trace?.Invoke($"WlanScan returned {status}");
            if (status == ErrorAccessDenied)
            {
                return result with { LocationDenied = true };
            }

            // A refused scan (for example while the adapter is busy) still leaves the list Windows already has.
            if (status == 0)
            {
                done.Wait(ScanLimit, cancellationToken);
            }
            else
            {
                _log.Warn("The Wi-Fi scan was not started", ("error", status));
            }

            Trace?.Invoke("unregister");
            session.StopListening();

            Trace?.Invoke("WlanGetNetworkBssList");
            status = WlanNative.WlanGetNetworkBssList(session.Handle, in id, IntPtr.Zero, BssTypeAny, 0, IntPtr.Zero, out var bssList);
            Trace?.Invoke($"WlanGetNetworkBssList returned {status}");
            if (status == ErrorAccessDenied)
            {
                return result with { LocationDenied = true };
            }

            if (status != 0)
            {
                return result with { Problem = L.F("Windows did not return the list of networks (error {0}).", status) };
            }

            byte[] data;
            try
            {
                data = Copy(bssList, Math.Clamp(Marshal.ReadInt32(bssList), 8, MaxListBytes));
            }
            finally
            {
                WlanNative.WlanFreeMemory(bssList);
            }

            result = result with
            {
                Time = DateTimeOffset.Now,
                IsFresh = completed,
                AccessPoints = WlanData.ParseAccessPoints(data),
            };

            // Both of the following only add to the list, so the scan succeeds without them.
            if (WlanNative.WlanGetAvailableNetworkList(session.Handle, in id, 0, IntPtr.Zero, out var networks) == 0)
            {
                try
                {
                    var count = Math.Clamp(Marshal.ReadInt32(networks), 0, 4096);
                    result = result with { Networks = WlanData.ParseNetworks(Copy(networks, 8 + (count * WlanData.NetworkEntrySize))) };
                }
                finally
                {
                    WlanNative.WlanFreeMemory(networks);
                }
            }

            if (WlanNative.WlanQueryInterface(session.Handle, in id, WlanNative.OpcodeCurrentConnection, IntPtr.Zero, out var size, out var current, IntPtr.Zero) == 0)
            {
                try
                {
                    var connection = WlanData.ParseConnection(Copy(current, (int)Math.Min(size, 64 * 1024)));
                    if (connection.State == WirelessState.Connected && !connection.Bssid.IsZero)
                    {
                        result = result with { ConnectedBssid = connection.Bssid };
                    }
                }
                finally
                {
                    WlanNative.WlanFreeMemory(current);
                }
            }

            return result;
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
        {
            _log.Error("Wi-Fi scan data from the driver could not be decoded", ex);
            return result with { Problem = L.T("The wireless driver returned data that could not be read.") };
        }
    }

    private string? Connect(string adapterId, string profileName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(profileName) || profileName.Length > 255)
        {
            return L.T("There is no saved profile for this network.");
        }

        using var session = Session.Open(adapterId);
        if (session.Problem is { } problem)
        {
            return problem;
        }

        var id = session.Id;
        using var done = new ManualResetEventSlim();
        uint? reason = null;
        session.Listen(notification =>
        {
            if (notification.Code is AcmConnectionComplete or AcmConnectionAttemptFail
                && notification.DataSize >= ReasonOffset + 4 && notification.Data != IntPtr.Zero)
            {
                var code = (uint)Marshal.ReadInt32(notification.Data, ReasonOffset);
                reason = code;

                // A failed attempt may be followed by another one; completion is final.
                if (notification.Code == AcmConnectionComplete)
                {
                    done.Set();
                }
            }
        });

        var parameters = new WlanNative.ConnectionParameters
        {
            ConnectionMode = ModeProfile,
            Profile = profileName,
            BssType = BssTypeInfrastructure,
        };
        var status = WlanNative.WlanConnect(session.Handle, in id, in parameters, IntPtr.Zero);
        if (status != 0)
        {
            session.StopListening();
            return Refused(status);
        }

        var finished = done.Wait(ConnectLimit, cancellationToken);
        session.StopListening();
        if (reason == 0)
        {
            _log.Info("Wi-Fi connected on request");
            return null;
        }

        if (reason is { } failure)
        {
            return L.F("Windows could not connect: {0}", ReasonText(failure));
        }

        return finished ? null : L.T("Windows did not confirm the connection in time. Check the connection state.");
    }

    private static string Refused(int status) => status == ErrorAccessDenied
        ? L.T("Windows did not allow this. Check Location access and the permissions of your account.")
        : L.F("Windows refused the request (error {0}).", status);

    private static byte[] Copy(IntPtr pointer, int length)
    {
        var data = new byte[length];
        Marshal.Copy(pointer, data, 0, length);
        return data;
    }

    private sealed class Session : IDisposable
    {
        private WlanNative.NotificationCallback? _callback;

        public IntPtr Handle { get; private set; }

        public Guid Id { get; private init; }

        public string? Problem { get; private init; }

        public static Session Open(string adapterId)
        {
            if (!Guid.TryParse(adapterId, out var id))
            {
                return new Session { Problem = L.T("Windows provides no Wi-Fi information for this adapter (the driver may not support it).") };
            }

            try
            {
                var status = WlanNative.WlanOpenHandle(WlanNative.ClientVersion, IntPtr.Zero, out _, out var handle);
                return status == 0
                    ? new Session { Handle = handle, Id = id }
                    : new Session
                    {
                        Problem = status == ErrorServiceNotActive
                            ? L.T("The WLAN AutoConfig service is not running, so Windows provides no Wi-Fi information.")
                            : L.F("Windows did not open the Wi-Fi interface (error {0}).", status),
                    };
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return new Session { Problem = L.T("The Windows Wireless LAN component is not installed on this system.") };
            }
        }

        /// <summary>Calls back, on a thread of Windows, for the connection manager notifications of this adapter.</summary>
        public void Listen(Action<WlanNative.Notification> received)
        {
            var wanted = Id;

            // Held in a field so that the delegate outlives the native registration.
            _callback = (data, _) =>
            {
                var notification = Marshal.PtrToStructure<WlanNative.Notification>(data);
                if (notification.Source == WlanNative.SourceAcm && notification.InterfaceId == wanted)
                {
                    received(notification);
                }
            };
            WlanNative.WlanRegisterNotification(Handle, WlanNative.SourceAcm, 0, _callback, IntPtr.Zero, IntPtr.Zero, out _);
        }

        /// <summary>Returns only when no callback is running.</summary>
        public void StopListening()
        {
            if (_callback is not null)
            {
                WlanNative.WlanRegisterNotification(Handle, WlanNative.SourceNone, 0, null, IntPtr.Zero, IntPtr.Zero, out _);
                GC.KeepAlive(_callback);
                _callback = null;
            }
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero)
            {
                StopListening();
                WlanNative.WlanCloseHandle(Handle, IntPtr.Zero);
                Handle = IntPtr.Zero;
            }
        }
    }
}
