Field Network Assistant (VMVFNA) 0112262121 for Windows 11, x64 and ARM64. Publisher: **VMV Systems**, https://vmvsys.net, max@vmvsys.net

[Русский перевод](https://github.com/mvvlasov/vmvfna/blob/main/docs/ru/release-notes-0112262121.md)

## Downloads

| File | Contents |
|---|---|
| `VMVFNA-Setup-0112262121.exe` | installer, x64 |
| `VMVFNA-Portable-0112262121.zip` | portable, x64 |
| `VMVFNA-Setup-0112262121-arm64.exe` | installer, ARM64 |
| `VMVFNA-Portable-0112262121-arm64.zip` | portable, ARM64 |

Self-contained: no .NET runtime or driver required. Not code-signed.

## Changes since 0112260037

### Dashboard
- One tile per interface: wired and Wi-Fi adapters always, VPN and virtual adapters while they hold an address.
- Link state, IPv4 addresses and their origin, gateway, DNS, DHCP lease, link speed, MAC; Wi-Fi signal and channel,
  SSID if reading it is enabled. Traffic rate sampled every 2 s, byte counters.
- **Use for the tools** selects the working interface; system settings are not changed. Navigation buttons removed.

### Packet capture
- The packet monitor method (pktmon) shows packets during the capture, about 1 s behind. After the stop the view is
  loaded from the capture file.
- The live view may skip packets under load, keeps up to 9216 bytes per packet and the newest 20 000 rows. The file is
  the record.
- 802.11 data frames are decoded.

### TCP and UDP ports
- Catalog of 145 customary service and vendor ports: [list](https://github.com/mvvlasov/vmvfna/blob/main/docs/en/ports.md). New scanner profile
  **All known ports (TCP and UDP)**; **Identify** checks the whole catalog.
- Port list syntax: `22, 80, 8000-8010, 161/udp`, up to 4096 ports per profile.
- UDP results: *Open* - a reply was received; *Closed* - ICMP port unreachable; *No answer* - open or filtered.
- Protocol requests: DNS, TFTP (read of a nonexistent file), NTP, NetBIOS, SNMPv3 discovery, IPMI, SQL Browser, SSDP,
  STUN, KNXnet/IP, WS-Discovery, mDNS, SIP, CoAP, MikroTik, Ubiquiti, Hikvision SADP, BACnet. Other ports get an empty
  datagram. No password or community is sent.
- Built-in profiles *Network Equipment* and *Video Surveillance* gain UDP ports unless they were edited.

### SNMP
- A port scan and **Identify** send SNMPv3 engine discovery to UDP 161, without credentials. Agents limited to v1/v2c
  may not answer.
- **Detect algorithms**: with the user name and password(s) you enter, tries authentication (SHA-1, SHA-256, MD5,
  SHA-512, SHA-384), then privacy (AES-128, DES, AES-256, AES-192 including the Cisco variants, 3DES) against the
  selected device. At most about 40 requests; a device that counts failed logins records the wrong variants. Passwords
  are not guessed.
- An empty privacy password means the authentication password.

### Topology
- The default gateway is on top, behind the access point or switch port of this computer; that link is marked
  *Inferred*.

## Upgrade
- Copy `%LOCALAPPDATA%\VMVFNA` first, then install over the existing version.
- Returning to 0112260037 discards port profiles that contain UDP entries.

## Verification
Windows Server 2025 x64, virtual machine: interface check 31/31, self-test of the installed program 59/59, installer
14/14, upgrade from 3011262236 9/9, interface check after the upgrade 32/32.
[Test report](https://github.com/mvvlasov/vmvfna/blob/main/docs/TEST_REPORT.md).

## Not verified
- ARM64 files: built, never run.
- Upgrade from 0112260037.
- Windows 11, physical adapters and Wi-Fi: live capture, dashboard, topology.
- UDP port checks and SNMP detection on real devices.
- Npcap on Windows.
- On real Windows: applying the network setup of a profile, restoring a backup on another computer, drag and drop,
  opening stored files, shutdown with unsaved changes.

[Known limitations](https://github.com/mvvlasov/vmvfna/blob/main/docs/en/known-limitations.md)
