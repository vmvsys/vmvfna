# Hardware test checklist

[Russian](ru/HARDWARE_TEST_CHECKLIST.md)

These checks were **not performed** during development: there are no physical network cards, Wi-Fi, cameras or switches available to it. Test only equipment and networks you are allowed to.

Version: ____________  Computer: ______________________  Date: ____________  Tester: ______________

Anything different from the expected result is a defect: attach a screenshot and `%LOCALAPPDATA%\VMVFNA\logs\app.log` after removing customer addresses, names and serial numbers. Do not send passwords or packet captures.

## 1. Installation, upgrade, language, scaling

| # | Action | Expected | Result |
|---|---|---|---|
| 1.1 | Windows 11 x64: run the new installer over the installed release | upgrade without errors; one VMVFNA entry with the new version, publisher VMV Systems | |
| 1.2 | Open the program after the upgrade | settings, sites, devices, favorites, notes and saved scans are there | |
| 1.3 | Windows 11 ARM64: install the ARM64 package | the process is ARM64 in Task Manager | |
| 1.4 | Uninstall while addresses are configured | added addresses are gone, DHCP enabled | |
| 1.5 | About page, window title, file properties | Field Network Assistant, VMV Systems, website, contact, version | |
| 1.6 | Russian and English Windows; switch the language | language follows Windows; switching changes every page | |
| 1.7 | Scaling 100, 125, 150, 200 %: every page and Infrastructure tab | nothing cut off, everything reachable by scrolling | |

## 2. Basic functions (regression)

| # | Action | Expected | Result |
|---|---|---|---|
| 2.1 | Ethernet: Start, then Stop and remove | one UAC prompt; DHCP, gateway, DNS unchanged; addresses removed | |
| 2.2 | Wi-Fi and USB Ethernet: add a subnet | connection not interrupted; Wi-Fi profile unchanged | |
| 2.3 | Pull the cable during a scan; sleep and wake | clear message; addresses restored | |
| 2.4 | Two interfaces and a VPN: choose each; watch with an analyser | every check leaves through the chosen interface | |
| 2.5 | DHCP inspector and route table against `ipconfig /all`, `route print -4` | the same values | |
| 2.6 | Switch an interface to manual settings and back | as entered; DHCP restored | |
| 2.7 | Scan and Loop scan; connect and disconnect a device | devices found; changes logged | |
| 2.8 | Traceroute against `tracert -d` | the same hops, silent ones `*` | |
| 2.9 | Wi-Fi scan, channel advice, join with a wrong then right password, show and delete a profile | correct data; wrong password leaves no profile; no password in logs | |
| 2.10 | ONVIF and UPnP discovery, Read details | cameras found once each; correct data | |
| 2.11 | Monitor, Identify, reports (PDF, CSV in Excel, HTML, JSON) | plausible results; no passwords in files | |

## 3. SNMP

| # | Action | Expected | Result |
|---|---|---|---|
| 3.1 | v1, v2c with the correct community: System information | matches the device settings | |
| 3.2 | v3: noAuthNoPriv, authNoPriv, authPriv with every algorithm your devices offer | answer received; note failing combinations | |
| 3.3 | Wrong community; wrong v3 password | one clear message; no other values tried; account not locked | |
| 3.4 | GET, GETNEXT, GETBULK, walk of interfaces; cancel a long walk | values correct; stops at once | |
| 3.5 | Save a profile; check Credential Manager, program files, `app.log`, exported site | secret only in Credential Manager | |
| 3.6 | Remove the profile; delete the site | the credential entries are removed | |

## 4. Switches, port mapping, LLDP/CDP, topology, PoE

| # | Action | Expected | Result |
|---|---|---|---|
| 4.1 | Add two connected switches, Read all | interfaces, speeds, VLANs, serial numbers match the web interface or CLI | |
| 4.2 | Cisco switch with and without per-VLAN reading | with it, the table of every VLAN is present | |
| 4.3 | Find port for a computer connected directly | the right switch and port, high or confirmed confidence | |
| 4.4 | Find port for a device behind a second switch, an IP telephone, an access point, a link aggregation | uplinks are not given as the answer; evidence is correct | |
| 4.5 | Find port for a switched-off device | reasons given, no guess | |
| 4.6 | Neighbours over SNMP against the switch | same neighbours and ports | |
| 4.7 | Cable neighbours on an LLDP switch and a CDP switch | switch, port, VLAN, management address within a minute; file deleted | |
| 4.8 | Topology: compare with the cabling; export SVG, JSON, CSV | no duplicate devices; line classes agree with reality; files open | |
| 4.9 | PoE against the switch (states, classes, budget, per-port power on Cisco) | values and units agree; unsupported ones show Not available | |
| 4.10 | Capture the traffic to the switch while reading | only GET, GETNEXT, GETBULK; no SET | |

## 5. Dahua switches

| # | Action | Expected | Result |
|---|---|---|---|
| 5.1 | Record model and firmware; enable SNMP on the switch | pages as described in [SNMP](en/snmp.md#preparing-a-switch); note differences | |
| 5.2 | SNMP v2c, then v3 with the algorithms offered (MD5, SHA, DES/3DES, AES) | answer received; note which "DES" setting works | |
| 5.3 | Read the switch; open the list of answered tables | record which of bridge, Q-BRIDGE, LLDP, PoE, ENTITY answer | |
| 5.4 | Compare MAC table, VLANs, LLDP neighbours and PoE with the web interface; run 4.3 to 4.5 | agreement; hints shown where a table is missing | |

## 6. Packet capture

| # | Action | Expected | Result |
|---|---|---|---|
| 6.1 | Windows packet monitor, Windows 11, Ethernet: 30 s, filter UDP 53 | UAC prompt; only matching packets; opens in Wireshark; nothing left in `C:\ProgramData\VMVFNA\captures` | |
| 6.2 | The same on Wi-Fi and USB Ethernet | packets of that interface only | |
| 6.3 | Stop early; close the program during a capture; start while another pktmon capture runs | stops at once; `pktmon status` shows not running; refusal without disturbing the other | |
| 6.4 | Npcap installed by you: live view, BPF filter, wrong filter, size and count limits | live packets; wrong filter rejected before start; limits hold | |
| 6.5 | Npcap "administrators only" | clear explanation | |

## 7. Cameras and comparison

| # | Action | Expected | Result |
|---|---|---|---|
| 7.1 | For each camera and recorder you have: choose manufacturer, Try these paths | the working path is found or the list ends; one login failure at most | |
| 7.2 | Record manufacturer, model, firmware and working path | material to correct the path list | |
| 7.3 | Check video arrival over TCP and UDP | packets counted; session closed on the camera | |
| 7.4 | Scan, read switches, save; move a cable, change a VLAN, switch a PoE device off; scan again; compare and export | changes shown; values not collected are marked, not reported as removed | |

## 8. Site profiles

| # | Action | Expected | Result |
|---|---|---|---|
| 8.1 | Upgrade over a version with sites | sites appear as profiles with their devices and scans; the program starts as a guest | |
| 8.2 | Guest: scan, close | asked to save; saved profile holds the data; without saving it is gone | |
| 8.3 | Save a profile with additional subnets running and a manual address; open another, then this one again | the network setup is listed and applied after one confirmation and UAC; leaving offers DHCP | |
| 8.4 | Open the profile a day later and scan, read switches | saved scan shown first; changes marked; results compared | |
| 8.5 | Add notes with several files; add folders and files by button and by dragging from Explorer | files appear in Explorer; comments in `.txt` files; Cyrillic names work | |
| 8.6 | Copy full path of a stored configuration; restore it on a switch | the path is accepted by the browser file dialog | |
| 8.7 | Back up everything; restore on another computer | all profiles, folders and files as before; passwords asked again | |
| 8.8 | Shut Windows down with unsaved work | the data is back at the next start | |
