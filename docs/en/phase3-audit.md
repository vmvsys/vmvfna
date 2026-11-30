# Phase 3 audit

[Русский](../ru/phase3-audit.md) · This describes the state **before** phase 3; for the outcome see the
[test report](../PHASE3_TEST_REPORT.md).

Date: 30 November 2026. Baseline: commit `d158746` (release 2911262306 was built from `6c66131`).
Method: reading the source, tests, workflows and documentation. Line counts: about 32,000 lines of product code and
12,000 lines of tests.

## Structure

| Project | Content |
|---|---|
| `src/FieldNetworkAssistant.Core` | platform independent logic: addressing, configuration broker, scanning, diagnostics, ONVIF, RTSP, SNMP, SSDP, Wi-Fi, inventory, sites, fingerprinting, monitoring, localization |
| `src/FieldNetworkAssistant.Windows` | Windows APIs: IP Helper, ARP, ICMP, DHCP, routes, Wi-Fi, credential store, elevated helper |
| `src/FieldNetworkAssistant.Reports` | PDF, HTML, CSV and JSON reports |
| `src/FieldNetworkAssistant.App` | Avalonia user interface (MVVM), diagnostics modes |
| `tests/*` | Core tests (portable), headless interface tests, Windows integration tests |

Persistence is JSON files written atomically (`Core/Persistence/JsonStore.cs`); there is no database. Schema changes
are additive properties with defaults, so older files keep loading.

## Feature coverage matrix

| Feature | Status at the audit | Existing implementation | Required changes |
|---|---|---|---|
| SNMPv1 | Missing | `Snmp/SnmpMessage.cs` parses version 0 but the client never sends it | add version, error handling of v1 |
| SNMPv2c | Partially implemented | `Snmp/SnmpClient.cs` (GET only) | GETNEXT, GETBULK, WALK |
| SNMPv3 (noAuthNoPriv, authNoPriv, authPriv) | Partially implemented | `Snmp/SnmpClient.cs`, `Snmp/SnmpSecurity.cs`: MD5, SHA-1, SHA-2, DES, AES-128 | reusable session for walks, context name, AES-192/256 |
| OID definitions | Missing | OIDs are constants in `Snmp/SnmpSystem.cs` | data file with names, types and tables; user extensions |
| SNMP credential profiles | Partially implemented | per-device secrets in Windows Credential Manager (`App/ViewModels/SnmpViewModel.cs`, `Windows/WindowsCredentialStore.cs`) | named profiles per site and device, removal, export without secrets |
| SNMP page | Implemented but requiring improvement | `App/Views/SnmpView.axaml`: system group only | operations, profiles, OID table, copy, export |
| Interface, bridge, VLAN, LAG, entity tables | Missing | - | collectors over WALK |
| Switch Port Mapper | Missing | MAC addresses come from `Scanning` (ARP) and `Inventory` | new engine, uses the collectors |
| LLDP/CDP (through SNMP) | Missing | - | LLDP-MIB and CISCO-CDP-MIB readers |
| LLDP/CDP (frames on the wire) | Missing | no packet capture exists | decoders, fed by packet capture |
| Network topology | Missing | - | graph model, builder, view |
| PoE diagnostics | Missing | - | POWER-ETHERNET-MIB and vendor readers |
| Packet capture | Missing | - | capture backends, decoder, filters, page |
| Scan comparison | Implemented but requiring improvement | `Sites/ScanSnapshot.cs` (`ScanComparer`), Sites page, tests in `SiteTests.cs` | more fields, statuses including "not collected", summary, export |
| RTSP tester | Fully implemented (test steps, video arrival) | `Rtsp/*`, `App/ViewModels/RtspViewModel.cs` | vendor and model selection |
| RTSP vendor path library | Missing | one example path in the address field placeholder | data file with sources, templates, document |
| Device inventory | Fully implemented, reusable | `Inventory/DeviceInventory.cs`; automatic facts separate from user fields (`Enrich`) | add switch port, VLAN, PoE, neighbours |
| Fingerprinting | Fully implemented, reusable | `Fingerprinting/*`, `data/fingerprint-rules.json` | use LLDP capabilities as evidence |
| Site profiles and scan history | Fully implemented, reusable | `Sites/SiteManager.cs` | store infrastructure data and SNMP profile metadata |
| Reports | Fully implemented, reusable | `Reports/*` | sections for ports, topology, PoE, comparison |
| English and Russian | Fully implemented | `Core/Localization`; a test requires a translation for every text | every new text |
| About page, publisher identity | Partially implemented | window title and Settings show the version; installer publisher is "VMVFNA" | product name, owner, website, contact everywhere |
| English-first repository | Missing | documentation is in Russian | English documentation with Russian equivalents, community files |

## Reused without change

Interface selection and source address binding (`Net/Interfaces.cs`, `SourceChoice`), the elevated helper and its
protocol (`Broker/*`), secure credential storage, report document model, localization, logging, bounded concurrency of
the scanner, the layout audit used by interface tests.

## Technical risks

| Risk | Consequence | Handling |
|---|---|---|
| SNMP table layouts differ between vendors (per-VLAN bridge tables on Cisco, FDB identifiers that are not VLAN numbers) | wrong or empty port mapping | resolve every link of the chain from tables, show evidence and confidence, never guess |
| No switches, PoE switches or cameras available to the developer | behaviour on hardware unknown | protocol fixtures and simulated agents; hardware checklist; documented as untested |
| Windows does not hand LLDP/CDP frames to ordinary programs | no direct observation without capture | SNMP is the main source; frames are decoded from captures |
| Npcap may not be redistributed without an OEM licence | cannot ship a capture driver | optional: detect an installed Npcap; use the capture tool built into Windows otherwise |
| Large walks on busy switches | slow, load on the device | bulk requests, limits, cancellation, progress |

## CI cost (measured from run history)

| Runner | Minutes used (22 runs, 28-29 November) | Price per minute | Cost |
|---|---|---|---|
| Windows x64 | 403 | $0.010 | $4.03 |
| Windows ARM64 | 466 | $0.010 | $4.66 |
| Linux | 0 | $0.006 | $0 |

The free plan includes $12 of compute per month, 500 MB of artifact storage and 10 GB of cache
([billing](https://docs.github.com/en/billing/concepts/product-billing/github-actions),
[prices](https://docs.github.com/en/billing/reference/actions-runner-pricing), read 30 November 2026). 4.4 GB of
binary artifacts were being stored. Causes: every push ran the complete suite twice (x64, then ARM64), interface
tests ran on Windows although they are portable, and binaries were kept for 90 days.

## Repository cleanup needed

- Documentation only in Russian; two audit/checklist documents of a finished phase in `docs/`.
- No `CONTRIBUTING.md`, `SECURITY.md`, issue or pull request templates, no licence file.
- No secrets, personal paths or tool references were found in tracked files (searched on 30 November 2026). Older
  commit messages carry tool trailers; history is not rewritten.
