using System;
using System.Collections.Generic;

// Everything the UI needs from Windows Firewall. WindowsFirewall is the real one;
// tests/demo swaps in a fake so the UI can be exercised on Linux.
interface IFirewall
{
    void SetLogger(Action<string> logger);
    FirewallStatus GetStatus();

    // Location code -> IPs in this app's rule for it. probeCodes are checked by name if the
    // firewall's rule list can't be enumerated.
    Dictionary<string, HashSet<string>> GetRules(IEnumerable<string> probeCodes);

    // Creates (or replaces) the block rule for one location.
    void AddPopRule(RelayPop pop);

    // Deletes this app's rule for one location; no-op if there isn't one.
    void RemovePopRule(string code);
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
    public Dictionary<string, HashSet<string>> Rules { get; set; }
}

// Lets the demo build stand in for process detection on Linux.
interface IProcessProbe
{
    bool IsDeadlockRunning();

    // Process IDs of the running game (empty when it isn't running), so Live route can pick out its traffic.
    int[] DeadlockProcessIds();
}
