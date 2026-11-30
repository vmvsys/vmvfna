# Architecture

[Русский](../ru/architecture.md)

## Projects

| Project | Content | Depends on the OS |
|---|---|---|
| `FieldNetworkAssistant.Core` | models, address configuration, scanning, diagnostics, SNMP, switches, topology, packet capture, cameras, inventory, sites, storage, localization | no |
| `FieldNetworkAssistant.Windows` | IP Helper, ARP, ICMP, DHCP, routes, Wi-Fi, credential store, change notifications, elevated helper | Windows |
| `FieldNetworkAssistant.Reports` | PDF, HTML, CSV and JSON reports | no |
| `FieldNetworkAssistant.App` | Avalonia interface (MVVM), entry point, diagnostic modes | Windows (runs headless elsewhere in tests) |

Decisions are made in `Core` behind interfaces (`INetworkEnvironment`, `IUnicastAddressApi`, `IArpService`,
`IPingService`, `ITcpPortProbe`, `IAddressBroker`, `ICaptureBackend`), so they are tested on a simulated network
without administrator rights or real devices.

| Function | Where |
|---|---|
| Interface and address management | `Core/Net`, `Core/Configuration`, `Core/Broker`, `Windows` |
| Wi-Fi | `Core/Wireless`, `Windows/Wireless` |
| Scanner and scan loop | `Core/Scanning` |
| DHCP, routes, traceroute | `Core/Diagnostics`, `Windows` |
| ONVIF, RTSP and vendor paths, SSDP | `Core/Onvif`, `Core/Rtsp`, `data/rtsp-paths.json`, `Core/Ssdp` |
| SNMP and credential profiles | `Core/Snmp`, `data/snmp-mibs.json`, `Core/Sites/SnmpProfiles` |
| Switches, port mapping, LLDP/CDP, PoE | `Core/Infrastructure` |
| Topology | `Core/Topology`, `App/Views/TopologyCanvas` |
| Packet capture | `Core/Capture`, `Windows/WindowsPacketMonitor` |
| Inventory, device types | `Core/Inventory`, `Core/Fingerprinting` |
| Profiles, notes, files, results, backup, scan comparison | `Core/Sites` |
| Reports | `Reports` |
| Localization | `Core/Localization`, `App/Localization`, `Windows/WindowsLanguage` |

## Processes and rights

```
VMVFNA.exe (normal rights, asInvoker)
   |  interface, scanner, monitor, reading of the network configuration, SNMP, cameras
   |
   |  only for an operation that needs it: ShellExecute "runas" -> UAC prompt
   v
VMVFNA.exe --helper (administrator, no window)
   |  named pipe, one JSON object per line
   |  ping, add, remove, removeAll, owned, options, renewDhcp, setIpv4,
   |  readWifiKey, deleteWifiProfile, packetMonitor, cancel, shutdown
```

Administrator rights are needed only to add and remove addresses, renew a DHCP lease, switch between DHCP and manual
settings, read or delete a Wi-Fi profile saved for all users, and capture with the packet monitor of Windows.

The helper does not trust its caller: the pipe has a random name, `FirstPipeInstance` and an access list for the
starting user only; the process identifier and executable path of the parent are checked (and the server by the
client); every safety rule is enforced again inside the broker; the register of owned addresses in
`%ProgramData%\VMVFNA` is writable by administrators only; Windows libraries load only from System32.

## Interfaces and additional addresses

`AdapterSnapshot` describes an interface; its category (Ethernet, USB Ethernet, Wi-Fi, virtual, VPN, other) comes from
NDIS data, VPN recognition partly from the description. `AdapterPolicy` decides where addresses may be added and is
applied in the planner and again in the helper. `SourceChoice` picks the source address on the chosen interface.

Additional addresses use `CreateUnicastIpAddressEntry`: only the running network stack changes, DHCP stays enabled, no
gateway or DNS is set, and the address disappears after a restart. An address counts as owned only if adapter, address,
prefix and creation time match the register, which is written before the call. Candidates start at the preferred host
number; Windows performs duplicate address detection, and a duplicate is removed and the next address tried. A subnet
is skipped if adding it would redirect other traffic. `AutoConfigurationService` repeats snapshot -> plan -> actions,
woken by Windows change notifications.

Switching DHCP and manual settings is the only operation that changes stored Windows configuration. It runs
`System32\netsh.exe` without a shell, with arguments built from parsed numbers and addresses, after checks in the
broker.

## Scanner

ICMP and ARP per host with bounded concurrency, only inside ranges directly connected to the chosen adapter, at most
/20. A TCP port is open only after a completed handshake. Grey means nothing was detected, not that the address is free.

## Diagnostic tools

All are asynchronous, cancellable, time-limited and bound to the chosen interface; network input is size-limited and
stripped of control characters.

- **DHCP and routes** read Windows data; renewal is an explicit helper operation.
- **Traceroute** probes all hops per round and keeps bounded history.
- **ONVIF, UPnP** talk only to the address that answered; no redirects or proxies; passwords only as digests.
- **RTSP** TCP -> OPTIONS -> DESCRIBE -> SDP -> SETUP/TEARDOWN; the video check counts RTP headers and decodes nothing.
  The path library (`rtsp-paths.json`) records manufacturer, family, template, sources and whether a source is
  official; a path search tries at most 16 with a pause and stops at a stream or an authentication answer.
- **SNMP** is the project's own implementation of GET, GETNEXT, GETBULK and walk (no SET) for v1, v2c and v3 (RFC
  3414, 3826, 7860, and the key extensions used for AES-192/256 and 3DES). The socket is connected to the target;
  unauthenticated or unencrypted answers are rejected where the level requires more; walks are bounded and stop when
  object identifiers do not increase. Profile secrets are stored in Windows Credential Manager or kept in memory.
- **Switches**: `SwitchCollector` reads sections and records for each whether it was collected, empty, partial, failed
  or not read. A failed reading never replaces an earlier snapshot. `PortMapper` follows MAC -> forwarding entry ->
  bridge port -> interface over an index and grades the confidence; `PoeDiagnostics` states the source of every value.
- **Topology**: one node per device (matched by MAC, address and name), every link with a class and sources; own layout
  and drawing, export to SVG, JSON, CSV.
- **Packet capture**: `NpcapBackend` loads libpcap from `System32\Npcap` at run time; `PktmonBackend` asks the helper,
  where `PacketMonitorController` runs `pktmon.exe` with validated values only, refuses to disturb a foreign capture,
  limits the duration and cleans up. File reading and protocol decoding check every length.
- **Device types** come from weighted rules in JSON; the result is an estimate with its reasons.

## Data

| Content | Location |
|---|---|
| program settings, profiles, working copy, log | `%LOCALAPPDATA%\VMVFNA` (override with `VMVFNA_DATA_DIR`) |
| register of added addresses, helper log | `%ProgramData%\VMVFNA` |

JSON files are written atomically with a `.bak` copy; a damaged file is renamed, not overwritten. Schema changes only
add properties with defaults. Program files contain no secrets. Scan comparison compares only what both snapshots
collected. Report data passes secret masking; CSV cells are protected against formula execution.

### Profiles

`SiteManager` keeps each profile as a folder under `Profiles/<name>/` (`Settings`, `Logs`, `Chat`, `Files`; layout in
[profiles](profiles.md#on-disk)). The program works on a copy in `Session/` of the open profile or of the empty guest.
`Save` replaces the profile's `Settings` atomically; a signature of the working copy tells whether there are unsaved
changes; an unfinished session is resumed. Per-profile settings are copied into the live program settings on opening.
The network setup (`SiteNetworkState`) is recorded from user actions and applied only after a confirmation.

`ToolResults`/`ResultMaps` turn the output of every tool into keyed items with named values; `ResultComparer` compares
two runs, ignoring values marked as changing by nature. `ProfileChat` and `FileLibrary` store notes and files as plain
files (comments as `<name>.txt`). `ProgramBackup` zips profiles and settings and restores them through a staging folder,
refusing entries outside the expected tree.

## Localization

The English text is the key (`L.T`, `L.F`, `{l:T '...'}`); Russian texts are in `Core/Localization/Russian.cs`. A test
requires a translation with matching placeholders for every text; interface tests check at several window sizes that
nothing is cut off in either language. The language follows Windows by default and changes without a restart.

## Technology choice

C# on .NET 10 LTS with Avalonia 12: one self-contained executable, MVVM, headless interface tests, and development
outside Windows. WPF does not build or test on other systems, WinUI 3 requires Windows builds and complicates
single-file packaging, C++ costs considerably more to develop. No third-party networking library is shipped; libpcap is
used only from an Npcap the user installed.
