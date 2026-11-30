# CI check: silent install, run the installed program, uninstall with an added address still present.
# Requires an elevated console on a disposable machine with a DHCP-configured Ethernet adapter.
param([Parameter(Mandatory)][string]$Folder, [Parameter(Mandatory)][string]$Reports, [string]$Suffix = "")
$ErrorActionPreference = "Stop"
$script:failures = 0
New-Item -ItemType Directory -Force $Reports | Out-Null
$report = Join-Path (Resolve-Path $Reports) "installer.txt"
Set-Content $report "VMVFNA installer check"

function Check([string]$name, [bool]$passed, [string]$detail = "") {
    if (-not $passed) { $script:failures++ }
    $line = "{0}  {1}  [{2}]" -f $(if ($passed) { "PASS" } else { "FAIL" }), $name, $detail
    Add-Content $report $line
    Write-Host $line
}

function Wait-Until([scriptblock]$condition, [int]$seconds) {
    for ($i = 0; $i -lt $seconds * 4; $i++) {
        if (& $condition) { return $true }
        Start-Sleep -Milliseconds 250
    }
    return $false
}

$build = (Get-Content (Join-Path $Folder "BUILD.txt")).Trim()
$setup = (Resolve-Path (Join-Path $Folder "VMVFNA-Setup-$build$Suffix.exe")).Path
$app = Join-Path $env:ProgramFiles "VMVFNA"
$exe = Join-Path $app "VMVFNA.exe"
$data = Join-Path $env:ProgramData "VMVFNA"
$shortcut = Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\VMVFNA.lnk"

$p = Start-Process $setup -ArgumentList "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/LOG=`"$report.setup.log`"" -PassThru -Wait
Check "Silent installation succeeds" ($p.ExitCode -eq 0) "exit $($p.ExitCode)"
Check "The program is installed in Program Files\VMVFNA" (Test-Path $exe) $exe
$same = (Test-Path $exe) -and ((Get-FileHash $exe).Hash -eq (Get-FileHash (Join-Path $Folder "VMVFNA.exe")).Hash)
Check "The installed file is identical to the portable one" $same
Check "A Start menu shortcut VMVFNA exists" (Test-Path $shortcut) $shortcut
$entry = Get-ItemProperty "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*" -ErrorAction SilentlyContinue |
    Where-Object { $_.PSObject.Properties.Name -contains "DisplayName" -and $_.DisplayName -eq "Field Network Assistant (VMVFNA)" }
Check "Windows lists the product, its publisher and the build as version" ($null -ne $entry -and $entry.DisplayVersion -eq $build -and $entry.Publisher -eq "VMV Systems") "$($entry.DisplayName) $($entry.DisplayVersion) / $($entry.Publisher)"
$info = (Get-Item $exe).VersionInfo
Check "File properties show the product, publisher and version" ($info.ProductName -eq "Field Network Assistant" -and $info.CompanyName -eq "VMV Systems" -and $info.ProductVersion -eq $build) "$($info.ProductName) / $($info.CompanyName) / $($info.ProductVersion) / $($info.FileVersion)"

& "$PSScriptRoot\run-app.ps1" -Exe $exe -Arguments "--verify", "`"$(Join-Path (Resolve-Path $Reports) 'installed')`"", "--force-helper"
$verifyExit = $LASTEXITCODE
$verify = Join-Path $Reports "installed\verify.txt"
if (Test-Path $verify) { Get-Content $verify | Write-Host }
Check "The installed program passes its self-test through the helper" ($verifyExit -eq 0)
Check "The protected data folder is ProgramData\VMVFNA" (Test-Path (Join-Path $data "helper.log")) $data

# Leave one address behind, as after a crash of an elevated instance, then uninstall.
# Some runners also have a physical adapter without an IP stack (the network card behind accelerated networking),
# so take the one that actually gets its IPv4 configuration from DHCP.
$adapter = Get-NetAdapter -Physical | Where-Object Status -eq "Up" | Where-Object {
    (Get-NetIPInterface -InterfaceIndex $_.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue).Dhcp -eq "Enabled"
} | Select-Object -First 1
Check "There is a physical adapter configured by DHCP" ($null -ne $adapter) "$($adapter.Name)"
$before = (Get-NetIPInterface -InterfaceIndex $adapter.ifIndex -AddressFamily IPv4).Dhcp
$address = "172.31.251.249"
$hold = Start-Process $exe -ArgumentList "--verify-hold", $address, "--adapter", $adapter.InterfaceGuid, "--direct" -PassThru
$present = { $null -ne (Get-NetIPAddress -IPAddress $address -ErrorAction SilentlyContinue | Where-Object AddressState -eq "Preferred") }
$added = Wait-Until $present 40
Start-Sleep -Seconds 2
if (-not $hold.HasExited) { $hold.Kill(); $hold.WaitForExit() }
Check "An added address is still present after the program was killed" ($added -and (& $present))

$uninstaller = Join-Path $app "unins000.exe"
Start-Process $uninstaller -ArgumentList "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART" -Wait
$gone = Wait-Until { -not (Test-Path $app) } 60
Check "Uninstallation removes the program folder" $gone
Check "Uninstallation removes the added address" ($null -eq (Get-NetIPAddress -IPAddress $address -ErrorAction SilentlyContinue))
$after = (Get-NetIPInterface -InterfaceIndex $adapter.ifIndex -AddressFamily IPv4).Dhcp
Check "DHCP is still enabled afterwards" ($before -eq "Enabled" -and $after -eq "Enabled") "$before -> $after"
Check "ProgramData\VMVFNA and the shortcut are removed" (-not (Test-Path $data) -and -not (Test-Path $shortcut))
Get-NetIPAddress -IPAddress $address -ErrorAction SilentlyContinue | Remove-NetIPAddress -Confirm:$false

Add-Content $report "RESULT: $script:failures failed"
Write-Host "RESULT: $script:failures failed"
exit $(if ($script:failures -eq 0) { 0 } else { 1 })
