Field Network Assistant (VMVFNA) for Windows 11, x64 and ARM64. Publisher: **VMV Systems**, https://vmvsys.net, max@vmvsys.net

[Русский перевод](https://github.com/mvvlasov/vmvfna/blob/main/docs/ru/release-notes-0112260037.md)

## Downloads

| File | For |
|---|---|
| `VMVFNA-Setup-0112260037.exe` | installer, x64 (most computers) |
| `VMVFNA-Portable-0112260037.zip` | portable, x64 |
| `VMVFNA-Setup-0112260037-arm64.exe` | installer, ARM64 |
| `VMVFNA-Portable-0112260037-arm64.zip` | portable, ARM64 |

No .NET installation or driver is needed. The files are not code-signed.

## What is new

- **Site profiles are the basis of the program.** It starts with an empty guest profile; opening a profile switches
  everything to that site and offers its network setup. Closing or switching asks what to do with unsaved changes.
- **Back on a site:** the last scan is shown at once, the next one marks what changed; the results of every tool are
  kept and compared between visits.
- **Notes** with attached files and a **file manager** with comments for configuration backups, per profile.
- **Backup and restore** of all profiles, files and settings.
- Profiles are plain files in the data folder.
- Publisher name corrected to VMV Systems.

## Upgrade

Copy the data folder `%LOCALAPPDATA%\VMVFNA` first. Run the installer over the installed version. Sites become profiles at the first start; the old files are kept.

## Not verified

- The ARM64 files were built but have not been run.
- Real equipment: switches, cameras, Wi-Fi, USB Ethernet. Npcap on Windows.
- On Windows: applying a profile's network setup, restoring a backup on another computer, dragging files in,
  opening stored files, shutting down with unsaved changes.

Details: `docs/en/known-limitations.md` and `docs/TEST_REPORT.md` in the repository.
