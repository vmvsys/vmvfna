# Test report

[Русский](ru/TEST_REPORT.md)

**Field Network Assistant (VMVFNA), build 0112262121**, commit `73484e3`, 1 December 2026: interface tiles on the
dashboard, packets shown during capture, finding SNMP agents and algorithms, the topology through the access point,
TCP and UDP ports. Published as [release 0112262121](https://github.com/mvvlasov/vmvfna/releases/tag/0112262121); the files are those built by
[packaging run 46713844129](https://github.com/mvvlasov/vmvfna/actions/runs/46713844129).

## Files

| File | SHA-256 |
|---|---|
| `VMVFNA-Setup-0112262121.exe` (x64) | `5800478be6b2c66b8eaad2f68c3eb79cddea7fcda2564b3ffb810f3dc8d0434b` |
| `VMVFNA-Portable-0112262121.zip` (x64) | `2e497f9f247fbe0fa6d8ce38e84609e1a13c223ca61e27e721ffc17ba01bb722` |
| `VMVFNA-Setup-0112262121-arm64.exe` | `01a2bb7ca394ec12d4c8915b3f94a49be55db972c4af2861dbf16ea9f2ac1899` |
| `VMVFNA-Portable-0112262121-arm64.zip` | `41cbe75d4298b522d9834f1a76a0f11f8b83196da0d83ae0c64f7296f9c06278` |

## Running on Windows (x64, Windows Server 2025, virtual machine)

[Packaging run 46713844129](https://github.com/mvvlasov/vmvfna/actions/runs/46713844129), build 0112262121:

| Check | Result |
|---|---|
| Interface check of the program, including the interface tiles with traffic totals | 31 / 31 |
| Self-test of the installed program through the elevated helper, including packets shown during a capture, a UDP port that answers and one that does not | 59 / 59 |
| Installer: install, publisher and version information, run, uninstall | passed (14 checks) |
| Upgrade from release 3011262236: 237 devices and the favorite kept | passed (9 checks) |
| Interface check of the upgraded program | 32 / 32 |

The Windows integration tests were not repeated in this round; they last ran at commit `3123a2b` (32 passed,
4 skipped).

## Outside Windows (macOS)

| Check | Result |
|---|---|
| Release build, warnings are errors | passed |
| Core tests, including Net-SNMP | 818 passed, 1 skipped (download from the IEEE) |
| Interface tests without text fitting | 92 passed |
| Text fitting in both languages | 9 passed, before the last change of three shorter labels |

The Linux checks were not run for this commit.

## Not tested

- Upgrade from release **0112260037**: the automatic check starts from 3011262236. Copy the data folder first.
- ARM64: built and packaged, never run.
- Packets during capture on Windows 11, on a physical card and on Wi-Fi; under heavy traffic.
- UDP questions and detecting SNMP algorithms against real devices, including Ubiquiti and Dahua.
- The dashboard and the topology with real Wi-Fi.
- On real Windows: applying the network setup of a profile, restoring a backup on another computer, dragging files
  from Explorer, opening stored files, Windows shutdown with unsaved work.
- Npcap.

See [known limitations](en/known-limitations.md) and the [hardware checklist](HARDWARE_TEST_CHECKLIST.md).
