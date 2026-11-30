Field Network Assistant (VMVFNA) for Windows 11, x64 and ARM64. Publisher: **VMV Systems**, https://vmvsys.net, max@vmvsys.net

[Русский перевод](https://github.com/mvvlasov/vmvfna/blob/main/docs/ru/release-notes.md)

## Downloads

| File | For |
|---|---|
| `VMVFNA-Setup-3011262236.exe` | installer, x64 (most computers) |
| `VMVFNA-Portable-3011262236.zip` | portable, x64 |
| `VMVFNA-Setup-3011262236-arm64.exe` | installer, ARM64 |
| `VMVFNA-Portable-3011262236-arm64.zip` | portable, ARM64 |

No .NET installation or driver is needed. The files are not code-signed.

## What is new

- **SNMP** v1, v2c and v3: GET, GETNEXT, GETBULK and walk, object names, export, access profiles kept in Windows Credential Manager.
- **Infrastructure**: switch tables, switch port of a device with confidence and evidence, LLDP and CDP, PoE diagnostics, hints for Dahua switches.
- **Topology** with the source of every link; export to SVG, JSON and CSV.
- **Packet capture** with the packet monitor of Windows, or with Npcap if you installed it.
- **RTSP** paths of common camera manufacturers with their sources.
- **Scan comparison** with switch port, VLAN, PoE and device facts; export to PDF, CSV and JSON.
- Documentation in English and Russian.

## Upgrade

Run the installer over the installed version. Settings, sites, devices and scans are kept.

## Not verified

- The ARM64 files were built but have not been run.
- Switches (including Dahua), PoE, LLDP and CDP, topology and RTSP paths were tested against simulations only.
- Npcap was not tested on Windows.
- The publisher name inside the program files of this build lacks its last letter; the next build corrects it.

Details: `docs/en/known-limitations.md` and `docs/PHASE3_TEST_REPORT.md` in the repository.
