using System;
using System.Collections.Generic;
using System.Linq;

// Wording for log lines that sum up many things at once. Kept apart from the window so it can be tested.
static class LogText
{
    // "ams, dfra, dlhr and 4 more"
    public static string CodeList(IEnumerable<string> codes, int max = 12)
    {
        List<string> list = codes.ToList();
        if (list.Count <= max)
            return string.Join(", ", list);
        return string.Join(", ", list.Take(max)) + " and " + (list.Count - max) + " more";
    }

    // "3 to block, 1 to update, 2 to unblock"
    public static string PlanSummary(BlockPlan plan)
    {
        var parts = new List<string>();
        if (plan.ToAdd.Count > 0)
            parts.Add(plan.ToAdd.Count + " to block");
        if (plan.ToUpdate.Count > 0)
            parts.Add(plan.ToUpdate.Count + " to update");
        if (plan.ToRemove.Count > 0)
            parts.Add(plan.ToRemove.Count + " to unblock");
        return parts.Count == 0 ? "nothing to change" : string.Join(", ", parts);
    }

    // "Removed 32 blocks (auto-unblock); 1 rule turned off instead, because Windows wouldn't delete it: ams; still blocked: par."
    public static string UnblockSummary(RuleChangeReport report, string reason)
    {
        int removed = report.Unblocked.Count + report.TurnedOff.Count;
        if (removed + report.Failed.Count == 0)
            return "There were no blocks to remove.";
        var parts = new List<string> { "Removed " + removed + (removed == 1 ? " block" : " blocks") + (reason == null ? "" : " (" + reason + ")") };
        int off = report.TurnedOff.Count;
        if (off > 0)
            parts.Add((off == 1 ? "1 rule" : off + " rules") + " turned off instead, because Windows wouldn't delete " + (off == 1 ? "it" : "them") + ": " + CodeList(report.TurnedOff));
        if (report.Failed.Count > 0)
            parts.Add("still blocked: " + CodeList(report.Failed.Select(f => f.Code)));
        return string.Join("; ", parts) + ".";
    }

    // "now blocked: fra, lhr; no longer blocked: ams", or null when the two sets are the same.
    public static string RuleChanges(IEnumerable<string> before, IEnumerable<string> after)
    {
        var old = new HashSet<string>(before, StringComparer.OrdinalIgnoreCase);
        var now = new HashSet<string>(after, StringComparer.OrdinalIgnoreCase);
        List<string> added = now.Where(code => !old.Contains(code)).OrderBy(code => code, StringComparer.Ordinal).ToList();
        List<string> removed = old.Where(code => !now.Contains(code)).OrderBy(code => code, StringComparer.Ordinal).ToList();
        if (added.Count == 0 && removed.Count == 0)
            return null;

        var parts = new List<string>();
        if (added.Count > 0)
            parts.Add("now blocked: " + CodeList(added));
        if (removed.Count > 0)
            parts.Add("no longer blocked: " + CodeList(removed));
        return string.Join("; ", parts);
    }

    // "33 of 35 locations answer (best: Dubai, 21 ms); 2 blocked and silent", plus the cases worth a look:
    // blocked locations that still answer (the block isn't working) and unblocked ones that don't.
    public static string PingSummary(IEnumerable<RelayPop> pops, IDictionary<string, int> pings, IEnumerable<string> blockedCodes)
    {
        var blocked = new HashSet<string>(blockedCodes, StringComparer.OrdinalIgnoreCase);
        List<RelayPop> measured = pops.Where(p => !p.IsStale && pings.ContainsKey(p.Code)).ToList();
        List<RelayPop> answering = measured.Where(p => pings[p.Code] >= 0).OrderBy(p => pings[p.Code]).ToList();

        var parts = new List<string>
        {
            answering.Count + " of " + measured.Count + " locations answer"
            + (answering.Count > 0 ? " (best: " + answering[0].Desc + ", " + pings[answering[0].Code] + " ms)" : "")
        };
        int blockedSilent = measured.Count(p => blocked.Contains(p.Code) && pings[p.Code] < 0);
        if (blockedSilent > 0)
            parts.Add(blockedSilent + " blocked and silent");
        List<string> leaking = Codes(answering.Where(p => blocked.Contains(p.Code)));
        if (leaking.Count > 0)
            parts.Add("blocked but still answering: " + CodeList(leaking));
        List<string> silent = Codes(measured.Where(p => !blocked.Contains(p.Code) && pings[p.Code] < 0));
        if (silent.Count > 0)
            parts.Add("not blocked but silent: " + CodeList(silent));
        return string.Join("; ", parts) + ".";
    }

    // Which locations were silent or leaking, so a ping round is only logged when that changes.
    public static string PingState(IDictionary<string, int> pings, IEnumerable<string> blockedCodes)
    {
        var blocked = new HashSet<string>(blockedCodes, StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> silent = pings.Where(p => p.Value < 0).Select(p => p.Key.ToLowerInvariant());
        IEnumerable<string> leaking = pings.Where(p => p.Value >= 0 && blocked.Contains(p.Key)).Select(p => p.Key.ToLowerInvariant());
        return string.Join(",", silent.OrderBy(c => c, StringComparer.Ordinal)) + "|" + string.Join(",", leaking.OrderBy(c => c, StringComparer.Ordinal));
    }

    // Log lines are one line each.
    public static string OneLine(string text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        return string.Join(" ", text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(part => part.Trim()))
            .Trim();
    }

    static List<string> Codes(IEnumerable<RelayPop> pops) => pops.Select(p => p.Code).OrderBy(c => c, StringComparer.Ordinal).ToList();
}
