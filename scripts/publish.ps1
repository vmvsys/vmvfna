# Builds the portable, self-contained VMVFNA.exe for Windows (x64 by default, or win-arm64) into .\release
param(
    [string]$Output = "$PSScriptRoot\..\release",
    [string]$Runtime = "win-x64",
    # The version of the build, DDMMYYHHmm; the current local time when not given.
    [string]$BuildNumber = (Get-Date -Format "ddMMyyHHmm")
)
$ErrorActionPreference = "Stop"
if ($BuildNumber -notmatch "^\d{10}$") { throw "The build number must be DDMMYYHHmm." }
Write-Host "Version $BuildNumber"
dotnet publish "$PSScriptRoot\..\src\FieldNetworkAssistant.App" -c Release -r $Runtime --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:PublishReadyToRun=true -p:DebugType=embedded -p:BuildNumber=$BuildNumber -o $Output
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
# Native debug symbols shipped by the graphics packages are not part of the product.
Remove-Item (Join-Path $Output "*.pdb") -ErrorAction SilentlyContinue
Get-Item (Join-Path $Output "VMVFNA.exe") | Select-Object FullName, Length
