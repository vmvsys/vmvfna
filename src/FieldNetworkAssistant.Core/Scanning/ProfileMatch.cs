namespace FieldNetworkAssistant.Core.Scanning;

/// <summary>
/// Which open ports make a device "match" a port profile. Discovery always uses ping and ARP; a profile only chooses
/// the ports to check, and the match singles out devices whose open ports are typical for the profile. It is a hint,
/// not an identification.
/// </summary>
public static class ProfileMatch
{
    // Web ports are checked by these profiles too, but nearly everything with a web page has them.
    private static readonly int[] Video = [554, 4520, 7660, 8000, 8200, 8554, 9000, 34567, 34599, 37777];
    private static readonly int[] NetworkEquipment = [22, 23, 53, 830, 4786, 8291, 8728, 8729];
    private static readonly int[] VideoUdp = [3702, 37020, 37778, 37810];
    private static readonly int[] NetworkEquipmentUdp = [161, 5678, 10001];

    /// <summary>The UDP ports among those checked that make a device match.</summary>
    public static IReadOnlyList<int> UdpPorts(string profileId, IReadOnlyList<int> checkedPorts) => profileId switch
    {
        PortProfile.VideoId => checkedPorts.Intersect(VideoUdp).ToList(),
        PortProfile.NetworkId => checkedPorts.Intersect(NetworkEquipmentUdp).ToList(),
        _ => checkedPorts,
    };

    /// <summary>The ports among those checked that make a device match.</summary>
    public static IReadOnlyList<int> Ports(string profileId, IReadOnlyList<int> checkedPorts) => profileId switch
    {
        PortProfile.VideoId => checkedPorts.Intersect(Video).ToList(),
        PortProfile.NetworkId => checkedPorts.Intersect(NetworkEquipment).ToList(),
        _ => checkedPorts,
    };

    public static bool Matches(HostResult result, IReadOnlyCollection<int> matchPorts, IReadOnlyCollection<int>? matchUdpPorts = null) =>
        result.IsPresent && (result.OpenPorts.Any(p => matchPorts.Contains(p.Port)) || result.OpenUdpPorts.Any(p => matchUdpPorts?.Contains(p.Port) == true));
}
