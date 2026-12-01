# Field Network Assistant (VMVFNA)

English | [Русский](README.ru.md)

A Windows 11 tool (x64 and ARM64) for network engineers working on site. It keeps a chosen interface (Ethernet,
USB Ethernet or Wi-Fi) in several IPv4 subnets at once without switching DHCP off, finds and checks devices, reads
switches, draws the network, records packets and writes reports.

Publisher: **VMV Systems** - <https://vmvsys.net> - <max@vmvsys.net>

## What it does

| Area | Functions |
|---|---|
| Interfaces | additional IPv4 addresses with duplicate detection; DHCP or manual settings; DHCP inspector; route table; Wi-Fi scanner with channel advice, joining networks and managing saved profiles |
| Discovery | network scanner (ICMP, ARP, TCP and UDP ports) with loop mode; traceroute with delay graphs; ONVIF and UPnP discovery; device type estimate with its reasons |
| Cameras | RTSP check step by step, video arrival, documented paths of common manufacturers with their sources |
| Infrastructure | SNMP v1, v2c and v3 (GET, GETNEXT, GETBULK, walk); switch tables; switch port of a device with confidence and evidence; LLDP and CDP; PoE diagnostics; network topology |
| Packet capture | with the packet monitor built into Windows or with an installed Npcap; protocol view, filters, pcap and pcapng files |
| Site profiles | one profile per site, starting from an empty guest: settings, network setup and every tool's results, what changed since the last visit, notes with attachments, a file manager for configuration backups, backup and restore of everything |
| Documentation of a site | device list, monitoring, saved scans and their comparison, reports in PDF, HTML, CSV and JSON |

The user interface is in English and Russian and follows the Windows display language; it can be switched at any time.

Everything that reads switches and cameras is read-only. The program has no default passwords, tries none, and sends no
usage data anywhere.

## Install

Download the files of the latest release.

| Variant | File |
|---|---|
| Installer, x64 | `VMVFNA-Setup-<version>.exe` |
| Installer, ARM64 | `VMVFNA-Setup-<version>-arm64.exe` |
| Portable, x64 / ARM64 | `VMVFNA-Portable-<version>.zip` / `VMVFNA-Portable-<version>-arm64.zip` |

No separate .NET installation and no driver is needed. The version is the build time written as `DDMMYYHHmm`.
The files are not code-signed, so SmartScreen may warn ("More info" -> "Run anyway"). See
[installation and upgrade](docs/en/installation.md).

## Documentation

- [User guide](docs/en/user-guide.md)
- [Site profiles: guest, notes, files, changes, backup](docs/en/profiles.md)
- [Switches, port mapping, LLDP/CDP, topology, PoE](docs/en/infrastructure.md)
- [Ports the program knows, TCP and UDP](docs/en/ports.md)
- [SNMP](docs/en/snmp.md)
- [Packet capture](docs/en/packet-capture.md)
- [RTSP paths by manufacturer](docs/RTSP_VENDOR_PATHS.md)
- [Known limitations](docs/en/known-limitations.md)
- [Architecture](docs/en/architecture.md) | [Dependencies and licences](docs/en/dependencies.md) | [Builds and CI](docs/en/ci.md)
- [Test report](docs/TEST_REPORT.md) | [Hardware test checklist](docs/HARDWARE_TEST_CHECKLIST.md)

## Build from source

The .NET SDK named in [global.json](global.json) is required.

```bash
dotnet test tests/FieldNetworkAssistant.Core.Tests -c Release
dotnet test tests/FieldNetworkAssistant.App.Tests -c Release
```

On Windows, `scripts/package.ps1` builds the portable executable, the installer and the portable archive (Inno Setup 6
is needed for the installer). Details: [Builds and CI](docs/en/ci.md), [contributing](CONTRIBUTING.md).

## Security

Please report security problems privately; see [SECURITY.md](SECURITY.md).

## Licence

© 2026 VMV Systems. No licence for reuse is granted yet; see [licensing](docs/en/licensing.md). Third-party components
keep their own licences ([list](docs/en/dependencies.md)); their texts are delivered in `THIRD-PARTY-NOTICES.txt`.
