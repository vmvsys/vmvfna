# Builds VMVFNA-Setup-<build>.exe from a published folder. Requires Inno Setup 6.
param(
    [Parameter(Mandatory)][string]$SourceDir,
    [Parameter(Mandatory)][ValidatePattern("^\d{10}$")][string]$BuildNumber
)
$ErrorActionPreference = "Stop"
$source = (Resolve-Path $SourceDir).Path
$compiler = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $compiler) { throw "Inno Setup 6 (ISCC.exe) was not found." }
$numeric = (Get-Item (Join-Path $source "VMVFNA.exe")).VersionInfo.FileVersion
& $compiler "/DBuildNumber=$BuildNumber" "/DNumericVersion=$numeric" "/DSourceDir=$source" "/O$source" "$PSScriptRoot\..\installer\VMVFNA.iss"
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed with exit code $LASTEXITCODE." }
Get-Item (Join-Path $source "VMVFNA-Setup-$BuildNumber.exe") | Select-Object FullName, Length
