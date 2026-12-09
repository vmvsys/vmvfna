# User guide

[Russian](../ru/user-guide.md) | [Installation and upgrade](installation.md) | [Known limitations](known-limitations.md)

## Language

By default (**Automatic (Windows language)**) the program follows the display language of the current Windows user:
Russian gives a Russian interface, any other language an English one. Choose it by hand under **Settings -> Language**.
The change applies at once, without a restart or a save button, and is remembered. **Reset all settings** returns to
automatic. Messages shown on pages before the switch are cleared.

## Quick start

1. Connect the cable or Wi-Fi. The program opens on **Site profiles** with an empty guest profile; open the profile of
   the site if you have one ([profiles](profiles.md)). On **Network interfaces** choose the interface (its type is shown
   in square brackets).
2. Tick the subnets you need. If one is missing (for example `172.16.10.0/24`), type it below the list and press
   **Add subnet**.
3. Press **Start** and confirm the UAC prompt.
4. Wait for `Active: x.x.x.249` next to the subnet. The DHCP address, gateway and DNS stay as they were.
5. Press **Scan** next to the subnet, choose ports to check if needed, and on the scanner page press **Scan / rescan**
   (once) or **Loop scan** (repeatedly).
6. Click a tile: MAC address, manufacturer, ports, web interface, notes, favorite, monitoring.
7. **Stop and remove**, or closing the program, removes the added addresses.

## Interfaces

Every function works through **one chosen interface**; the choice is shared by all pages and shown in the status bar.
The default route is not assumed: ping, ARP, the scanner and the monitor send from the address of that interface.

| Type | Adding addresses |
|---|---|
| Ethernet, USB Ethernet, Wi-Fi | yes |
| Virtual (Hyper-V, VMware, VirtualBox) | only after enabling it in the settings; listed with **Show virtual, VPN and other adapters** |
| VPN, tunnels, others | never; they can only be viewed and scanned |

- Changing the interface while a configuration is running stops it and removes the added addresses; press **Start** for
  the new one.
- If two interfaces are in the same IP network the program warns you: the **web browser** follows Windows routing and
  may use the other interface.
- A monitored device stays bound to the interface that was chosen when it was added. While that interface is
  unavailable, **No interface** is shown and no losses are counted.
- An additional address reaches only devices **in the same layer 2 segment**. It does not lead into another VLAN or a
  routed network.

## Wi-Fi

When the computer has a Wi-Fi adapter, the **Wi-Fi** page appears after **Network interfaces**.

- **Scan** makes one pass; **Loop scan** repeats every 5 to 60 seconds; the same button stops it. Scanning happens only
  on request.
- After a scan, the **recommended channel for each band** is shown with a rating, the number and strength of
  neighbouring networks, and advice about your current channel. Your own network is not counted as a neighbour (choose
  another one, or count all, on the **Channels** tab). A neighbour counts from nothing at -90 dBm to fully at -50 dBm,
  partial overlap is worse than a shared channel, and the advertised airtime load is included. In 2.4 GHz only 1, 6 and
  11 are proposed; in 5 and 6 GHz a channel with a clean 80 MHz block is preferred, then one without DFS. This is an
  estimate from the received networks: interference from other sources is not measured.
- Windows 11 shows Wi-Fi networks to programs only when location access is allowed (**Settings -> Privacy & security ->
  Location**, including desktop apps). Without it the program explains this and offers to open the settings.
- **Networks**: name (SSID), signal, channel, band 2.4 / 5 / 6 GHz, width, security, standard (Wi-Fi 4 to 7), access
  point address (BSSID), manufacturer, last seen. Band filter, search, hidden networks, sorting. Open, WEP and WPA
  networks are highlighted.
- A click on a row shows details: signal with its range, centre frequency, theoretical maximum rate and streams,
  authentication and ciphers, management frame protection (802.11w), WPS and the device it announces, client count and
  channel load if reported, 802.11k/r/v, beacon interval, country code, saved profile.
- **Channels**: the spectrum used by each access point and a channel load table. **Signal over time**: the signal of
  the selected, connected and strongest networks across passes, for walking a site.
- **Connect** (with a saved profile) and **Disconnect** ask for confirmation.
- A new network: select it, enter the password (and the name of a hidden one), optionally **Connect automatically when
  in range**, press **Save and connect**. If joining fails, the new profile is removed. Open, Enhanced Open, WPA, WPA2,
  WPA3-Personal and WPA2/WPA3 transition networks are supported; add Enterprise, WEP and ad hoc networks in Windows.
- **Enter a new password** replaces a saved profile after confirmation; if joining fails the old one is restored.
- **Saved networks**: connect, **Show password**, delete. A password is shown only on request after a confirmation and
  disappears when you select another network, tab or page; copying puts it on the clipboard, which other programs can
  read. Profiles saved for all users need administrator rights, which the program explains before the UAC prompt.
- The program **does not keep, log or report passwords**, does not try any, does not change adapter settings and does
  not connect or disconnect by itself.
- The list of networks exists only in memory unless you save a report with the **Wi-Fi networks** section.

The **Connection** tab shows the state, signal, channel, standard, rate and connection events. The network name, access
point and security are read there only after **Show network name and access point**.

Client isolation, ARP filtering, firewalls or network policy can hide devices on Wi-Fi. The scanner mentions this
possibility but cannot prove it from the laptop. After moving to another network the added addresses are removed and
assigned again with a new duplicate check.

## Pages

### Dashboard

The open profile and automatic configuration, then **a tile for every interface**: wired and Wi-Fi adapters whether
connected or not, VPN and virtual adapters while they carry an address. A tile shows the state, addresses and their
origin, gateway, DNS, DHCP and lease, link speed, Wi-Fi network and signal, MAC, the **current traffic** (measured every
two seconds while the page is open) and the totals since the adapter started. **Use for the tools** makes it the
interface the other pages work through; nothing on the computer changes. Below: devices by estimated type and the last
scan. Settings are changed on the **Network interfaces** page.

### Network interfaces

- Adapter state, DHCP, all IPv4 addresses (those added by the program are marked), gateway, DNS.
- **Start** keeps the chosen subnets configured; **Stop and remove** ends it and removes what was added; **Retry
  failed** tries failed subnets again; **Remove added addresses** also removes addresses left from an earlier run.
- **DHCP: get settings automatically** switches the interface. Clearing it opens a form (address, mask or prefix,
  gateway, two DNS servers; gateway and DNS may stay empty). **Apply** works after a confirmation and a UAC prompt.
  This is a permanent Windows setting: it survives closing the program and restarting, and the connection is briefly
  interrupted, so remote access can be lost. Not available for VPN adapters.

| Subnet status | Meaning |
|---|---|
| `Active: address` | the address was added and passed the duplicate check |
| already has an address | the subnet is present (for example from DHCP); nothing is added |
| waiting for DHCP | waiting for a lease (20 s by default) |
| skipped | adding it would break routing: overlap with another interface, route, gateway or DNS |
| failed | no free address was found or Windows returned an error |

### DHCP inspector

DHCP state, server, lease times, T1/T2, address, mask, gateway, DNS, suffix, MAC. Reading only. **Renew DHCP lease...**
asks Windows to renew this interface's lease after a warning and a UAC prompt.

### Network scanner

- The subnet list holds the networks in which the adapter currently has an address; `a.b.c.d/n` (/20 to /30) can be
  typed. A network can be scanned only if the adapter has an address in it; otherwise **Add address for this subnet**.
- **Scan / rescan** makes one pass. **Loop scan** repeats passes and logs devices that appear, disappear or change MAC,
  and the tile that changed flashes. A device is reported gone after two silent passes.
- **Fast**: one ping. **Detailed**: three attempts, host names, service banners.
- When ports are checked, each device found is also asked on **UDP 161** whether an SNMP agent answers. No password or
  community is sent. Such a device shows port 161/udp in its details; this finds agents that speak SNMPv3 only.
- **Ports to check (profile)** chooses TCP and UDP ports; it never limits which devices are listed. Profiles: quick (no
  ports), network equipment, video surveillance, **all known ports** ([list](ports.md)) and your own
  (`22, 80, 8000-8010, 161/udp`). For UDP, "no answer" means open or filtered. Checking all known ports takes noticeably
  longer. Devices with ports typical of the profile are marked and can be filtered with **Matches the port profile**.
- Colours: **green** answers ping (the time is on the tile); **yellow** does not, but is visible by ARP (`arp` fresh,
  `cache` possibly stale); **grey** nothing detected, which **does not mean** the address is free.
- A finished scan is saved in the open profile for comparison.

### Traceroute

Traceroute and ping together: each round probes every hop. **Trace / retrace** runs a number of rounds, **Loop trace**
repeats. The table shows sent, loss and current, average, minimum and maximum delay with a graph per hop; in loop mode
delay over time is drawn for the selected hops. **Figures over** limits them to the last 10 s, 1 min or 5 min. The
colour thresholds of 100 and 200 ms are the program's choice. `*` means no reply: routers often filter or deprioritise
ICMP, so loss on one middle hop alone does not mean a broken path.

### Route table

All IPv4 routes with gateway, interface, metric, type and origin; filter and sorting. **Read only.**

### ONVIF discovery

WS-Discovery through the chosen interface, which also finds cameras that ignore ping; one address can be probed
directly. **Read details** reads manufacturer, model, firmware, services and capabilities, asking for credentials only
if the device does. Requests go only to the address that answered; passwords are sent only as digests.

### UPnP discovery

SSDP search through the chosen interface. The description of a device is read only on **Read description** and only
from the address that answered. No firewall rules are created.

### RTSP tester

Address `rtsp://...` or host and port, transport, user name and password. The stages are shown separately: TCP,
OPTIONS, DESCRIBE, stream description, transport setup. An open port 554 is not taken as proof of a stream. One attempt
per password, Basic authentication only with your permission.

**Paths by manufacturer**: choose the manufacturer (preselected for a known device), the model family and channel.
**Use** puts the path into the address; **Try these paths** checks them one after another with only the credentials you
typed, and stops at the first stream or when the device asks for or rejects credentials. Source and reliability are
shown for each path ([list](../RTSP_VENDOR_PATHS.md)).

**Check video arrival** requests the stream for 1 to 30 seconds, counts RTP packets and ends the session. Nothing is
decoded, shown or stored.

### SNMP

Address, access profile (or values typed here), timeout and retries, then an operation: **System information**,
**GET**, **GETNEXT**, **GETBULK** or **Walk**. For SNMPv3, **Detect algorithms** finds the authentication and encryption
for the user name and password you typed. Objects are given as numbers or names (`sysName.0`,
`1.3.6.1.2.1.2.2.1.2`) or as a ready set. Results can be copied and exported to CSV and JSON. Nothing can be changed on
a device. Details: [SNMP](snmp.md).

### Infrastructure

Reading switch tables, finding the switch port of a MAC or IP address, PoE diagnostics, LLDP/CDP announcements from
the cable and SNMP profiles: [separate page](infrastructure.md).

### Packet capture

Recording packets of the chosen interface on request, shown while they arrive, with limits and protocol decoding:
[separate page](packet-capture.md).

### Device inventory

All tools write into one list. Search, category filter, favorites, sorting. Details show the scanner's findings, the
**type estimate with its reasons and confidence**, ONVIF, UPnP, RTSP, SNMP and web information, the switch port with
the time it was read, and your notes. Your description, category, notes and favorites are never changed automatically.
**Find switch port** opens the port search. **Identify** (or **Identify all**) connects to known ports, reads the start
page and sends RTSP OPTIONS. It checks all [known TCP and UDP ports](ports.md), uses no passwords and reads nothing
over SNMP. Do not keep passwords in notes: they are plain text.

### Topology

A drawing of the network from the switches read and the device list; every link states its source.
[Details](infrastructure.md#topology).

### Monitor

Add addresses or **Add favorites**, choose ICMP or a TCP port and an interval, press **Start monitoring**. A device is
unavailable after two failures in a row; availability in percent appears after 10 samples. Monitoring never starts by
itself.

### Site profiles

The first page and the basis of the program: it starts with an empty guest profile; open the profile of a site and
everything switches to it. Notes, files, results of every tool and what changed since the last visit are there.
[Details](profiles.md).

### Reports

PDF, HTML, CSV and JSON from the current device list or a saved scan, with chosen sections (including **Wi-Fi
networks**, traceroute, **Infrastructure** and **Topology**). Saved passwords never enter reports and values such as
`password=...` are hidden. Notes are off by default because a secret in free text cannot be recognised.

### Settings and About

Language, subnet and port profiles, duplicate check, scanner and monitor options, virtual adapters, Wi-Fi name
reading, start and exit behaviour, manufacturer database (update from IEEE or import CSV), reset. **About** shows the
version, publisher, website and contact.

## Your own definitions

Files placed in `%LOCALAPPDATA%\VMVFNA` extend the built-in data; restart the program afterwards. Entries with the same
identifier replace built-in ones.

- `fingerprint-rules.json` - device types, like [the built-in file](../../data/fingerprint-rules.json).
- `snmp-mibs.json` - object names and sets, like [the built-in file](../../data/snmp-mibs.json).
- `rtsp-paths.json` - camera paths, like [the built-in file](../../data/rtsp-paths.json).

## Command line

| Command | Action |
|---|---|
| `VMVFNA.exe --cleanup` | remove all addresses added by the program |
| `VMVFNA.exe --verify C:\Temp\vmvfna` | self-test on this computer, report `verify.txt` |
| `VMVFNA.exe --verify C:\Temp\vmvfna --force-helper` | the same through the separate helper process, including cleanup after a crash |
| `VMVFNA.exe --ui-check C:\Temp\vmvfna-ui` | open the window, visit the pages, scan the local network, save screenshots and a report |
| `VMVFNA.exe --check-data C:\Temp\vmvfna-data.txt` | read settings, profiles, devices and scans and report what was found; changes nothing |

`--verify` **temporarily adds** addresses from `172.31.253.0/24` and `192.168.253.0/24`, and captures a few DNS packets
into a file that it deletes. Run it on your own test network with DHCP, with the normal program closed. `--adapter
"Wi-Fi"` chooses the adapter.

## Data

- `%LOCALAPPDATA%\VMVFNA` - program settings (`settings.json`), window position (`window.json`), profiles with their
  data, notes and files (`Profiles\`), the guest profile and working copy (`Guest\`, `Session\`), log
  (`logs\app.log`). See [profiles](profiles.md#on-disk). Set `VMVFNA_DATA_DIR` for another location.
- `%ProgramData%\VMVFNA` - register of added addresses and the helper log.
- Windows Credential Manager - camera passwords, SNMP communities and passwords, only if you allow saving them
  (entries `VMVFNA:...`).

To remove a portable copy: run `--cleanup`, turn off start with Windows, delete the program, both folders and the
`VMVFNA:...` entries in Credential Manager.

## Troubleshooting

| Symptom | Check |
|---|---|
| A new Wi-Fi network does not connect | password and security type; WPA3 support of the adapter; Enterprise networks belong in Windows settings |
| No networks on the Wi-Fi page | location access, Wi-Fi switched on, service WLAN AutoConfig |
| The DHCP box is disabled | a VPN or virtual adapter is selected |
| Addresses are not added | UAC confirmation; subnet status; `helper.log` |
| Subnet skipped because it overlaps | another interface uses it; disable that interface or remove the subnet |
| All tiles grey | is there an address in this subnet; the right adapter; the cable |
| A device does not open in the browser | other prefix or web port; check with a port profile |
| ONVIF or UPnP finds nothing | interface; VLAN; Wi-Fi client isolation; firewall; UPnP disabled on the device |
| No SNMP answer | SNMP enabled; community and permitted managers on the device; UDP 161 filtered |
| Switch tables empty | the SNMP view must include 1.3.6.1, 1.0.8802 and 1.2.840; per-VLAN reading on Cisco |
| Capture does not start | packet monitor already in use or foreign filters; UAC prompt; Npcap "administrators only" |
| No video over UDP but over TCP | a firewall drops UDP |
| Addresses left after a crash | **Remove added addresses**, `--cleanup` or restart Windows |
