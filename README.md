# Deadlock Server Blocker 1.8.0

A small Windows app that blocks Valve relay locations with Windows Firewall rules, so Deadlock matchmaking skips those regions. It works the same way as the Overwatch server blockers and the CS2 server pickers. Not affiliated with Valve.

## What it does

- Downloads Valve's public relay list. It tries Deadlock's own list first (`GetSDRConfig`, app 1422450) and falls back to CS2's list (app 730), which the CS2 server pickers say Deadlock shares. The last good copy is saved for offline use.
- Shows every relay location grouped by region, with live ping refreshed every 15 seconds.
- Groups locations by Valve's place names first, then by location code. If Valve adds a location whose name the app doesn't recognise, it's grouped by the map position Valve gives it and marked **(by map position)**, so Block Europe still covers a new European location. Valve's positions are only used if they line up with the locations the app does recognise, because a few of them are known to be wrong.
- Blocks the IPv4 relay addresses Valve lists. Valve's list has no IPv6 relays today; if it adds them, they're blocked too.
- **Block Europe** ticks every European location and applies it in one click. You can also tick any rows yourself and press **Apply ticks**.
- **Click a region's heading** in the list, like "Asia · 5 locations", to block that whole region in one click, the same way Block Europe does. The pointer turns into a hand over the headings. Clicking a heading never unblocks anything, so a stray click can't open up a region you blocked.
- **Block all** blocks every location in one click. Deadlock then has no servers to use until you unblock some: untick them and press **Apply ticks**, or use **Unblock all**.
- Each blocked location gets one outbound Block rule named `Deadlock Server Blocker - <code>` (group "Deadlock Server Blocker"). The app only ever reads, changes or deletes rules with that name. It never resets, disables or reconfigures the firewall.
- **Unblock all** removes only this app's rules.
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
  - Auto-unblock, the self-test, errors and crashes.

  Checks that repeat in the background (firewall and ping every 15 seconds, Deadlock every 3) only add a line when their result changes. Ping summaries point out blocked locations that still answer and unblocked ones that don't.
- **Copy report** copies a short plain-text report to the clipboard: app and Windows version, firewall state, relay list, current blocks and their status, best ping per region, the last self-test result and the last 60 log lines. Your Windows user folder is replaced with `%USERPROFILE%` so your account name isn't in it. Paste it into a message when asking for help.

## Using it

1. Run `DeadlockServerBlocker-1.8.0.exe` and click **Yes** on the admin prompt. Changing firewall rules needs admin rights. If blocks from last time are still on, the app offers to remove them. Say No if you're about to play with them.
   - The exe isn't code-signed, so Windows SmartScreen may say "Windows protected your PC". Click **More info**, then **Run anyway**.
   - Some antivirus tools are suspicious of unsigned apps that change firewall rules. Everything it does is in `src/WindowsFirewall.cs`.
2. The first time, click **Test this PC** (with Deadlock closed). "This PC is ready" means blocks will work here.
3. **Before launching Deadlock**, click **Block Europe**, or click the heading of any region you want blocked (or tick the rows you want and click **Apply ticks**). Don't block during a match: Windows re-checks open connections whenever firewall rules change, so blocking a relay you're connected through drops you from the match.
4. Check the Status column. **Blocked ✓** means those relays stopped answering ping, so the block is working. **Not working: still answers ping** means something else (a third-party firewall, a VPN) is getting around Windows Firewall. If you're stuck, click **Copy report** and paste the report into a message.
5. Launch Deadlock and queue.
6. When you close Deadlock, the blocks come off automatically, as long as auto-unblock is ticked and the app is still open.

Nothing to install: it runs on .NET Framework 4.8, which comes with Windows 10 (version 1903 and later) and Windows 11.

## Playing as a party across regions (read this)

Deadlock puts the whole party on one server. If you're in the Middle East and your friend is in Europe, it's probably your friend's low ping to Europe that keeps pulling the party there. So **your friend should run this too and block Europe on their PC**. Blocking only on the Middle East side may change little, because Valve's network measures ping over the best route it can find. With the European relays blocked, you can still reach European servers through another relay.

This is a workaround, not a setting Valve supports:

- It's not guaranteed. The matchmaker may still pick a region you blocked, or send you somewhere unexpected.
- If the matchmaker picks a server you've blocked, you may fail to connect. Deadlock's leaver penalties start with queue timeouts and escalate to low-priority games. Valve doesn't say whether a failed connection counts as leaving. If a match won't connect, unblock and requeue.
- Blocking too many locations can cause timeouts when a match is found. Block only what you need.
- While blocks are active, they also apply to other Valve games that use the same relays (CS2, Dota 2). Auto-unblock or **Unblock all** clears them.
- VPNs and third-party firewalls or antivirus can bypass or replace Windows Firewall.

## Files

- Settings, the saved relay list and the log are in `%LOCALAPPDATA%\DeadlockServerBlocker` (Win+R, paste that path, Enter). The log is `log.txt`; past 1 MB it becomes `log.old.txt` and a new one starts. Nothing is ever uploaded.
- To remove the rules by hand: open **Windows Defender Firewall with Advanced Security** (`wf.msc`), go to **Outbound Rules**, and delete everything in the group "Deadlock Server Blocker". The self-test's temporary rule is `Deadlock Server Blocker - selftest`; it's normally gone within seconds, and **Unblock all** removes it too if it was ever left behind.

## Building from source

- **Windows:** `dotnet build -c Release`, or open `DeadlockServerBlocker.csproj` in Visual Studio or Rider. The exe is in `bin/Release/net48/`.
- **Linux/macOS:** install the .NET SDK and Mono (`mono-devel`), then run `./build.sh`. This produces `dist/DeadlockServerBlocker-<version>.exe`.
- **Tests:** `tests/run-tests.sh` covers relay-list parsing, region grouping, address handling, the Apply planner, the self-test's choice of relay and verdicts, which region heading a click lands on, the log's summary lines and file rotation, and the report (including masking the user folder). `tests/demo/run-demo.sh` runs the real UI on Linux with a fake firewall, for smoke testing. Set `DSB_DEMO_NOT_ENFORCED=1` to make the fake firewall ignore its rules, `DSB_DEMO_STUCK_TEST_RULE=1` to make the first removal of the test rule fail, or `DSB_DEMO_FORGET_LIST=1` (with `DSB_DEMO_PRESET`) to start with blocks but no saved relay list. `DSB_DEMO_SCREEN=1024x600x24` runs it on a small screen.
- **Icon:** `python3 tools/make_icon.py` redraws `src/app.ico` (needs Pillow).

| File | What it does |
|---|---|
| `src/MainForm.cs` | The window, Block Europe / region headings / Block all, Apply / Unblock all, auto-unblock |
| `src/WindowsFirewall.cs` | Windows Firewall through its COM API (one rule per location) |
| `src/SdrConfigService.cs`, `src/SdrConfigParser.cs` | Download, cache and parse Valve's relay list |
| `src/RegionClassifier.cs` | Groups locations into regions |
| `src/BlockPlanner.cs` | Works out which rules Apply adds, updates or removes |
| `src/IcmpPinger.cs` | Live ping, which also confirms that blocks work |
| `src/DeadlockProcessProbe.cs` | Detects `deadlock.exe` for auto-unblock |
| `src/SelfTest.cs` | Test this PC: picks the relay to test with and words the result |
| `src/LogText.cs` | Wording of the log's summary lines (plans, rule changes, ping rounds) |
| `src/RegionHeadings.cs` | Works out which region heading a click in the list landed on |
| `src/DiagnosticsReport.cs` | Copy report: builds the text and masks the user folder |

## Versions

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
