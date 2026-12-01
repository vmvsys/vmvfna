# Порты, известные программе

[English](../en/ports.md)

Записей: 145. Профиль сканера **Все известные порты (TCP и UDP)** проверяет их все; кнопка **Определить** делает это для одного устройства. Назначения взяты из реестра IANA и общепринятых у производителей. Название - подсказка, а не идентификация; производитель или администратор может перенести службу на другой порт. **Этим проектом на оборудовании не проверено.**

## Что означает результат

| | TCP | UDP |
|---|---|---|
| Открыт | соединение установлено | от устройства что-то пришло в ответ |
| Закрыт | устройство отказало | устройство отказало (ICMP port unreachable) |
| Нет ответа | фильтруется или молчит | **открыт или фильтруется**: по UDP это не различить |

UDP-порт со знаком * получает безобидный вопрос своей службы (запрос имени или времени, запрос обнаружения). Остальные получают пустую датаграмму: она может показать отказ, но редко - открытый порт. Пароль и community не передаются. Некоторые устройства отвечают на обнаружение только на запрос всей сети, а не одного адреса; так ищут страницы ONVIF и UPnP. Многие устройства ограничивают частоту отказов, поэтому закрытый UDP-порт может выглядеть как «нет ответа».

Свой список вводится в сканере так: `22, 80, 8000-8010, 161/udp` (до 4096 портов в профиле).

## Общие службы

| Порт | Обычная служба |
|---|---|
| 21/tcp | FTP |
| 22/tcp | SSH |
| 23/tcp | Telnet |
| 25/tcp | SMTP |
| 53/tcp | DNS |
| 80/tcp | HTTP |
| 81/tcp | HTTP (дополнительный) |
| 88/tcp | Kerberos |
| 110/tcp | POP3 |
| 111/tcp | ONC RPC |
| 119/tcp | NNTP |
| 143/tcp | IMAP |
| 179/tcp | BGP |
| 389/tcp | LDAP |
| 443/tcp | HTTPS |
| 465/tcp | SMTP поверх TLS |
| 514/tcp | Удалённая оболочка / syslog |
| 587/tcp | Отправка почты SMTP |
| 636/tcp | LDAP поверх TLS |
| 873/tcp | rsync |
| 990/tcp | FTP поверх TLS |
| 993/tcp | IMAP поверх TLS |
| 995/tcp | POP3 поверх TLS |
| 1080/tcp | SOCKS |
| 2222/tcp | SSH (альтернативный) |
| 2323/tcp | Telnet (альтернативный) |
| 3128/tcp | HTTP-прокси |
| 8000/tcp | HTTP / SDK камер (Hikvision) |
| 8008/tcp | HTTP (дополнительный) |
| 8080/tcp | HTTP-прокси / альтернативный (UniFi inform) |
| 8081/tcp | HTTP (дополнительный) |
| 8443/tcp | HTTPS (альтернативный, контроллер UniFi) |
| 8888/tcp | HTTP (дополнительный) |
| 53/udp * | DNS |
| 67/udp | DHCP-сервер |
| 68/udp | Клиент DHCP |
| 69/udp * | TFTP |
| 123/udp * | NTP |
| 161/udp * | SNMP |
| 162/udp | Уведомления SNMP (trap) |
| 514/udp | Syslog |
| 520/udp | RIP |

## Windows, серверы, хранилища, виртуализация, базы данных, удалённый доступ

| Порт | Обычная служба |
|---|---|
| 135/tcp | MS RPC |
| 139/tcp | Сеансы NetBIOS |
| 445/tcp | SMB |
| 548/tcp | AFP (файловый доступ Apple) |
| 902/tcp | VMware ESXi |
| 1433/tcp | Microsoft SQL Server |
| 1521/tcp | База данных Oracle |
| 2049/tcp | NFS |
| 3260/tcp | iSCSI |
| 3306/tcp | MySQL / MariaDB |
| 3389/tcp | Удалённый рабочий стол |
| 5000/tcp | HTTP / SDK (Synology DSM) |
| 5001/tcp | HTTPS (Synology DSM) |
| 5432/tcp | PostgreSQL |
| 5555/tcp | Отладка Android (ADB) |
| 5900/tcp | VNC |
| 5985/tcp | Удалённое управление Windows |
| 5986/tcp | Удалённое управление Windows поверх TLS |
| 6379/tcp | Redis |
| 8006/tcp | Proxmox VE |
| 9090/tcp | Управление по HTTP |
| 9443/tcp | Управление по HTTPS |
| 10000/tcp | Webmin / управление |
| 27017/tcp | MongoDB |
| 88/udp | Kerberos |
| 111/udp | ONC RPC |
| 137/udp * | Служба имён NetBIOS |
| 138/udp | Датаграммы NetBIOS |
| 389/udp | LDAP без соединения |
| 623/udp * | IPMI (управление сервером) |
| 1434/udp * | SQL Server Browser |
| 2049/udp | NFS |
| 3389/udp | Удалённый рабочий стол |

## VPN

| Порт | Обычная служба |
|---|---|
| 1194/tcp | OpenVPN |
| 1723/tcp | PPTP |
| 500/udp | IKE (VPN IPsec) |
| 1194/udp | OpenVPN |
| 1701/udp | L2TP |
| 4500/udp | IPsec через NAT |
| 51820/udp | WireGuard |

## Сетевое оборудование и управление им

| Порт | Обычная служба |
|---|---|
| 49/tcp | TACACS+ |
| 830/tcp | NETCONF |
| 2000/tcp | Cisco SCCP / тест скорости MikroTik |
| 4786/tcp | Cisco Smart Install |
| 6789/tcp | Тест скорости UniFi |
| 7547/tcp | TR-069 (управление провайдером) |
| 8291/tcp | MikroTik Winbox |
| 8728/tcp | MikroTik API |
| 8729/tcp | MikroTik API поверх TLS |
| 8843/tcp | Гостевой портал UniFi поверх TLS |
| 8880/tcp | Гостевой портал UniFi |
| 1812/udp | Аутентификация RADIUS |
| 1813/udp | Учёт RADIUS |
| 3478/udp * | STUN (UniFi) |
| 5678/udp * | Обнаружение соседей MikroTik |
| 10001/udp * | Обнаружение устройств Ubiquiti |

## Видеонаблюдение

| Порт | Обычная служба |
|---|---|
| 554/tcp | RTSP |
| 1935/tcp | RTMP |
| 4520/tcp | Устройство Hanwha (Samsung) |
| 7660/tcp | Hikvision ISUP |
| 8200/tcp | HTTP-служба Hikvision |
| 8554/tcp | RTSP (дополнительный) |
| 9000/tcp | Reolink: медиа / HTTP |
| 34567/tcp | XMEye / Xiongmai DVR |
| 34599/tcp | XMEye (мобильный доступ) |
| 37777/tcp | служба DVR/NVR Dahua |
| 37020/udp * | Обнаружение Hikvision SADP |
| 37778/udp | Данные Dahua (UDP) |
| 37810/udp | Обнаружение устройств Dahua |

## Протоколы обнаружения

| Порт | Обычная служба |
|---|---|
| 1900/udp * | SSDP / UPnP |
| 3702/udp * | WS-Discovery (ONVIF) |
| 5353/udp * | mDNS |
| 5355/udp | LLMNR |

## Телефония и домофоны

| Порт | Обычная служба |
|---|---|
| 1720/tcp | H.323 |
| 5038/tcp | Управление Asterisk |
| 5060/tcp | SIP |
| 5061/tcp | SIP поверх TLS |
| 2427/udp | MGCP |
| 4569/udp | IAX2 (Asterisk) |
| 5060/udp * | SIP |

## Контроль доступа

| Порт | Обычная служба |
|---|---|
| 4370/tcp | Терминал СКУД ZKTeco |
| 51211/tcp | Устройство Suprema BioStar |
| 4370/udp | Терминал СКУД ZKTeco |

## Печать

| Порт | Обычная служба |
|---|---|
| 515/tcp | Печать LPD |
| 631/tcp | Печать IPP |
| 9100/tcp | печать RAW |
| 631/udp | Обнаружение IPP |

## Автоматизация зданий и производства, интернет вещей

| Порт | Обычная служба |
|---|---|
| 102/tcp | Siemens S7 |
| 502/tcp | Modbus TCP |
| 1883/tcp | MQTT |
| 1911/tcp | Niagara Fox |
| 4840/tcp | OPC UA |
| 8883/tcp | MQTT поверх TLS |
| 20000/tcp | DNP3 |
| 41794/tcp | Управление Crestron |
| 41795/tcp | Терминал Crestron |
| 44818/tcp | EtherNet/IP |
| 2222/udp | EtherNet/IP I/O |
| 3671/udp * | KNXnet/IP |
| 5683/udp * | CoAP |
| 9600/udp | Omron FINS |
| 44818/udp | EtherNet/IP |
| 47808/udp * | BACnet/IP |
