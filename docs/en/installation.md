# Installation and upgrade

[Russian](../ru/installation.md)

No separate .NET installation and no driver is needed. Npcap is needed only for packet capture with a live view and
libpcap filters; without it capture uses the tools built into Windows.

| Variant | File | Location |
|---|---|---|
| **Installer, x64** (most computers) | `VMVFNA-Setup-<version>.exe` | `C:\Program Files\VMVFNA`, VMVFNA in the Start menu, removal through Settings -> Apps |
| Installer, ARM64 | `VMVFNA-Setup-<version>-arm64.exe` | the same, for laptops with ARM processors |
| Portable | `VMVFNA-Portable-<version>.zip` (x64) or `VMVFNA-Portable-<version>-arm64.zip`, containing `VMVFNA.exe` | extract anywhere, preferably where ordinary programs cannot write |

Requirements: Windows 11 (the program also accepts Windows 10 version 2004, which has not been tested). The installer
uses English or Russian according to the Windows language.

The files are not code-signed, so SmartScreen may warn: "More info" -> "Run anyway". Compare the SHA-256 checksum of a
download with the one published next to it.

## Upgrade

Run the new installer over the installed version; it offers to close a running program. Settings, devices, favorites,
notes and saved scans are kept in `%LOCALAPPDATA%\VMVFNA`. Sites of earlier versions are copied into
[profiles](profiles.md#earlier-versions) at the first start; the old files stay unchanged.

To move to another computer, use **Back up everything** and **Restore from backup** ([profiles](profiles.md#backup-and-moving-to-another-computer)).

Copy that folder before upgrading if you may want to go back. Switch data (`infrastructure.json`) and SNMP profiles are
added to the existing files; earlier versions do not read them and may drop the SNMP profiles if you return to them.

## Removal

Uninstalling removes the IP addresses added by the program and the folder `C:\ProgramData\VMVFNA`. Your data in
`%LOCALAPPDATA%\VMVFNA` and passwords saved in Windows Credential Manager remain.
