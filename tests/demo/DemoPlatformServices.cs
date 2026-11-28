using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
        await Task.Delay(300).ConfigureAwait(false);
        // DSB_DEMO_NOT_ENFORCED=1 acts like a PC where something gets around Windows Firewall.
        bool enforced = Environment.GetEnvironmentVariable("DSB_DEMO_NOT_ENFORCED") != "1";
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (RelayPop pop in pops)
            result[pop.Code] = enforced && pop.Relays.Any(firewall.IsBlocked) ? -1 : BaseMs(pop.Region) + pop.Code.Sum(c => c) % 9;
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
}
