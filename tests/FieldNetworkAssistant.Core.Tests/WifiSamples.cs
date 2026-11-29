using System.Buffers.Binary;
using System.Text;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Wireless;

namespace FieldNetworkAssistant.Core.Tests;

/// <summary>Information elements and Windows structures as access points and drivers deliver them.</summary>
public static class WifiBytes
{
    public static byte[] Element(int id, params byte[] body) => [(byte)id, (byte)body.Length, .. body];

    public static byte[] Extension(int id, params byte[] body) => Element(255, [(byte)id, .. body]);

    public static byte[] Ssid(string name) => Element(0, Encoding.UTF8.GetBytes(name));

    public static byte[] HtCapabilities(int streams)
    {
        var body = new byte[26];
        body[0] = 0x6E;
        for (var i = 0; i < streams; i++)
        {
            body[3 + i] = 0xFF;
        }

        return Element(45, body);
    }

    /// <param name="offset">1: the second channel is above, 3: below, 0: 20 MHz only.</param>
    public static byte[] HtOperation(int primary, int offset)
    {
        var body = new byte[22];
        body[0] = (byte)primary;
        body[1] = (byte)(offset == 0 ? 0 : offset | 4);
        return Element(61, body);
    }

    private static byte[] Map(int streams)
    {
        var map = 0;
        for (var i = 0; i < 8; i++)
        {
            map |= (i < streams ? 2 : 3) << (i * 2);
        }

        return [(byte)map, (byte)(map >> 8)];
    }

    public static byte[] VhtCapabilities(int streams)
    {
        var body = new byte[12];
        Map(streams).CopyTo(body, 4);
        return Element(191, body);
    }

    public static byte[] VhtOperation(int mode, int first, int second) => Element(192, (byte)mode, (byte)first, (byte)second, 0, 0);

    public static byte[] HeCapabilities(int streams)
    {
        var body = new byte[21];
        Map(streams).CopyTo(body, 17);
        return Extension(35, body);
    }

    /// <summary>HE operation with the 6 GHz information. Width code: 0 = 20, 1 = 40, 2 = 80, 3 = 160 MHz.</summary>
    public static byte[] HeOperation6(int primary, int widthCode, int first, int second) =>
        Extension(36, [0, 0, 0x02, 1, 0xFC, 0xFF, (byte)primary, (byte)widthCode, (byte)first, (byte)second, 6]);

    /// <summary>EHT operation. Width code: 4 = 320 MHz.</summary>
    public static byte[] EhtOperation(int widthCode, int first, int second) =>
        Extension(106, [1, 0, 0, 0, 0, (byte)widthCode, (byte)first, (byte)second]);

    private static byte[] Suites(byte[] oui, int[] types) =>
        [(byte)types.Length, 0, .. types.SelectMany(t => new byte[] { oui[0], oui[1], oui[2], (byte)t })];

    public static byte[] Rsn(int[] akms, int[]? ciphers = null, int capabilities = 0)
    {
        byte[] oui = [0x00, 0x0F, 0xAC];
        return Element(48, [1, 0, .. oui, 4, .. Suites(oui, ciphers ?? [4]), .. Suites(oui, akms), (byte)capabilities, (byte)(capabilities >> 8)]);
    }

    public static byte[] Wpa(int[] akms)
    {
        byte[] oui = [0x00, 0x50, 0xF2];
        return Element(221, [.. oui, 1, 1, 0, .. oui, 2, .. Suites(oui, [2]), .. Suites(oui, akms)]);
    }

    public static byte[] Wps(bool locked, string manufacturer, string model)
    {
        static byte[] Attribute(int type, byte[] value) => [(byte)(type >> 8), (byte)type, (byte)(value.Length >> 8), (byte)value.Length, .. value];
        return Element(221, [
            0x00, 0x50, 0xF2, 4,
            .. Attribute(0x1044, [2]),
            .. Attribute(0x1057, [(byte)(locked ? 1 : 0)]),
            .. Attribute(0x1021, Encoding.UTF8.GetBytes(manufacturer)),
            .. Attribute(0x1023, Encoding.UTF8.GetBytes(model))]);
    }

    public static byte[] BssLoad(int stations, int busy) => Element(11, (byte)stations, (byte)(stations >> 8), (byte)busy, 0, 0);

    /// <summary>A WLAN_BSS_LIST with the elements after the entries, as Windows lays it out.</summary>
    public static byte[] BssList(params (string Ssid, string Bssid, int Rssi, int Mhz, int Capability, byte[] Elements)[] entries)
    {
        var fixedPart = 8 + (entries.Length * WlanData.BssEntrySize);
        var data = new byte[fixedPart + entries.Sum(e => e.Elements.Length)];
        BinaryPrimitives.WriteInt32LittleEndian(data, data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), entries.Length);
        var elements = fixedPart;
        for (var i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            var start = 8 + (i * WlanData.BssEntrySize);
            var item = data.AsSpan(start, WlanData.BssEntrySize);
            var name = Encoding.UTF8.GetBytes(e.Ssid);
            BinaryPrimitives.WriteInt32LittleEndian(item, name.Length);
            name.CopyTo(item[4..]);
            Convert.FromHexString(e.Bssid.Replace(":", string.Empty)).CopyTo(item[40..]);
            BinaryPrimitives.WriteInt32LittleEndian(item[48..], 1);
            BinaryPrimitives.WriteInt32LittleEndian(item[56..], e.Rssi);
            BinaryPrimitives.WriteInt32LittleEndian(item[60..], 70);
            BinaryPrimitives.WriteInt16LittleEndian(item[66..], 100);
            BinaryPrimitives.WriteUInt16LittleEndian(item[88..], (ushort)e.Capability);
            BinaryPrimitives.WriteInt32LittleEndian(item[92..], e.Mhz * 1000);
            int[] rates = [0x8002, 0x8004, 0x800B, 0x8016, 108];
            BinaryPrimitives.WriteInt32LittleEndian(item[96..], rates.Length);
            for (var r = 0; r < rates.Length; r++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(item[(100 + (r * 2))..], (ushort)rates[r]);
            }

            BinaryPrimitives.WriteInt32LittleEndian(item[352..], elements - start);
            BinaryPrimitives.WriteInt32LittleEndian(item[356..], e.Elements.Length);
            e.Elements.CopyTo(data, elements);
            elements += e.Elements.Length;
        }

        return data;
    }

    /// <summary>A WLAN_AVAILABLE_NETWORK_LIST.</summary>
    public static byte[] NetworkList(params (string Ssid, string Profile, uint Flags, int Quality)[] entries)
    {
        var data = new byte[8 + (entries.Length * WlanData.NetworkEntrySize)];
        BinaryPrimitives.WriteInt32LittleEndian(data, entries.Length);
        for (var i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            var item = data.AsSpan(8 + (i * WlanData.NetworkEntrySize), WlanData.NetworkEntrySize);
            Encoding.Unicode.GetBytes(e.Profile).CopyTo(item);
            var name = Encoding.UTF8.GetBytes(e.Ssid);
            BinaryPrimitives.WriteInt32LittleEndian(item[512..], name.Length);
            name.CopyTo(item[516..]);
            BinaryPrimitives.WriteInt32LittleEndian(item[556..], 1);
            BinaryPrimitives.WriteInt32LittleEndian(item[604..], e.Quality);
            BinaryPrimitives.WriteUInt32LittleEndian(item[620..], e.Flags);
        }

        return data;
    }

    /// <summary>A neighbourhood as it might be heard in an office, decoded from bytes like the real one.</summary>
    public static IReadOnlyList<WifiAccessPoint> Office() => WlanData.ParseAccessPoints(BssList(
        ("Site-Office", "00:11:22:33:44:01", -48, 5180, 0x11,
            [.. Ssid("Site-Office"), .. VhtCapabilities(2), .. HeCapabilities(2), .. VhtOperation(1, 42, 0), .. Rsn([2, 8], capabilities: 0x80), .. BssLoad(14, 90), .. Element(7, (byte)'U', (byte)'S', 32), .. Element(70, 1, 0, 0, 0, 0), .. Element(54, 1, 2, 3), .. Element(127, 0, 0, 8)]),
        ("Site-Office", "00:11:22:33:44:02", -63, 2437, 0x11,
            [.. Ssid("Site-Office"), .. Element(3, 6), .. HtCapabilities(2), .. HtOperation(6, 0), .. Rsn([2, 8], capabilities: 0x80)]),
        ("Neighbour with a very long network name", "A4:2B:B0:10:20:30", -71, 2412, 0x11,
            [.. Ssid("Neighbour with a very long network name"[..32]), .. HtCapabilities(3), .. HtOperation(1, 1), .. Rsn([2]), .. Wps(false, "Example Networks", "AX-9000")]),
        ("Guest", "00:11:22:33:44:03", -55, 2462, 0x01, [.. Ssid("Guest")]),
        ("", "DA:11:22:33:44:55", -80, 5745, 0x11, [.. Element(0, 0, 0, 0, 0), .. VhtCapabilities(1), .. VhtOperation(1, 155, 0), .. Rsn([1], capabilities: 0xC0)]),
        ("Lab 6E", "3C:EF:8C:AA:BB:CC", -66, 5975, 0x11,
            [.. Ssid("Lab 6E"), .. HeCapabilities(4), .. HeOperation6(5, 3, 7, 15), .. Rsn([8], [4, 9], 0xC0)])));

    public static IReadOnlyList<WifiNetwork> OfficeNetworks() => WlanData.ParseNetworks(NetworkList(
        ("Site-Office", "Site-Office", 3, 80),
        ("Guest", "Guest network", 2, 70),
        ("Lab 6E", "", 0, 50)));
}

/// <summary>Answers scans from a list, keeps saved profiles like Windows and remembers what was asked of it.</summary>
public sealed class FakeWifiScanner : IWirelessScanner
{
    private DateTimeOffset _time = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    public FakeWifiScanner()
    {
        Add("Site-Office", WifiJoinSecurity.Wpa3Transition, "office-secret-1", WifiProfileScope.AllUsers);
        Add("Guest network", WifiJoinSecurity.Open, null, WifiProfileScope.CurrentUser, ssid: "Guest");
        Add("Workshop router", WifiJoinSecurity.Wpa2Personal, "workshop pass 7", WifiProfileScope.CurrentUser);
        Administrator = new ElevatedStore(this);
    }

    public List<WifiAccessPoint> AccessPoints { get; } = [.. WifiBytes.Office()];

    public List<WifiNetwork> Networks { get; } = [.. WifiBytes.OfficeNetworks()];

    /// <summary>The profile store: the description with the key readable, and the scope.</summary>
    public Dictionary<string, (string Xml, WifiProfileScope Scope)> Saved { get; } = [];

    /// <summary>The same store as a process with administrator rights sees it.</summary>
    public IWifiProfileStore Administrator { get; }

    public MacAddress? Connected { get; set; } = MacAddress.Parse("00:11:22:33:44:01");

    public bool LocationDenied { get; set; }

    public string? Problem { get; set; }

    /// <summary>The message a connection attempt ends with; null for success.</summary>
    public string? ConnectProblem { get; set; }

    /// <summary>Windows refuses to change or delete profiles of all users without administrator rights.</summary>
    public bool ProtectAllUserProfiles { get; set; }

    public TimeSpan Delay { get; set; }

    public int Scans { get; private set; }

    public List<(string Action, string AdapterId, string Profile)> Actions { get; } = [];

    public void Add(string name, WifiJoinSecurity security, string? password, WifiProfileScope scope, string? ssid = null) =>
        Saved[name] = (WifiProfileXml.Build(new WifiJoin
        {
            Name = name,
            Ssid = System.Text.Encoding.UTF8.GetBytes(ssid ?? name),
            Security = security,
            Password = password,
        }), scope);

    public async Task<WifiScanResult> ScanAsync(string adapterId, CancellationToken cancellationToken = default)
    {
        await Task.Delay(Delay, cancellationToken);
        Scans++;
        _time = _time.AddSeconds(5);
        return new WifiScanResult
        {
            AdapterId = adapterId,
            Time = _time,
            LocationDenied = LocationDenied,
            Problem = Problem,
            AccessPoints = LocationDenied || Problem is not null ? [] : [.. AccessPoints],
            Networks = [.. Networks],
            ConnectedBssid = Connected,
        };
    }

    public Task<string?> ConnectAsync(string adapterId, string profileName, CancellationToken cancellationToken = default)
    {
        Actions.Add(("connect", adapterId, profileName));
        if (ConnectProblem is null)
        {
            var ssid = WifiProfileXml.Parse(Saved[profileName].Xml)!.Ssid;
            Connected = AccessPoints.FirstOrDefault(a => a.Ssid == ssid)?.Bssid ?? Connected;
            for (var i = 0; i < Networks.Count; i++)
            {
                Networks[i] = Networks[i] with { IsConnected = Networks[i].ProfileName == profileName };
            }
        }

        return Task.FromResult(ConnectProblem);
    }

    public Task<string?> DisconnectAsync(string adapterId, CancellationToken cancellationToken = default)
    {
        Actions.Add(("disconnect", adapterId, string.Empty));
        Connected = null;
        for (var i = 0; i < Networks.Count; i++)
        {
            Networks[i] = Networks[i] with { IsConnected = false };
        }

        return Task.FromResult<string?>(null);
    }

    public Task<WifiProfileList> ListProfilesAsync(string adapterId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Problem is { } problem
            ? new WifiProfileList([], problem)
            : new WifiProfileList(Saved.Select(p =>
            {
                var details = WifiProfileXml.Parse(p.Value.Xml)!;
                return new WifiProfile(p.Key, p.Value.Scope, details.Ssid, details.Security, details.AutoConnect);
            }).ToList()));

    public Task<WifiProfileRead> ReadProfileAsync(string adapterId, string name, bool withKey, CancellationToken cancellationToken = default)
    {
        Actions.Add((withKey ? "read-key" : "read", adapterId, name));
        return Task.FromResult(Read(name, withKey, administrator: false));
    }

    public Task<WifiProfileResult> SaveProfileAsync(string adapterId, string xml, WifiProfileScope scope, bool overwrite, CancellationToken cancellationToken = default)
    {
        var details = WifiProfileXml.Parse(xml)!;
        Actions.Add(("save", adapterId, details.Name));
        if (Saved.TryGetValue(details.Name, out var old))
        {
            if (!overwrite || old.Scope != scope)
            {
                return Task.FromResult(new WifiProfileResult(WifiProfileStatus.AlreadyExists));
            }

            if (ProtectAllUserProfiles && old.Scope == WifiProfileScope.AllUsers)
            {
                return Task.FromResult(new WifiProfileResult(WifiProfileStatus.AccessDenied));
            }
        }

        Saved[details.Name] = (xml, scope);
        var index = Networks.FindIndex(n => n.Ssid == details.Ssid);
        var entry = new WifiNetwork { Ssid = details.Ssid, ProfileName = details.Name };
        if (index < 0)
        {
            Networks.Add(entry);
        }
        else
        {
            Networks[index] = Networks[index] with { ProfileName = details.Name };
        }

        return Task.FromResult(WifiProfileResult.Done);
    }

    public Task<WifiProfileResult> DeleteProfileAsync(string adapterId, string name, CancellationToken cancellationToken = default)
    {
        Actions.Add(("delete", adapterId, name));
        return Task.FromResult(Delete(name, administrator: false));
    }

    private WifiProfileRead Read(string name, bool withKey, bool administrator)
    {
        if (!Saved.TryGetValue(name, out var profile))
        {
            return new(new(WifiProfileStatus.NotFound, "Windows has no saved profile with this name."));
        }

        // As Windows does: without the permission the call succeeds, but the key stays encrypted.
        var readable = withKey && (administrator || profile.Scope != WifiProfileScope.AllUsers);
        var xml = readable ? profile.Xml : System.Text.RegularExpressions.Regex.Replace(
            profile.Xml.Replace("<protected>false</protected>", "<protected>true</protected>"),
            "<keyMaterial>.*?</keyMaterial>",
            "<keyMaterial>01000000D08C9DDF</keyMaterial>");
        return new(WifiProfileResult.Done, xml, profile.Scope);
    }

    private WifiProfileResult Delete(string name, bool administrator)
    {
        if (!Saved.TryGetValue(name, out var profile))
        {
            return new(WifiProfileStatus.NotFound);
        }

        if (!administrator && ProtectAllUserProfiles && profile.Scope == WifiProfileScope.AllUsers)
        {
            return new(WifiProfileStatus.AccessDenied);
        }

        Saved.Remove(name);
        for (var i = 0; i < Networks.Count; i++)
        {
            if (Networks[i].ProfileName == name)
            {
                Networks[i] = Networks[i] with { ProfileName = null, IsConnected = false };
            }
        }

        return WifiProfileResult.Done;
    }

    private sealed class ElevatedStore(FakeWifiScanner owner) : IWifiProfileStore
    {
        public Task<WifiProfileRead> ReadProfileAsync(string adapterId, string name, bool withKey, CancellationToken cancellationToken = default)
        {
            owner.Actions.Add(("admin-read-key", adapterId, name));
            return Task.FromResult(owner.Read(name, withKey, administrator: true));
        }

        public Task<WifiProfileResult> DeleteProfileAsync(string adapterId, string name, CancellationToken cancellationToken = default)
        {
            owner.Actions.Add(("admin-delete", adapterId, name));
            return Task.FromResult(owner.Delete(name, administrator: true));
        }
    }
}
