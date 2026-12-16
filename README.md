# Deadlock Server Blocker 1.11.0

A small Windows app that blocks Valve relay locations with Windows Firewall rules, so Deadlock matchmaking skips those regions. It works the same way as the Overwatch server blockers and the CS2 server pickers. It also shows how good your route to each location is, which relay a match actually runs through, and whether a busy connection makes you lag. Not affiliated with Valve.

**Download:** the latest version is on the [Releases page](https://github.com/ZHUM-REPO/deadlock-server-blocker/releases/latest). From 1.9.0 on, the app keeps itself up to date (see [Updates](#updates)).

## What it does

- Downloads Valve's public relay list. It tries Deadlock's own list first (`GetSDRConfig`, app 1422450) and falls back to CS2's list (app 730), which the CS2 server pickers say Deadlock shares. The last good copy is saved for offline use.
- Shows every relay location grouped by region, with live ping refreshed every 15 seconds.
- Groups locations by Valve's place names first, then by location code. If Valve adds a location whose name the app doesn't recognise, it's grouped by the map position Valve gives it and marked **(by map position)**, so Block Europe still covers a new European location. Valve's positions are only used if they line up with the locations the app does recognise, because a few of them are known to be wrong.
- Blocks the IPv4 relay addresses Valve lists. Valve's list has no IPv6 relays today; if it adds them, they're blocked too.
- **Block Europe** ticks every European location and applies it in one click. You can also tick any rows yourself and press **Apply ticks**.
- **Click a region's heading** in the list, like "Asia · 5 locations", to block that whole region in one click, the same way Block Europe does. The pointer turns into a hand over the headings. Clicking a heading never unblocks anything, so a stray click can't open up a region you blocked.
- **Block all** blocks every location in one click. Deadlock then has no servers to use until you unblock some: untick them and press **Apply ticks**, or use **Unblock all**.
- Each blocked location gets one outbound Block rule named `Deadlock Server Blocker - <code>` (group "Deadlock Server Blocker"). The app only ever reads, changes, turns off or deletes rules with that name. It never resets, disables or reconfigures the firewall.
- **Unblock all** removes only this app's rules. It tries every location even if one fails. If Windows won't delete a rule (this happens when Windows Firewall gets stuck, until the PC restarts), the app asks Windows to turn the rule off, which usually lets Windows delete it after all. If not, the rule stays off, so the location is unblocked anyway, and the app deletes it the next time it starts. Such a location shows **Open · stuck rule turned off**.
- Shows whether Windows Firewall is actually on for your current network, and warns you if it's off or controlled by Group Policy. If it's off, the rules do nothing.
- **Auto-unblock when Deadlock closes**: once `deadlock.exe` has been seen running, the blocks are removed a few seconds after it exits. Blocks you set while Deadlock is closed wait for your next game. This only works while the window is open. If you close the window with blocks still active, it asks whether to remove them first.
- **Leftover blocks**: blocks stay in place after a crash, a PC restart, or answering No when closing. With auto-unblock on, the app offers to remove them when it starts, unless Deadlock is already running. With auto-unblock off it assumes you want them kept.
- **Blocking while Deadlock runs**: the app asks first, because blocking a relay you're using mid-match drops you from the match. No changes nothing. From the main menu it's normally fine to say Yes.
- **Test this PC** checks that blocking works on this PC before you rely on it. It blocks one far-away relay for a few seconds, checks that Windows lists the rule and that the relay stops answering ping, removes the rule, and checks the relay answers again. Your own blocks aren't touched. If something fails, it says what to try. It needs Deadlock closed, and takes a few seconds.
- **Log**: the window's log and `log.txt` record everything the app does:
  - Every click, tick, question and your answer.
  - Downloading or loading Valve's relay list, including entries it skipped and why.
  - Windows Firewall's state, and this app's rules found at startup or changed by something else.
  - Every rule added or removed, a ping summary after each change, and Deadlock starting and closing.
  - When Windows refuses a change: which rule, which step failed (looking it up, deleting it, turning it off) and Windows' error code.
  - Auto-unblock, the self-test, errors and crashes.

  Checks that repeat in the background (firewall and ping every 15 seconds, Deadlock every 3) only add a line when their result changes. Ping summaries point out blocked locations that still answer and unblocked ones that don't.
- **Copy report** copies a short plain-text report to the clipboard: app and Windows version, firewall state, relay list, current blocks and their status, best ping per region, the last self-test result, the connection analyzer's findings and the last 60 log lines. Your Windows user folder is replaced with `%USERPROFILE%` so your account name isn't in it. Paste it into a message when asking for help.
- **Jitter, Loss and Route columns** next to Ping, and **right-click a location** to traceroute it. See [Connection analyzer](#connection-analyzer).
- **Connection analyzer** (button in the side panel): Live route, match graphs, the bufferbloat test, and your city for the Route column.
- **Updates**: checks GitHub for a new version and installs it by itself when the app isn't in use, or asks first if you untick **Update automatically**. See [Updates](#updates).

## Using it

1. Run `DeadlockServerBlocker-1.9.0.exe` and click **Yes** on the admin prompt. Changing firewall rules needs admin rights. If blocks from last time are still on, the app offers to remove them. Say No if you're about to play with them.
   - The exe isn't code-signed, so Windows SmartScreen may say "Windows protected your PC". Click **More info**, then **Run anyway**.
   - Some antivirus tools are suspicious of unsigned apps that change firewall rules. Everything it does is in `src/WindowsFirewall.cs`.
2. The first time, click **Test this PC** (with Deadlock closed). "This PC is ready" means blocks will work here.
3. **Before launching Deadlock**, click **Block Europe**, or click the heading of any region you want blocked (or tick the rows you want and click **Apply ticks**). Don't block during a match: Windows re-checks open connections whenever firewall rules change, so blocking a relay you're connected through drops you from the match.
4. Check the Status column. **Blocked ✓** means those relays stopped answering ping, so the block is working. **Not working: still answers ping** means something else (a third-party firewall, a VPN) is getting around Windows Firewall. If you're stuck, click **Copy report** and paste the report into a message.
5. Launch Deadlock and queue.
6. When you close Deadlock, the blocks come off automatically, as long as auto-unblock is ticked and the app is still open.

Nothing to install: it runs on .NET Framework 4.8, which comes with Windows 10 (version 1903 and later) and Windows 11.

## Connection analyzer

None of this changes your connection; it only measures it.

- **Jitter and Loss** (list columns): from the 15-second ping rounds over the last 5 minutes or so. Jitter is how much a location's ping moves from round to round. Loss counts every relay ping that got no reply. They show `…` for the first minute and `–` for blocked locations, which are silent on purpose.
- **Route** (list column): compares each location's ping with the lowest ping physics allows over that distance (light in fibre covers about 200 km per millisecond, so about 1 ms of ping per 100 km). Set your city in the Connection analyzer first; until then the column says "(set city)".
  - **Normal**: the extra ping is within 30 ms, or 1.5 times the minimum, whichever is larger. Cables don't run in straight lines, so some extra is always there.
  - **Long**: up to twice that allowance.
  - **Detour**: more than that. The route probably goes the long way round, for example through another country. That's the case where a relay server of your own could help.
  - These are rules of thumb. On 4G, every ping is 20–40 ms higher, so nearby locations can show Long just because of the 4G link.
  - The app uses its own list of about 200 cities for the locations it recognises, and Valve's map position for the rest. A few of Valve's positions are wrong, so a recognised city wins.
- **Traceroute**: right-click a location and choose Traceroute. Each router on the way is tried three times. The highlighted hop is where ping rises most and stays high: that's where the route gets long. Router names often hint at the city they're in. Blocked locations can't be traced, since the block stops the trace too. **Copy** puts the result on the clipboard.
- **Live route**: while Deadlock runs, the app watches its network traffic through Windows' own event tracing (no driver, nothing installed) and shows which relay the match runs through, with its ping, jitter and loss, under the Deadlock line and in the Connection analyzer. It notices when the game switches relay mid-match. This needs the admin rights the app already has.
- **Match graphs**: each match is recorded, one ping a second to the relay it runs through, and saved as a CSV and a PNG picture in the `matches` folder next to `log.txt`. The newest 30 are kept. A match starts with game traffic and ends 30 seconds after it stops; anything under a minute isn't kept. Red marks along the bottom are lost pings; a dashed line marks a relay switch.
- **Bufferbloat test**: measures your ping with the connection quiet, then while it downloads and while it uploads as fast as it can, using Cloudflare's speed test servers (about 12 seconds each, roughly 150 MB on a 100 Mbps line; it asks first). If ping rises a lot, other downloads, uploads or streams make your games lag. **Test with my own speed test** measures for 30 seconds while you run any speed test yourself, for when Cloudflare can't be reached.

## Updates

Each version is built and tested on Windows by GitHub Actions in this repository and published on the [Releases page](https://github.com/ZHUM-REPO/deadlock-server-blocker/releases) with the exe, its SHA-256 checksum and the source code.

- The app checks the latest release about 20 seconds after it starts and every 6 hours after that. It only talks to `api.github.com` and GitHub's download servers, and sends nothing about you.
- When there's a newer version, an **Update to 1.x.0** button appears at the top of the side panel. Click it to update right away.
- **Update automatically** (in the side panel, on unless you untick it): the new version installs itself once Deadlock is closed and nobody has used the app's windows for a minute. It also waits while a message or another window of the app is open, while blocks are being changed, just before auto-unblock runs, and during the bufferbloat test. It never updates during a match. If the window was minimized or behind other windows, the new version starts minimized, so nothing pops up. Afterwards the button at the top says **Updated to 1.x.0 · what's new**; click it for the release notes, which are in the log too. If an automatic update fails, nothing is changed, the log says why, and it tries again at the next start (or click the button).
- With **Update automatically** unticked, the app asks whether to update instead, at the same quiet moments. Say No and the button stays until you use it.
- Updating downloads the new exe next to the running one, checks that its SHA-256 matches the published one and that it really is this app at that version, then swaps it in and restarts. Your blocks stay on. A file named `DeadlockServerBlocker-1.10.0.exe` becomes `DeadlockServerBlocker-1.11.0.exe`; a name you chose yourself is kept. If anything goes wrong, the old version is put back.
- Anyone who can publish releases in this repository can ship a new version to everyone who uses the app, and with automatic updates it installs and runs with admin rights without anyone looking at it first. Keep two-factor authentication on for the GitHub account.
- Versions before 1.9.0 can't update themselves: download the latest version once from the Releases page. 1.9.0 and 1.10.0 ask once before installing a newer version; from 1.11.0 on, updates are automatic.

## Playing as a party across regions (read this)

Deadlock puts the whole party on one server. If you're in the Middle East and your friend is in Europe, it's probably your friend's low ping to Europe that keeps pulling the party there. So **your friend should run this too and block Europe on their PC**. Blocking only on the Middle East side may change little, because Valve's network measures ping over the best route it can find. With the European relays blocked, you can still reach European servers through another relay.

This is a workaround, not a setting Valve supports:

- It's not guaranteed. The matchmaker may still pick a region you blocked, or send you somewhere unexpected.
- If the matchmaker picks a server you've blocked, you may fail to connect. Deadlock's leaver penalties start with queue timeouts and escalate to low-priority games. Valve doesn't say whether a failed connection counts as leaving. If a match won't connect, unblock and requeue.
- Blocking too many locations can cause timeouts when a match is found. Block only what you need.
- While blocks are active, they also apply to other Valve games that use the same relays (CS2, Dota 2). Auto-unblock or **Unblock all** clears them.
- VPNs and third-party firewalls or antivirus can bypass or replace Windows Firewall.

## Files

- Settings, the saved relay list and the log are in `%LOCALAPPDATA%\DeadlockServerBlocker` (Win+R, paste that path, Enter). The log is `log.txt`; past 1 MB it becomes `log.old.txt` and a new one starts. Match recordings are in the `matches` folder there, and your city is in `analyzer.ini`. Nothing is ever uploaded.
- To remove the rules by hand: open **Windows Defender Firewall with Advanced Security** (`wf.msc`), go to **Outbound Rules**, and delete everything in the group "Deadlock Server Blocker". The self-test's temporary rule is `Deadlock Server Blocker - selftest`; it's normally gone within seconds, and **Unblock all** removes it too if it was ever left behind. A rule that's switched off blocks nothing; the app deletes it when it starts.

## Building from source

- **Windows:** `dotnet build -c Release`, or open `DeadlockServerBlocker.csproj` in Visual Studio or Rider. The exe is in `bin/Release/net48/`.
- **GitHub Actions** (`.github/workflows/build.yml`) builds every push on `windows-latest`, runs the unit tests and the Windows-only checks in `tests/windows` (real firewall rules, a rule Windows won't delete, Live route's event tracing, ICMP ping and traceroute, the updater's file swap), and keeps the exe as a build artifact. Pushing a tag like `v1.11.0` that matches `<Version>` in the .csproj publishes a release, with notes taken from this README's Versions entry. So does running the workflow by hand (Actions tab → **Build and test** → **Run workflow**) with **Publish** ticked: it tests that commit, then creates the tag and the release.
- **Linux/macOS:** install the .NET SDK and Mono (`mono-devel`), then run `./build.sh`. This produces `dist/DeadlockServerBlocker-<version>.exe`.
- **Tests:** `tests/run-tests.sh` covers relay-list parsing, region grouping, address handling, the Apply planner, the self-test's choice of relay and verdicts, which region heading a click lands on, the log's summary lines and file rotation, the report (including masking the user folder), and 1.9.0's connection analyzer (ping statistics, the detour check, traceroute, Live route's packet counting and Windows' event layout, match recording and graphs, the bufferbloat test) and updater (release parsing, checksum and identity checks, the file swap and its undo), 1.10.0's handling of rules Windows won't delete (retrying, turning rules off, carrying on past failures, and the messages and log lines), and 1.11.0's automatic updates (when an update may install itself, what counts as using the app, the setting, and the notes and window state passed to the new version). On Linux the graph tests need Xvfb, which the script starts itself. `tests/demo/run-demo.sh` runs the real UI on Linux with a fake firewall, for smoke testing. Set `DSB_DEMO_NOT_ENFORCED=1` to make the fake firewall ignore its rules, `DSB_DEMO_STUCK_TEST_RULE=1` to make the first removal of the test rule fail, or `DSB_DEMO_FORGET_LIST=1` (with `DSB_DEMO_PRESET`) to start with blocks but no saved relay list. `DSB_DEMO_STUCK=ams,par` makes Windows refuse to delete those rules (they can still be turned off), `DSB_DEMO_STUCK_RESAVES=ams` makes turning off fail but lets the next delete work (what Windows did in GitHub's check), `DSB_DEMO_STUCK_HARD=lhr` makes nothing work, and `DSB_DEMO_PRESET_OFF=ams` starts with that rule turned off. `DSB_DEMO_UPDATE=1.99.0` pretends GitHub has that version (its download always fails, so nothing is replaced), and `DSB_DEMO_IDLE_SECONDS=5` makes an automatic update start after 5 idle seconds instead of a minute. `DSB_DEMO_SCREEN=1024x600x24` runs it on a small screen. For the analyzer: `touch /tmp/dsb-demo-game-running /tmp/dsb-demo-in-match` makes Live route see a match through Dubai (`DSB_DEMO_MATCH_RELAY=fra` picks another location), `DSB_DEMO_DETOUR=dxb` makes that location's ping far higher than its distance explains, and `DSB_DEMO_TRACE_FAILS=1` makes the event tracing fail to start.
- **Icon:** `python3 tools/make_icon.py` redraws `src/app.ico` (needs Pillow).

| File | What it does |
|---|---|
| `src/MainForm.cs` | The window, Block Europe / region headings / Block all, Apply / Unblock all, auto-unblock |
| `src/WindowsFirewall.cs` | Windows Firewall through its COM API (one rule per location) |
| `src/RuleRemoval.cs` | Deleting a rule, and what to do when Windows won't (retry, turn it off) |
| `src/RuleWork.cs` | Unblock all and Apply, carrying on past failures, and the messages that explain them |
| `src/SdrConfigService.cs`, `src/SdrConfigParser.cs` | Download, cache and parse Valve's relay list |
| `src/RegionClassifier.cs` | Groups locations into regions |
| `src/BlockPlanner.cs` | Works out which rules Apply adds, updates or removes |
| `src/IcmpPinger.cs` | Live ping, which also confirms that blocks work |
| `src/DeadlockProcessProbe.cs` | Detects `deadlock.exe` for auto-unblock |
| `src/SelfTest.cs` | Test this PC: picks the relay to test with and words the result |
| `src/LogText.cs` | Wording of the log's summary lines (plans, rule changes, ping rounds) |
| `src/RegionHeadings.cs` | Works out which region heading a click in the list landed on |
| `src/DiagnosticsReport.cs` | Copy report: builds the text and masks the user folder |
| `src/ConnectionAnalyzer.cs` | Runs Live route while Deadlock is open, records matches, keeps your city |
| `src/AnalyzerWindow.cs`, `src/TracerouteWindow.cs`, `src/MatchGraph.cs`, `src/WrappingLabel.cs` | The Connection analyzer and traceroute windows, and the match graph |
| `src/LiveRoute.cs`, `src/EtwUdpEventSource.cs` | Finds the relay a match runs through, from Windows' network events |
| `src/PingStats.cs`, `src/Geo.cs`, `src/Cities.cs` | Jitter and loss, the detour check, and the city list |
| `src/Traceroute.cs`, `src/Probing.cs` | Traceroute and the analyzer's single pings |
| `src/MatchRecorder.cs` | When a match starts and ends, its summary, and the CSV files |
| `src/Bufferbloat.cs` | The bufferbloat test and its use of Cloudflare's speed test servers |
| `src/Updater.cs` | Checking GitHub for a new version, checking the download, and the file swap |
| `src/AutoUpdate.cs` | When an update may install itself, and whether someone is using the app |

## Versions

- **1.11.0**
  - **Updates install themselves.** Once Deadlock is closed and nobody has used the app for a minute, a new version downloads, gets checked and restarts the app, with your blocks still on. Never during a match.
  - Untick **Update automatically** in the side panel to be asked first instead.
  - After an update, the button at the top shows what's new. If the window was out of sight, the new version starts minimized, so nothing pops up.
  - A failed automatic update changes nothing and doesn't interrupt you: the log says why, and it tries again at the next start.
  - The first version on the Releases page. It includes everything from 1.9.0 (Connection analyzer, updates from GitHub) and 1.10.0 (unblocking no longer stops at a stuck rule).
- **1.10.0**: bug fixes.
  - **Unblocking no longer stops at a stuck rule.** If Windows won't delete a rule, the app asks Windows to turn it off, which lets Windows delete it after all. If the rule still won't go, it stays off, so the location is unblocked anyway, and the app deletes it the next time it starts. Every other location is still tried, and Apply carries on past a failure the same way. (On one PC, Windows kept listing a rule but said it didn't exist whenever the app deleted it, until the PC was restarted. Unblocking stopped at that rule, so every block stayed on.)
  - If a block still can't be removed, the message names the locations still blocked, says what Windows said, and what to do (usually: restart the PC).
  - Blocking a location again while its old rule is stuck reuses that rule instead of adding a second one.
  - The log records which rule, which step failed and Windows' error code. **Copy report** lists turned-off rules, and **Test this PC** reports a stuck firewall.
  - GitHub's Windows check now recreates a stuck rule and checks that the app unblocks and re-blocks it.
- **1.9.0**
  - **Connection analyzer**: Live route shows which relay a match runs through, with its ping, jitter and loss; each match is saved as a graph; the bufferbloat test shows whether a busy connection makes you lag.
  - **Jitter, Loss and Route columns** in the list. Route compares each location's ping with the lowest possible over its distance and flags detours, once you've set your city.
  - **Right-click a location to traceroute it**, with the hop where ping jumps highlighted.
  - **Updates from GitHub**: the app checks for a new version, asks, then downloads, checks and installs it and restarts, keeping your blocks. Each version is now built and tested on Windows by GitHub Actions.
  - The window is wider, to fit the new columns. It still shrinks to fit small screens.
- **1.8.0**
  - The log now records everything the app does: every click, tick, question and answer, the relay list download (with entries it skipped and why), firewall state, rules changed outside the app, ping summaries, Deadlock starting and closing, auto-unblock, errors and crashes. Background checks only add a line when something changes.
  - Crashes now also show in the window's log, so **Copy report** includes them.
  - When log.txt passes 1 MB it's renamed log.old.txt instead of deleted, so recent history isn't lost.
  - **Copy report** includes the last 60 log lines instead of 30.
- **1.7.0**
  - Click a region's heading in the list to block that whole region at once.
  - **Block all** blocks every location at once. It sits next to **Unblock all**.
  - Both ask first while Deadlock is running, like Block Europe. Clicking a region that's already fully blocked just says so.
  - The side tip about blocking mid-match is gone, since the app now asks at that moment anyway.
- **1.6.0**: bug fixes.
  - The window no longer runs off the screen. At 150% display scaling on a 1080p laptop, or on a 1366×768 screen, it was taller than the screen and the log ended up under the taskbar. It now shrinks to fit the screen it opens on.
  - If something went wrong while the app was loading, auto-unblock and the ping refresh stayed off for the whole session without any sign of it. They now always start.
  - Crash entries in log.txt now start with the date and time, like every other line.
- **1.5.0**: fixes a crash on Windows.
  - Blocking could crash the app on Windows ("Error creating window handle", or a NullReferenceException), and the list could then lose its ticks, so the next Apply removed your blocks. Starting the app with blocks left on from an earlier session could crash it the same way. The cause: on Windows, changing a group title such as "Europe · 13 blocked" makes the list throw away and rebuild its window, and the rows Windows re-ticks meanwhile reached a half-rebuilt list. Titles are now set only when the list is built. When the counts change the list is rebuilt, keeping your unapplied ticks, and ticks that Windows replays are ignored.
- **1.4.0**: bug fixes.
  - Blocking right after closing Deadlock no longer gets undone. Before, if you clicked Block Europe or Apply within a few seconds of closing the game, auto-unblock removed everything, the new blocks included. Blocks set while Deadlock is closed now wait for your next game.
  - Closing Deadlock while "Deadlock is running. Block now?" was open could make Yes block nothing at all, because auto-unblock ran underneath the question. The app now pauses its timers while any question is open.
  - Test this PC waits a second after adding its rule before checking it, in case Windows takes a moment to apply it, so it can't wrongly report that blocking doesn't work.
  - Clicking Copy report twice no longer resets "Copied ✓" early.
  - Rules shown before Valve's list has loaded no longer claim the location was dropped from Valve's list.
- **1.3.0**
  - **Test this PC**: blocks one far-away relay for a few seconds to check that this PC can add, enforce and remove firewall rules, then explains any failure.
  - **Copy report**: copies a troubleshooting report to the clipboard, with your Windows user folder masked.
  - "Reload relay list" is now "Reload list", so the four smaller buttons fit in two rows.
- **1.2.0**
  - Asks before blocking while Deadlock is running, since blocking mid-match can drop you. Block Europe asks before ticking anything, so No leaves the list as it was.
  - On startup, offers to remove blocks left over from an earlier session (with auto-unblock on, and Deadlock not running).
  - Locations with unrecognised names are grouped by Valve's map position, marked "(by map position)". This is only used when Valve's positions line up with the recognised locations. Valve's alternative location codes ("aliases") are also used.
  - Blocks IPv6 relay addresses if Valve's list ever includes them. Ping checks stay on IPv4 when a location has any.
- **1.1.0**: bug fixes.
  - A failed rule deletion could be reported as "Unblocked". Only "rule not found" is now treated as harmless; any other firewall error is shown.
  - The window can now be closed while the relay list is still downloading. Before, it refused with a misleading "still working on the firewall".
  - An auto-unblock firing while the "remove blocks before closing?" question was open could make "Yes" do nothing.
  - Fallback notes and a repeating firewall read error no longer fill the log every 15 seconds.
  - TLS is no longer forced to 1.2, so Windows can use 1.3.
  - Relay IPs must be plain dotted-decimal (e.g. no leading zeros), so the address written to the rule is the one that was checked.
  - One unreadable third-party firewall rule no longer forces the slower by-name rule lookup.
  - The version number is set in one place (the .csproj).
- **1.0.0**: first release. Relay locations by region with live ping, Block Europe preset, safe unblock, firewall-state warning, auto-unblock when Deadlock closes, single exe.
