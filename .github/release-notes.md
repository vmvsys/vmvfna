<!-- Draft for the next release. Not published. Replace {VERSION} and {COMMIT} when a release is authorised. -->
**Field Network Assistant (VMVFNA) {VERSION}** (commit `{COMMIT}`), VMV System. Windows 11 x64 and ARM64.
No .NET installation or driver needed.

## New

- **SNMP**: v1 added; GET, GETNEXT, GETBULK and walk; object names and ready sets; export; credential profiles per
  site in Windows Credential Manager; AES-192/256 and 3DES.
- **Infrastructure**: reading switch tables; switch port of a device with confidence and evidence; LLDP and CDP over
  SNMP and from the cable; PoE diagnostics. Hints for Dahua switches.
- **Topology** with the source of every link; export to SVG, JSON, CSV.
- **Packet capture** with the packet monitor of Windows, or with Npcap if you installed it; protocol view and filters.
- **RTSP**: documented paths of manufacturers with their sources.
- **Scan comparison**: switch port, VLAN, PoE, model, firmware, links; export to PDF, CSV, JSON.
- About page; reports with infrastructure and topology.
- Downloads are now an installer and a portable zip archive. Documentation in English and Russian.

## Not verified on hardware

Switches (including Dahua), PoE, LLDP/CDP, topology and RTSP paths were tested against simulations only; Npcap was
not tested on Windows. See docs/en/known-limitations.md and docs/PHASE3_TEST_REPORT.md in the
repository.

## Upgrade

Run the installer over the installed version; settings, sites, devices and scans are kept.
Details: docs/en/installation.md. Files are not code-signed.

---

## По-русски

- **SNMP**: добавлена версия 1; GET, GETNEXT, GETBULK и walk; имена объектов и готовые наборы; выгрузка; профили
  доступа объекта в диспетчере учётных данных Windows; AES-192/256, 3DES.
- **Инфраструктура**: чтение таблиц коммутаторов; порт коммутатора для устройства с достоверностью и основаниями;
  LLDP и CDP по SNMP и по кабелю; диагностика PoE. Подсказки для коммутаторов Dahua.
- **Топология** с источником каждой связи; выгрузка в SVG, JSON, CSV.
- **Захват пакетов** монитором пакетов Windows или установленным вами Npcap; разбор протоколов и фильтры.
- **RTSP**: документированные пути производителей с источниками.
- **Сравнение сканирований**: порт, VLAN, PoE, модель, прошивка, связи; выгрузка в PDF, CSV, JSON.
- Страница «О программе»; разделы инфраструктуры и топологии в отчётах.
- Файлы выпуска: установщик и переносной zip-архив. Документация на русском и английском.

Коммутаторы (в том числе Dahua), PoE, LLDP/CDP, топология и пути RTSP проверены только на имитации; Npcap в Windows
не проверялся. Подробнее: docs/ru/known-limitations.md.
