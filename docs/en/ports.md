# Ports the program knows

[Russian](../ru/ports.md)

145 entries. **All known ports (TCP and UDP)** in the scanner checks all of them; **Identify** does so for one device. Assignments are those of IANA and the customary ones of manufacturers. A name is a hint, not an identification, and a manufacturer or an administrator may move a service to another port. **Not verified on hardware by this project.**

## What the result means

| | TCP | UDP |
|---|---|---|
| Open | the connection was established | something came back from the device |
| Closed | the device refused | the device refused (ICMP port unreachable) |
| No answer | filtered or silent | **open or filtered**: UDP does not tell |

A UDP port marked * is asked the harmless question of its service (a name or time query, a discovery request). The others get an empty datagram, which can show a refusal but rarely an open port. No password or community is sent. Some devices answer discovery only to the whole network, not to one address; the ONVIF and UPnP pages search that way. Many devices limit how often they send refusals, so a closed UDP port may show as "no answer".

Own lists are typed in the scanner as `22, 80, 8000-8010, 161/udp` (up to 4096 ports per profile).

## General services

| Port | Usual service |
|---|---|
| 21/tcp | FTP |
| 22/tcp | SSH |
| 23/tcp | Telnet |
| 25/tcp | SMTP |
| 53/tcp | DNS |
| 80/tcp | HTTP |
| 81/tcp | HTTP (alternate) |
| 88/tcp | Kerberos |
| 110/tcp | POP3 |
| 111/tcp | ONC RPC |
| 119/tcp | NNTP |
| 143/tcp | IMAP |
| 179/tcp | BGP |
| 389/tcp | LDAP |
| 443/tcp | HTTPS |
| 465/tcp | SMTP over TLS |
| 514/tcp | Remote shell / syslog |
| 587/tcp | SMTP submission |
| 636/tcp | LDAP over TLS |
| 873/tcp | rsync |
| 990/tcp | FTP over TLS |
| 993/tcp | IMAP over TLS |
| 995/tcp | POP3 over TLS |
| 1080/tcp | SOCKS |
| 2222/tcp | SSH (alternate) |
| 2323/tcp | Telnet (alternate) |
| 3128/tcp | HTTP proxy |
| 8000/tcp | HTTP / camera SDK (Hikvision) |
| 8008/tcp | HTTP (alternate) |
| 8080/tcp | HTTP proxy / alternate (UniFi inform) |
| 8081/tcp | HTTP (alternate) |
| 8443/tcp | HTTPS (alternate, UniFi controller) |
| 8888/tcp | HTTP (alternate) |
| 53/udp * | DNS |
| 67/udp | DHCP server |
| 68/udp | DHCP client |
| 69/udp * | TFTP |
| 123/udp * | NTP |
| 161/udp * | SNMP |
| 162/udp | SNMP traps |
| 514/udp | Syslog |
| 520/udp | RIP |

## Windows, servers, storage, virtualization, databases, remote access

| Port | Usual service |
|---|---|
| 135/tcp | MS RPC |
| 139/tcp | NetBIOS session |
| 445/tcp | SMB |
| 548/tcp | AFP (Apple file sharing) |
| 902/tcp | VMware ESXi |
| 1433/tcp | Microsoft SQL Server |
| 1521/tcp | Oracle database |
| 2049/tcp | NFS |
| 3260/tcp | iSCSI |
| 3306/tcp | MySQL / MariaDB |
| 3389/tcp | Remote Desktop |
| 5000/tcp | HTTP / SDK (Synology DSM) |
| 5001/tcp | HTTPS (Synology DSM) |
| 5432/tcp | PostgreSQL |
| 5555/tcp | Android debug bridge |
| 5900/tcp | VNC |
| 5985/tcp | Windows Remote Management |
| 5986/tcp | Windows Remote Management over TLS |
| 6379/tcp | Redis |
| 8006/tcp | Proxmox VE |
| 9090/tcp | HTTP management |
| 9443/tcp | HTTPS management |
| 10000/tcp | Webmin / management |
| 27017/tcp | MongoDB |
| 88/udp | Kerberos |
| 111/udp | ONC RPC |
| 137/udp * | NetBIOS name service |
| 138/udp | NetBIOS datagrams |
| 389/udp | LDAP (connectionless) |
| 623/udp * | IPMI (server management) |
| 1434/udp * | SQL Server Browser |
| 2049/udp | NFS |
| 3389/udp | Remote Desktop |

## VPN

| Port | Usual service |
|---|---|
| 1194/tcp | OpenVPN |
| 1723/tcp | PPTP |
| 500/udp | IKE (IPsec VPN) |
| 1194/udp | OpenVPN |
| 1701/udp | L2TP |
| 4500/udp | IPsec NAT traversal |
| 51820/udp | WireGuard |

## Network equipment and its management

| Port | Usual service |
|---|---|
| 49/tcp | TACACS+ |
| 830/tcp | NETCONF |
| 2000/tcp | Cisco SCCP / MikroTik bandwidth test |
| 4786/tcp | Cisco Smart Install |
| 6789/tcp | UniFi speed test |
| 7547/tcp | TR-069 (provider management) |
| 8291/tcp | MikroTik Winbox |
| 8728/tcp | MikroTik API |
| 8729/tcp | MikroTik API over TLS |
| 8843/tcp | UniFi guest portal over TLS |
| 8880/tcp | UniFi guest portal |
| 1812/udp | RADIUS authentication |
| 1813/udp | RADIUS accounting |
| 3478/udp * | STUN (UniFi) |
| 5678/udp * | MikroTik neighbour discovery |
| 10001/udp * | Ubiquiti device discovery |

## Video surveillance

| Port | Usual service |
|---|---|
| 554/tcp | RTSP |
| 1935/tcp | RTMP |
| 4520/tcp | Hanwha (Samsung) device |
| 7660/tcp | Hikvision ISUP |
| 8200/tcp | Hikvision HTTP service |
| 8554/tcp | RTSP (alternate) |
| 9000/tcp | Reolink media / HTTP |
| 34567/tcp | XMEye / Xiongmai DVR |
| 34599/tcp | XMEye mobile |
| 37777/tcp | Dahua DVR/NVR service |
| 37020/udp * | Hikvision SADP discovery |
| 37778/udp | Dahua data (UDP) |
| 37810/udp | Dahua device discovery |

## Discovery protocols

| Port | Usual service |
|---|---|
| 1900/udp * | SSDP / UPnP |
| 3702/udp * | WS-Discovery (ONVIF) |
| 5353/udp * | mDNS |
| 5355/udp | LLMNR |

## Telephony and intercoms

| Port | Usual service |
|---|---|
| 1720/tcp | H.323 |
| 5038/tcp | Asterisk manager |
| 5060/tcp | SIP |
| 5061/tcp | SIP over TLS |
| 2427/udp | MGCP |
| 4569/udp | IAX2 (Asterisk) |
| 5060/udp * | SIP |

## Access control

| Port | Usual service |
|---|---|
| 4370/tcp | ZKTeco access control terminal |
| 51211/tcp | Suprema BioStar device |
| 4370/udp | ZKTeco access control terminal |

## Printing

| Port | Usual service |
|---|---|
| 515/tcp | LPD printing |
| 631/tcp | IPP printing |
| 9100/tcp | Raw printing |
| 631/udp | IPP discovery |

## Building and industrial automation, Internet of things

| Port | Usual service |
|---|---|
| 102/tcp | Siemens S7 |
| 502/tcp | Modbus TCP |
| 1883/tcp | MQTT |
| 1911/tcp | Niagara Fox |
| 4840/tcp | OPC UA |
| 8883/tcp | MQTT over TLS |
| 20000/tcp | DNP3 |
| 41794/tcp | Crestron control |
| 41795/tcp | Crestron terminal |
| 44818/tcp | EtherNet/IP |
| 2222/udp | EtherNet/IP I/O |
| 3671/udp * | KNXnet/IP |
| 5683/udp * | CoAP |
| 9600/udp | Omron FINS |
| 44818/udp | EtherNet/IP |
| 47808/udp * | BACnet/IP |
