#!/bin/sh
# Cross-builds the portable, self-contained Windows x64 executable into ./release (works on macOS and Linux).
set -eu
cd "$(dirname "$0")/.."
# DDMMYYHHmm; the current local time unless BUILD_NUMBER is set.
BUILD_NUMBER="${BUILD_NUMBER:-$(date +%d%m%y%H%M)}"
echo "Build number $BUILD_NUMBER"
dotnet publish src/FieldNetworkAssistant.App -c Release -r "${1:-win-x64}" --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true \
  -p:PublishReadyToRun=true -p:DebugType=embedded -p:BuildNumber="$BUILD_NUMBER" -o release
# Native debug symbols shipped by the graphics packages are not part of the product.
rm -f release/*.pdb
ls -l release
