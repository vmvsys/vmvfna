# Known limitations

[Russian](../ru/known-limitations.md)

## Not verified on real hardware

Testing used GitHub virtual machines (Windows Server 2025 x64, Windows 11 ARM64) with virtual network adapters,
development computers and simulated devices. **Not verified:**

| What | Partly replaced by |
|---|---|
| Real Wi-Fi: scanning, joining, passwords and profiles, location permission, addresses on Wi-Fi, roaming | parsing tested on synthetic data; behaviour without an adapter on real Windows; the rest simulated |
| DHCP switching on a physical adapter and through UAC from a normal instance | a separate virtual adapter from an elevated process |
| USB Ethernet and docking stations, physical network cards, pulling a cable, sleep and hibernation | unit tests and virtual adapters |
| UAC prompt and helper start from a normal instance, including another administrator's password | the helper protocol with an already elevated parent |
| Real VPN clients | recognition on sample descriptions |
| Windows 11 on an x64 processor, Windows 10 | x64 build on Windows Server 2025 and under emulation on Windows 11 ARM64 |
| Real cameras, recorders and intercoms: ONVIF, UPnP, RTSP, video arrival, device types | simulated devices written from the specifications |
| RTSP vendor paths on real cameras | taken from the stated sources |
| **SNMP of real network devices**, including Dahua switches | simulated agent; Net-SNMP and SharpSnmpLib (except MD5 with AES-256 and MD5 with 3DES); Windows Server SNMP service |
| **Switch tables, port mapping, LLDP/CDP, PoE, topology** on real equipment | simulated switches following published MIBs |
| **Npcap on Windows** | the calls tested with libpcap on macOS and Linux |
| Packet monitor capture on Windows 11, physical cards and Wi-Fi, including the live view | tested on a Windows Server 2025 virtual machine |
| LLDP/CDP frames from a real switch | decoding of frames built from the standard and protocol description |
| Opening reports in Excel, printing PDF; clipboard, file dialogs, start with Windows; dark theme | code present; reports checked programmatically |
| Display scaling 125 to 200 % on a real screen | layout checked at the matching logical window sizes |
| A Russian Windows installation | language detection tested with a simulated system value |

Run the [hardware checklist](../HARDWARE_TEST_CHECKLIST.md) before relying on the program in the field.

## Addresses and interfaces

- A device that is off during the duplicate check cannot be detected; if duplicate address detection is disabled on the
  adapter, the program warns.
- Addresses are configured on one interface at a time; only IPv4. They disappear after a restart or adapter reset.
- A subnet overlapping another interface, route, gateway or DNS server is skipped and cannot be forced (Hyper-V, WSL
  and Docker often occupy `172.x`).
- Added addresses are usable as source addresses and may therefore register in dynamic DNS.
- Browsers and other programs follow Windows routing, not the program's choice. Host names use the system resolver.
- Unfamiliar VPN clients that look like Ethernet are treated as virtual adapters (unchanged by default).
- If both the program and the helper are killed, addresses remain until restart; the next start offers removal.
- DHCP switching uses `netsh`, is permanent, may cut a remote connection and has no automatic rollback; the manual form
  sets one address.

## Scanner, traceroute, discovery

- Only directly connected ranges, /20 to /30; unknown subnets are not discovered by listening.
- A /24 takes about 15 to 40 s; loop mode reports a device gone after two silent passes.
- ARP answers may come from the cache; proxy ARP makes one MAC answer for many addresses (a warning is shown).
- A UDP port is shown open only when something came back; "no answer" cannot tell open from filtered, and many devices
  limit refusals. The [port list](ports.md) is customary assignments, not verified on hardware. Service names by port number are hints.
- Traceroute is IPv4 ICMP; silent routers show as `*`; history is not kept between runs.
- ONVIF and UPnP find devices in the same layer 2 segment only; Wi-Fi access points often drop multicast; HTTPS
  certificates of devices are not verified, and readable passwords are never sent over those connections.

## Wi-Fi

- Only what the adapter and driver receive; no monitor mode, noise measurement or packet capture of other networks.
- The channel recommendation is an estimate from networks received at one place.
- Network name, access point and security need location access.
- New profiles only for open, Enhanced Open and WPA/WPA2/WPA3-Personal networks.
- A displayed or copied password can be seen by others and by programs reading the clipboard.

## RTSP

- The path list is incomplete and may not match a particular firmware; unofficial entries are marked.
- RTSP 1.0 over TCP only; no `rtsps`, HTTP tunnelling or RTSP 2.0. Video is not played or decoded.
- UDP packets are accepted only from the tested address; no firewall rules are created.
- A rejected password may count as a failed login on the camera; it is not repeated.

## SNMP

- Reading only: no SET, traps or informs. Vendor MIB files are not loaded; names come from `snmp-mibs.json`.
- Looking for agents finds those that speak SNMPv3. Detecting algorithms needs the user name and password.
- SHA-224 is not supported. AES-192/256 and 3DES are not standardised; MD5 with AES-256 and MD5 with 3DES are unconfirmed.
- MD5, SHA-1 and DES are weak but common; Windows FIPS mode may forbid them.
- One address at a time. A wrong community simply gets no answer. An empty table does not say whether it is
  unsupported, hidden by a view or empty. Large tables take time and load the device.

## Switches, port mapping, PoE, topology

- Results reflect what switches recorded: forwarding entries age out in minutes and silent devices are missing.
- Only switches that were read are known; an unread neighbour can leave an uplink unrecognised.
- Per-VLAN reading covers Cisco's method; other vendor schemes are not supported.
- Power per port exists only with the Cisco extension MIB; other PoE vendor MIBs, including Dahua's, are not used.
- Some PoE and LLDP port numbers cannot be matched to interfaces with certainty and are marked.
- The topology shows only what tables reveal; unmanaged switches and cabling are invisible.

## Packet capture

- Packet monitor of Windows: no libpcap filter or packet count limit, one capture per computer. The view during the
  capture is read from Windows events and may skip packets under load; the file shown afterwards is the record.
- Ethernet and 802.11 data frames; no 802.11 monitor mode.
- Network card offloading can make checksums and sizes of sent packets differ from the wire; packets can be lost under
  load.
- Not every protocol is decoded.

## Profiles

- Passwords are not part of backups or exports: Windows keeps them per user and computer.
- Settings, devices and results reach a profile only when it is saved; notes and files at once.
- Network setup covers additional addresses and manual IPv4 settings made in the program while the profile was open;
  other Windows settings (routes, Wi-Fi profiles, proxy) are not saved or applied.
- Comparing results matches items by address, port or similar keys; a device that changed its address appears as gone
  and new. Only values read both times are compared.
- Pages other than the scanner, device list, switches and topology show earlier results on the profile page, not in
  their own tables.
- A file comment is a text file beside the file; Windows Explorer does not show it as a property.
- Very large files make saving a copy, duplicating a profile and backups slow.
- Two computers must not work on the same data folder at once.

## Reports and the application

- Profile folders, exports and backups hold devices, notes and files in plain text; passwords are kept only by Windows
  Credential Manager and can be read by programs running under your account.
- Comparison matches devices by MAC and IP; random MAC addresses and proxy ARP reduce accuracy.
- Reports mask recognisable passwords, not secrets in free text. The PDF font covers Latin and Cyrillic only.
- The files are not code-signed. A portable copy should be kept where other programs cannot write.
- One instance per user session; monitoring runs only while the program is open.
- English and Russian only; messages produced by Windows appear in its language.
- IEEE publishes no explicit redistribution licence for its manufacturer list, see [dependencies](dependencies.md).
