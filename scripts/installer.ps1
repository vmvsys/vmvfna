# Builds VMVFNA-Setup-<build>.exe from a published folder. Requires Inno Setup 6.
param(
    [Parameter(Mandatory)][string]$SourceDir,
    [Parameter(Mandatory)][ValidatePattern("^\d{10}$")][string]$BuildNumber,
    [ValidateSet("win-x64", "win-arm64")][string]$Runtime = "win-x64"
)
$ErrorActionPreference = "Stop"
$source = (Resolve-Path $SourceDir).Path
$compiler = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $compiler) { throw "Inno Setup 6 (ISCC.exe) was not found." }
$numeric = (Get-Item (Join-Path $source "VMVFNA.exe")).VersionInfo.FileVersion
$arch = if ($Runtime -eq "win-arm64") { "arm64" } else { "x64compatible" }
$suffix = if ($Runtime -eq "win-arm64") { "-arm64" } else { "" }
& $compiler "/DBuildNumber=$BuildNumber" "/DNumericVersion=$numeric" "/DSourceDir=$source" "/DArch=$arch" "/DSuffix=$suffix" "/O$source" "$PSScriptRoot\..\installer\VMVFNA.iss"
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed with exit code $LASTEXITCODE." }
Get-Item (Join-Path $source "VMVFNA-Setup-$BuildNumber$suffix.exe") | Select-Object FullName, Length
