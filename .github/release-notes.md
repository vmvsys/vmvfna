<!-- Draft for the next release. Not published; publish only when authorised. -->
Field Network Assistant (VMVFNA) for Windows 11, x64 and ARM64. Publisher: **VMV Systems**, https://vmvsys.net, max@vmvsys.net

[Русский перевод](https://github.com/mvvlasov/vmvfna/blob/main/docs/ru/release-notes-0112262121.md)

## Downloads

| File | For |
|---|---|
| `VMVFNA-Setup-0112262121.exe` | installer, x64 (most computers) |
| `VMVFNA-Portable-0112262121.zip` | portable, x64 |
| `VMVFNA-Setup-0112262121-arm64.exe` | installer, ARM64 |
| `VMVFNA-Portable-0112262121-arm64.zip` | portable, ARM64 |

No .NET installation or driver is needed. The files are not code-signed.

## What is new

- **Dashboard:** a tile for every network interface with its settings, Wi-Fi signal and current traffic.
- **Packet capture** built into Windows shows packets while they arrive.
- **TCP and UDP ports:** a catalog of 145 customary ports of services and manufacturers; UDP ports are asked in the
  scanner and by Identify.
- **SNMP:** agents are found on UDP 161 without any password; with your user name and password the program finds the
  authentication and encryption.
- **Topology:** the default gateway is drawn behind the access point or switch port of this computer.

## Upgrade

Copy the data folder `%LOCALAPPDATA%\VMVFNA` first. Run the installer over the installed version.

## Not verified

- The ARM64 files were built but have not been run.
- Upgrade from 0112260037 was not checked automatically.
- Real equipment and Wi-Fi: packets during capture, UDP ports, SNMP detection, topology. Npcap on Windows.

Details: `docs/en/known-limitations.md` and `docs/TEST_REPORT.md` in the repository.
