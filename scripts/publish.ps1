# Builds the portable, self-contained Windows x64 executable into .\release
param([string]$Output = "$PSScriptRoot\..\release", [string]$Runtime = "win-x64")
$ErrorActionPreference = "Stop"
dotnet publish "$PSScriptRoot\..\src\FieldNetworkAssistant.App" -c Release -r $Runtime --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:PublishReadyToRun=true -p:DebugType=embedded -o $Output
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Get-Item (Join-Path $Output "FieldNetworkAssistant.exe") | Select-Object FullName, Length
