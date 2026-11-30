# Test report

[Русский](ru/TEST_REPORT.md)

State of commit `17efcc3` (build number 0112260035), 1 December 2026: site profiles as the basis of the program.
**This build is not released and has not completed its checks on Windows.**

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

## Running on Windows (x64, Windows Server 2025, virtual machine)

[Packaging run 46513869204](https://github.com/mvvlasov/vmvfna/actions/runs/46513869204), commit `173ec12`:

| Check | Result |
|---|---|
| Self-test of the installed program through the elevated helper, including saving, opening and deleting profiles | 56 / 56 |
| Installer: install, run, uninstall | passed |
| Upgrade from release 3011262236: the sites became profiles, 221 devices and the favorite kept, old files unchanged | passed |
| Interface check of the program | 28 / 29 |
| Interface check on the upgraded data | 29 / 30 |

The failed step in both interface checks was the check itself: it saved a profile while monitoring was running, and at
closing the program asked whether to update the profile, with nobody to answer. Commit `17efcc3` makes the check close
without the question. **The checks on Windows were not repeated after it**:
[run 46518327763](https://github.com/mvvlasov/vmvfna/actions/runs/46518327763) was not started by GitHub because of
the account's Actions spending limit.

## Not tested

- The installer and portable packages of `17efcc3` from GitHub (not produced). Portable archives cross-built on macOS
  have never been run.
- ARM64.
- On real Windows: applying the network setup of a profile (manual addresses, additional subnets), restoring a backup
  on another computer, dragging files from Explorer, opening stored files, Windows shutdown with unsaved work.
- Physical equipment: switches (including Dahua), cameras, Wi-Fi, network cards. Npcap.

See [known limitations](en/known-limitations.md) and the [hardware checklist](HARDWARE_TEST_CHECKLIST.md).
