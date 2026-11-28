# CI helper: runs the UI check with a restricted (non-administrator) token, as an ordinary start of the program would.
param([Parameter(Mandatory)][string]$Exe, [Parameter(Mandatory)][string]$Folder)
New-Item -ItemType Directory -Force $Folder | Out-Null
icacls $Folder /grant "*S-1-5-32-545:(OI)(CI)M" | Out-Null
runas.exe /trustlevel:0x20000 "`"$Exe`" --ui-check `"$Folder`""
$report = Join-Path $Folder "ui-check.txt"
for ($i = 0; $i -lt 240; $i++) {
    if ((Test-Path $report) -and (Select-String -Path $report -Pattern "^RESULT:" -Quiet)) { break }
    Start-Sleep -Seconds 1
}
if (-not (Test-Path $report)) { Write-Host "The restricted process produced no report."; exit 1 }
Get-Content $report
$log = Join-Path $Folder "data\logs\app.log"
if (Test-Path $log) { Select-String -Path $log -Pattern "Application started" | ForEach-Object Line }
Get-Process FieldNetworkAssistant -ErrorAction SilentlyContinue | Stop-Process -Force
if (Select-String -Path $report -Pattern "^RESULT: \d+ passed, 0 failed" -Quiet) { exit 0 } else { exit 1 }
