#!/bin/sh
# Cross-builds the portable, self-contained Windows x64 executable into ./release (works on macOS and Linux).
set -eu
cd "$(dirname "$0")/.."
dotnet publish src/FieldNetworkAssistant.App -c Release -r "${1:-win-x64}" --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true \
  -p:PublishReadyToRun=true -p:DebugType=embedded -o release
ls -l release
