using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;

// Stand-ins used only by tests/demo, so the real UI can be exercised on Linux under Mono.
// Replaces src/PlatformServices.cs in that build; never part of the shipped exe.
static class PlatformServices
{
    static readonly FakeFirewall Firewall = new FakeFirewall();

    public static bool IsElevated() => true;
    public static bool TryRelaunchElevated() => false;
    public static IFirewall CreateFirewall() => Firewall;
    public static IPinger CreatePinger() => new FakePinger(Firewall);
    public static IProcessProbe CreateProcessProbe() => new FakeProcessProbe();
    public static IUdpEventSource CreateUdpEventSource() => new FakeUdpEventSource();
    public static IProber CreateProber() => new FakeProber();
    public static ILoadGenerator CreateLoadGenerator() => new FakeLoad();
    public static string DescribeSystem() => "Linux demo build (Mono), fake firewall";
}

sealed class FakeFirewall : IFirewall
{
    readonly Dictionary<string, HashSet<string>> rules = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

    // DSB_DEMO_PRESET=fra,ams starts the demo with those blocks already in place, like after a restart.
    public FakeFirewall()
    {
        string preset = Environment.GetEnvironmentVariable("DSB_DEMO_PRESET");
        if (string.IsNullOrEmpty(preset))
            return;
        try
        {
            SdrConfig config = SdrConfigParser.Parse(File.ReadAllText(Path.Combine(AppInfo.DataDir, "relay-cache.json")), 1422450);
            foreach (string code in preset.Split(','))
            {
                RelayPop pop = config.Pops.FirstOrDefault(p => p.Code == code.Trim());
                if (pop != null)
                    rules[pop.Code] = new HashSet<string>(pop.Relays);
            }

            // DSB_DEMO_FORGET_LIST=1: the saved relay list is gone too, so the app starts with rules but no list.
            if (Environment.GetEnvironmentVariable("DSB_DEMO_FORGET_LIST") == "1")
            {
                File.Delete(Path.Combine(AppInfo.DataDir, "relay-cache.json"));
                File.Delete(Path.Combine(AppInfo.DataDir, "relay-cache.txt"));
            }
        }
        catch (Exception)
        {
            // demo only: start empty
        }
    }

    public void SetLogger(Action<string> logger) { }

    public FirewallStatus GetStatus() =>
        new FirewallStatus { Available = true, Enforcing = true, Summary = "Windows Firewall is on (Private network). [demo]" };

    public Dictionary<string, HashSet<string>> GetRules(IEnumerable<string> probeCodes)
    {
        lock (rules)
            return rules.ToDictionary(kv => kv.Key, kv => new HashSet<string>(kv.Value), StringComparer.OrdinalIgnoreCase);
    }

    public void AddPopRule(RelayPop pop)
    {
        Thread.Sleep(30);
        lock (rules)
            rules[pop.Code] = new HashSet<string>(pop.Relays);
    }

    // DSB_DEMO_STUCK_TEST_RULE=1: the first removal of the test rule does nothing, like a rule Windows won't let go of.
    bool stuckTestRule = Environment.GetEnvironmentVariable("DSB_DEMO_STUCK_TEST_RULE") == "1";

    public void RemovePopRule(string code)
    {
        Thread.Sleep(30);
        lock (rules)
        {
            if (stuckTestRule && code == SelfTest.RuleCode)
            {
                stuckTestRule = false;
                return;
            }
            rules.Remove(code);
        }
    }

    public bool IsBlocked(string ip)
    {
        lock (rules)
            return rules.Values.Any(set => set.Contains(ip));
    }
}

sealed class FakePinger : IPinger
{
    public void SetLogger(Action<string> log) { }

    readonly FakeFirewall firewall;

    public FakePinger(FakeFirewall firewall)
    {
        this.firewall = firewall;
    }

    public async Task<Dictionary<string, int>> PingAsync(IList<RelayPop> pops)
    {
        Dictionary<string, PingRound> rounds = await PingRoundAsync(pops).ConfigureAwait(false);
        return rounds.ToDictionary(r => r.Key, r => r.Value.Best, StringComparer.OrdinalIgnoreCase);
    }

    readonly Random random = new Random(3);

    // Up to four relays per location, a few ms apart, with the odd lost reply, so jitter and loss have something to show.
    public async Task<Dictionary<string, PingRound>> PingRoundAsync(IList<RelayPop> pops)
    {
        await Task.Delay(300).ConfigureAwait(false);
        // DSB_DEMO_NOT_ENFORCED=1 acts like a PC where something gets around Windows Firewall.
        bool enforced = Environment.GetEnvironmentVariable("DSB_DEMO_NOT_ENFORCED") != "1";
        var result = new Dictionary<string, PingRound>(StringComparer.OrdinalIgnoreCase);
        lock (random)
        {
            foreach (RelayPop pop in pops)
            {
                int count = Math.Max(1, IcmpPinger.PingTargets(pop).Count);
                bool silent = enforced && pop.Relays.Any(firewall.IsBlocked);
                int baseMs = BaseMs(pop.Region) + pop.Code.Sum(c => c) % 9;
                // DSB_DEMO_DETOUR=dxb makes that location's ping far higher than its distance explains.
                if (Environment.GetEnvironmentVariable("DSB_DEMO_DETOUR") == pop.Code)
                    baseMs += 95;
                var replies = new int[count];
                // The odd lost reply, but never the first relay's, so an open location never looks silent.
                for (int i = 0; i < count; i++)
                    replies[i] = silent || (i > 0 && random.Next(15) == 0) ? -1 : baseMs + random.Next(6);
                result[pop.Code] = PingRound.From(replies);
            }
        }
        return result;
    }

    static int BaseMs(string region)
    {
        switch (region)
        {
            case "Middle East": return 21;
            case "Europe": return 94;
            case "Africa": return 148;
            case "Asia": return 126;
            case "China": return 171;
            case "Oceania": return 238;
            case "North America": return 196;
            case "South America": return 262;
            default: return 180;
        }
    }
}

sealed class FakeProcessProbe : IProcessProbe
{
    public bool IsDeadlockRunning() => File.Exists("/tmp/dsb-demo-game-running");
    public int[] DeadlockProcessIds() => IsDeadlockRunning() ? new[] { FakeUdpEventSource.GamePid } : new int[0];
}

// Live route in the demo: while /tmp/dsb-demo-in-match exists (and the game "runs"), the game exchanges about 60
// packets a second with the first relay of the location named in DSB_DEMO_MATCH_RELAY (default dxb).
sealed class FakeUdpEventSource : IUdpEventSource
{
    public const int GamePid = 4242;
    public event Action<UdpPacketEvent> Packet;
    Thread thread;
    volatile bool stop;

    public bool Running => thread != null;

    public bool Start(out string error)
    {
        error = null;
        if (Environment.GetEnvironmentVariable("DSB_DEMO_TRACE_FAILS") == "1")
        {
            error = "Windows wouldn't start network tracing (error 5). [demo]";
            return false;
        }
        stop = false;
        thread = new Thread(Run) { IsBackground = true, Name = "demo live route" };
        thread.Start();
        return true;
    }

    void Run()
    {
        IPAddress relay = MatchRelay();
        while (!stop)
        {
            if (relay != null && File.Exists("/tmp/dsb-demo-in-match"))
            {
                for (int i = 0; i < 6; i++)
                {
                    Packet?.Invoke(new UdpPacketEvent { ProcessId = GamePid, Remote = relay, Outgoing = true, Bytes = 140 });
                    Packet?.Invoke(new UdpPacketEvent { ProcessId = GamePid, Remote = relay, Outgoing = false, Bytes = 420 });
                }
            }
            Thread.Sleep(100);
        }
    }

    static IPAddress MatchRelay()
    {
        try
        {
            string code = Environment.GetEnvironmentVariable("DSB_DEMO_MATCH_RELAY") ?? "dxb";
            SdrConfig config = SdrConfigParser.Parse(File.ReadAllText(Path.Combine(AppInfo.DataDir, "relay-cache.json")), 1422450);
            RelayPop pop = config.Pops.FirstOrDefault(p => p.Code == code);
            return pop == null ? null : IPAddress.Parse(pop.Relays[0]);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void Stop()
    {
        stop = true;
        thread = null;
    }

    public void Dispose() => Stop();
}

// The analyzer's pings and traceroute in the demo: about 25 ms with a little jitter, more while FakeLoad runs.
// Traceroute shows six routers, the fifth adding a long hop.
sealed class FakeProber : IProber
{
    static readonly Random random = new Random(11);

    public async Task<ProbeResult> ProbeAsync(IPAddress target, int ttl, int timeoutMs)
    {
        await Task.Delay(15).ConfigureAwait(false);
        lock (random)
        {
            if (ttl < 64)
            {
                if (ttl == 3)
                    return ProbeResult.NoReply(IPStatus.TimedOut);
                long[] hopMs = { 1, 8, 0, 12, 19, 21 };
                if (ttl <= 6)
                    return new ProbeResult { Status = IPStatus.TtlExpired, From = IPAddress.Parse("100.64." + ttl + ".1"), RoundTripMs = hopMs[ttl - 1] + random.Next(3) };
            }
            if (random.Next(60) == 0)
                return ProbeResult.NoReply(IPStatus.TimedOut);
            long extra = FakeLoad.Downloading ? 160 : FakeLoad.Uploading ? 45 : 0;
            return new ProbeResult { Status = IPStatus.Success, From = target, RoundTripMs = 23 + random.Next(5) + extra };
        }
    }
}

// The bufferbloat test's load in the demo: no real traffic, it just pretends the line is full.
sealed class FakeLoad : ILoadGenerator
{
    public static volatile bool Downloading;
    public static volatile bool Uploading;

    public async Task SaturateAsync(bool upload, LoadCounter counter, CancellationToken ct)
    {
        if (upload) Uploading = true; else Downloading = true;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                counter.Add(upload ? 25000 : 120000);
                await Task.Delay(10).ConfigureAwait(false);
            }
        }
        finally
        {
            if (upload) Uploading = false; else Downloading = false;
        }
    }
}
