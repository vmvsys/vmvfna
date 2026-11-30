# Builds and CI

[Русский](../ru/ci.md)

## What "verified" means

| Level | Meaning | Where |
|---|---|---|
| Cross-platform compile and tests | the projects build; portable logic and the headless interface are tested | Linux, macOS |
| Windows-targeted build | `win-x64` / `win-arm64` executables are produced; nothing is run | any system |
| Windows runtime check | integration tests and checks of the published program on a real Windows | `windows-checks`, `extended` |
| Installer check | install, start, uninstall, upgrade from the previous release | `package`, `extended` |
| Hardware check | physical adapters, switches, cameras | by people, [checklist](../PHASE3_HARDWARE_TEST_CHECKLIST.md); **CI never does this** |

## Workflows

| Workflow | Starts | Runner | Does | Artifacts (kept) |
|---|---|---|---|---|
| `ci` | push that changes code, tests or data; by hand | Linux | Release build with warnings as errors, core tests, interface tests except text fitting | none |
| `windows-checks` | push that changes the Windows project, diagnostics, manifest or Windows tests; by hand | Windows x64 | integration tests, self-test through the helper, interface check of the executable | reports on failure (3 days) |
| `package` | by hand | Windows x64 | installer and portable archive for x64 and ARM64, interface check, install/uninstall, upgrade from the previous release | packages and reports (7 days) |
| `extended` | by hand | Windows x64, optionally Windows 11 ARM64 | everything above plus all tests, neighbour container, SNMP service, runs without administrator rights, ARM64 execution | packages and reports (3 days) |

Documentation-only changes start nothing. `[skip ci]` in a commit message skips push workflows. A newer push cancels
the running one. NuGet packages are cached. No workflow publishes a release.

Text fitting tests run during development and in `extended`, because they depend on the fonts.

## Build locally

```bash
dotnet build FieldNetworkAssistant.slnx -c Release
dotnet test tests/FieldNetworkAssistant.Core.Tests -c Release
dotnet test tests/FieldNetworkAssistant.App.Tests -c Release
```

Optional: `FNA_SNMPD=<path to snmpd>` adds interoperability tests with Net-SNMP; `FNA_SCREENSHOTS=<folder>` saves
screenshots of the interface tests. Windows integration tests need `FNA_IT=1` and change the network configuration.

On Windows, packages are made with (Inno Setup 6 and Python required):

```powershell
./scripts/package.ps1 -Output "$pwd/out" -BuildNumber (git log -1 --format=%cd --date=format:%d%m%y%H%M)
./scripts/package.ps1 -Output "$pwd/out-arm64" -BuildNumber <the same> -Runtime win-arm64
```

## Cost

Prices and the free allowance were read on 30 November 2026 from GitHub's
[billing](https://docs.github.com/en/billing/concepts/product-billing/github-actions) and
[runner pricing](https://docs.github.com/en/billing/reference/actions-runner-pricing) pages: the free plan includes
$12 of compute per month; Linux 2-core $0.006 and Windows 2-core (x64 and ARM64) $0.010 per minute. Figures below are
run time multiplied by the price; GitHub rounds each job up to whole minutes, so invoices differ slightly.

### Before (28-29 November)

Every push ran the complete suite on Windows x64 and then ARM64, and binaries were stored for 90 days: 403 x64 and 466
ARM64 minutes in 22 runs, **$8.69** in two days.

### After

| Run | Measured duration | Cost |
|---|---|---|
| `ci` (Linux) | about 3.5 min (30 November) | $0.02 |
| `windows-checks` | 13 min (30 November) | $0.13 |
| `package`, x64 and ARM64 packages | 18.5 min (30 November, [report](../PHASE3_TEST_REPORT.md)) | $0.19 |
| `extended`, x64 only | about 37 min (29 November, similar steps) | $0.37 |
| `extended`, with ARM64 | about 85 min (29 November) | $0.85 |

An ordinary change now costs $0.02, a change of Windows-specific code $0.15, instead of about $0.85.

### Alternatives

None of these was set up; a paid service needs the owner's approval.

| Option | Free allowance | Remarks |
|---|---|---|
| Public repository on GitHub | standard hosted runners are free in public repositories ([billing](https://docs.github.com/en/billing/concepts/product-billing/github-actions)) | applies after the repository is published; larger runners are still charged |
| Self-hosted runner on your own Windows computer | no per-minute charge shown on the pages above | you maintain and secure the machine; do not attach it to a public repository that accepts outside pull requests |
| Azure DevOps | 1,800 min per month for a private project, after linking an Azure subscription ([source](https://learn.microsoft.com/en-us/azure/devops/pipelines/licensing/concurrent-jobs)) | second system to maintain |
| CircleCI | 30,000 credits per month, about 750 minutes of a medium Windows machine ([source](https://circleci.com/pricing/)) | second system to maintain |

Recommendation: keep GitHub Actions with the current triggers; it fits the free allowance at the present rate of work.
