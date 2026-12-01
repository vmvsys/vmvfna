namespace FieldNetworkAssistant.Core.Scanning;

public enum PortProtocol
{
    Tcp,
    Udp,
}

/// <summary>A port and the service customarily found on it.</summary>
public sealed record KnownPort(int Port, PortProtocol Protocol, string Service);

/// <summary>
/// Ports met in field networks: general services, network equipment, video surveillance, telephony, access control,
/// printing, servers, building and industrial automation. The assignments are those of IANA and the customary ones of
/// manufacturers. A name is a hint, not an identification: any program may listen on any port.
/// </summary>
public static class PortCatalog
{
    public static readonly IReadOnlyList<KnownPort> All =
    [
        // General services
        .. Tcp((21, "FTP"), (22, "SSH"), (23, "Telnet"), (25, "SMTP"), (53, "DNS"), (80, "HTTP"), (81, "HTTP (alternate)"),
            (88, "Kerberos"), (110, "POP3"), (111, "ONC RPC"), (119, "NNTP"), (143, "IMAP"), (179, "BGP"), (389, "LDAP"),
            (443, "HTTPS"), (465, "SMTP over TLS"), (514, "Remote shell / syslog"), (587, "SMTP submission"), (636, "LDAP over TLS"),
            (873, "rsync"), (990, "FTP over TLS"), (993, "IMAP over TLS"), (995, "POP3 over TLS"), (1080, "SOCKS"),
            (2222, "SSH (alternate)"), (2323, "Telnet (alternate)"), (3128, "HTTP proxy"), (8000, "HTTP / camera SDK (Hikvision)"),
            (8008, "HTTP (alternate)"), (8080, "HTTP proxy / alternate (UniFi inform)"), (8081, "HTTP (alternate)"),
            (8443, "HTTPS (alternate, UniFi controller)"), (8888, "HTTP (alternate)")),
        .. Udp((53, "DNS"), (67, "DHCP server"), (68, "DHCP client"), (69, "TFTP"), (123, "NTP"), (161, "SNMP"),
            (162, "SNMP traps"), (514, "Syslog"), (520, "RIP")),

        // Windows, servers, storage, virtualization, databases, remote access
        .. Tcp((135, "MS RPC"), (139, "NetBIOS session"), (445, "SMB"), (548, "AFP (Apple file sharing)"), (902, "VMware ESXi"),
            (1433, "Microsoft SQL Server"), (1521, "Oracle database"), (2049, "NFS"), (3260, "iSCSI"), (3306, "MySQL / MariaDB"),
            (3389, "Remote Desktop"), (5000, "HTTP / SDK (Synology DSM)"), (5001, "HTTPS (Synology DSM)"), (5432, "PostgreSQL"),
            (5555, "Android debug bridge"), (5900, "VNC"), (5985, "Windows Remote Management"), (5986, "Windows Remote Management over TLS"),
            (6379, "Redis"), (8006, "Proxmox VE"), (9090, "HTTP management"), (9443, "HTTPS management"), (10000, "Webmin / management"),
            (27017, "MongoDB")),
        .. Udp((88, "Kerberos"), (111, "ONC RPC"), (137, "NetBIOS name service"), (138, "NetBIOS datagrams"), (389, "LDAP (connectionless)"),
            (623, "IPMI (server management)"), (1434, "SQL Server Browser"), (2049, "NFS"), (3389, "Remote Desktop")),

        // VPN
        .. Tcp((1194, "OpenVPN"), (1723, "PPTP")),
        .. Udp((500, "IKE (IPsec VPN)"), (1194, "OpenVPN"), (1701, "L2TP"), (4500, "IPsec NAT traversal"), (51820, "WireGuard")),

        // Network equipment and its management
        .. Tcp((49, "TACACS+"), (830, "NETCONF"), (2000, "Cisco SCCP / MikroTik bandwidth test"), (4786, "Cisco Smart Install"),
            (6789, "UniFi speed test"), (7547, "TR-069 (provider management)"), (8291, "MikroTik Winbox"), (8728, "MikroTik API"),
            (8729, "MikroTik API over TLS"), (8843, "UniFi guest portal over TLS"), (8880, "UniFi guest portal")),
        .. Udp((1812, "RADIUS authentication"), (1813, "RADIUS accounting"), (3478, "STUN (UniFi)"), (5678, "MikroTik neighbour discovery"),
            (10001, "Ubiquiti device discovery")),

        // Video surveillance
        .. Tcp((554, "RTSP"), (1935, "RTMP"), (4520, "Hanwha (Samsung) device"), (7660, "Hikvision ISUP"), (8200, "Hikvision HTTP service"),
            (8554, "RTSP (alternate)"), (9000, "Reolink media / HTTP"), (34567, "XMEye / Xiongmai DVR"), (34599, "XMEye mobile"),
            (37777, "Dahua DVR/NVR service")),
        .. Udp((37020, "Hikvision SADP discovery"), (37778, "Dahua data (UDP)"), (37810, "Dahua device discovery")),

        // Discovery protocols
        .. Udp((1900, "SSDP / UPnP"), (3702, "WS-Discovery (ONVIF)"), (5353, "mDNS"), (5355, "LLMNR")),

        // Telephony and intercoms
        .. Tcp((1720, "H.323"), (5038, "Asterisk manager"), (5060, "SIP"), (5061, "SIP over TLS")),
        .. Udp((2427, "MGCP"), (4569, "IAX2 (Asterisk)"), (5060, "SIP")),

        // Access control
        .. Tcp((4370, "ZKTeco access control terminal"), (51211, "Suprema BioStar device")),
        .. Udp((4370, "ZKTeco access control terminal")),

        // Printing
        .. Tcp((515, "LPD printing"), (631, "IPP printing"), (9100, "Raw printing")),
        .. Udp((631, "IPP discovery")),

        // Building and industrial automation, Internet of things
        .. Tcp((102, "Siemens S7"), (502, "Modbus TCP"), (1883, "MQTT"), (1911, "Niagara Fox"), (4840, "OPC UA"), (8883, "MQTT over TLS"),
            (20000, "DNP3"), (41794, "Crestron control"), (41795, "Crestron terminal"), (44818, "EtherNet/IP")),
        .. Udp((2222, "EtherNet/IP I/O"), (3671, "KNXnet/IP"), (5683, "CoAP"), (9600, "Omron FINS"), (44818, "EtherNet/IP"), (47808, "BACnet/IP")),
    ];

    private static readonly Dictionary<(int, PortProtocol), string> Names = All.ToDictionary(p => (p.Port, p.Protocol), p => p.Service);

    /// <summary>The service customarily found on a port, or null.</summary>
    public static string? UsualService(int port, PortProtocol protocol = PortProtocol.Tcp) => Names.GetValueOrDefault((port, protocol));

    public static IReadOnlyList<int> Ports(PortProtocol protocol) => [.. All.Where(p => p.Protocol == protocol).Select(p => p.Port).Order()];

    private static IEnumerable<KnownPort> Tcp(params (int Port, string Service)[] ports) =>
        ports.Select(p => new KnownPort(p.Port, PortProtocol.Tcp, p.Service));

    private static IEnumerable<KnownPort> Udp(params (int Port, string Service)[] ports) =>
        ports.Select(p => new KnownPort(p.Port, PortProtocol.Udp, p.Service));
}
