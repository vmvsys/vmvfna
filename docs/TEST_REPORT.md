# Test report

[Русский](ru/TEST_REPORT.md)

**Field Network Assistant (VMVFNA), build 0112260037**, commit `e72af73`, 1 December 2026: site profiles as the basis
of the program. Published as [release 0112260037](https://github.com/mvvlasov/vmvfna/releases/tag/0112260037); the
files are those built by [packaging run 46543164868](https://github.com/mvvlasov/vmvfna/actions/runs/46543164868).
The program code is that of `17efcc3`; the later commit changes documentation only.

## Files

| File | SHA-256 |
|---|---|
| `VMVFNA-Setup-0112260037.exe` (x64) | `2df39a7f3311c0ddce0d11373d37e6f4160809ffb7c7d269f7677b4895ad4c49` |
| `VMVFNA-Portable-0112260037.zip` (x64) | `999d57ba5c42e9c4c1198a32a674c8f4af23922779f33a2b95c396670b6ed3f0` |
| `VMVFNA-Setup-0112260037-arm64.exe` | `3063a82860ca2783a24476295d69d016dc206af4003e04b69e5eb505d8079b5c` |
| `VMVFNA-Portable-0112260037-arm64.zip` | `1951d69b44cc791d4b34311f64c8f6a12c846e1c67cc292b54f27df8d2dd16d7` |

## Running on Windows (x64, Windows Server 2025, virtual machine)

[Packaging run 46543164868](https://github.com/mvvlasov/vmvfna/actions/runs/46543164868), build 0112260037:

| Check | Result |
|---|---|
| Interface check of the program, including saving the guest profile | 31 / 31 |
| Self-test of the installed program through the elevated helper, including saving, opening and deleting profiles and a packet capture | 56 / 56 |
| Installer: install, publisher and version information, run, uninstall | passed (14 checks) |
| Upgrade from release 3011262236: sites became profiles, 150 devices and the favorite kept, old files unchanged | passed (9 checks) |
| Interface check of the upgraded program | 32 / 32 |

The previous run, [46513869204](https://github.com/mvvlasov/vmvfna/actions/runs/46513869204) at `173ec12`, found a
defect in the interface check itself (it was left waiting at the question about saving the profile); it is corrected.

The Windows integration tests were not repeated in this round; they last ran at commit `3123a2b` (32 passed,
4 skipped). The code of the Windows layer has not changed since.

## Outside Windows

| Check | Commit | Result |
|---|---|---|
| Release build, warnings are errors | `17efcc3` | passed |
| Core tests, macOS, including Net-SNMP | `173ec12` plus the final fix | 782 passed, 1 skipped (download from the IEEE) |
| Core tests, Linux CI [46513862109](https://github.com/mvvlasov/vmvfna/actions/runs/46513862109) | `173ec12` | 775 passed, 8 skipped (Net-SNMP not installed, IEEE) |
| Interface tests without text fitting, Linux CI, same run | `173ec12` | 90 passed |
| Interface tests, macOS, full set including text fitting in both languages | before the last two changes | 98 passed |
| Interface tests without text fitting, macOS | before the last change | 90 passed |
| Profile interface tests, macOS | `17efcc3` | 7 passed |

## Not tested

- ARM64: built and packaged, never run.
- On real Windows: applying the network setup of a profile (manual addresses, additional subnets), restoring a backup
  on another computer, dragging files from Explorer, opening stored files, Windows shutdown with unsaved work.
- Physical equipment: switches (including Dahua), cameras, Wi-Fi, network cards. Npcap.

See [known limitations](en/known-limitations.md) and the [hardware checklist](HARDWARE_TEST_CHECKLIST.md).
