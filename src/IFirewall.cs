using System;
using System.Collections.Generic;
using System.Linq;

// Everything the UI needs from Windows Firewall. WindowsFirewall is the real one;
// tests/demo swaps in a fake so the UI can be exercised on Linux.
interface IFirewall
{
    void SetLogger(Action<string> logger);
    FirewallStatus GetStatus();

    // This app's rules. probeCodes are checked by name if the firewall's rule list can't be enumerated.
    FirewallRules GetRules(IEnumerable<string> probeCodes);

    // Creates (or replaces) the block rule for one location. Throws FirewallException.
    void AddPopRule(RelayPop pop);

    // Deletes this app's rules for one location. If Windows lists a rule but won't delete it, the rule is
    // switched off instead (TurnedOff), so the location is unblocked anyway. Throws FirewallException.
    RuleRemoval RemovePopRule(string code);
}

// This app's rules as Windows lists them.
sealed class FirewallRules
{
    // Location code -> the IPs its rules block. Only rules that are switched on.
    public Dictionary<string, HashSet<string>> Blocks { get; } = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

    // Locations with a rule that's switched off, such as one Windows wouldn't delete. These block nothing.
    public SortedSet<string> TurnedOff { get; } = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

    // Locations whose rules are all switched off: nothing is blocked there, and the rules can be deleted.
    public List<string> TurnedOffOnly => TurnedOff.Where(code => !Blocks.ContainsKey(code)).ToList();

    public void AddBlock(string code, IEnumerable<string> ips)
    {
        if (!Blocks.TryGetValue(code, out HashSet<string> set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            Blocks[code] = set;
        }
        set.UnionWith(ips);
    }

    public void Clear()
    {
        Blocks.Clear();
        TurnedOff.Clear();
    }
}

sealed class FirewallStatus
{
    public bool Available { get; set; }   // could talk to Windows Firewall at all
    public bool Enforcing { get; set; }   // on for every active network profile and not overridden by Group Policy
    public string Summary { get; set; }   // one line for the banner
}

sealed class FirewallSnapshot
{
    public FirewallStatus Status { get; set; }
    public FirewallRules Rules { get; set; }
}

// Lets the demo build stand in for process detection on Linux.
interface IProcessProbe
{
    bool IsDeadlockRunning();

    // Process IDs of the running game (empty when it isn't running), so Live route can pick out its traffic.
    int[] DeadlockProcessIds();
}
