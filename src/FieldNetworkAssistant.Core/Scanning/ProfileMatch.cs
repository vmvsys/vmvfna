namespace FieldNetworkAssistant.Core.Scanning;

/// <summary>
/// Which open ports make a device "match" a port profile. Discovery always uses ping and ARP; a profile only chooses
/// the ports to check, and the match singles out devices whose open ports are typical for the profile. It is a hint,
/// not an identification.
/// </summary>
public static class ProfileMatch
{
    // Web ports are checked by these profiles too, but nearly everything with a web page has them.
    private static readonly int[] Video = [554, 8000, 8554, 34567, 37777];
    private static readonly int[] NetworkEquipment = [22, 23, 53, 161];

    /// <summary>The ports among those checked that make a device match.</summary>
    public static IReadOnlyList<int> Ports(string profileId, IReadOnlyList<int> checkedPorts) => profileId switch
    {
        PortProfile.VideoId => checkedPorts.Intersect(Video).ToList(),
        PortProfile.NetworkId => checkedPorts.Intersect(NetworkEquipment).ToList(),
        _ => checkedPorts,
    };

    public static bool Matches(HostResult result, IReadOnlyCollection<int> matchPorts) =>
        matchPorts.Count > 0 && result.IsPresent && result.OpenPorts.Any(p => matchPorts.Contains(p.Port));
}
