# Packet capture

[Russian](../ru/packet-capture.md)

Packets are recorded only after you press **Start capture** (or **Listen** for cable neighbours), only on the chosen
interface, within the limits you set, into a file on this computer. Nothing is uploaded, nothing runs in the
background, and captures are never added to reports. Captured traffic can contain passwords and personal data: capture
only networks you are allowed to examine.

## Methods

| | Built into Windows (pktmon) | Npcap |
|---|---|---|
| Installation | none, part of Windows 11 | installed by you from [npcap.com](https://npcap.com/) |
| Rights | administrator (elevated helper) | normal user, unless Npcap was installed "administrators only" |
| Live view | yes, within about a second; after the stop the complete file replaces it | yes |
| Filter | protocol, address, port, VLAN | the same fields or a libpcap filter expression, checked before the start |
| File | pcapng | pcap |
| Limits | duration; file size (oldest packets are overwritten when full) | duration, packet count, file size |
| Verification | tested on Windows Server 2025 in CI | interface calls tested with libpcap on macOS and Linux; **not tested with Npcap on Windows** |

The program prefers Npcap when it is installed, and you can choose either.

### Packet monitor of Windows

The elevated helper runs `pktmon.exe` from the system directory with values only (no command text from the interface),
for the one component that stands for the chosen adapter. It writes into `C:\ProgramData\VMVFNA\captures`, readable
only by administrators and you; the finished file is converted to pcapng, copied to your folder and removed from there.
If another tool is using the packet monitor, or has set packet monitor filters, the program refuses to start rather
than disturb it. Filters it adds itself are removed at the end. Capture stops at the time limit even if the program is
closed, and the helper stops it when it ends.

While it records, the helper also listens to the events of the packet monitor and passes the packets to the window, so
they appear as they arrive. **Scroll to new packets** keeps the newest in sight; selecting a packet switches it off.
Under heavy traffic the view may skip packets (the file does not), shows at most 9216 bytes of each and keeps the newest
20 000 rows. If Windows does not allow the view, the status line says so and packets appear after the stop.

### Npcap and its licence

Npcap is a separate product of the Nmap Project with its own
[licence](https://github.com/nmap/npcap/blob/master/LICENSE): the free edition may be installed on up to five
computers (unlimited when used only with Nmap, Wireshark or Microsoft Defender for Identity) and **may not be
redistributed**. For this reason it is not bundled, downloaded or installed by this program. If you need it on more
computers or want it delivered with the program, an OEM licence from its authors is required. The program loads it only
from `System32\Npcap`.

## Viewing

Open the captured file or any pcap/pcapng file. Recognised: Ethernet, VLAN tags, ARP, IPv4, IPv6, ICMP, ICMPv6, IGMP,
TCP, UDP, 802.11 data frames, DHCP, DNS/mDNS/LLMNR, RTSP, ONVIF and WS-Discovery, HTTP and SSDP first lines, SNMP version and request type
(never the community), LLDP, CDP. Passwords in addresses and headers are not shown in the decoded fields; the
hexadecimal view shows the raw bytes as recorded.

Display filter: words that must all match - a protocol (`dns`), an address (`10.0.0.20` or `ip=10.0.0.20`),
`port=554`, `mac=00:11:22:33:44:55`, `vlan=10`, or any text; `!` negates, for example `!arp`.

Up to 100 000 packets are loaded and 20 000 listed; use the filter for larger files, or a dedicated analyser.
