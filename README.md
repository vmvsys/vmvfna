# Field Network Assistant (VMVFNA)

Windows 11 program (x64 and ARM64) for work on a site network. It keeps one chosen interface (Ethernet, USB Ethernet, or Wi-Fi) in several IPv4 subnets at once without turning DHCP off, finds devices, reads switches, draws the network, records packets, and writes reports.

Publisher: VMV Systems, <https://vmvsys.net>, <max@vmvsys.net>

Russian translation: [docs/ru.md](docs/ru.md).

## Requirements

- To run: Windows 11, x64 or ARM64. The program also starts on Windows 10 version 2004; that version has not been tested.
- To build: the .NET SDK named in [global.json](global.json).
- To build the installer and the portable archive: Windows, Inno Setup 6, and Python. Details are in [builds and CI](docs/en/ci.md).
- A separate .NET runtime is not required. No driver is required. Npcap is optional and is not part of the package; without it, packet capture uses the tools built into Windows.

## Build

```bash
dotnet build FieldNetworkAssistant.slnx -c Release
dotnet test tests/FieldNetworkAssistant.Core.Tests -c Release
dotnet test tests/FieldNetworkAssistant.App.Tests -c Release
```

On Windows:

```powershell
./scripts/package.ps1 -Output "$pwd/out" -BuildNumber (git log -1 --format=%cd --date=format:%d%m%y%H%M)
```

ARM64 uses `-Runtime win-arm64` with the same build number. The version is the build time written as `DDMMYYHHmm`.

## What a release contains

| File | Contents |
|---|---|
| `VMVFNA-Setup-<version>.exe` | installer, x64 |
| `VMVFNA-Portable-<version>.zip` | portable executable, x64 |
| `VMVFNA-Setup-<version>-arm64.exe` | installer, ARM64 |
| `VMVFNA-Portable-<version>-arm64.zip` | portable executable, ARM64 |

The portable archive contains `VMVFNA.exe`, `THIRD-PARTY-NOTICES.txt`, this README, and the Russian translation. The installer places the program in `C:\Program Files\VMVFNA`. The files are not code-signed, so SmartScreen may warn. Compare the SHA-256 published with the release.

## Documentation

- [User guide](docs/en/user-guide.md)
- [Installation and upgrade](docs/en/installation.md)
- [Builds and CI](docs/en/ci.md)
- [Known limitations](docs/en/known-limitations.md)
- [Security](SECURITY.md)

## Licence

MIT. Copyright 2026 VMV Systems. See [LICENSE](LICENSE). Third-party components keep their own licences ([list](docs/en/dependencies.md)). Noto Sans stays under the SIL Open Font License. The IEEE manufacturer list is the public listing; IEEE does not assert copyright in it. Their texts are delivered in `THIRD-PARTY-NOTICES.txt`.
