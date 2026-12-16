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

    // DSB_DEMO_IDLE_SECONDS=5 lets an automatic update start after 5 idle seconds instead of a minute.
    public static TimeSpan AutoUpdateIdle =>
        TimeSpan.FromSeconds(int.TryParse(Environment.GetEnvironmentVariable("DSB_DEMO_IDLE_SECONDS"), out int seconds) ? seconds : 60);

    // DSB_DEMO_UPDATE=1.99.0 pretends GitHub has that version. Its download always fails, so the demo never
    // replaces anything; what's shown is how the app finds, waits for and starts an update, and how it takes a failure.
    public static void ConfigureUpdater(SelfUpdater updater)
    {
        string version = Environment.GetEnvironmentVariable("DSB_DEMO_UPDATE");
        if (string.IsNullOrEmpty(version))
            return;
        string exe = "DeadlockServerBlocker-" + version + ".exe";
        string download = "https://github.com/" + UpdateFeed.Repository + "/releases/download/v" + version + "/";
        updater.GetText = url => url == UpdateFeed.LatestReleaseApi
            ? "{\"tag_name\": \"v" + version + "\", \"draft\": false, \"prerelease\": false, "
              + "\"body\": \"- **Demo release.** Nothing changes.\\n- A second line.\", "
              + "\"html_url\": \"https://github.com/" + UpdateFeed.Repository + "/releases/tag/v" + version + "\", "
              + "\"assets\": [{\"name\": \"" + exe + "\", \"browser_download_url\": \"" + download + exe + "\", \"size\": 350000}, "
              + "{\"name\": \"" + exe + ".sha256\", \"browser_download_url\": \"" + download + exe + ".sha256\", \"size\": 100}]}"
            : new string('0', 64) + "  " + exe;
        updater.DownloadFile = (url, path, percent) =>
        {
            percent?.Invoke(40);
            Thread.Sleep(500);
            throw new WebException("The demo can't download anything.");
        };
    }
}

sealed class FakeFirewall : IFirewall
{
    readonly Dictionary<string, HashSet<string>> rules = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> off = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // rules switched off

    // DSB_DEMO_STUCK=ams,par: Windows won't delete those rules (0x80070002), but they can be switched off.
    // DSB_DEMO_STUCK_RESAVES=ams: switching off fails (0x800700B7) but saves the rule again, so the next delete works.
    //   That's what GitHub's Windows machine did with a rule whose saved copy was gone.
    // DSB_DEMO_STUCK_HARD=lhr: switching off fails and nothing helps, like the PC in the 1.6.0 report before its restart.
    readonly HashSet<string> stuck = CodesFrom("DSB_DEMO_STUCK");
    readonly HashSet<string> stuckResaves = CodesFrom("DSB_DEMO_STUCK_RESAVES");
    readonly HashSet<string> resaved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> stuckHard = CodesFrom("DSB_DEMO_STUCK_HARD");
    Action<string> log = delegate { };

    // DSB_DEMO_PRESET=fra,ams starts the demo with those blocks already in place, like after a restart.
    // DSB_DEMO_PRESET_OFF=ams starts with that location's rule switched off, as 1.10.0 leaves a stuck rule.
    public FakeFirewall()
    {
        foreach (string code in CodesFrom("DSB_DEMO_PRESET_OFF"))
            off.Add(code);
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

    static HashSet<string> CodesFrom(string variable) =>
        new HashSet<string>((Environment.GetEnvironmentVariable(variable) ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(c => c.Trim()), StringComparer.OrdinalIgnoreCase);

    public void SetLogger(Action<string> logger) { log = logger ?? delegate { }; }

    public FirewallStatus GetStatus() =>
        new FirewallStatus { Available = true, Enforcing = true, Summary = "Windows Firewall is on (Private network). [demo]" };

    public FirewallRules GetRules(IEnumerable<string> probeCodes)
    {
        lock (rules)
        {
            var result = new FirewallRules();
            foreach (KeyValuePair<string, HashSet<string>> rule in rules)
                result.AddBlock(rule.Key, rule.Value);
            foreach (string code in off)
                result.TurnedOff.Add(code);
            return result;
        }
    }

    // Same steps as WindowsFirewall.AddPopRule: delete the old rule, or reuse it when Windows won't let go of it.
    public void AddPopRule(RelayPop pop)
    {
        Thread.Sleep(30);
        string name = AppInfo.RulePrefix + pop.Code;
        RuleRemoval old = RuleRemover.RemoveAll(new DemoRuleStore(this, pop.Code), name, pop.Code, log);
        lock (rules)
        {
            off.Remove(pop.Code);
            rules[pop.Code] = new HashSet<string>(pop.Relays);
        }
        if (old == RuleRemoval.TurnedOff)
            log("Windows wouldn't delete the old rule \"" + name + "\", so it was updated and switched back on instead.");
    }

    // DSB_DEMO_STUCK_TEST_RULE=1: the first removal of the test rule does nothing, like a rule Windows won't let go of.
    bool stuckTestRule = Environment.GetEnvironmentVariable("DSB_DEMO_STUCK_TEST_RULE") == "1";

    public RuleRemoval RemovePopRule(string code)
    {
        Thread.Sleep(30);
        lock (rules)
        {
            if (stuckTestRule && code == SelfTest.RuleCode)
            {
                stuckTestRule = false;
                return RuleRemoval.Deleted;
            }
        }
        return RuleRemover.RemoveAll(new DemoRuleStore(this, code), AppInfo.RulePrefix + code, code, log);
    }

    public bool IsBlocked(string ip)
    {
        lock (rules)
            return rules.Values.Any(set => set.Contains(ip));
    }

    // Windows' answer when it can't find a rule: HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND).
    static Exception NotFound() => new FileNotFoundException("The system cannot find the file specified. (Exception from HRESULT: 0x80070002)");

    // Windows' answer when asked to switch off a rule it can't delete: HRESULT_FROM_WIN32(ERROR_ALREADY_EXISTS).
    static Exception AlreadyExists() =>
        new System.Runtime.InteropServices.COMException("Cannot create a file when that file already exists.", unchecked((int)0x800700B7));

    sealed class DemoRuleStore : IRuleStore
    {
        readonly FakeFirewall owner;
        readonly string code;

        public DemoRuleStore(FakeFirewall owner, string code)
        {
            this.owner = owner;
            this.code = code;
        }

        public bool Exists(string name)
        {
            lock (owner.rules)
                return owner.rules.ContainsKey(code) || owner.off.Contains(code);
        }

        public void Delete(string name)
        {
            lock (owner.rules)
            {
                if (owner.stuck.Contains(code) || owner.stuckHard.Contains(code)
                    || owner.stuckResaves.Contains(code) && !owner.resaved.Contains(code))
                    throw NotFound();
                if (!owner.rules.Remove(code) && !owner.off.Remove(code))
                    throw NotFound();
            }
        }

        public int TurnOffAll(string name)
        {
            lock (owner.rules)
            {
                if (owner.stuckHard.Contains(code))
                    throw AlreadyExists();
                if (owner.stuckResaves.Contains(code))
                {
                    owner.resaved.Add(code);
                    throw AlreadyExists();
                }
                owner.rules.Remove(code);
                owner.off.Add(code);
                return 1;
            }
        }

        public void Reopen() { }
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
