using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

// Tests for the platform-independent logic: relay list parsing, region grouping,
// address handling and the Apply planner. Build and run with tests/run-tests.sh.
static class TestRunner
{
    static int passed;
    static readonly List<string> Failures = new List<string>();

    static int Main()
    {
        string json = File.ReadAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sample-sdr.json"));
        SdrConfig config = SdrConfigParser.Parse(json, SdrConfigService.DeadlockAppId);

        // Parsing
        Check("revision is read as text", config.Revision == "1731500000");
        Check("app id is kept", config.AppId == 1422450);
        Check("locations without relays are skipped", Find(config, "nor") == null);
        Check("unsafe location codes are skipped", config.Pops.All(p => SdrConfigParser.IsSafeCode(p.Code)) && !config.Pops.Any(p => p.Desc == "Unsafe code"));
        Check("a location with only LAN/loopback IPs is skipped", Find(config, "lan") == null);
        Check("duplicate relay IPs are merged", Find(config, "ams").Relays.Count == 3, string.Join(",", Find(config, "ams").Relays));
        Check("invalid and non-public IPv6 entries are ignored", Find(config, "nodesc").Relays.SequenceEqual(new[] { "203.0.113.95" }),
              string.Join(",", Find(config, "nodesc").Relays));
        Check("missing desc falls back to the code", Find(config, "nodesc").Desc == "NODESC");
        Check("expected number of locations", config.Pops.Count == 35, "got " + config.Pops.Count);

        // IPv6 relays (Valve lists none today; blocked if it ever does)
        Check("IPv6 relay is kept, normalized", Find(config, "ams").Relays.Contains("2001:db8::10"), string.Join(",", Find(config, "ams").Relays));
        Check("IPv6-only location is kept", Find(config, "v6only") != null && Find(config, "v6only").Relays.SequenceEqual(new[] { "2001:db8::200" }));
        Check("IPv6 normalizes case and zeros", SdrConfigParser.TryNormalizePublicIPv6("2001:DB8:0:0:0:0:0:1", out string v6) && v6 == "2001:db8::1", v6);
        foreach (string bad6 in new[] { "fe80::1", "::1", "fd00::1", "ff02::1", "::ffff:192.0.2.1", "2001:db8::1%3", "2001:db8::/32", "192.0.2.1", "" })
            Check("rejects IPv6 '" + bad6 + "'", !SdrConfigParser.TryNormalizePublicIPv6(bad6, out string _));
        Check("ping prefers IPv4 relays", IcmpPinger.PingTargets(Find(config, "ams")).All(ip => ip.IndexOf(':') < 0));
        Check("ping uses IPv6 when that's all there is", IcmpPinger.PingTargets(Find(config, "v6only")).SequenceEqual(new[] { "2001:db8::200" }));

        // Regions from Valve's map coordinates, only for names that aren't recognised
        ExpectRegion(config, "qqa", RegionClassifier.Europe);
        ExpectRegion(config, "qqb", RegionClassifier.MiddleEast);
        ExpectRegion(config, "qqc", RegionClassifier.Other);   // open sea: no region box
        Check("map-placed locations are marked", Find(config, "qqa").PlacedByCoordinates && Find(config, "qqb").PlacedByCoordinates);
        Check("named locations aren't marked", !Find(config, "ams").PlacedByCoordinates && !Find(config, "qqc").PlacedByCoordinates);
        ExpectRegion(config, "xfr1", RegionClassifier.Europe);   // through its alias "fra"
        Check("alias-placed location isn't map-marked", !Find(config, "xfr1").PlacedByCoordinates);
        Check("coordinates: Dubai", RegionClassifier.FromCoordinates(25.27, 55.3) == RegionClassifier.MiddleEast);
        Check("coordinates: Amsterdam", RegionClassifier.FromCoordinates(52.37, 4.9) == RegionClassifier.Europe);
        Check("coordinates: Istanbul", RegionClassifier.FromCoordinates(41.01, 28.98) == RegionClassifier.Europe);
        Check("coordinates: Cairo", RegionClassifier.FromCoordinates(30.04, 31.24) == RegionClassifier.Africa);
        Check("coordinates: Karachi", RegionClassifier.FromCoordinates(24.86, 67.0) == RegionClassifier.Asia);
        Check("coordinates: Sydney", RegionClassifier.FromCoordinates(-33.87, 151.21) == RegionClassifier.Oceania);
        Check("coordinates: Bogota", RegionClassifier.FromCoordinates(4.71, -74.07) == RegionClassifier.SouthAmerica);
        Check("coordinates: Mexico City", RegionClassifier.FromCoordinates(19.43, -99.13) == RegionClassifier.NorthAmerica);
        Check("coordinates: mid-Pacific", RegionClassifier.FromCoordinates(0, -150) == null);

        // If Valve's coordinates don't line up with the named locations, they aren't used at all
        string swapped = "{\"pops\":{"
            + "\"ams\":{\"desc\":\"Amsterdam (Netherlands)\",\"geo\":[52.37,4.9],\"relays\":[{\"ipv4\":\"192.0.2.10\"}]},"
            + "\"fra\":{\"desc\":\"Frankfurt (Germany)\",\"geo\":[50.11,8.68],\"relays\":[{\"ipv4\":\"192.0.2.20\"}]},"
            + "\"dxb\":{\"desc\":\"Dubai (UAE)\",\"geo\":[25.27,55.3],\"relays\":[{\"ipv4\":\"198.51.100.10\"}]},"
            + "\"iad\":{\"desc\":\"Sterling (Virginia)\",\"geo\":[39.01,-77.43],\"relays\":[{\"ipv4\":\"203.0.113.10\"}]},"
            + "\"gru\":{\"desc\":\"Sao Paulo (Brazil)\",\"geo\":[-23.55,-46.63],\"relays\":[{\"ipv4\":\"203.0.113.50\"}]},"
            + "\"jnb\":{\"desc\":\"Johannesburg (South Africa)\",\"geo\":[-26.2,28.05],\"relays\":[{\"ipv4\":\"198.51.100.20\"}]},"
            + "\"qqx\":{\"desc\":\"Unlisted\",\"geo\":[60.17,24.94],\"relays\":[{\"ipv4\":\"203.0.113.150\"}]}}}";
        RelayPop swappedUnknown = SdrConfigParser.Parse(swapped, 730).Pops.First(p => p.Code == "qqx");
        Check("coordinates in the wrong order aren't trusted", swappedUnknown.Region == RegionClassifier.Other && !swappedUnknown.PlacedByCoordinates,
              swappedUnknown.Region);
        string fewSamples = "{\"pops\":{"
            + "\"ams\":{\"desc\":\"Amsterdam (Netherlands)\",\"geo\":[4.9,52.37],\"relays\":[{\"ipv4\":\"192.0.2.10\"}]},"
            + "\"fra\":{\"desc\":\"Frankfurt (Germany)\",\"geo\":[8.68,50.11],\"relays\":[{\"ipv4\":\"192.0.2.20\"}]},"
            + "\"qqy\":{\"desc\":\"Unlisted\",\"geo\":[24.94,60.17],\"relays\":[{\"ipv4\":\"203.0.113.160\"}]}}}";
        Check("too few named locations to check coordinates against", SdrConfigParser.Parse(fewSamples, 730).Pops.First(p => p.Code == "qqy").Region == RegionClassifier.Other);

        // Regions from place names
        ExpectRegion(config, "ams", RegionClassifier.Europe);
        ExpectRegion(config, "lhr", RegionClassifier.Europe);
        ExpectRegion(config, "sto", RegionClassifier.Europe);
        ExpectRegion(config, "sto2", RegionClassifier.Europe);
        ExpectRegion(config, "hel", RegionClassifier.Europe);
        ExpectRegion(config, "dxb", RegionClassifier.MiddleEast);
        ExpectRegion(config, "jnb", RegionClassifier.Africa);
        ExpectRegion(config, "bom2", RegionClassifier.Asia);
        ExpectRegion(config, "hkg", RegionClassifier.Asia);
        ExpectRegion(config, "man", RegionClassifier.Asia);
        ExpectRegion(config, "canm", RegionClassifier.China);
        ExpectRegion(config, "pwg", RegionClassifier.China);
        ExpectRegion(config, "syd", RegionClassifier.Oceania);
        ExpectRegion(config, "iad", RegionClassifier.NorthAmerica);
        ExpectRegion(config, "atl", RegionClassifier.NorthAmerica);
        ExpectRegion(config, "eat", RegionClassifier.NorthAmerica);
        ExpectRegion(config, "gru", RegionClassifier.SouthAmerica);
        ExpectRegion(config, "lim", RegionClassifier.SouthAmerica);
        ExpectRegion(config, "zzz", RegionClassifier.Other);

        // Regions from codes when the description doesn't say
        Check("code fallback: fra", RegionClassifier.Classify("fra", "") == RegionClassifier.Europe);
        Check("code fallback: sto2", RegionClassifier.Classify("sto2", "STO2") == RegionClassifier.Europe);
        Check("code fallback: dxb", RegionClassifier.Classify("dxb", "DXB") == RegionClassifier.MiddleEast);
        Check("code fallback: pwj", RegionClassifier.Classify("pwj", "") == RegionClassifier.China);
        Check("code fallback: unknown", RegionClassifier.Classify("qqq", "QQQ") == RegionClassifier.Other);
        Check("no false match inside words", RegionClassifier.Classify("x", "Climate Lab") == RegionClassifier.Other);
        Check("Istanbul counts as Europe", RegionClassifier.Classify("ist", "Istanbul (Turkey)") == RegionClassifier.Europe);
        Check("Tel Aviv counts as Middle East", RegionClassifier.Classify("tlv", "Tel Aviv (Israel)") == RegionClassifier.MiddleEast);

        // Sorting: groups in display order, alphabetical inside a group
        int[] order = config.Pops.Select(p => RegionClassifier.RegionIndex(p.Region)).ToArray();
        Check("locations are sorted by region", order.SequenceEqual(order.OrderBy(i => i)));
        Check("Europe is listed first", config.Pops[0].Region == RegionClassifier.Europe);
        Check("Europe sorted by name", config.Pops.Where(p => p.Region == RegionClassifier.Europe).Select(p => p.Desc)
            .SequenceEqual(config.Pops.Where(p => p.Region == RegionClassifier.Europe).Select(p => p.Desc).OrderBy(d => d, StringComparer.OrdinalIgnoreCase)));
        Check("13 European locations (10 named, 1 by alias, 1 by map, 1 IPv6-only)", config.Pops.Count(p => p.Region == RegionClassifier.Europe) == 13,
              "got " + config.Pops.Count(p => p.Region == RegionClassifier.Europe));

        // Address checks
        Check("public IPv4 accepted", SdrConfigParser.IsPublicIPv4("155.133.248.34"));
        foreach (string bad in new[] { "10.1.2.3", "172.16.0.1", "172.31.255.1", "192.168.0.1", "127.0.0.1", "0.0.0.0", "169.254.1.1",
                                       "100.64.0.1", "224.0.0.1", "255.255.255.255", "1.2.3", "300.1.1.1", "", "::1" })
            Check("rejects " + (bad.Length == 0 ? "empty" : bad), !SdrConfigParser.IsPublicIPv4(bad));
        Check("172.32.x is public", SdrConfigParser.IsPublicIPv4("172.32.0.1"));
        foreach (string odd in new[] { "010.1.2.3", "1.2.3.04", "203.000.113.81", " 8.8.8.8", "8.8.8.8 " })
            Check("rejects non-canonical '" + odd + "'", !SdrConfigParser.IsPublicIPv4(odd));
        Check("non-canonical relay IPs are skipped", Find(config, "zzz").Relays.SequenceEqual(new[] { "203.0.113.80" }));

        // "Rule not found" is the only firewall error treated as harmless
        Check("not-found as FileNotFoundException", Com.IsNotFound(new TargetInvocationException(new FileNotFoundException())));
        Check("not-found as COMException", Com.IsNotFound(new TargetInvocationException(new COMException("x", unchecked((int)0x80070002)))));
        Check("access denied is a real error", !Com.IsNotFound(new TargetInvocationException(new COMException("x", unchecked((int)0x80070005)))));
        Check("UnauthorizedAccess is a real error", !Com.IsNotFound(new TargetInvocationException(new UnauthorizedAccessException())));
        Check("other COM errors are real errors", !Com.IsNotFound(new COMException("x", unchecked((int)0x800706BA))));

        // Version shown in the title
        Check("version strips source revision", AppInfo.CleanVersion("1.1.0+3f2c9e1") == "1.1.0");
        Check("version keeps plain numbers", AppInfo.CleanVersion(" 2.0.0 ") == "2.0.0");
        Check("missing version has a fallback", AppInfo.CleanVersion(null) == "0.0.0");

        // Firewall address strings
        HashSet<string> parsed = IpList.Parse("192.0.2.10/255.255.255.255, 192.0.2.11/32,192.0.2.12,,*");
        Check("RemoteAddresses parsed and normalized", parsed.SetEquals(new[] { "192.0.2.10", "192.0.2.11", "192.0.2.12" }));
        Check("ranges are kept as-is", IpList.Parse("192.0.2.0/255.255.255.0").Contains("192.0.2.0/255.255.255.0"));
        Check("Format sorts and de-duplicates", IpList.Format(new[] { "192.0.2.2", "192.0.2.1", "192.0.2.2" }) == "192.0.2.1,192.0.2.2");
        Check("SameSet ignores order", IpList.SameSet(new[] { "a", "b" }, new[] { "b", "a" }));
        Check("SameSet spots differences", !IpList.SameSet(new[] { "a" }, new[] { "a", "b" }));
        HashSet<string> mixed = IpList.Parse("2001:DB8::10/128, 192.0.2.10/255.255.255.255, 192.0.2.11/32, 2001:db8::/32");
        Check("IPv6 rule addresses normalized; /32 on IPv6 stays a range",
              mixed.SetEquals(new[] { "2001:db8::10", "192.0.2.10", "192.0.2.11", "2001:db8::/32" }), string.Join(",", mixed));
        Check("a rule written with IPv6 matches the relay list",
              !BlockPlanner.IsOutdated(Find(config, "ams"), new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
              {
                  { "ams", IpList.Parse("192.0.2.11/255.255.255.255,2001:db8::10/128,192.0.2.10/255.255.255.255") }
              }));

        // Apply planner
        var existing = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            { "fra", new HashSet<string> { "192.0.2.20" } },                 // outdated: Valve added .21
            { "lhr", new HashSet<string> { "192.0.2.30" } },                 // no longer wanted
            { "par", new HashSet<string> { "192.0.2.40/255.255.255.255" } }, // up to date (as Windows reports it after parsing)
        };
        existing["par"] = IpList.Parse("192.0.2.40/255.255.255.255");
        BlockPlan plan = BlockPlanner.Plan(config.Pops, new[] { "ams", "FRA", "par" }, existing);
        Check("plan adds new locations", plan.ToAdd.Select(p => p.Code).SequenceEqual(new[] { "ams" }));
        Check("plan updates outdated rules", plan.ToUpdate.Select(p => p.Code).SequenceEqual(new[] { "fra" }));
        Check("plan removes unticked rules", plan.ToRemove.SequenceEqual(new[] { "lhr" }));
        Check("plan leaves current rules alone", plan.Count == 3);
        Check("IsOutdated sees changed relays", BlockPlanner.IsOutdated(Find(config, "fra"), existing));
        Check("IsOutdated ignores current rules", !BlockPlanner.IsOutdated(Find(config, "par"), existing));

        var stale = new RelayPop("old", "Old rule", RegionClassifier.Other, new List<string> { "203.0.113.200" }, isStale: true);
        var staleExisting = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase) { { "old", new HashSet<string> { "203.0.113.201" } } };
        Check("stale rules are never rewritten", BlockPlanner.Plan(new[] { stale }, new[] { "old" }, staleExisting).Count == 0);
        Check("stale rules are removed when unticked", BlockPlanner.Plan(new[] { stale }, new string[0], staleExisting).ToRemove.SequenceEqual(new[] { "old" }));
        Check("empty plan when nothing changes", BlockPlanner.Plan(config.Pops, new string[0], new Dictionary<string, HashSet<string>>()).Count == 0);

        // Bad input
        Throws("success=false is an error", () => SdrConfigParser.Parse("{\"success\": false, \"pops\": {}}", 730));
        Throws("no pops is an error", () => SdrConfigParser.Parse("{\"revision\": 1}", 730));
        Throws("pops without relays is an error", () => SdrConfigParser.Parse("{\"pops\": {\"x\": {\"desc\": \"X\"}}}", 730));
        Throws("non-object JSON is an error", () => SdrConfigParser.Parse("[1,2,3]", 730));
        Throws("empty text is an error", () => SdrConfigParser.Parse("  ", 730));
        Check("string revision is kept", SdrConfigParser.Parse("{\"revision\": \"abc\", \"pops\": {\"fra\": {\"relays\": [{\"ipv4\": \"192.0.2.1\"}]}}}", 730).Revision == "abc");

        LogStamps();
        LogWording(config);
        LogFileRotation();
        RegionHeadingClicks();
        SelfTestTargets(config);
        SelfTestVerdicts();
        Report();
        RouteAndStats(config);
        AnalyzerTests.Run(Check);
        UpdaterTests.Run(Check);
        FirewallTests.Run(Check);
        AutoUpdateTests.Run(Check);

        Console.WriteLine();
        Console.WriteLine(passed + " passed, " + Failures.Count + " failed");
        foreach (string failure in Failures)
            Console.WriteLine("  FAIL: " + failure);
        return Failures.Count == 0 ? 0 : 1;
    }

    // The summaries the log uses for plans, rule changes, ping rounds and skipped relay-list entries.
    static void LogWording(SdrConfig config)
    {
        Check("log: short code lists stay whole", LogText.CodeList(new[] { "ams", "fra" }) == "ams, fra");
        Check("log: long code lists are cut", LogText.CodeList(Enumerable.Range(1, 15).Select(i => "c" + i), 12).EndsWith("c12 and 3 more", StringComparison.Ordinal));

        var plan = new BlockPlan();
        plan.ToAdd.Add(Find(config, "ams"));
        plan.ToAdd.Add(Find(config, "fra"));
        plan.ToRemove.Add("dxb");
        Check("log: plan summary", LogText.PlanSummary(plan) == "2 to block, 1 to unblock", LogText.PlanSummary(plan));
        Check("log: empty plan", LogText.PlanSummary(new BlockPlan()) == "nothing to change");

        Check("log: no rule changes", LogText.RuleChanges(new[] { "ams", "fra" }, new[] { "FRA", "ams" }) == null);
        Check("log: rule changes", LogText.RuleChanges(new[] { "ams", "fra" }, new[] { "fra", "lhr" }) == "now blocked: lhr; no longer blocked: ams",
              LogText.RuleChanges(new[] { "ams", "fra" }, new[] { "fra", "lhr" }));

        var some = new List<RelayPop> { Find(config, "ams"), Find(config, "fra"), Find(config, "dxb"), Find(config, "syd") };
        var pings = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { { "ams", -1 }, { "fra", 92 }, { "dxb", 21 }, { "syd", -1 } };
        string summary = LogText.PingSummary(some, pings, new[] { "ams", "fra" });
        Check("log: ping summary", summary == "2 of 4 locations answer (best: " + Find(config, "dxb").Desc + ", 21 ms); 1 blocked and silent; "
                                              + "blocked but still answering: fra; not blocked but silent: syd.", summary);
        string quiet = LogText.PingSummary(some, new Dictionary<string, int> { { "ams", -1 } }, new[] { "ams" });
        Check("log: ping summary before replies", quiet == "0 of 1 locations answer; 1 blocked and silent.", quiet);
        Check("log: ping state ignores times", LogText.PingState(pings, new[] { "ams" }) == LogText.PingState(
                  new Dictionary<string, int> { { "ams", -1 }, { "fra", 40 }, { "dxb", 99 }, { "syd", -1 } }, new[] { "AMS" }));
        Check("log: ping state sees a new silent location", LogText.PingState(pings, new[] { "ams" }) != LogText.PingState(
                  new Dictionary<string, int> { { "ams", -1 }, { "fra", -1 }, { "dxb", 21 }, { "syd", -1 } }, new[] { "ams" }));
        Check("log: one line", LogText.OneLine("Windows Firewall is off.\n\nTurn it on.\r\n") == "Windows Firewall is off. Turn it on.");

        Check("log: skipped entries say why", config.Skipped.Contains("nor (no relay addresses)") && config.Skipped.Contains("lan (no public relay addresses)")
              && config.Skipped.Any(entry => entry.StartsWith("\"bad code!\"", StringComparison.Ordinal)), string.Join(" | ", config.Skipped));
        Check("log: ignored addresses are counted", config.IgnoredAddresses > 0, config.IgnoredAddresses.ToString());
    }

    // Past the size limit, log.txt becomes log.old.txt (replacing the previous one) and a new log starts.
    static void LogFileRotation()
    {
        string dir = Path.Combine(Path.GetTempPath(), "dsb-log-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string log = Path.Combine(dir, "log.txt");
            string old = Path.Combine(dir, "log.old.txt");
            File.WriteAllText(old, "older");
            FileLog.Append(log, old, "first", 10);
            FileLog.Append(log, old, "second", 10);   // log.txt is 6-7 bytes: under the limit
            Check("log file: grows under the limit", File.ReadAllText(log) == "first" + Environment.NewLine + "second" + Environment.NewLine && File.ReadAllText(old) == "older");
            FileLog.Append(log, old, "third", 10);    // now over: rotate first
            Check("log file: rotates past the limit", File.ReadAllText(log) == "third" + Environment.NewLine
                  && File.ReadAllText(old) == "first" + Environment.NewLine + "second" + Environment.NewLine);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // A click between one region's last row and the next region's first row is on the next region's heading.
    static void RegionHeadingClicks()
    {
        var rows = new List<RegionHeadings.Row>
        {
            new RegionHeadings.Row("Europe", 30, 50), new RegionHeadings.Row("Europe", 50, 70),
            new RegionHeadings.Row("Middle East", 100, 120), new RegionHeadings.Row("Middle East", 120, 140),
            new RegionHeadings.Row("Asia", 170, 190),
        };
        Check("heading: first region's heading", RegionHeadings.GroupAt(rows, 10) == "Europe");
        Check("heading: a row isn't a heading", RegionHeadings.GroupAt(rows, 35) == null && RegionHeadings.GroupAt(rows, 69) == null);
        Check("heading: next region starts right under the last row", RegionHeadings.GroupAt(rows, 70) == "Middle East");
        Check("heading: up to the region's first row", RegionHeadings.GroupAt(rows, 99) == "Middle East");
        Check("heading: the first row of a region is a row", RegionHeadings.GroupAt(rows, 100) == null);
        Check("heading: later regions", RegionHeadings.GroupAt(rows, 150) == "Asia");
        Check("heading: empty space below the list", RegionHeadings.GroupAt(rows, 190) == null && RegionHeadings.GroupAt(rows, 400) == null);

        var shuffled = new List<RegionHeadings.Row> { rows[4], rows[1], rows[3], rows[0], rows[2] };
        Check("heading: row order doesn't matter", RegionHeadings.GroupAt(shuffled, 75) == "Middle East" && RegionHeadings.GroupAt(shuffled, 10) == "Europe");

        // Scrolled down: Europe's rows (and heading) are above the visible area.
        var scrolled = new List<RegionHeadings.Row>
        {
            new RegionHeadings.Row("Europe", -40, -20), new RegionHeadings.Row("Europe", -20, 0),
            new RegionHeadings.Row("Middle East", 30, 50),
        };
        Check("heading: scrolled list", RegionHeadings.GroupAt(scrolled, 5) == "Middle East" && RegionHeadings.GroupAt(scrolled, 40) == null);
        Check("heading: empty list", RegionHeadings.GroupAt(new List<RegionHeadings.Row>(), 10) == null);
    }

    // Every log line starts with the same stamp, crash entries included, whatever the Windows region settings.
    static void LogStamps()
    {
        var when = new DateTime(2026, 11, 25, 13, 0, 16);
        Check("log stamp format", FileLog.Stamp(when) == "2026-11-25 13:00:16", FileLog.Stamp(when));
        System.Globalization.CultureInfo before = System.Threading.Thread.CurrentThread.CurrentCulture;
        try
        {
            foreach (string name in new[] { "ar-SA", "fa-IR", "th-TH", "de-DE" })
            {
                System.Threading.Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo(name);
                Check("log stamp ignores region settings (" + name + ")", FileLog.Stamp(when) == "2026-11-25 13:00:16", FileLog.Stamp(when));
            }
        }
        finally
        {
            System.Threading.Thread.CurrentThread.CurrentCulture = before;
        }
    }

    // "Test this PC" picks far-away, unblocked locations that just answered ping.
    static void SelfTestTargets(SdrConfig config)
    {
        var none = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var pings = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { { "fra", 90 }, { "dxb", 20 }, { "syd", 240 }, { "gru", 260 }, { "ams", 95 } };
        List<RelayPop> picked = SelfTest.PickTargets(config.Pops, none, pings);
        Check("self-test: farthest first", picked.Select(p => p.Code).SequenceEqual(new[] { "gru", "syd", "ams" }), string.Join(",", picked.Select(p => p.Code)));

        var blockedGru = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase) { { "gru", new HashSet<string>() } };
        Check("self-test: skips blocked locations", !SelfTest.PickTargets(config.Pops, blockedGru, pings).Any(p => p.Code == "gru"));

        var silent = new Dictionary<string, int>(pings, StringComparer.OrdinalIgnoreCase) { ["gru"] = -1 };
        Check("self-test: skips locations that don't answer", !SelfTest.PickTargets(config.Pops, none, silent).Any(p => p.Code == "gru"));
        Check("self-test: nothing answers, nothing picked",
              SelfTest.PickTargets(config.Pops, none, new Dictionary<string, int>()).Count == 0);

        var v6 = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { { "v6only", 300 }, { "fra", 90 } };
        Check("self-test: skips IPv6-only locations", SelfTest.PickTargets(config.Pops, none, v6).Select(p => p.Code).SequenceEqual(new[] { "fra" }));

        var stale = new RelayPop("old", "Old rule", RegionClassifier.Other, new List<string> { "203.0.113.200" }, isStale: true);
        Check("self-test: skips old rules", SelfTest.PickTargets(new[] { stale }, none, new Dictionary<string, int> { { "old", 50 } }).Count == 0);

        RelayPop rule = SelfTest.RuleFor(Find(config, "ams"));
        Check("self-test rule has its own code", rule.Code == SelfTest.RuleCode && SdrConfigParser.IsSafeCode(rule.Code));
        Check("self-test rule blocks only the IPv4 relays ping checks",
              rule.Relays.Count > 0 && rule.Relays.All(ip => ip.IndexOf(':') < 0)
              && IcmpPinger.PingTargets(Find(config, "ams")).All(rule.Relays.Contains),
              string.Join(",", rule.Relays));
        Check("self-test rule can't collide with a real location", Find(config, SelfTest.RuleCode) == null);
    }

    static void SelfTestVerdicts()
    {
        var passedRun = new SelfTestNotes();
        passedRun.Pass("Added");
        passedRun.Pass("Removed");
        Check("self-test verdict: passed", passedRun.Verdict == "passed" && passedRun.Message().EndsWith("blocks made here will work.", StringComparison.Ordinal),
              passedRun.Message());

        var unsure = new SelfTestNotes();
        unsure.Pass("Added");
        unsure.Skip("Couldn't check");
        Check("self-test verdict: not fully checked", unsure.Verdict == "not fully checked" && unsure.Lines[1].StartsWith("– ", StringComparison.Ordinal));

        var failedRun = new SelfTestNotes();
        failedRun.Pass("Added");
        failedRun.Fail("Still answers", "Turn off the VPN.");
        failedRun.Skip("Couldn't check");
        failedRun.Fail("Not removed", "Click Unblock all.");
        Check("self-test verdict: a failure wins", failedRun.Verdict == "found a problem");
        Check("self-test advice comes from the first failure", failedRun.Advice == "Turn off the VPN." && failedRun.Message().EndsWith("Turn off the VPN.", StringComparison.Ordinal),
              failedRun.Message());
        Check("self-test lines keep their order and marks",
              failedRun.Lines.SequenceEqual(new[] { "✓ Added", "✗ Still answers", "– Couldn't check", "✗ Not removed" }), string.Join("|", failedRun.Lines));

        var noAdvice = new SelfTestNotes();
        noAdvice.Fail("Stopped", null);
        noAdvice.Fail("Not removed", "Click Unblock all.");
        Check("self-test advice skips failures without one", noAdvice.Advice == "Click Unblock all.");
    }

    // "Copy report": sections, log cap, and masking of the Windows user folder.
    static void Report()
    {
        string profile = @"C:\Users\Zed Zed";
        var data = new ReportData
        {
            AppVersion = "1.3.0",
            LocalTime = new DateTimeOffset(2026, 11, 17, 21, 5, 0, TimeSpan.FromHours(3)),
            System = "Windows 11 24H2 (build 26100.2314), 64-bit, .NET Framework 4.8.1 (release 533325)",
            Firewall = "Windows Firewall is on (Private network).",
            RelayList = "Deadlock's relay list · revision 1 · 35 locations",
            Game = "not running  ·  auto-unblock on",
            SelfTest = "passed at 21:04 (using Sao Paulo (Brazil))",
            Pending = 1
        };
        data.Blocks.Add("fra  Frankfurt (Germany): Blocked ✓ (ping blocked)");
        data.Waiting.Add("ams  Amsterdam (Netherlands): Blocks when you Apply (ping 95 ms)");
        data.BestPingByRegion.Add("Middle East 21 ms (dxb)");
        int total = DiagnosticsReport.MaxLogLines + 10;
        for (int i = 1; i <= total; i++)
            data.RecentLog.Add("21:00:00  line " + i + ".");
        data.RecentLog.Add(@"21:01:00  Saved a copy to C:\USERS\zed zed\AppData\Local\DeadlockServerBlocker\relay-cache.json");
        data.RecentLog.Add(@"21:01:01  Crash log at C:\Users\Zed Zedson\Desktop\crash.txt and C:\Users\Zed Zed");

        string report = DiagnosticsReport.Build(data, profile);
        Check("report: header has version and UTC offset", report.StartsWith("Deadlock Server Blocker 1.3.0 · report from 2026-11-17 21:05 (UTC+03:00)", StringComparison.Ordinal),
              report.Split('\n')[0]);
        foreach (string part in new[] { "System: Windows 11", "Firewall: Windows Firewall is on", "Relay list: Deadlock's relay list", "Deadlock: not running",
                                        "Self-test: passed at 21:04", "Blocks (1):", "  fra  Frankfurt", "Ticked, waiting for Apply (1):", "Pending changes: 1",
                                        "Best ping by region: Middle East 21 ms (dxb)" })
            Check("report has '" + part + "'", report.Contains(part));
        // The last MaxLogLines lines are kept: the two path lines plus "line (total - MaxLogLines + 3)" onwards.
        int firstKept = total - DiagnosticsReport.MaxLogLines + 3;
        Check("report: log is capped", report.Contains("Recent log (last " + DiagnosticsReport.MaxLogLines + " lines):")
              && !report.Contains("line " + (firstKept - 1) + ".") && report.Contains("line " + firstKept + "."));
        Check("report: profile folder masked, any case", report.Contains(@"%USERPROFILE%\AppData\Local\DeadlockServerBlocker") && !report.Contains("zed zed\\"));
        Check("report: other user folders masked", report.Contains(@"C:\Users\<user>\Desktop\crash.txt") && !report.Contains("Zedson"));
        Check("report: profile path at the end of a line is masked", report.Contains("and %USERPROFILE%"));
        Check("report: user name gone entirely", report.IndexOf("Zed", StringComparison.OrdinalIgnoreCase) < 0, report);

        string empty = DiagnosticsReport.Build(new ReportData { AppVersion = "1.3.0", LocalTime = DateTimeOffset.Now }, profile);
        Check("report: empty sections say so", empty.Contains("Blocks: none") && empty.Contains("Ticked, waiting for Apply: none")
              && empty.Contains("Pending changes: none") && empty.Contains("Self-test: not run this session") && empty.Contains("Recent log (last 0 lines):"));
        Check("report: forward-slash paths masked", DiagnosticsReport.Sanitize("/Users/zz/Library/x", null) == "/Users/<user>/Library/x");
        Check("report: a similar user name isn't half-masked",
              DiagnosticsReport.Sanitize(@"C:\Users\Bobby\x", @"C:\Users\Bob") == @"C:\Users\<user>\x");
    }

    // 1.9.0: Valve's positions kept only where they can be trusted, the relay position used by the Route column,
    // and the per-location jitter and loss from ping rounds.
    static void RouteAndStats(SdrConfig config)
    {
        RelayPop dxb = Find(config, "dxb");
        Check("trusted position kept for a named location", dxb.Geo != null && Math.Abs(dxb.Geo.Latitude - 25.27) < 0.01, dxb.Geo == null ? "null" : dxb.Geo.Latitude.ToString());
        Check("map-placed location keeps its position", Find(config, "qqa").Geo != null);
        Check("no position for a location in open sea", Find(config, "qqc").Geo == null);
        string wrongBox = "{\"pops\":{"
            + "\"ams\":{\"desc\":\"Amsterdam (Netherlands)\",\"geo\":[4.9,52.37],\"relays\":[{\"ipv4\":\"192.0.2.10\"}]},"
            + "\"fra\":{\"desc\":\"Frankfurt (Germany)\",\"geo\":[8.68,50.11],\"relays\":[{\"ipv4\":\"192.0.2.20\"}]},"
            + "\"lhr\":{\"desc\":\"London (England)\",\"geo\":[-0.12,51.5],\"relays\":[{\"ipv4\":\"192.0.2.30\"}]},"
            + "\"dxb\":{\"desc\":\"Dubai (UAE)\",\"geo\":[55.3,25.27],\"relays\":[{\"ipv4\":\"198.51.100.10\"}]},"
            + "\"iad\":{\"desc\":\"Sterling (Virginia)\",\"geo\":[-77.43,39.01],\"relays\":[{\"ipv4\":\"203.0.113.10\"}]},"
            + "\"gru\":{\"desc\":\"Sao Paulo (Brazil)\",\"geo\":[-46.63,-23.55],\"relays\":[{\"ipv4\":\"203.0.113.50\"}]},"
            + "\"mad\":{\"desc\":\"Madrid (Spain)\",\"geo\":[151.2,-33.8],\"relays\":[{\"ipv4\":\"203.0.113.70\"}]}}}";
        SdrConfig wrong = SdrConfigParser.Parse(wrongBox, 730);
        Check("position outside the named region is dropped", wrong.Pops.First(p => p.Code == "mad").Geo == null);
        Check("positions are dropped when Valve's coordinates are swapped",
              SdrConfigParser.Parse(wrongBox.Replace("[4.9,52.37]", "[52.37,4.9]").Replace("[8.68,50.11]", "[50.11,8.68]")
                  .Replace("[-0.12,51.5]", "[51.5,-0.12]").Replace("[55.3,25.27]", "[25.27,55.3]")
                  .Replace("[-77.43,39.01]", "[39.01,-77.43]").Replace("[-46.63,-23.55]", "[-23.55,-46.63]"), 730)
                  .Pops.All(p => p.Geo == null));

        // A known city's coordinates win over Valve's (one Stockholm entry sits on Moscow).
        var sto = new RelayPop("sto", "Stockholm (Kista)", RegionClassifier.Europe, new List<string> { "192.0.2.60" }, geo: new GeoPoint(55.75, 37.62));
        LatLon? stoAt = RelayPosition.For(sto);
        Check("route: known city beats Valve's position", stoAt.HasValue && Math.Abs(stoAt.Value.Lat - 59.329) < 0.01, stoAt.ToString());
        var unknownPlace = new RelayPop("eat", "Moses Lake (Washington)", RegionClassifier.NorthAmerica, new List<string> { "203.0.113.20" }, geo: new GeoPoint(47.13, -119.28));
        Check("route: Valve's position for a place not in the city list", RelayPosition.For(unknownPlace)?.Lat == 47.13);
        Check("route: no position, no route", RelayPosition.For(new RelayPop("zz", "Nowhere", RegionClassifier.Other, new List<string> { "203.0.113.99" })) == null);
        Check("route: old rules have no position", RelayPosition.For(new RelayPop("sto", "Stockholm", RegionClassifier.Other, new List<string>(), isStale: true)) == null);
        Check("route: place name", RelayPosition.PlaceName("Dubai (United Arab Emirates)") == "Dubai" && RelayPosition.PlaceName("Hong Kong") == "Hong Kong"
              && RelayPosition.PlaceName("") == "");

        // Jitter and loss for the list
        var stats = new LocationStats();
        Check("stats: waiting at first", stats.JitterText() == "…" && stats.LossText() == "…");
        stats.Add(PingRound.From(new[] { 40, 42, -1, 41 }));
        stats.Add(PingRound.From(new[] { 44, 45, 46, 47 }));
        stats.Add(PingRound.From(new[] { 41, -1, -1, 43 }));
        stats.Add(PingRound.From(new[] { 45, 46, 47, 48 }));
        Check("stats: jitter from the best of each round", stats.JitterText() == "4 ms", stats.JitterText());          // 40→44→41→45: 4,3,4
        Check("stats: loss from every relay ping", stats.LossText() == "19%", stats.LossText());                    // 3 of 16
        Check("stats: round's best", PingRound.From(new[] { -1, 50, 30 }).Best == 30 && PingRound.From(new[] { -1, -1 }).Best == -1);
        stats.Clear();
        Check("stats: cleared", stats.JitterText() == "…");
    }

    static RelayPop Find(SdrConfig config, string code) => config.Pops.FirstOrDefault(p => p.Code == code);

    static void ExpectRegion(SdrConfig config, string code, string region)
    {
        RelayPop pop = Find(config, code);
        Check(code + " is in " + region, pop != null && pop.Region == region, pop == null ? "missing" : "got " + pop.Region);
    }

    static void Check(string name, bool ok, string detail = null)
    {
        if (ok)
        {
            passed++;
            Console.Write(".");
        }
        else
        {
            Failures.Add(name + (detail == null ? "" : " (" + detail + ")"));
            Console.Write("F");
        }
    }

    static void Throws(string name, Action action)
    {
        try
        {
            action();
            Check(name, false, "no exception");
        }
        catch (FormatException)
        {
            Check(name, true);
        }
        catch (Exception ex)
        {
            Check(name, false, ex.GetType().Name + ": " + ex.Message);
        }
    }
}
