using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using Microsoft.Win32;

// Runs on a real Windows PC as administrator (GitHub Actions' windows-latest): the parts of the app the Linux tests
// can only fake. Usage: DeadlockServerBlocker.WindowsTests.exe <path to the built DeadlockServerBlocker.exe> <version>
static class WindowsTests
{
    static int passed;
    static readonly List<string> Failures = new List<string>();

    [STAThread]
    static int Main(string[] args)
    {
        if (Environment.OSVersion.Platform != PlatformID.Win32NT)
        {
            Console.WriteLine("These checks need Windows.");
            return 2;
        }
        Console.WriteLine("System: " + PlatformServices.DescribeSystem() + ", " + (IntPtr.Size * 8) + "-bit process, admin: " + PlatformServices.IsElevated());

        Run("event tracing layout", EtwLayout);
        Run("Live route", LiveRoute);
        Run("Windows Firewall", Firewall);
        Run("a rule Windows won't delete", StuckRule);
        Run("ping and traceroute", PingAndTraceroute);
        Run("process probe", ProcessProbe);
        Run("updater", () => Updater(args));

        Console.WriteLine();
        Console.WriteLine(passed + " passed, " + Failures.Count + " failed");
        foreach (string failure in Failures)
            Console.WriteLine("  FAIL: " + failure);
        return Failures.Count == 0 ? 0 : 1;
    }

    static void Run(string section, Action body)
    {
        Console.WriteLine();
        Console.WriteLine("== " + section);
        try
        {
            body();
        }
        catch (Exception ex)
        {
            Check(section + " finished without an exception", false, ex.ToString());
        }
    }

    static void Check(string name, bool ok, string detail = null)
    {
        if (ok)
        {
            passed++;
            Console.WriteLine("ok    " + name);
        }
        else
        {
            Failures.Add(name + (detail == null ? "" : " (" + detail + ")"));
            Console.WriteLine("FAIL  " + name + (detail == null ? "" : "  [" + detail + "]"));
        }
    }

    static void Note(string text) => Console.WriteLine("note  " + text);

    // The structures handed to Windows' tracing functions must match the Windows SDK's sizes exactly.
    static void EtwLayout()
    {
        if (IntPtr.Size == 8)
        {
            Check("EVENT_TRACE_PROPERTIES is 120 bytes", global::EtwLayout.PropertiesSize == 120, global::EtwLayout.PropertiesSize.ToString());
            Check("EVENT_TRACE_LOGFILEW is 448 bytes", global::EtwLayout.LogfileSize == 448, global::EtwLayout.LogfileSize.ToString());
            Check("EventRecordCallback at 424", global::EtwLayout.EventRecordCallbackOffset == 424);
        }
        else
        {
            Check("EVENT_TRACE_LOGFILEW is 416 bytes (32-bit)", global::EtwLayout.LogfileSize == 416, global::EtwLayout.LogfileSize.ToString());
        }
    }

    // Starts the real tracing session, sends UDP from this process and checks it's reported correctly:
    // right process, right address in the right byte order, right size, and both directions.
    static void LiveRoute()
    {
        int pid;
        using (Process self = Process.GetCurrentProcess())
            pid = self.Id;
        var seen = new ConcurrentBag<UdpPacketEvent>();
        var source = new EtwUdpEventSource();
        source.Packet += e => { if (e.ProcessId == pid) seen.Add(e); };
        bool started = source.Start(out string error);
        Check("tracing starts", started, error);
        if (!started)
            return;
        Note(source.Unfiltered ? "Windows didn't take the event-ID filter: every network event is delivered." : "event-ID filter accepted");
        try
        {
            Thread.Sleep(1500);   // let the session settle

            // 203.0.113.0/24 is set aside for documentation: nothing there answers, nothing is disturbed.
            var target = new IPEndPoint(IPAddress.Parse("203.0.113.9"), 27015);
            using (var udp = new UdpClient(AddressFamily.InterNetwork))
            {
                for (int i = 0; i < 40; i++)
                {
                    udp.Send(new byte[100], 100, target);
                    Thread.Sleep(20);
                }
            }

            // Received packets: loopback, from this process to itself.
            using (var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            using (var sender = new UdpClient(AddressFamily.InterNetwork))
            {
                receiver.Client.ReceiveTimeout = 1000;
                var to = (IPEndPoint)receiver.Client.LocalEndPoint;
                for (int i = 0; i < 20; i++)
                {
                    sender.Send(new byte[64], 64, to);
                    IPEndPoint from = null;
                    try { receiver.Receive(ref from); } catch (SocketException) { }
                }
            }

            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < deadline && !(seen.Any(e => e.Outgoing && target.Address.Equals(e.Remote)) && seen.Count(e => e.Outgoing && target.Address.Equals(e.Remote)) >= 30))
                Thread.Sleep(250);
            Thread.Sleep(1500);   // stragglers

            List<UdpPacketEvent> mine = seen.ToList();
            List<UdpPacketEvent> sends = mine.Where(e => e.Outgoing && target.Address.Equals(e.Remote)).ToList();
            string remotes = string.Join(", ", mine.Select(e => (e.Outgoing ? "to " : "from ") + e.Remote).Distinct().Take(10));
            Check("sees this process's UDP sends to 203.0.113.9 (address in the right byte order)", sends.Count >= 30,
                  sends.Count + " of 40; this process's events: " + mine.Count + " [" + remotes + "]");
            Check("reports the payload size", sends.Count > 0 && sends.All(e => e.Bytes == 100), sends.Count > 0 ? string.Join(",", sends.Select(e => e.Bytes).Distinct()) : "none");
            bool received = mine.Any(e => !e.Outgoing && IPAddress.Loopback.Equals(e.Remote));
            if (received)
                Check("sees received packets", true);
            else
                Note("no events for loopback receives (Windows may skip loopback); real matches use the network, so this isn't a failure");

            // The tracker turns them into a route.
            var tracker = new LiveRouteTracker();
            tracker.SetProcessIds(new[] { pid });
            tracker.SetRelayLookup(ip => ip.Equals(target.Address) ? new RelayInfo("tst", "Test relay") : null);
            DateTime t0 = DateTime.UtcNow;
            foreach (UdpPacketEvent e in sends)
                tracker.OnPacket(e, t0);
            LiveRouteSnapshot snap = tracker.Snapshot(t0.AddSeconds(1));
            Check("tracker names the relay", snap.Talkers.Any(t => t.Relay != null && t.Relay.Code == "tst") && !tracker.SawReversedAddresses);
        }
        finally
        {
            source.Stop();
        }
        Check("tracing stops", !source.Running);

        // A session left behind (as after a crash) is taken over by the next start.
        var first = new EtwUdpEventSource();
        var second = new EtwUdpEventSource();
        try
        {
            Check("first session starts", first.Start(out string e1), e1);
            Check("a second start replaces the leftover session", second.Start(out string e2), e2);
        }
        finally
        {
            second.Stop();
            first.Stop();
        }
        Check("restart after stop", new Func<bool>(() =>
        {
            var again = new EtwUdpEventSource();
            bool ok = again.Start(out string e3);
            again.Stop();
            return ok;
        })());
    }

    // Adds, reads back, replaces and removes a rule for a documentation address, through the same code the app uses.
    static void Firewall()
    {
        var firewall = new WindowsFirewall();
        firewall.SetLogger(Note);
        FirewallStatus status = Sta.Run(() => firewall.GetStatus()).Result;
        Note("firewall: " + status.Summary);
        Check("Windows Firewall can be read", status.Available, status.Summary);
        if (!status.Available)
            return;

        const string code = "citest";
        var pop = new RelayPop(code, "CI test", RegionClassifier.Other, new List<string> { "203.0.113.77", "203.0.113.78" });
        try
        {
            Sta.Run(() => { firewall.AddPopRule(pop); return true; }).Wait();
            Dictionary<string, HashSet<string>> rules = Sta.Run(() => firewall.GetRules(new[] { code })).Result.Blocks;
            Check("rule added and listed with its addresses", rules.ContainsKey(code) && rules[code].SetEquals(pop.Relays),
                  rules.ContainsKey(code) ? string.Join(",", rules[code]) : "missing");

            var changed = new RelayPop(code, "CI test", RegionClassifier.Other, new List<string> { "203.0.113.79" });
            Sta.Run(() => { firewall.AddPopRule(changed); return true; }).Wait();
            rules = Sta.Run(() => firewall.GetRules(new[] { code })).Result.Blocks;
            Check("rule replaced", rules.ContainsKey(code) && rules[code].SetEquals(changed.Relays));
            Check("replacing doesn't leave a second rule", Sta.Run(() => CountRulesNamed(AppInfo.RulePrefix + code)).Result == 1);
        }
        finally
        {
            Check("rule deleted", Sta.Run(() => firewall.RemovePopRule(code)).Result == RuleRemoval.Deleted);
        }
        FirewallRules left = Sta.Run(() => firewall.GetRules(new[] { code })).Result;
        Check("rule removed", !left.Blocks.ContainsKey(code) && !left.TurnedOff.Contains(code));
        RuleRemoval again = RuleRemoval.Deleted;
        try { again = Sta.Run(() => firewall.RemovePopRule(code)).Result; }
        catch (Exception ex) { Note("removing again: " + ex); }
        Check("removing a rule that's gone is harmless", again == RuleRemoval.NotThere, again.ToString());
    }

    const string SavedRulesKey = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";

    // One PC (1.6.0): Windows kept listing a rule but said it didn't exist whenever the app deleted it
    // (0x80070002), until a restart. The likely cause: the firewall service's copy of the rules in memory and its
    // saved copy in the registry had fallen out of step. This removes test rules' saved copies behind the service's
    // back, reports whether that recreates the error, and checks that the app unblocks and re-blocks such rules anyway.
    static void StuckRule()
    {
        var firewall = new WindowsFirewall();
        firewall.SetLogger(line => Note("app: " + line));
        string[] codes = { "citestraw", "citeststuck", "citestreblock", "citestkeep", "citestnormal" };
        List<RelayPop> pops = codes.Select((c, i) => new RelayPop(c, "CI stuck-rule test", RegionClassifier.Other,
                                                                  new List<string> { "203.0.113." + (90 + i) })).ToList();
        try
        {
            foreach (RelayPop pop in pops)
                Sta.Run(() => { firewall.AddPopRule(pop); return true; }).Wait();

            // 1. Does a rule without its saved copy behave like the one in the 1.6.0 report?
            string problem = DeleteSavedCopy("citestraw");
            if (problem != null)
            {
                Annotate("warning", "Couldn't remove a test rule's saved copy (" + problem + "), so the explanation for the stuck-rule error wasn't checked.");
                return;
            }
            string raw = Sta.Run(() => RawDelete(AppInfo.RulePrefix + "citestraw")).Result;
            bool recreated = raw == "refused";
            if (recreated)
                Annotate("notice", "Recreated the stuck-rule error from the 1.6.0 report: after a rule's saved copy was removed, Windows still listed the rule but said it doesn't exist when deleting it (0x80070002).");
            else if (raw == "gone")
                Annotate("warning", "Not recreated: Windows dropped the rule as soon as its saved copy was removed, so that isn't what happened on the PC in the 1.6.0 report.");
            else if (raw == "deleted")
                Annotate("warning", "Not recreated: Windows deleted the rule without its saved copy, so that isn't what happened on the PC in the 1.6.0 report.");
            else
                Annotate("warning", "Not recreated: deleting a rule without its saved copy gave " + raw + ".");

            // 2. The app unblocks such a rule, whatever Windows does.
            DeleteSavedCopy("citeststuck");
            RuleRemoval removal = Remove(firewall, "citeststuck", out string error);
            FirewallRules afterRemoval = Sta.Run(() => firewall.GetRules(new[] { "citeststuck" })).Result;
            Check("app unblocks a rule Windows won't delete (" + removal + ")", error == null && !afterRemoval.Blocks.ContainsKey("citeststuck"), error);
            if (recreated)
            {
                Check("app noticed the stuck rule", removal != RuleRemoval.NotThere, removal.ToString());
                Annotate("notice", removal == RuleRemoval.Deleted
                    ? "The app unblocked the stuck rule and Windows deleted it (see the app's log lines above for the steps)."
                    : "The app unblocked the stuck rule by turning it off; Windows still won't delete it until a restart.");
            }

            // 3. Blocking again (Apply, or new relays) over a stuck rule updates it rather than adding a second one.
            DeleteSavedCopy("citestreblock");
            var changed = new RelayPop("citestreblock", "CI stuck-rule test", RegionClassifier.Other, new List<string> { "203.0.113.99" });
            string addError = null;
            try { Sta.Run(() => { firewall.AddPopRule(changed); return true; }).Wait(); }
            catch (Exception ex) { addError = Com.Describe(ex.InnerException ?? ex); }
            FirewallRules afterAdd = Sta.Run(() => firewall.GetRules(new[] { "citestreblock" })).Result;
            Check("app blocks again over a stuck rule", addError == null && afterAdd.Blocks.TryGetValue("citestreblock", out HashSet<string> ips)
                  && ips.SetEquals(changed.Relays), addError);
            Check("blocking again leaves one rule switched on", Sta.Run(() => CountRulesNamed(AppInfo.RulePrefix + "citestreblock", enabledOnly: true)).Result == 1);

            // 4. Unblock all carries on past a stuck rule.
            DeleteSavedCopy("citestkeep");
            var log = new List<string>();
            RuleChangeReport report = Sta.Run(() => RuleWork.Unblock(firewall, new[] { "citestkeep", "citestnormal" }, new string[0], c => c, log.Add)).Result;
            foreach (string line in log)
                Note("unblock: " + line);
            FirewallRules afterAll = Sta.Run(() => firewall.GetRules(new[] { "citestkeep", "citestnormal" })).Result;
            Check("unblock all: nothing failed", report.Failed.Count == 0, string.Join("; ", report.Failed.Select(f => f.Code + ": " + Com.Describe(f.Error))));
            Check("unblock all: both unblocked", !afterAll.Blocks.ContainsKey("citestkeep") && !afterAll.Blocks.ContainsKey("citestnormal"));
        }
        finally
        {
            foreach (string code in codes)
            {
                try { Note("cleanup " + code + ": " + Sta.Run(() => firewall.RemovePopRule(code)).Result); }
                catch (Exception ex) { Note("cleanup " + code + ": " + Com.Describe(ex.InnerException ?? ex)); }
            }
        }
    }

    static RuleRemoval Remove(WindowsFirewall firewall, string code, out string error)
    {
        error = null;
        try
        {
            return Sta.Run(() => firewall.RemovePopRule(code)).Result;
        }
        catch (Exception ex)
        {
            error = Com.Describe(ex.InnerException ?? ex);
            return RuleRemoval.NotThere;
        }
    }

    // Null when the rule's saved copy was removed from the registry; otherwise why not.
    static string DeleteSavedCopy(string code)
    {
        string marker = "|Name=" + AppInfo.RulePrefix + code + "|";
        try
        {
            using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (RegistryKey key = hklm.OpenSubKey(SavedRulesKey, writable: true))
            {
                if (key == null)
                    return "the firewall's rules key isn't there";
                List<string> values = key.GetValueNames()
                    .Where(v => (key.GetValue(v) as string ?? "").IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0)
                    .ToList();
                if (values.Count == 0)
                    return "no saved copy found";
                foreach (string value in values)
                    key.DeleteValue(value);
                Note("removed the saved copy of \"" + AppInfo.RulePrefix + code + "\" from the registry (" + string.Join(", ", values) + ")");
                return null;
            }
        }
        catch (Exception ex)
        {
            return ex.GetType().Name + ": " + ex.Message;
        }
    }

    // Straight through COM, without the app's retries: "gone", "deleted", "refused" (0x80070002) or "error: …".
    static string RawDelete(string name)
    {
        object policy = Com.Create("HNetCfg.FwPolicy2");
        object rules = Com.Get(policy, "Rules");
        try
        {
            try { Com.Release(Com.Call(rules, "Item", name)); }
            catch (Exception ex) when (Com.IsNotFound(ex)) { return "gone"; }
            try
            {
                Com.Call(rules, "Remove", name);
                return "deleted";
            }
            catch (Exception ex)
            {
                return Com.IsNotFound(ex) ? "refused" : "error: " + Com.Describe(ex);
            }
        }
        finally
        {
            Com.Release(rules);
            Com.Release(policy);
        }
    }

    static int CountRulesNamed(string name, bool enabledOnly = false)
    {
        object policy = Com.Create("HNetCfg.FwPolicy2");
        object rules = Com.Get(policy, "Rules");
        int count = 0;
        try
        {
            foreach (object rule in (System.Collections.IEnumerable)rules)
            {
                try
                {
                    if (string.Equals(Com.Get(rule, "Name") as string, name, StringComparison.OrdinalIgnoreCase)
                        && (!enabledOnly || Convert.ToBoolean(Com.Get(rule, "Enabled"))))
                        count++;
                }
                catch (Exception) { /* another program's odd rule */ }
                finally { Com.Release(rule); }
            }
        }
        finally
        {
            Com.Release(rules);
            Com.Release(policy);
        }
        return count;
    }

    // Shows on the GitHub Actions run's summary page as well as in the log.
    static void Annotate(string level, string message)
    {
        Note(message);
        Console.WriteLine("::" + level + " title=Stuck rule test::" + message.Replace("%", "%25"));
    }

    static void PingAndTraceroute()
    {
        var prober = new IcmpProber();
        ProbeResult echo = prober.ProbeAsync(IPAddress.Loopback, 128, 1000).Result;
        Check("ICMP echo to loopback", echo.Status == IPStatus.Success && echo.RoundTripMs.HasValue, echo.Status.ToString());
        TraceResult trace = new Traceroute(prober).RunAsync(IPAddress.Loopback, null, CancellationToken.None).Result;
        Check("traceroute to loopback ends at hop 1", trace.ReachedTarget && trace.Hops.Count == 1, trace.Hops.Count + " hops");

        Dictionary<string, PingRound> rounds = new IcmpPinger().PingRoundAsync(new[]
        {
            new RelayPop("lo", "Loopback", RegionClassifier.Other, new List<string> { "127.0.0.1", "127.0.0.2" })
        }).Result;
        Check("ping round keeps each relay's reply", rounds["lo"].Replies.Length == 2 && rounds["lo"].Best >= 0,
              string.Join(",", rounds["lo"].Replies));

        // The internet may or may not answer ICMP from GitHub's machines, so this is informational.
        ProbeResult outside = prober.ProbeAsync(IPAddress.Parse("1.1.1.1"), 128, 2000).Result;
        Note("ping 1.1.1.1: " + outside.Status + (outside.RoundTripMs.HasValue ? " " + outside.RoundTripMs + " ms" : ""));
        if (outside.Status == IPStatus.Success)
        {
            TraceResult far = new Traceroute(prober) { MaxHops = 20 }.RunAsync(IPAddress.Parse("1.1.1.1"), null, CancellationToken.None).Result;
            Note("traceroute 1.1.1.1: " + Traceroute.Summary(far));
            Check("routers' TTL-expired replies get a time", far.Hops.Where(h => h.Address != null && !h.IsTarget).All(h => h.BestMs.HasValue));
        }
    }

    static void ProcessProbe()
    {
        var probe = new DeadlockProcessProbe();
        int[] ids = probe.DeadlockProcessIds();
        Check("process probe runs", ids != null);
        Check("probe agrees with itself", probe.IsDeadlockRunning() == (ids.Length > 0));
    }

    static void Updater(string[] args)
    {
        if (args.Length >= 2 && VersionNumbers.TryParse(args[1], out Version version))
        {
            string exe = Path.GetFullPath(args[0]);
            bool ok = true;
            string why = null;
            try { SelfUpdater.VerifyIsThisApp(exe, version); }
            catch (Exception ex) { ok = false; why = ex.Message; }
            Check("the built exe passes the updater's identity check as " + args[1], ok, why);
            Note("built exe SHA-256: " + SelfUpdater.Sha256Of(exe));
        }
        else
        {
            Note("no exe/version given; skipping the identity check");
        }

        // Windows lets a running exe be renamed but not overwritten: the update relies on that. A copy of
        // ping.exe stands in for the running app.
        string dir = Path.Combine(Path.GetTempPath(), "dsb-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string running = Path.Combine(dir, "Blocker.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), running);
        Process process = Process.Start(new ProcessStartInfo(running, "-n 30 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true });
        try
        {
            Thread.Sleep(500);
            bool overwriteBlocked;
            try
            {
                File.WriteAllText(running, "x");
                overwriteBlocked = false;
            }
            catch (IOException)
            {
                overwriteBlocked = true;
            }
            catch (UnauthorizedAccessException)
            {
                overwriteBlocked = true;
            }
            Check("a running exe can't be overwritten", overwriteBlocked);

            UpdatePlan plan = UpdateInstaller.Plan(running, new Version(9, 9, 9));
            string part = Path.Combine(dir, "DeadlockServerBlocker-9.9.9.exe.part");
            File.WriteAllText(part, "new version");
            UpdateInstaller.Install(plan, part);
            Check("the running exe is renamed aside and the new one takes its name",
                  File.ReadAllText(running) == "new version" && File.Exists(plan.Backup) && !process.HasExited);

            // The new version waits for the old one to exit, then deletes it.
            var handover = new UpdateHandover { OldExe = plan.ToDeleteLater, OldProcessId = process.Id, FromVersion = "9.9.8" };
            new Thread(() => { Thread.Sleep(1000); try { process.Kill(); } catch (Exception) { } }) { IsBackground = true }.Start();
            var watch = Stopwatch.StartNew();
            handover.WaitForOldVersion(TimeSpan.FromSeconds(20));
            Check("waits for the old version to exit", process.HasExited && watch.Elapsed.TotalSeconds < 15, watch.Elapsed.TotalSeconds.ToString("0.0") + " s");
            string problem = handover.DeleteOldExe(running);
            Check("deletes the old version once it has exited", problem == null && !File.Exists(plan.Backup), problem);
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(); } catch (Exception) { }
            process.Dispose();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }
}
