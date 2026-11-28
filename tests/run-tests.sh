#!/usr/bin/env bash
# Builds and runs the logic tests. On Linux/macOS this needs the .NET SDK and Mono
# (mono-devel provides the .NET Framework 4.8 reference assemblies and runs the result).
set -euo pipefail
cd "$(dirname "$0")"

EXTRA=()
if [[ -d /usr/lib/mono/4.8-api ]]; then
  EXTRA=(-p:FrameworkPathOverride=/usr/lib/mono/4.8-api/ -p:AutomaticallyUseReferenceAssemblyPackages=false)
fi

# On .NET Framework, changing a ListViewGroup's Header after it's in the list destroys and re-creates the whole
# list window, which crashed 1.4.0 on Windows (the Mono demo doesn't do this, so only this check catches it).
if grep -nE '\.Header\s*=' ../src/*.cs; then
  echo "FAIL: src sets ListViewGroup.Header on an existing group. Give new groups their title in RebuildList instead."
  exit 1
fi
echo "ok    no group title edits (they re-create the list window on Windows)"

dotnet build Tests.csproj -c Release -v quiet -nologo "${EXTRA[@]}"

if command -v mono >/dev/null 2>&1; then
  # The match graph tests draw text, which Mono's Windows Forms can only do with an X display.
  if [[ -z "${DISPLAY:-}" ]] && command -v Xvfb >/dev/null 2>&1; then
    Xvfb :97 -screen 0 1024x768x24 >/dev/null 2>&1 &
    XVFB=$!
    trap 'kill $XVFB 2>/dev/null' EXIT
    export DISPLAY=:97
    sleep 1
  fi
  mono bin/Release/net48/DeadlockServerBlocker.Tests.exe
else
  bin/Release/net48/DeadlockServerBlocker.Tests.exe
fi
