#!/usr/bin/env bash
# Builds dist/DeadlockServerBlocker-<version>.exe (.NET Framework 4.8; runs on any Windows 10/11 PC as-is).
#
# On Windows you don't need this script: run  dotnet build -c Release  or open the .csproj in Visual Studio/Rider.
# On Linux/macOS it needs the .NET SDK plus Mono's .NET Framework 4.8 reference assemblies (package mono-devel).
set -euo pipefail
cd "$(dirname "$0")"

VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' DeadlockServerBlocker.csproj)
EXTRA=()
if [[ -d /usr/lib/mono/4.8-api ]]; then
  EXTRA=(-p:FrameworkPathOverride=/usr/lib/mono/4.8-api/ -p:AutomaticallyUseReferenceAssemblyPackages=false)
fi

dotnet build DeadlockServerBlocker.csproj -c Release -nologo "${EXTRA[@]}"
mkdir -p dist
cp bin/Release/net48/DeadlockServerBlocker.exe "dist/DeadlockServerBlocker-$VERSION.exe"
echo "Built dist/DeadlockServerBlocker-$VERSION.exe"
