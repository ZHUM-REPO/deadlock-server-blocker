#!/usr/bin/env bash
# UI smoke test on Linux: builds the demo (real UI, fake firewall/ping/game detection),
# seeds the synthetic relay list, and starts it on a virtual display (Xvfb :99).
# Needs: dotnet SDK, mono-complete, xvfb, imagemagick. Take screenshots with:
#   import -display :99 -window root shot.png
# Pretend Deadlock is running with:  touch /tmp/dsb-demo-game-running   (rm it to "close" the game)
set -euo pipefail
cd "$(dirname "$0")"

dotnet build Demo.csproj -c Release -v quiet -nologo \
  -p:FrameworkPathOverride=/usr/lib/mono/4.8-api/ -p:AutomaticallyUseReferenceAssemblyPackages=false

DATA="$HOME/.local/share/DeadlockServerBlocker"
rm -rf "$DATA" && mkdir -p "$DATA"
cp ../sample-sdr.json "$DATA/relay-cache.json"
python3 -c "import datetime as d; print('1422450|%d' % ((d.datetime.now(d.UTC).replace(tzinfo=None) - d.datetime(1, 1, 1)).total_seconds() * 10**7))" > "$DATA/relay-cache.txt"
rm -f /tmp/dsb-demo-game-running
# DSB_DEMO_HOME="Riyadh, Saudi Arabia|24.714,46.675" starts with that city set for the Route column.
if [[ -n "${DSB_DEMO_HOME:-}" ]]; then
  printf 'home_name=%s\nhome=%s\n' "${DSB_DEMO_HOME%%|*}" "${DSB_DEMO_HOME##*|}" > "$DATA/analyzer.ini"
fi

pkill -f "Xvfb :99" 2>/dev/null || true
pkill -f DeadlockServerBlocker.Demo.exe 2>/dev/null || true
Xvfb :99 -screen 0 "${DSB_DEMO_SCREEN:-1280x860x24}" >/tmp/xvfb.log 2>&1 &
sleep 2
DISPLAY=:99 mono bin/Release/net48/DeadlockServerBlocker.Demo.exe >/tmp/demo.out 2>&1 &
echo "Demo running on DISPLAY=:99 (pid $!). Log: $DATA/log.txt"
