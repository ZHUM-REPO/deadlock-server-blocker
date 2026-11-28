using System;
using System.Collections.Generic;
using System.Linq;

// "Test this PC": shows that this PC can add, enforce and remove a firewall rule by briefly blocking one
// far-away relay that isn't already blocked. The rule uses its own code, so it never mixes with real blocks,
// and Unblock all still finds it if the app is closed halfway through.
static class SelfTest
{
    public const string RuleCode = "selftest";
    public const int MaxCandidates = 3;

    // Locations that just answered ping and aren't blocked, farthest first, so the brief block can't
    // touch a relay that's likely in use. IPv6-only locations are skipped because ping checks use IPv4.
    public static List<RelayPop> PickTargets(IEnumerable<RelayPop> pops, IDictionary<string, HashSet<string>> blocked, IDictionary<string, int> pings)
    {
        var answering = new List<KeyValuePair<RelayPop, int>>();
        foreach (RelayPop pop in pops)
        {
            if (pop.IsStale || blocked.ContainsKey(pop.Code) || !pop.Relays.Any(IsIPv4))
                continue;
            if (pings.TryGetValue(pop.Code, out int ms) && ms >= 0)
                answering.Add(new KeyValuePair<RelayPop, int>(pop, ms));
        }
        return answering
            .OrderByDescending(p => p.Value)
            .ThenBy(p => p.Key.Code, StringComparer.Ordinal)
            .Take(MaxCandidates)
            .Select(p => p.Key)
            .ToList();
    }

    // The temporary rule: the target's IPv4 relays (the ones ping checks), under the self-test code.
    public static RelayPop RuleFor(RelayPop target)
    {
        return new RelayPop(RuleCode, "Self-test using " + target.Desc, RegionClassifier.Other, target.Relays.Where(IsIPv4).ToList());
    }

    static bool IsIPv4(string ip) => ip.IndexOf(':') < 0;
}

// What the test found, one line per step: ✓ worked, ✗ failed, – couldn't be checked.
sealed class SelfTestNotes
{
    public readonly List<string> Lines = new List<string>();
    public string Advice { get; private set; }   // what to do about the first failure that has a fix
    public bool Failed { get; private set; }
    public bool Unsure { get; private set; }

    public void Pass(string line) => Lines.Add("✓ " + line);

    public void Skip(string line)
    {
        Unsure = true;
        Lines.Add("– " + line);
    }

    public void Fail(string line, string advice)
    {
        Failed = true;
        Lines.Add("✗ " + line);
        Advice = Advice ?? advice;
    }

    public string Verdict => Failed ? "found a problem" : Unsure ? "not fully checked" : "passed";

    public string Message()
    {
        string closing = Failed ? Advice
            : Unsure ? "Nothing failed, but not every step could be checked."
            : "This PC is ready: blocks made here will work.";
        return string.Join("\n", Lines) + (closing == null ? "" : "\n\n" + closing);
    }
}
