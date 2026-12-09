# Builds the distribution of one architecture: the installer VMVFNA-Setup-<build>.exe, the portable package
# VMVFNA-Portable-<build>.zip and their checksums. Requires Inno Setup 6.
param(
    [Parameter(Mandatory)][string]$Output,
    [Parameter(Mandatory)][ValidatePattern("^\d{10}$")][string]$BuildNumber,
    [ValidateSet("win-x64", "win-arm64")][string]$Runtime = "win-x64"
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$suffix = if ($Runtime -eq "win-arm64") { "-arm64" } else { "" }

& "$PSScriptRoot\publish.ps1" -Output $Output -Runtime $Runtime -BuildNumber $BuildNumber
Set-Content -Path (Join-Path $Output "BUILD.txt") -Value $BuildNumber
python "$PSScriptRoot\build-notices.py" $Output $Runtime
if ($LASTEXITCODE -ne 0) { throw "third-party notices failed" }
& "$PSScriptRoot\installer.ps1" -SourceDir $Output -BuildNumber $BuildNumber -Runtime $Runtime

# The portable package carries the same program with the notices its components require.
$portable = Join-Path $Output "VMVFNA-Portable-$BuildNumber$suffix.zip"
$files = "VMVFNA.exe", "THIRD-PARTY-NOTICES.txt" | ForEach-Object { Join-Path $Output $_ }
$russian = Join-Path $Output "README.ru.md"
Copy-Item (Join-Path $root "docs\ru.md") $russian
$files += (Join-Path $root "README.md"), $russian
Compress-Archive -Path $files -DestinationPath $portable -Force

$lines = foreach ($name in "VMVFNA-Setup-$BuildNumber$suffix.exe", "VMVFNA-Portable-$BuildNumber$suffix.zip") {
    "$((Get-FileHash (Join-Path $Output $name) -Algorithm SHA256).Hash.ToLower())  $name"
}
Set-Content -Path (Join-Path $Output "SHA256$suffix.txt") -Value $lines
Get-Content (Join-Path $Output "SHA256$suffix.txt")
