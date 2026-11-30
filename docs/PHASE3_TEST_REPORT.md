# Phase 3 test report

[Русский](ru/PHASE3_TEST_REPORT.md)

**Field Network Assistant (VMVFNA), build 3011262236**, commit `1528951`, 30 November 2026.
No release was published: the files are artifacts of
[packaging run 46497108373](https://github.com/mvvlasov/vmvfna/actions/runs/46497108373) (kept 7 days).

## Files

| File | SHA-256 |
|---|---|
| `VMVFNA-Setup-3011262236.exe` (x64) | `8c1c30c4848da57498d3bf40854a220ee843805f330d1e384621c4ce785adadf` |
| `VMVFNA-Portable-3011262236.zip` (x64) | `2899c218a46d6aefe9a0d6855809b7b59bef2bf11af9fedb0e7da81ade95d400` |
| `VMVFNA-Setup-3011262236-arm64.exe` | `dec8f6f5d657ea033ea285101651e99bafa805ff0ffdf2ef9b1203842e5b0f3d` |
| `VMVFNA-Portable-3011262236-arm64.zip` | `7ba16d93543548b09b7c7d4206c7b0375a9bd2c112ee1adcdda8b3d730e9db9c` |

## By level of verification

### Compile and tests outside Windows

| Check | Result |
|---|---|
| Release build, warnings are errors (macOS and Linux) | passed |
| Core tests, macOS, including Net-SNMP | 744 passed, 1 skipped (download from the IEEE) |
| Core tests, Linux CI [46497112357](https://github.com/mvvlasov/vmvfna/actions/runs/46497112357) | 737 passed, 8 skipped (Net-SNMP not installed, IEEE) |
| Interface tests without text fitting, Linux CI, same run | 83 passed |
| Interface tests, macOS, full set of 92, before the last changes | 91 passed, 1 failed: an outdated expected list of report sections; corrected |
| Affected interface tests, macOS, after the correction | 19 passed |
| Infrastructure and text fitting tests, macOS, after the last change | 20 passed |

The full set of 92 interface tests was not repeated on macOS after the last changes.

### Windows build

x64 and ARM64 installers and portable archives were produced.

### Running on Windows (x64, Windows Server 2025, virtual machine)

| Check | Build | Result |
|---|---|---|
| Windows integration tests, real network stack, including the packet monitor | commit `3123a2b`, [run 46492886148](https://github.com/mvvlasov/vmvfna/actions/runs/46492886148) | 32 passed, 4 skipped (no neighbour container, SNMP service or second adapter) |
| Interface check of the published executable | 3011262236 | 30 / 30 |
| Self-test of the installed program through the elevated helper, including a packet capture (8 packets) and SNMP profile storage | 3011262236 | 56 / 56 |
| Installer: install, publisher and version information, run, uninstall | 3011262236 | passed (14 checks) |
| Upgrade from release 2911262306: data unchanged, 224 devices kept | 3011262236 | passed (9 checks) |
| Interface check of the upgraded program | 3011262236 | 31 / 31 |

The previous release itself passed 29 of 30 checks on the same machine; the failing one (traceroute graph) is the known
one of that release. The Windows integration tests were not repeated after commit `3123a2b`; the later changes are the
broker operation below, covered by a core test and the self-test, and one column width.

## Defects found by these checks and corrected

| Defect | Found by | Correction |
|---|---|---|
| Capture with the packet monitor of Windows did not work from the program: the broker did not implement the operation. Tests had used a substitute for the broker | self-test on Windows | implemented; the test now uses the real broker through the helper protocol |
| Column title "Neighbours" cut off with Windows fonts | interface check on Windows | wider column |

Corrected during development of the new functions: slow topology building for large networks; this computer merged
with a switch sharing an address; selections lost when pages were reopened; truncated packets not always marked; the
capture method not reverting when Npcap disappeared.

## Not tested

- **ARM64: built and packaged, never run** in this phase.
- The `extended` workflow, including its changes to packaging, was not run.
- No physical hardware: switches (including Dahua), PoE, cameras, network cards, Wi-Fi.
- **Npcap on Windows.**
- LLDP/CDP from a real switch, RTSP vendor paths on real cameras, MD5 with AES-256 and with 3DES.
- Windows 11 on x64, Russian Windows, display scaling on a real screen.

See [known limitations](en/known-limitations.md) and the [hardware checklist](PHASE3_HARDWARE_TEST_CHECKLIST.md).

## Phase 3 results

| # | Item | Result | Where |
|---|---|---|---|
| 1 | Audit matrix | done | [audit](en/phase3-audit.md) |
| 2 | Reused functions | interface selection, helper, credential storage, reports, localization, scanner limits, layout audit | [audit](en/phase3-audit.md) |
| 3 | New functions | SNMP operations and profiles, switches, port mapping, LLDP/CDP, topology, PoE, capture, RTSP paths, extended comparison, About | [guide](en/user-guide.md) |
| 4 | Defects corrected | see above; no defect of previously released functions was identified | this report |
| 5 | SNMP support matrix | v1, v2c, v3 | [SNMP](en/snmp.md) |
| 6 | Port mapper capabilities | chain, confidence, evidence; simulation only | [infrastructure](en/infrastructure.md) |
| 7 | LLDP/CDP | SNMP and cable | [infrastructure](en/infrastructure.md#lldp-and-cdp) |
| 8 | PoE MIB coverage | POWER-ETHERNET-MIB, Cisco extension | [infrastructure](en/infrastructure.md#power-over-ethernet) |
| 9 | Capture implementation and licensing | packet monitor; optional Npcap, not bundled | [capture](en/packet-capture.md) |
| 10 | RTSP database | 12 manufacturers, 22 profiles, with sources | [paths](RTSP_VENDOR_PATHS.md) |
| 11 | Topology | five link classes, export | [infrastructure](en/infrastructure.md#topology) |
| 12 | CI cost | $8.69 in two days before; $0.02 to $0.19 per run now | [CI](en/ci.md#cost) |
| 13 | Updated workflows | `ci`, `windows-checks`, `package`, `extended` | [CI](en/ci.md#workflows) |
| 14 | Documentation in English and Russian | done | [README](../README.md) |
| 15 | Repository clean-up | obsolete Russian root documents and phase 2 audit, checklist and report replaced; English-first with Russian equivalents; community files; build telemetry off; no tool references or secrets in tracked files; no licence file (decision open) | [licensing](en/licensing.md) |
| 16 | Release clean-up | releases 2911262013, 2911260345, 2811261854 and 2811261707 deleted (their tags remain); release 2911262306 kept with its installers and portable archives only (x64 and ARM64), the other 10 files removed; nothing new published | — |
| 17 | Test report | this document | |
| 18 | Limitations | done | [limitations](en/known-limitations.md) |
| 19 | Installation and upgrade | done | [installation](en/installation.md) |
| 20 | Windows installer | x64 and ARM64 | files above |
| 21 | Portable package | x64 and ARM64 | files above |

## Privacy review

The program connects to the devices and networks the user works with, resolves host names through Windows, and
downloads the manufacturer list from the IEEE only on request. It has no telemetry or update check. Secrets stay in
Windows Credential Manager or memory. A build-time telemetry task of the interface library was switched off.
