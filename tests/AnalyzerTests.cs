using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;

// Tests for 1.9.0's connection analyzer: ping statistics, the detour check, traceroute, Live route,
// Windows' network event layout, match recording, the graph, the bufferbloat test and the analyzer's flow.
// Run from TestRunner, which owns the pass/fail count.
static class AnalyzerTests
{
    static Action<string, bool, string> report;

    static void Check(string name, bool ok, string detail = null) => report("analyzer: " + name, ok, detail);

    public static void Run(Action<string, bool, string> check)
    {
        report = check;
        PingStatsTests();
        GeoTests();
        CityTests();
        TracerouteTests();
        LiveRouteTests();
        PayloadTests();
        EtwLayoutTests();
        MatchTests();
        CsvTests();
        GraphTests();
        BufferbloatTests();
        AnalyzerFlowTests();
    }

    // ---------------------------------------------------------------- ping stats
    static void PingStatsTests()
    {
        var s = new PingStats(5);
        Check("stats: empty has no loss figure", s.LossPercent == null && s.AverageMs == null && s.JitterMs == null);
        s.Add(40); s.Add(44); s.Add(null); s.Add(42);
        Check("stats: loss counts the missing reply", Math.Abs(s.LossPercent.Value - 25) < 1e-9, s.LossPercent.ToString());
        Check("stats: average of replies", Math.Abs(s.AverageMs.Value - 42) < 1e-9);
        // consecutive replies: 40→44 (4), 44→42 (2, skipping the loss) → 3
        Check("stats: jitter skips lost pings", Math.Abs(s.JitterMs.Value - 3) < 1e-9, s.JitterMs.ToString());
        Check("stats: last attempt", s.LastMs == 42);
        s.Add(50); s.Add(60);   // wraps: oldest (40) drops out
        List<long?> order = s.Ordered();
        Check("stats: ordered oldest first after wrapping", order.SequenceEqual(new long?[] { 44, null, 42, 50, 60 }), string.Join(",", order));
        Check("stats: best", s.BestMs == 42);
        var few = new PingStats(20);
        few.Add(10); few.Add(null);
        Check("stats: too few attempts show a dash", few.LossText() == "–" && few.JitterText() == "–");
        few.Add(12); few.Add(14);
        Check("stats: enough attempts show numbers", few.LossText() == "25%" && few.JitterText() == "2 ms", few.LossText() + " " + few.JitterText());
        Check("stats: small loss keeps a decimal", PingStats.FormatPercent(0.4) == "0.4%" && PingStats.FormatPercent(0.04) == "0.1%");
        Check("stats: big loss rounds", PingStats.FormatPercent(12.4) == "12%" && PingStats.FormatPercent(0) == "0%");
        Check("stats: negative times clamp to zero", new Func<bool>(() => { var t = new PingStats(3); t.Add(-5); return t.BestMs == 0; })());
    }

    // ---------------------------------------------------------------- geo + detour
    static void GeoTests()
    {
        var riyadh = new LatLon(24.714, 46.675);
        var dubai = new LatLon(25.205, 55.271);
        var london = new LatLon(51.507, -0.128);
        var paris = new LatLon(48.857, 2.352);
        double rd = GeoMath.DistanceKm(riyadh, dubai);
        double lp = GeoMath.DistanceKm(london, paris);
        Check("geo: Riyadh–Dubai about 870 km", rd > 850 && rd < 890, rd.ToString("0"));
        Check("geo: London–Paris about 344 km", lp > 335 && lp < 350, lp.ToString("0"));
        Check("geo: distance is symmetric", Math.Abs(GeoMath.DistanceKm(dubai, riyadh) - rd) < 1e-6);
        Check("geo: same point is zero", GeoMath.DistanceKm(riyadh, riyadh) < 1e-6);
        Check("geo: 1000 km costs at least 10 ms", Math.Abs(GeoMath.MinimumPingMs(1000) - 10) < 1e-9);
        double antipode = GeoMath.DistanceKm(new LatLon(0, 0), new LatLon(0, 180));
        Check("geo: half the world is about 20,000 km", antipode > 19990 && antipode < 20030, antipode.ToString("0"));

        DetourResult normal = DetourCheck.Evaluate(riyadh, dubai, 30);
        DetourResult longer = DetourCheck.Evaluate(riyadh, dubai, 50);
        DetourResult detour = DetourCheck.Evaluate(riyadh, dubai, 120);
        Check("detour: 30 ms to Dubai from Riyadh is normal", normal.Verdict == RouteVerdict.Normal, normal.ExtraMs.ToString("0.0"));
        Check("detour: 50 ms is a long route", longer.Verdict == RouteVerdict.Long, longer.ExtraMs.ToString("0.0"));
        Check("detour: 120 ms is a detour", detour.Verdict == RouteVerdict.Detour, detour.ExtraMs.ToString("0.0"));
        var frankfurt = new LatLon(50.111, 8.682);
        Check("detour: 95 ms Riyadh-Frankfurt is normal for the distance", DetourCheck.Evaluate(riyadh, frankfurt, 95).Verdict == RouteVerdict.Normal);
        Check("detour: 150 ms Riyadh-Frankfurt is a long route", DetourCheck.Evaluate(riyadh, frankfurt, 150).Verdict == RouteVerdict.Long);
        Check("detour: 250 ms Riyadh-Frankfurt is a detour", DetourCheck.Evaluate(riyadh, frankfurt, 250).Verdict == RouteVerdict.Detour);
        Check("detour: 28 ms to a relay in the next town is normal", DetourCheck.Evaluate(riyadh, new LatLon(24.9, 46.9), 28).Verdict == RouteVerdict.Normal);
        Check("detour: no ping, no verdict", DetourCheck.Evaluate(riyadh, dubai, null).Verdict == RouteVerdict.Unknown);
        Check("detour: no city, no verdict", DetourCheck.Evaluate(new LatLon(double.NaN, 0), dubai, 30).Verdict == RouteVerdict.Unknown);
        Check("detour: ping below the minimum counts as zero extra", DetourCheck.Evaluate(riyadh, dubai, 1).ExtraMs == 0);
        Check("detour: describe", DetourCheck.Describe(detour) == "Detour +111 ms", DetourCheck.Describe(detour));

        LatLon p;
        Check("geo: parse 'lat, lon'", LatLon.TryParse("24.7, 46.7", out p) && Math.Abs(p.Lat - 24.7) < 1e-9 && Math.Abs(p.Lon - 46.7) < 1e-9);
        Check("geo: parse with spaces only", LatLon.TryParse(" -33.9 18.4 ", out p) && p.Lat < 0);
        Check("geo: reject text", !LatLon.TryParse("Riyadh", out p));
        Check("geo: reject out of range", !LatLon.TryParse("91, 10", out p) && !LatLon.TryParse("10, 181", out p));
        CultureInfo old = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new CultureInfo("de-DE");    // comma as the decimal separator
            Check("geo: parsing ignores region settings", LatLon.TryParse("24.7, 46.7", out p) && Math.Abs(p.Lon - 46.7) < 1e-9);
            Check("geo: printing ignores region settings", new LatLon(24.5, 46.25).ToString() == "24.5, 46.25");
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = old;
        }
    }

    static void CityTests()
    {
        Check("cities: plenty", Cities.All.Count > 150, Cities.All.Count.ToString());
        Check("cities: all coordinates valid", Cities.All.All(c => c.Point.IsValid));
        Check("cities: no duplicates", Cities.All.Select(c => c.Display).Distinct(StringComparer.OrdinalIgnoreCase).Count() == Cities.All.Count);
        Check("cities: sorted", Cities.All.Select(c => c.Display).SequenceEqual(Cities.All.Select(c => c.Display).OrderBy(d => d, StringComparer.OrdinalIgnoreCase)));
        Check("cities: find by name, any case", Cities.Find("riyadh") != null && Cities.Find("riyadh").Country == "Saudi Arabia");
        Check("cities: find by full name", Cities.Find("Dubai, United Arab Emirates") != null);
        Check("cities: unknown is null", Cities.Find("Atlantis") == null && Cities.Find("  ") == null);
        // Spot-check a few coordinates against known distances.
        double jr = GeoMath.DistanceKm(Cities.Find("Jeddah").Point, Cities.Find("Riyadh").Point);
        Check("cities: Jeddah–Riyadh about 850 km", jr > 830 && jr < 870, jr.ToString("0"));
        double mf = GeoMath.DistanceKm(Cities.Find("Mumbai").Point, Cities.Find("Frankfurt").Point);
        Check("cities: Mumbai–Frankfurt about 6,580 km", mf > 6500 && mf < 6650, mf.ToString("0"));
    }

    // ---------------------------------------------------------------- traceroute
    sealed class FakeHop
    {
        public IPStatus Status;
        public string From;
        public long[] Rtts;     // one per probe, cycled
    }

    sealed class FakeProber : IProber
    {
        readonly Dictionary<int, FakeHop> hops;
        readonly Dictionary<int, int> calls = new Dictionary<int, int>();
        public Func<IPAddress, ProbeResult> Echo;   // for ttl >= 64 (plain pings)
        public FakeProber(Dictionary<int, FakeHop> hops) { this.hops = hops; }
        public int Total;

        public Task<ProbeResult> ProbeAsync(IPAddress target, int ttl, int timeoutMs)
        {
            Interlocked.Increment(ref Total);
            if (Echo != null)
                return Task.FromResult(Echo(target));
            FakeHop hop;
            if (!hops.TryGetValue(ttl, out hop))
                return Task.FromResult(ProbeResult.NoReply(IPStatus.TimedOut));
            int n;
            calls.TryGetValue(ttl, out n);
            calls[ttl] = n + 1;
            if (hop.Status == IPStatus.TimedOut)
                return Task.FromResult(ProbeResult.NoReply(IPStatus.TimedOut));
            var r = new ProbeResult { Status = hop.Status, From = hop.From != null ? IPAddress.Parse(hop.From) : null };
            if (r.Answered)
                r.RoundTripMs = hop.Rtts[n % hop.Rtts.Length];
            return Task.FromResult(r);
        }
    }

    static void TracerouteTests()
    {
        IPAddress relay = IPAddress.Parse("155.133.1.10");
        // Hop 3 is silent, hop 4 answers traceroute slowly but the delay doesn't persist (hop 5 is fast),
        // hop 6 is where the route really gets long (+70 ms that stays).
        var hops = new Dictionary<int, FakeHop>
        {
            { 1, new FakeHop { Status = IPStatus.TtlExpired, From = "192.168.1.1", Rtts = new long[] { 1, 2, 1 } } },
            { 2, new FakeHop { Status = IPStatus.TtlExpired, From = "10.0.0.1", Rtts = new long[] { 18, 15, 16 } } },
            { 3, new FakeHop { Status = IPStatus.TimedOut } },
            { 4, new FakeHop { Status = IPStatus.TtlExpired, From = "62.0.0.4", Rtts = new long[] { 140, 150, 145 } } },
            { 5, new FakeHop { Status = IPStatus.TtlExpired, From = "62.0.0.5", Rtts = new long[] { 22, 21, 24 } } },
            { 6, new FakeHop { Status = IPStatus.TtlExpired, From = "80.0.0.6", Rtts = new long[] { 95, 92, 96 } } },
            { 7, new FakeHop { Status = IPStatus.TtlExpired, From = "80.0.0.7", Rtts = new long[] { 99, 94, 97 } } },
            { 8, new FakeHop { Status = IPStatus.Success, From = "155.133.1.10", Rtts = new long[] { 97, 96, 98 } } },
        };
        var prober = new FakeProber(hops);
        var progressHops = new List<int>();
        var tr = new Traceroute(prober);
        TraceResult r = tr.RunAsync(relay, new SyncProgress<TraceHop>(h => progressHops.Add(h.Ttl)), CancellationToken.None).Result;
        Check("trace: reaches the relay", r.ReachedTarget && r.Hops.Count == 8, r.Hops.Count.ToString());
        Check("trace: reports every hop as it goes", progressHops.SequenceEqual(Enumerable.Range(1, 8)));
        Check("trace: silent hop has no address", r.Hops[2].Address == null && r.Hops[2].Probes.All(p => !p.HasValue));
        Check("trace: best of the probes", r.Hops[1].BestMs == 15);
        Check("trace: a slow-but-not-persistent hop isn't the jump", r.BiggestJump != null && r.BiggestJump.Ttl == 6, r.BiggestJump?.Ttl.ToString());
        Check("trace: jump size is the persisting rise", r.BiggestJump.JumpMs == 92 - 21, r.BiggestJump.JumpMs.ToString());
        Check("trace: slow hop's floor is the later minimum", r.Hops[3].FloorMs == 21, r.Hops[3].FloorMs.ToString());
        Check("trace: three probes per hop", r.Hops.All(h => h.Probes.Count == 3));
        string text = Traceroute.Format(r, "Traceroute to Dubai (dxb) 155.133.1.10");
        Check("trace: text marks the jump and the relay", text.Contains("ping rises +71 ms here") && text.Contains("the relay"), text);
        Check("trace: summary names the hop", Traceroute.Summary(r).Contains("hop 6"), Traceroute.Summary(r));

        // First answering hop isn't counted as the jump, even if it's slow (that's your own line).
        var slowStart = new Dictionary<int, FakeHop>
        {
            { 1, new FakeHop { Status = IPStatus.TtlExpired, From = "10.1.1.1", Rtts = new long[] { 45 } } },
            { 2, new FakeHop { Status = IPStatus.TtlExpired, From = "10.1.1.2", Rtts = new long[] { 50 } } },
            { 3, new FakeHop { Status = IPStatus.Success, From = "155.133.1.10", Rtts = new long[] { 52 } } },
        };
        TraceResult r2 = new Traceroute(new FakeProber(slowStart)).RunAsync(relay, null, CancellationToken.None).Result;
        Check("trace: no jump when ping rises gradually", r2.ReachedTarget && r2.BiggestJump == null);
        Check("trace: gradual summary", Traceroute.Summary(r2).Contains("no single big jump"));

        // Gives up after 8 silent hops in a row.
        var dark = new Dictionary<int, FakeHop>
        {
            { 1, new FakeHop { Status = IPStatus.TtlExpired, From = "192.168.1.1", Rtts = new long[] { 1 } } },
        };
        var darkProber = new FakeProber(dark);
        TraceResult r3 = new Traceroute(darkProber) { MaxHops = 30 }.RunAsync(relay, null, CancellationToken.None).Result;
        Check("trace: gives up after 8 silent hops", r3.GaveUp && !r3.ReachedTarget && r3.Hops.Count == 9, r3.Hops.Count.ToString());

        // A router saying "unreachable" ends it.
        var unreachable = new Dictionary<int, FakeHop>
        {
            { 1, new FakeHop { Status = IPStatus.TtlExpired, From = "192.168.1.1", Rtts = new long[] { 1 } } },
            { 2, new FakeHop { Status = IPStatus.DestinationHostUnreachable, From = "10.0.0.1", Rtts = new long[] { 5 } } },
        };
        TraceResult r4 = new Traceroute(new FakeProber(unreachable)).RunAsync(relay, null, CancellationToken.None).Result;
        Check("trace: stops when a router says unreachable", r4.Hops.Count == 2 && r4.Hops[1].Note != null && !r4.ReachedTarget);

        // Cancel.
        var cts = new CancellationTokenSource();
        var cancelProber = new FakeProber(hops);
        var cancelled = new Traceroute(cancelProber).RunAsync(relay, new SyncProgress<TraceHop>(h => { if (h.Ttl == 2) cts.Cancel(); }), cts.Token).Result;
        Check("trace: cancelling stops early", cancelled.Cancelled && cancelled.Hops.Count == 2, cancelled.Hops.Count.ToString());
        Check("trace: cancelled summary", Traceroute.Summary(cancelled) == "Stopped.");
    }

    // Progress<T> posts to a SynchronizationContext; tests want the callback right away.
    sealed class SyncProgress<T> : IProgress<T>
    {
        readonly Action<T> action;
        public SyncProgress(Action<T> action) { this.action = action; }
        public void Report(T value) => action(value);
    }

    // ---------------------------------------------------------------- live route
    static void LiveRouteTests()
    {
        var dxb = IPAddress.Parse("155.133.233.98");
        var bom = IPAddress.Parse("155.133.244.50");
        var dns = IPAddress.Parse("1.1.1.1");
        var relays = new Dictionary<IPAddress, RelayInfo>
        {
            { dxb, new RelayInfo("dxb", "Dubai (United Arab Emirates)") },
            { bom, new RelayInfo("bom", "Mumbai (India)") },
        };
        var tracker = new LiveRouteTracker();
        tracker.SetRelayLookup(ip => { RelayInfo r; return relays.TryGetValue(ip, out r) ? r : null; });
        var t0 = new DateTime(2026, 11, 28, 18, 0, 0, DateTimeKind.Utc);

        // Not watching any process yet: everything ignored.
        tracker.OnPacket(new UdpPacketEvent { ProcessId = 42, Remote = dxb, Outgoing = true, Bytes = 100 }, t0);
        Check("live: ignores packets until Deadlock's PID is known", !tracker.Snapshot(t0.AddSeconds(2)).Talkers.Any());

        tracker.SetProcessIds(new[] { 42 });
        // 4 seconds of game traffic to Dubai: 60 out, 60 in per second; plus Mumbai pings (1/s) and a DNS query.
        for (int sec = 0; sec < 4; sec++)
        {
            DateTime t = t0.AddSeconds(sec);
            for (int i = 0; i < 60; i++)
            {
                tracker.OnPacket(new UdpPacketEvent { ProcessId = 42, Remote = dxb, Outgoing = true, Bytes = 120 }, t);
                tracker.OnPacket(new UdpPacketEvent { ProcessId = 42, Remote = dxb, Outgoing = false, Bytes = 400 }, t);
            }
            tracker.OnPacket(new UdpPacketEvent { ProcessId = 42, Remote = bom, Outgoing = true, Bytes = 60 }, t);
            tracker.OnPacket(new UdpPacketEvent { ProcessId = 42, Remote = bom, Outgoing = false, Bytes = 60 }, t);
            tracker.OnPacket(new UdpPacketEvent { ProcessId = 7, Remote = dxb, Outgoing = true, Bytes = 60 }, t);   // another process
        }
        tracker.OnPacket(new UdpPacketEvent { ProcessId = 42, Remote = dns, Outgoing = true, Bytes = 40 }, t0.AddSeconds(3));
        LiveRouteSnapshot snap = tracker.Snapshot(t0.AddSeconds(4));
        Check("live: in game", snap.InGame);
        Check("live: primary is Dubai", snap.Primary != null && snap.Primary.Relay != null && snap.Primary.Relay.Code == "dxb");
        Check("live: rates exclude other processes", Math.Abs(snap.Primary.SentPerSec - 60) < 1e-9 && Math.Abs(snap.Primary.ReceivedPerSec - 60) < 1e-9, snap.Primary.SentPerSec.ToString());
        Check("live: kbit/s", Math.Abs(snap.Primary.KbitInPerSec - 60 * 400 * 8 / 1000.0) < 1e-6);
        Check("live: busiest first", snap.Talkers[0].Address.Equals(dxb) && snap.Talkers.Count == 3, snap.Talkers.Count.ToString());
        Check("live: Mumbai pings aren't the game route", snap.Talkers.Any(x => x.Relay != null && x.Relay.Code == "bom" && x.PacketsPerSec < 3));
        Check("live: unknown address is labelled", snap.Talkers.Any(x => x.Relay == null && x.Label.Contains("not one of Valve's relays")));
        Check("live: label", snap.Primary.Label == "Dubai (United Arab Emirates) (dxb)", snap.Primary.Label);

        // The current partial second isn't counted; after the traffic stops the route disappears.
        Check("live: route ends a few seconds after traffic stops", !tracker.Snapshot(t0.AddSeconds(8)).InGame);
        Check("live: addresses are forgotten after 30 s", tracker.Snapshot(t0.AddSeconds(40)).Talkers.Count == 0);

        // Low-rate pings alone never count as a match.
        tracker.Reset();
        for (int sec = 0; sec < 5; sec++)
            for (int i = 0; i < 5; i++)
            {
                tracker.OnPacket(new UdpPacketEvent { ProcessId = 42, Remote = bom, Outgoing = true }, t0.AddSeconds(sec));
                tracker.OnPacket(new UdpPacketEvent { ProcessId = 42, Remote = bom, Outgoing = false }, t0.AddSeconds(sec));
            }
        Check("live: 5 packets a second is not a match", !tracker.Snapshot(t0.AddSeconds(5)).InGame);

        // One-way traffic (nothing coming back) isn't a working route either.
        tracker.Reset();
        for (int sec = 0; sec < 4; sec++)
            for (int i = 0; i < 40; i++)
                tracker.OnPacket(new UdpPacketEvent { ProcessId = 42, Remote = dxb, Outgoing = true }, t0.AddSeconds(sec));
        Check("live: sending without replies is not a match", !tracker.Snapshot(t0.AddSeconds(4)).InGame);

        // Byte-reversed IPv4 addresses are recognised and corrected.
        tracker.Reset();
        var reversed = new IPAddress(dxb.GetAddressBytes().Reverse().ToArray());
        for (int sec = 0; sec < 4; sec++)
            for (int i = 0; i < 30; i++)
            {
                tracker.OnPacket(new UdpPacketEvent { ProcessId = 42, Remote = reversed, Outgoing = true }, t0.AddSeconds(sec));
                tracker.OnPacket(new UdpPacketEvent { ProcessId = 42, Remote = reversed, Outgoing = false }, t0.AddSeconds(sec));
            }
        LiveRouteSnapshot rev = tracker.Snapshot(t0.AddSeconds(4));
        Check("live: reversed address resolves to the relay", rev.Primary != null && rev.Primary.Address.Equals(dxb) && rev.Primary.Relay.Code == "dxb");
        Check("live: reversal is reported", tracker.SawReversedAddresses);

        // Clearing the PIDs (Deadlock closed) drops everything.
        tracker.SetProcessIds(new int[0]);
        Check("live: Deadlock closed clears the counters", tracker.Snapshot(t0.AddSeconds(4)).Talkers.Count == 0);

        // Concurrent writers don't corrupt anything.
        tracker.SetProcessIds(new[] { 1 });
        var start = new DateTime(2026, 11, 28, 19, 0, 0, DateTimeKind.Utc);
        Parallel.For(0, 4, w =>
        {
            for (int i = 0; i < 20000; i++)
                tracker.OnPacket(new UdpPacketEvent { ProcessId = 1, Remote = dxb, Outgoing = i % 2 == 0 }, start.AddSeconds(i % 3));
        });
        LiveRouteSnapshot par = tracker.Snapshot(start.AddSeconds(3));
        Check("live: concurrent counting adds up", Math.Abs(par.Primary.PacketsPerSec * LiveRouteTracker.WindowSeconds - 80000) < 1e-6, (par.Primary.PacketsPerSec * 3).ToString());
    }

    // ---------------------------------------------------------------- ETW payloads
    static byte[] V4Payload(int pid, int size, string daddr, string saddr, ushort dport, ushort sport)
    {
        var b = new List<byte>();
        b.AddRange(BitConverter.GetBytes(pid));
        b.AddRange(BitConverter.GetBytes(size));
        b.AddRange(IPAddress.Parse(daddr).GetAddressBytes());
        b.AddRange(IPAddress.Parse(saddr).GetAddressBytes());
        b.AddRange(new[] { (byte)(dport >> 8), (byte)dport });
        b.AddRange(new[] { (byte)(sport >> 8), (byte)sport });
        b.AddRange(BitConverter.GetBytes(0));   // seqnum
        b.AddRange(BitConverter.GetBytes(0L));  // connid
        return b.ToArray();
    }

    static void PayloadTests()
    {
        byte[] sent = V4Payload(1234, 120, "155.133.233.98", "192.168.1.20", 27015, 51000);
        UdpPacketEvent e;
        Check("etw: parses UDP sent over IPv4", KernelNetworkPayload.TryParse(42, sent, sent.Length, out e)
            && e.ProcessId == 1234 && e.Bytes == 120 && e.Outgoing && e.Remote.Equals(IPAddress.Parse("155.133.233.98")));
        byte[] received = V4Payload(1234, 400, "192.168.1.20", "155.133.233.98", 51000, 27015);
        Check("etw: received packet's remote is the source", KernelNetworkPayload.TryParse(43, received, received.Length, out e)
            && !e.Outgoing && e.Remote.Equals(IPAddress.Parse("155.133.233.98")));
        Check("etw: short payload rejected", !KernelNetworkPayload.TryParse(42, sent, 15, out e));
        Check("etw: addresses are all it needs", KernelNetworkPayload.TryParse(42, sent, 16, out e) && e.Remote.Equals(IPAddress.Parse("155.133.233.98")));
        Check("etw: other events rejected", !KernelNetworkPayload.TryParse(10, sent, sent.Length, out e));
        Check("etw: length beyond the buffer rejected", !KernelNetworkPayload.TryParse(42, sent, sent.Length + 1, out e));

        var v6 = new List<byte>();
        v6.AddRange(BitConverter.GetBytes(99));
        v6.AddRange(BitConverter.GetBytes(64));
        v6.AddRange(IPAddress.Parse("2a01:4f8::1").GetAddressBytes());
        v6.AddRange(IPAddress.Parse("2001:db8::20").GetAddressBytes());
        v6.AddRange(new byte[] { 0x69, 0x87, 0xc7, 0x38 });
        byte[] v6b = v6.ToArray();
        Check("etw: parses UDP sent over IPv6", KernelNetworkPayload.TryParse(58, v6b, v6b.Length, out e)
            && e.Outgoing && e.Remote.Equals(IPAddress.Parse("2a01:4f8::1")) && e.ProcessId == 99);
        Check("etw: IPv6 received uses the source", KernelNetworkPayload.TryParse(59, v6b, v6b.Length, out e)
            && !e.Outgoing && e.Remote.Equals(IPAddress.Parse("2001:db8::20")));
        Check("etw: IPv6 needs 40 bytes of addresses", !KernelNetworkPayload.TryParse(58, v6b, 30, out e));
    }

    static void EtwLayoutTests()
    {
        if (IntPtr.Size != 8)
        {
            Console.WriteLine("skip  etw layout checks (not a 64-bit process)");
            return;
        }
        // Native x64 sizes from the Windows SDK headers.
        Check("etw layout: EVENT_TRACE_PROPERTIES is 120 bytes", EtwLayout.PropertiesSize == 120, EtwLayout.PropertiesSize.ToString());
        Check("etw layout: LoggerNameOffset field at 116", EtwLayout.LoggerNameOffset == 116, EtwLayout.LoggerNameOffset.ToString());
        Check("etw layout: TIME_ZONE_INFORMATION is 172 bytes", EtwLayout.TimeZoneSize == 172, EtwLayout.TimeZoneSize.ToString());
        Check("etw layout: EVENT_TRACE is 88 bytes", EtwLayout.EventTraceSize == 88, EtwLayout.EventTraceSize.ToString());
        Check("etw layout: TRACE_LOGFILE_HEADER is 280 bytes", EtwLayout.LogfileHeaderSize == 280, EtwLayout.LogfileHeaderSize.ToString());
        Check("etw layout: EVENT_TRACE_LOGFILEW is 448 bytes", EtwLayout.LogfileSize == 448, EtwLayout.LogfileSize.ToString());
        Check("etw layout: ProcessTraceMode at 28", EtwLayout.ProcessTraceModeOffset == 28, EtwLayout.ProcessTraceModeOffset.ToString());
        Check("etw layout: EventRecordCallback at 424", EtwLayout.EventRecordCallbackOffset == 424, EtwLayout.EventRecordCallbackOffset.ToString());
        Check("etw layout: ENABLE_TRACE_PARAMETERS is 48 bytes", EtwLayout.EnableParametersSize == 48, EtwLayout.EnableParametersSize.ToString());
        Check("etw layout: EVENT_FILTER_DESCRIPTOR is 16 bytes", EtwLayout.FilterDescriptorSize == 16, EtwLayout.FilterDescriptorSize.ToString());
        Check("etw layout: UserData pointer at 96", EventRecordLayout.UserDataOffset == 96);
    }

    // ---------------------------------------------------------------- matches
    static void MatchTests()
    {
        var rec = new MatchRecorder();
        var finished = new List<MatchRecording>();
        rec.Finished += finished.Add;
        var t0 = new DateTime(2026, 11, 28, 18, 0, 0, DateTimeKind.Utc);

        // 3 minutes of game with a relay switch and a spike, then quiet.
        for (int s = 0; s < 180; s++)
        {
            DateTime t = t0.AddSeconds(s);
            rec.Observe(t, true);
            long? ping = s == 50 ? (long?)null : s >= 100 && s < 103 ? 200 : 45 + s % 3;
            rec.AddSample(new MatchSample { TimeUtc = t, PingMs = ping, Relay = s < 120 ? "Dubai (dxb)" : "Mumbai (bom)", PacketsPerSec = 120 });
        }
        Check("match: recording while in game", rec.Current != null && finished.Count == 0);
        rec.Observe(t0.AddSeconds(200), false);
        Check("match: still open 20 s after traffic stops", rec.Current != null);
        rec.Observe(t0.AddSeconds(210), false);
        Check("match: ends 30 s after traffic stops", rec.Current == null && finished.Count == 1);
        MatchRecording m = finished[0];
        Check("match: duration is the game time", Math.Abs(m.Duration.TotalSeconds - 179) < 1e-9, m.Duration.TotalSeconds.ToString());
        MatchSummary sum = MatchSummary.Of(m);
        Check("match: loss", Math.Abs(sum.LossPercent.Value - 100.0 / 180) < 1e-9);
        Check("match: one spike for three high pings in a row", sum.Spikes == 1, sum.Spikes.ToString());
        Check("match: worst", sum.WorstMs == 200);
        Check("match: relays in order", sum.Relays.SequenceEqual(new[] { "Dubai (dxb)", "Mumbai (bom)" }));
        Check("match: one-line summary", sum.OneLine().StartsWith("avg ") && sum.OneLine().Contains("1 spike") && sum.OneLine().Contains("loss 0.6%"), sum.OneLine());

        // Short blips aren't kept.
        rec.Observe(t0.AddSeconds(300), true);
        rec.AddSample(new MatchSample { TimeUtc = t0.AddSeconds(300), PingMs = 40 });
        rec.Observe(t0.AddSeconds(320), true);
        int tooShort = 0;
        rec.TooShort += r => tooShort++;
        rec.Observe(t0.AddSeconds(360), false);
        Check("match: under a minute isn't kept", finished.Count == 1 && rec.Current == null && tooShort == 1);

        // Deadlock closing ends a long match at once.
        for (int s = 400; s < 500; s++)
        {
            rec.Observe(t0.AddSeconds(s), true);
            rec.AddSample(new MatchSample { TimeUtc = t0.AddSeconds(s), PingMs = 50 });
        }
        rec.Stop();
        Check("match: Deadlock closing ends it", finished.Count == 2 && rec.Current == null);
        Check("match: samples outside a match are ignored", new Func<bool>(() => { rec.AddSample(new MatchSample { TimeUtc = t0, PingMs = 1 }); return rec.Current == null; })());

        // Spikes split by normal pings count separately; a lost ping inside a spike doesn't split it.
        var spiky = new MatchRecording { StartUtc = t0, EndUtc = t0.AddSeconds(10) };
        long?[] pings = { 40, 41, 200, null, 210, 40, 42, 190, 40, 41 };
        for (int i = 0; i < pings.Length; i++)
            spiky.Samples.Add(new MatchSample { TimeUtc = t0.AddSeconds(i), PingMs = pings[i] });
        Check("match: spikes counted as moments", MatchSummary.Of(spiky).Spikes == 2, MatchSummary.Of(spiky).Spikes.ToString());
        Check("match: spike threshold", MatchSummary.SpikeThreshold(40) == 70 && MatchSummary.SpikeThreshold(100) == 150);
        Check("match: empty summary", MatchSummary.Of(new MatchRecording()).OneLine() == "no data");
    }

    static void CsvTests()
    {
        var t0 = new DateTime(2026, 11, 28, 18, 0, 0, DateTimeKind.Utc);
        var rec = new MatchRecording { StartUtc = t0, EndUtc = t0.AddSeconds(2) };
        rec.Samples.Add(new MatchSample { TimeUtc = t0, PingMs = 48, Relay = "Dubai (dxb)", PacketsPerSec = 62.25 });
        rec.Samples.Add(new MatchSample { TimeUtc = t0.AddSeconds(1), PingMs = null, Relay = "Weird, \"quoted\" name", PacketsPerSec = 61 });
        rec.Samples.Add(new MatchSample { TimeUtc = t0.AddSeconds(2), PingMs = 51, Relay = "Dubai (dxb)", PacketsPerSec = 0 });

        CultureInfo old = Thread.CurrentThread.CurrentCulture;
        try
        {
            // Saudi Arabia's default calendar is Hijri and its digits can differ; files must not depend on that.
            Thread.CurrentThread.CurrentCulture = new CultureInfo("ar-SA");
            string csv = MatchStore.ToCsv(rec);
            Check("csv: header", csv.StartsWith("time_utc,seconds,relay,ping_ms,packets_per_sec\r\n"));
            Check("csv: invariant timestamps and numbers", csv.Contains("2026-11-28T18:00:00Z,0,Dubai (dxb),48,62.2") || csv.Contains("2026-11-28T18:00:00Z,0,Dubai (dxb),48,62.3"), csv);
            Check("csv: lost ping is an empty field", csv.Contains(",,61\r\n"), csv);
            Check("csv: quotes fields with commas and quotes", csv.Contains("\"Weird, \"\"quoted\"\" name\""), csv);
            MatchRecording back = MatchStore.ParseCsv(csv);
            Check("csv: round trip", back != null && back.Samples.Count == 3 && back.Samples[0].PingMs == 48 && back.Samples[1].PingMs == null
                && back.Samples[1].Relay == "Weird, \"quoted\" name" && back.Samples[2].TimeUtc == t0.AddSeconds(2) && back.StartUtc == t0);
            Check("csv: base name is Gregorian with ASCII digits", System.Text.RegularExpressions.Regex.IsMatch(MatchStore.BaseName(rec), @"^match-20\d\d-\d\d-\d\d_\d\d-\d\d-\d\d$"), MatchStore.BaseName(rec));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = old;
        }
        Check("csv: not a recording", MatchStore.ParseCsv("hello\nworld") == null && MatchStore.ParseCsv("") == null);

        string dir = Path.Combine(Path.GetTempPath(), "dsb-match-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            for (int i = 0; i < MatchStore.Keep + 3; i++)
            {
                var r = new MatchRecording { StartUtc = t0.AddMinutes(i), EndUtc = t0.AddMinutes(i).AddSeconds(90) };
                r.Samples.Add(new MatchSample { TimeUtc = r.StartUtc, PingMs = 40 + i });
                int pngCalls = 0;
                MatchStore.Save(r, dir, (x, path) => { pngCalls++; File.WriteAllText(path, "png"); });
                if (pngCalls != 1)
                    Check("store: png written once", false);
            }
            List<string> names = MatchStore.List(dir);
            Check("store: keeps the newest 30", names.Count == MatchStore.Keep, names.Count.ToString());
            Check("store: newest first", names[0] == MatchStore.BaseName(new MatchRecording { StartUtc = t0.AddMinutes(MatchStore.Keep + 2) }));
            Check("store: pngs pruned too", Directory.GetFiles(MatchStore.Folder(dir), "*.png").Length == MatchStore.Keep);
            MatchRecording loaded = MatchStore.Load(dir, names[0]);
            Check("store: load", loaded != null && loaded.Samples[0].PingMs == 40 + MatchStore.Keep + 2 && loaded.FileName == names[0]);
            Check("store: missing file", MatchStore.Load(dir, "match-nope") == null);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    static void GraphTests()
    {
        var t0 = new DateTime(2026, 11, 28, 18, 0, 0, DateTimeKind.Utc);
        var rec = new MatchRecording { StartUtc = t0, EndUtc = t0.AddMinutes(35) };
        var rnd = new Random(1);
        for (int s = 0; s < 35 * 60; s++)
            rec.Samples.Add(new MatchSample
            {
                TimeUtc = t0.AddSeconds(s),
                PingMs = rnd.Next(100) == 0 ? (long?)null : 45 + rnd.Next(8) + (s > 1200 && s < 1210 ? 300 : 0),
                Relay = s < 900 ? "Dubai (dxb)" : "Mumbai (bom)",
            });
        string png = Path.Combine(Path.GetTempPath(), "dsb-graph-test.png");
        bool ok = true;
        string error = null;
        try
        {
            using (var font = new Font(FontFamily.GenericSansSerif, 9f))
            {
                MatchGraph.SavePng(rec, png, font);
                using (var bmp = new Bitmap(300, 150))
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    MatchGraph.Render(g, new Rectangle(0, 0, 300, 150), null, font, "empty");
                    MatchGraph.Render(g, new Rectangle(0, 0, 50, 30), rec, font, "too small");
                    var single = new MatchRecording { StartUtc = t0, EndUtc = t0 };
                    single.Samples.Add(new MatchSample { TimeUtc = t0, PingMs = 40 });
                    MatchGraph.Render(g, new Rectangle(0, 0, 300, 150), single, font, "");
                    var allLost = new MatchRecording { StartUtc = t0, EndUtc = t0.AddSeconds(5) };
                    for (int i = 0; i < 5; i++)
                        allLost.Samples.Add(new MatchSample { TimeUtc = t0.AddSeconds(i) });
                    MatchGraph.Render(g, new Rectangle(0, 0, 300, 150), allLost, font, "");
                }
            }
        }
        catch (Exception ex)
        {
            ok = false;
            error = ex.ToString();
        }
        Check("graph: renders all cases without errors", ok, error);
        Check("graph: PNG written", File.Exists(png) && new FileInfo(png).Length > 1000);
    }

    // ---------------------------------------------------------------- analyzer flow
    sealed class TestHost : IAnalyzerHost
    {
        public string DataDir { get; set; }
        public Font UiFont { get; set; }
        public readonly List<string> Logs = new List<string>();
        public Dictionary<IPAddress, RelayInfo> Relays = new Dictionary<IPAddress, RelayInfo>();
        public void Log(string message) => Logs.Add(message);
        public RelayInfo FindRelay(IPAddress a) { RelayInfo r; return Relays.TryGetValue(a, out r) ? r : null; }
        public bool IsBlocked(IPAddress a) => false;
        public IPAddress BestUnblockedRelay() => null;
    }

    sealed class ManualSource : IUdpEventSource
    {
        public event Action<UdpPacketEvent> Packet;
        public bool StartWorks = true;
        public int Starts, Stops;
        public bool Running { get; private set; }
        public bool Start(out string error)
        {
            Starts++;
            error = StartWorks ? null : "Windows wouldn't start network tracing (error 5).";
            Running = StartWorks;
            return StartWorks;
        }
        public void Stop() { Stops++; Running = false; }
        public void Dispose() => Stop();
        public void Die() => Running = false;   // Windows ended the session on its own
        public void Emit(IPAddress to, int count)
        {
            for (int i = 0; i < count; i++)
            {
                Packet?.Invoke(new UdpPacketEvent { ProcessId = 42, Remote = to, Outgoing = true, Bytes = 100 });
                Packet?.Invoke(new UdpPacketEvent { ProcessId = 42, Remote = to, Outgoing = false, Bytes = 300 });
            }
        }
    }

    static void AnalyzerFlowTests()
    {
        var dxb = IPAddress.Parse("155.133.233.98");
        var bom = IPAddress.Parse("155.133.244.50");
        string dir = Path.Combine(Path.GetTempPath(), "dsb-flow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var font = new Font(FontFamily.GenericSansSerif, 9f);
        try
        {
            var host = new TestHost { DataDir = dir, UiFont = font };
            host.Relays[dxb] = new RelayInfo("dxb", "Dubai (United Arab Emirates)");
            host.Relays[bom] = new RelayInfo("bom", "Mumbai (India)");
            var source = new ManualSource();
            var prober = new FakeProber(null) { Echo = ip => new ProbeResult { Status = IPStatus.Success, From = ip, RoundTripMs = ip.Equals(bom) ? 90 : 45 } };
            var analyzer = new ConnectionAnalyzer(host, source, prober);
            DateTime now = new DateTime(2026, 11, 28, 18, 0, 0, DateTimeKind.Utc);
            analyzer.Clock = () => now;
            int updates = 0, saved = 0;
            analyzer.Updated += () => updates++;
            analyzer.MatchSaved += r => saved++;

            Check("flow: not running before Deadlock starts", analyzer.StatusText().StartsWith("Deadlock isn't running"));
            analyzer.Tick(now);
            Check("flow: ticks do nothing while Deadlock is closed", updates == 0);

            analyzer.SetDeadlockProcesses(new[] { 42 });
            Check("flow: tracing starts with Deadlock", source.Starts == 1 && host.Logs.Any(l => l.Contains("watching Deadlock")));
            analyzer.SetDeadlockProcesses(new[] { 42 });
            Check("flow: same PIDs again change nothing", source.Starts == 1);
            Check("flow: waiting for a match", analyzer.StatusText().StartsWith("Watching Deadlock"));

            for (int s = 0; s < 90; s++)
            {
                source.Emit(s < 60 ? dxb : bom, 30);
                analyzer.Tick(now);
                now = now.AddSeconds(1);
            }
            Check("flow: match in progress", analyzer.CurrentMatch != null && analyzer.Live.InGame);
            Check("flow: live relay switched to Mumbai", analyzer.Live.Primary.Relay.Code == "bom");
            Check("flow: switch logged", host.Logs.Any(l => l.Contains("switched from Dubai (United Arab Emirates) (dxb) to Mumbai (India) (bom)")), string.Join(" | ", host.Logs));
            Check("flow: live ping reset at the switch", analyzer.LivePing.Attempts <= 30 && analyzer.LivePing.LastMs == 90);
            Check("flow: status line", analyzer.StatusText().Contains("In a match through Mumbai (India) (bom)") && analyzer.StatusText().Contains("Ping 90 ms"), analyzer.StatusText());
            Check("flow: one sample a second", analyzer.CurrentMatch.Samples.Count >= 85, analyzer.CurrentMatch.Samples.Count.ToString());

            for (int s = 0; s < 40; s++)
            {
                analyzer.Tick(now);
                now = now.AddSeconds(1);
            }
            Check("flow: match ends 30 s after the traffic stops", analyzer.CurrentMatch == null && analyzer.LastMatch != null && saved == 1);
            List<string> names = MatchStore.List(dir);
            Check("flow: match saved as CSV and PNG", names.Count == 1 && File.Exists(Path.Combine(MatchStore.Folder(dir), names[0] + ".png")));
            Check("flow: end logged with the summary", host.Logs.Any(l => l.Contains("match ended after 2 minutes") && l.Contains("avg ") && l.Contains(".csv and .png")), string.Join(" | ", host.Logs));
            Check("flow: saved match has both relays", MatchSummary.Of(MatchStore.Load(dir, names[0])).Relays.Count == 2);

            // Deadlock closes in the middle of a long match: it's saved right away.
            for (int s = 0; s < 70; s++)
            {
                source.Emit(dxb, 30);
                analyzer.Tick(now);
                now = now.AddSeconds(1);
            }
            analyzer.SetDeadlockProcesses(new int[0]);
            Check("flow: closing Deadlock saves the match", saved == 2 && analyzer.CurrentMatch == null);
            Check("flow: closing Deadlock stops tracing", source.Stops >= 1 && !analyzer.Live.InGame && analyzer.StatusText().StartsWith("Deadlock isn't running"));

            // City
            int homeChanges = 0;
            analyzer.HomeChanged += () => homeChanges++;
            analyzer.SetHome("Riyadh, Saudi Arabia", Cities.Find("Riyadh").Point);
            Check("flow: city saved", File.ReadAllText(AnalyzerSettings.PathIn(dir)).Contains("home_name=Riyadh, Saudi Arabia") && homeChanges == 1);
            analyzer.SetHome("Riyadh, Saudi Arabia", Cities.Find("Riyadh").Point);
            Check("flow: same city again changes nothing", homeChanges == 1);
            AnalyzerSettings reloaded = AnalyzerSettings.Load(dir);
            Check("flow: city loads back", reloaded.HomeName == "Riyadh, Saudi Arabia" && reloaded.Home.HasValue && Math.Abs(reloaded.Home.Value.Lat - 24.714) < 1e-9);
            analyzer.SetHome("", null);
            Check("flow: city cleared", !AnalyzerSettings.Load(dir).Home.HasValue && homeChanges == 2);

            // Disposing mid-match (app closing) saves it too.
            analyzer.SetDeadlockProcesses(new[] { 42 });
            for (int s = 0; s < 65; s++)
            {
                source.Emit(dxb, 30);
                analyzer.Tick(now);
                now = now.AddSeconds(1);
            }
            analyzer.Dispose();
            Check("flow: closing the app saves the match", saved == 3);
            analyzer.Tick(now);
            analyzer.SetDeadlockProcesses(new[] { 43 });
            Check("flow: nothing happens after dispose", source.Starts == 2);

            // Windows ends the session mid-game: said once, not waited on forever.
            var dying = new ManualSource();
            var host3 = new TestHost { DataDir = dir, UiFont = font };
            var a3 = new ConnectionAnalyzer(host3, dying, prober);
            a3.SetDeadlockProcesses(new[] { 42 });
            dying.Die();
            a3.Tick(now);
            a3.Tick(now.AddSeconds(1));
            Check("flow: tracing that stops by itself is reported once", a3.StatusText().Contains("stopped the network tracing")
                  && host3.Logs.Count(l => l.StartsWith("Live route stopped")) == 1, string.Join(" | ", host3.Logs));
            a3.Dispose();

            // Tracing can't start (not admin, Windows refused).
            var broken = new ManualSource { StartWorks = false };
            var host2 = new TestHost { DataDir = dir, UiFont = font };
            var a2 = new ConnectionAnalyzer(host2, broken, prober);
            a2.SetDeadlockProcesses(new[] { 42 });
            Check("flow: tracing failure is shown and logged", a2.StatusText().Contains("isn't available") && host2.Logs.Any(l => l.Contains("Live route isn't available")), a2.StatusText());
            a2.Dispose();

            // Settings file with junk in it.
            File.WriteAllText(AnalyzerSettings.PathIn(dir), "garbage\nhome=not,numbers\nhome_name=Somewhere\n");
            AnalyzerSettings junk = AnalyzerSettings.Load(dir);
            Check("flow: unreadable coordinates are ignored", junk.HomeName == "Somewhere" && !junk.Home.HasValue);
        }
        finally
        {
            font.Dispose();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    // ---------------------------------------------------------------- bufferbloat
    sealed class FakeLoad : ILoadGenerator
    {
        public volatile bool Downloading, Uploading;
        public bool FailDownload;
        public async Task SaturateAsync(bool upload, LoadCounter counter, CancellationToken ct)
        {
            if (!upload && FailDownload)
            {
                counter.Fail(new HttpRequestExceptionStub("No such host is known"));
                return;
            }
            if (upload) Uploading = true; else Downloading = true;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    counter.Add(50000);
                    await Task.Delay(5).ConfigureAwait(false);
                }
            }
            finally
            {
                if (upload) Uploading = false; else Downloading = false;
            }
        }
    }

    sealed class HttpRequestExceptionStub : Exception
    {
        public HttpRequestExceptionStub(string m) : base(m) { }
    }

    static BufferbloatTest FastTest(IProber prober) => new BufferbloatTest(prober)
    {
        IdleDurationMs = 200, LoadDurationMs = 300, RampUpMs = 40, PauseMs = 20, ManualDurationMs = 200, PingIntervalMs = 10, PingTimeoutMs = 100,
    };

    static void BufferbloatTests()
    {
        var relay = IPAddress.Parse("155.133.233.98");
        var load = new FakeLoad();
        var prober = new FakeProber(null)
        {
            Echo = ip => new ProbeResult { Status = IPStatus.Success, From = ip, RoundTripMs = load.Downloading ? 180 : load.Uploading ? 70 : 40 },
        };
        var messages = new List<string>();
        BufferbloatResult r = FastTest(prober).RunAsync(relay, load, new SyncProgress<string>(messages.Add), CancellationToken.None).Result;
        Check("bloat: idle median", r.IdleMs == 40, r.IdleMs.ToString());
        Check("bloat: download median", r.DownloadMs == 180, r.DownloadMs.ToString());
        Check("bloat: upload median", r.UploadMs == 70, r.UploadMs.ToString());
        Check("bloat: high when ping rises 140 ms", r.Level == BloatLevel.High);
        Check("bloat: advice points at downloads", r.Advice().Contains("Downloads are the bigger problem"), r.Advice());
        Check("bloat: speed measured", r.DownloadMbps > 1 && r.UploadMbps > 1 && r.BytesMoved > 0);
        Check("bloat: headline", r.Headline().StartsWith("Bufferbloat: high.") && r.Headline().Contains("Downloading: 180 ms"), r.Headline());
        Check("bloat: progress messages", messages.Count == 3, messages.Count.ToString());

        var load2 = new FakeLoad();
        var prober2 = new FakeProber(null)
        {
            Echo = ip => new ProbeResult { Status = IPStatus.Success, From = ip, RoundTripMs = load2.Uploading ? 95 : load2.Downloading ? 50 : 40 },
        };
        BufferbloatResult r2 = FastTest(prober2).RunAsync(relay, load2, null, CancellationToken.None).Result;
        Check("bloat: moderate when ping rises 55 ms", r2.Level == BloatLevel.Moderate, r2.Level.ToString());
        Check("bloat: advice points at uploads", r2.Advice().Contains("Uploads are the bigger problem"), r2.Advice());

        var load3 = new FakeLoad();
        var prober3 = new FakeProber(null)
        {
            Echo = ip => new ProbeResult { Status = IPStatus.Success, From = ip, RoundTripMs = load3.Downloading || load3.Uploading ? 52 : 40 },
        };
        BufferbloatResult r3 = FastTest(prober3).RunAsync(relay, load3, null, CancellationToken.None).Result;
        Check("bloat: low when ping rises 12 ms", r3.Level == BloatLevel.Low && r3.Advice().Contains("hardly changes"));

        var load4 = new FakeLoad();
        var prober4 = new FakeProber(null)
        {
            Echo = ip => load4.Downloading ? ProbeResult.NoReply(IPStatus.TimedOut) : new ProbeResult { Status = IPStatus.Success, From = ip, RoundTripMs = 40 },
        };
        BufferbloatResult r4 = FastTest(prober4).RunAsync(relay, load4, null, CancellationToken.None).Result;
        Check("bloat: every ping lost under load is high", r4.DownloadAllLost && r4.Level == BloatLevel.High && r4.Headline().Contains("every ping lost"), r4.Headline());

        var failing = new FakeLoad { FailDownload = true };
        BufferbloatResult r5 = FastTest(new FakeProber(null) { Echo = ip => new ProbeResult { Status = IPStatus.Success, RoundTripMs = 40 } })
            .RunAsync(relay, failing, null, CancellationToken.None).Result;
        Check("bloat: load failure is reported with the reason", r5.Error != null && r5.Error.Contains("No such host is known") && r5.Level == BloatLevel.Unknown, r5.Error);

        BufferbloatResult r6 = FastTest(new FakeProber(null) { Echo = ip => ProbeResult.NoReply(IPStatus.TimedOut) })
            .RunAsync(relay, new FakeLoad(), null, CancellationToken.None).Result;
        Check("bloat: no idle replies is an error", r6.Error != null && r6.Error.Contains("didn't answer"));

        int calls = 0;
        BufferbloatResult r7 = FastTest(new FakeProber(null)
        {
            Echo = ip => new ProbeResult { Status = IPStatus.Success, RoundTripMs = Interlocked.Increment(ref calls) > 22 ? 160 : 40 },
        }).RunAsync(relay, null, null, CancellationToken.None).Result;
        Check("bloat: manual mode uses the busy stretch", r7.Manual && r7.DownloadMs == 160 && r7.Level == BloatLevel.High, r7.DownloadMs + " " + r7.Level);
        Check("bloat: manual advice", r7.Advice().Contains("router's QoS"));
        Check("bloat: manual headline", r7.Headline().Contains("Busy: 160 ms") && !r7.Headline().Contains("Uploading"), r7.Headline());

        var cts = new CancellationTokenSource(100);
        bool cancelled = false;
        try
        {
            FastTest(prober3).RunAsync(relay, new FakeLoad(), null, cts.Token).Wait();
        }
        catch (AggregateException ex) when (ex.InnerException is OperationCanceledException)
        {
            cancelled = true;
        }
        Check("bloat: cancelling stops the test", cancelled);

        Check("bloat: median and percentile", BufferbloatTest.Median(new long?[] { 5, null, 1, 3 }) == 3 && BufferbloatTest.Percentile(new long?[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }, 0.9) == 9);
        Check("bloat: loss", Math.Abs(BufferbloatTest.Loss(new long?[] { 1, null, null, 4 }) - 50) < 1e-9 && BufferbloatTest.Loss(new long?[0]) == 0);
    }
}
