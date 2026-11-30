# CI check: install the previous release, let it write real user data, install the new build over it and confirm that
# the data is untouched and read correctly. Requires an elevated console on a disposable machine.
param(
    [Parameter(Mandatory)][string]$Previous,   # installer of the previous release
    [Parameter(Mandatory)][string]$Folder,     # folder with the new build
    [Parameter(Mandatory)][string]$Reports
)
$ErrorActionPreference = "Stop"
$script:failures = 0
New-Item -ItemType Directory -Force $Reports | Out-Null
$Reports = (Resolve-Path $Reports).Path
$report = Join-Path $Reports "upgrade.txt"
Set-Content $report "VMVFNA upgrade check"

function Check([string]$name, [bool]$passed, [string]$detail = "") {
    if (-not $passed) { $script:failures++ }
    $line = "{0}  {1}  [{2}]" -f $(if ($passed) { "PASS" } else { "FAIL" }), $name, $detail
    Add-Content $report $line
    Write-Host $line
}

$app = Join-Path $env:ProgramFiles "VMVFNA"
$exe = Join-Path $app "VMVFNA.exe"
$entries = {
    Get-ItemProperty "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*" -ErrorAction SilentlyContinue |
        Where-Object { $_.PSObject.Properties.Name -contains "DisplayName" -and $_.DisplayName -in "VMVFNA", "Field Network Assistant (VMVFNA)" }
}
$silent = "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART"

$p = Start-Process (Resolve-Path $Previous).Path -ArgumentList $silent -PassThru -Wait
$old = (& $entries).DisplayVersion
Check "The previous release installs" ($p.ExitCode -eq 0 -and (Test-Path $exe)) $old

# The previous program itself creates settings, a device list and a favorite.
$work = Join-Path $Reports "old"
& "$PSScriptRoot\run-app.ps1" -Exe $exe -Arguments "--ui-check", "`"$work`""
$data = Join-Path $work "data"
$devices = Join-Path $data "devices.json"
$written = (Test-Path $devices) -and (Test-Path (Join-Path $data "settings.json"))
Check "The previous release wrote user data" $written $data
if (-not $written) { exit 1 }
$count = @((Get-Content $devices -Raw | ConvertFrom-Json).Devices).Count
$favorites = @((Get-Content $devices -Raw | ConvertFrom-Json).Devices | Where-Object IsFavorite).Count
$before = Get-ChildItem $data -Filter *.json | ForEach-Object { "$($_.Name) $((Get-FileHash $_.FullName).Hash)" } | Sort-Object

$build = (Get-Content (Join-Path $Folder "BUILD.txt")).Trim()
$setup = (Resolve-Path (Join-Path $Folder "VMVFNA-Setup-$build.exe")).Path
$p = Start-Process $setup -ArgumentList $silent -PassThru -Wait
$entry = @(& $entries)
Check "The new version installs over the previous one" ($p.ExitCode -eq 0) "exit $($p.ExitCode)"
Check "Windows lists one program, in the new version" ($entry.Count -eq 1 -and $entry[0].DisplayVersion -eq $build) "$($entry.Count) entry: $old -> $($entry[0].DisplayVersion)"
$after = Get-ChildItem $data -Filter *.json | ForEach-Object { "$($_.Name) $((Get-FileHash $_.FullName).Hash)" } | Sort-Object
Check "The installer left the user data unchanged" (($before -join ";") -eq ($after -join ";")) "$($before.Count) file(s)"

$env:VMVFNA_DATA_DIR = $data
$check = Join-Path $Reports "data-check.txt"
& "$PSScriptRoot\run-app.ps1" -Exe $exe -Arguments "--check-data", "`"$check`"" -TimeoutSeconds 90
$read = if (Test-Path $check) { Get-Content $check -Raw } else { "" }
Write-Host $read
Check "The new version reads every device and favorite" ($read -match "devices=$count favorites=$favorites " -and $read -match "RESULT: data read") "$count device(s), $favorites favorite(s)"

# And it runs normally on that data.
$ui = Join-Path $Reports "new"
New-Item -ItemType Directory -Force $ui | Out-Null
Copy-Item $data (Join-Path $ui "data") -Recurse
Remove-Item Env:VMVFNA_DATA_DIR
& "$PSScriptRoot\run-app.ps1" -Exe $exe -Arguments "--ui-check", "`"$ui`""
$uiExit = $LASTEXITCODE
Get-Content (Join-Path $ui "ui-check.txt") | Write-Host
Check "The new version passes its interface check on the upgraded data" ($uiExit -eq 0)
# The earlier data is now a profile folder; the files of the previous version stay where they were.
$kept = 0
foreach ($file in Get-ChildItem (Join-Path $ui "data\Profiles") -Recurse -Filter devices.json) {
    $found = @((Get-Content $file.FullName -Raw | ConvertFrom-Json).Devices).Count
    if ($found -gt $kept) { $kept = $found }
}
$untouched = @((Get-Content (Join-Path $ui "data\devices.json") -Raw | ConvertFrom-Json).Devices).Count
Check "No device was lost" ($kept -ge $count -and $untouched -eq $count) "$count before; $kept in a profile, $untouched in the old file"

Start-Process (Join-Path $app "unins000.exe") -ArgumentList $silent -Wait
for ($i = 0; $i -lt 120 -and (Test-Path $exe); $i++) { Start-Sleep -Milliseconds 500 }
Check "The upgraded program uninstalls" (-not (Test-Path $exe))

Add-Content $report "RESULT: $script:failures failed"
Write-Host "RESULT: $script:failures failed"
exit $(if ($script:failures -eq 0) { 0 } else { 1 })
