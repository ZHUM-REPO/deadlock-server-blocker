using System;
using System.Collections.Generic;
using System.Linq;

enum RuleChange
{
    Unblock,
    Block,
    Update
}

sealed class RuleFailure
{
    public string Code;
    public RuleChange Change;
    public Exception Error;
}

// The outcome of changing several locations' rules. Every location is tried even after one fails, so one rule
// Windows won't let go of can't leave every other block in place (which happened before 1.10.0).
sealed class RuleChangeReport
{
    public readonly List<string> Unblocked = new List<string>();
    public readonly List<string> TurnedOff = new List<string>();        // Windows wouldn't delete the rule, so it's switched off
    public readonly List<string> Blocked = new List<string>();
    public readonly List<string> Updated = new List<string>();
    public readonly List<RuleFailure> Failed = new List<RuleFailure>();
    public readonly List<string> CleanedUp = new List<string>();        // turned-off rules from before, now deleted
    public readonly List<string> StillTurnedOff = new List<string>();   // turned-off rules from before that Windows still keeps
}

// Runs on the firewall thread. name(code) gives "Amsterdam (ams)" for the log.
static class RuleWork
{
    // Removes the blocks on `codes`, then, quietly, the turned-off rules in `leftovers`.
    public static RuleChangeReport Unblock(IFirewall firewall, IEnumerable<string> codes, IEnumerable<string> leftovers,
                                           Func<string, string> name, Action<string> log)
    {
        var report = new RuleChangeReport();
        foreach (string code in codes)
            Remove(firewall, code, name, log, report);
        foreach (string code in leftovers)
            CleanUp(firewall, code, name, log, report);
        return report;
    }

    // Unblocks, then updates, then new blocks, carrying on past any location that fails.
    public static RuleChangeReport Apply(IFirewall firewall, BlockPlan plan, Func<string, string> name, Action<string> log)
    {
        var report = new RuleChangeReport();
        foreach (string code in plan.ToRemove)
            Remove(firewall, code, name, log, report);
        foreach (RelayPop pop in plan.ToUpdate)
        {
            try
            {
                firewall.AddPopRule(pop);
                report.Updated.Add(pop.Code);
                log("Updated " + pop.Desc + " (" + pop.Code + ") to Valve's current relays.");
            }
            catch (Exception ex)
            {
                Fail(report, pop.Code, RuleChange.Update, ex, pop.Desc + " (" + pop.Code + ")", log);
            }
        }
        foreach (RelayPop pop in plan.ToAdd)
        {
            try
            {
                firewall.AddPopRule(pop);
                report.Blocked.Add(pop.Code);
                log("Blocked " + pop.Desc + " (" + pop.Code + "), " + (pop.Relays.Count == 1 ? "1 relay address" : pop.Relays.Count + " relay addresses") + ".");
            }
            catch (Exception ex)
            {
                Fail(report, pop.Code, RuleChange.Block, ex, pop.Desc + " (" + pop.Code + ")", log);
            }
        }
        return report;
    }

    static void Remove(IFirewall firewall, string code, Func<string, string> name, Action<string> log, RuleChangeReport report)
    {
        try
        {
            if (firewall.RemovePopRule(code) == RuleRemoval.TurnedOff)
            {
                report.TurnedOff.Add(code);
                log("Unblocked " + name(code) + ": Windows wouldn't delete its rule, so it's turned off instead.");
            }
            else
            {
                report.Unblocked.Add(code);
                log("Unblocked " + name(code) + ".");
            }
        }
        catch (Exception ex)
        {
            Fail(report, code, RuleChange.Unblock, ex, name(code), log);
        }
    }

    // A turned-off rule blocks nothing, so failing to delete it is only logged.
    static void CleanUp(IFirewall firewall, string code, Func<string, string> name, Action<string> log, RuleChangeReport report)
    {
        try
        {
            if (firewall.RemovePopRule(code) == RuleRemoval.TurnedOff)
            {
                report.StillTurnedOff.Add(code);
                log("Windows still won't delete the turned-off rule for " + name(code) + ". It doesn't block anything; restarting the PC clears it.");
            }
            else
            {
                report.CleanedUp.Add(code);
                log("Deleted the turned-off rule for " + name(code) + ".");
            }
        }
        catch (Exception ex)
        {
            report.StillTurnedOff.Add(code);
            log("Couldn't delete the turned-off rule for " + name(code) + ". It doesn't block anything. " + Sentence(Com.Describe(ex)));
        }
    }

    static void Fail(RuleChangeReport report, string code, RuleChange change, Exception ex, string label, Action<string> log)
    {
        report.Failed.Add(new RuleFailure { Code = code, Change = change, Error = ex });
        string verb = change == RuleChange.Unblock ? "unblock " : change == RuleChange.Block ? "block " : "update ";
        log("Couldn't " + verb + label + ". " + Sentence(Com.Describe(ex)));
    }

    static string Sentence(string text) => text.EndsWith(".") ? text : text + ".";
}

// A message box's worth of text.
sealed class UserMessage
{
    public bool IsError;
    public string Title;
    public string Text;
}

// What to tell the user after a batch of rule changes, in plain words. label(code) gives "Amsterdam".
static class RuleMessages
{
    // Null when everything went through and the log says enough.
    public static UserMessage After(RuleChangeReport report, Func<string, string> label)
    {
        bool failed = report.Failed.Count > 0;
        if (!failed && report.TurnedOff.Count == 0)
            return null;

        var paragraphs = new List<string>();
        if (failed)
        {
            var sentences = new List<string>();
            foreach (RuleChange change in new[] { RuleChange.Unblock, RuleChange.Block, RuleChange.Update })
            {
                List<string> names = report.Failed.Where(f => f.Change == change).Select(f => label(f.Code)).ToList();
                if (names.Count > 0)
                    sentences.Add(FailureSentence(change, names));
            }
            string rest = RestSentence(report);
            if (rest != null)
                sentences.Add(rest);
            paragraphs.Add(string.Join(" ", sentences));
            paragraphs.Add(WindowsSaid(report.Failed));
        }
        if (report.TurnedOff.Count > 0)
            paragraphs.Add(TurnedOffSentence(report.TurnedOff.Select(label).ToList()));
        paragraphs.Add(Advice(report));

        return new UserMessage { IsError = failed, Title = Title(report), Text = string.Join("\n\n", paragraphs) };
    }

    // In words for "Windows said: …".
    public static string Explain(Exception ex)
    {
        if (Com.IsNotFound(ex))
            return "the rule doesn't exist, even though it still lists it (0x80070002)";
        if (IsTurnOffFailure(ex))
            return "the rule doesn't exist, even though it still lists it, and it couldn't be turned off (0x" + Com.Unwrap(ex).HResult.ToString("X8") + ")";
        if (IsAccessDenied(ex))
            return "access denied (0x80070005)";
        Exception inner = Com.Unwrap(ex);
        if (inner is FirewallException firewallError)
        {
            if (firewallError.InnerException == null)
                return After(firewallError.Message, " failed: ");
            inner = Com.Unwrap(firewallError.InnerException);
        }
        return Com.Describe(inner);
    }

    // "Amsterdam", "Amsterdam and Paris", "Amsterdam, Paris, Madrid and 29 more"
    public static string NameList(IList<string> names)
    {
        if (names.Count == 1)
            return names[0];
        if (names.Count <= 4)
            return string.Join(", ", names.Take(names.Count - 1)) + " and " + names[names.Count - 1];
        return string.Join(", ", names.Take(3)) + " and " + (names.Count - 3) + " more";
    }

    static string FailureSentence(RuleChange change, List<string> names)
    {
        bool one = names.Count == 1;
        string list = NameList(names);
        switch (change)
        {
            case RuleChange.Unblock:
                return "Windows Firewall wouldn't remove the " + (one ? "block" : "blocks") + " on " + list + ", so "
                       + (one ? "it's" : "they're") + " still blocked.";
            case RuleChange.Block:
                return "Windows Firewall wouldn't add the " + (one ? "block" : "blocks") + " for " + list + ", so "
                       + (one ? "it isn't" : "they aren't") + " blocked.";
            default:
                return "Windows Firewall wouldn't update the " + (one ? "block" : "blocks") + " for " + list + " to Valve's current relays.";
        }
    }

    // What did go through, so the user knows the failure didn't undo everything.
    static string RestSentence(RuleChangeReport report)
    {
        bool onlyUnblocking = report.Blocked.Count == 0 && report.Updated.Count == 0 && report.Failed.All(f => f.Change == RuleChange.Unblock);
        if (onlyUnblocking)
        {
            int removed = report.Unblocked.Count;
            if (removed == 0)
                return null;
            if (report.TurnedOff.Count == 0)
                return removed == 1 ? "The other block was removed." : "The other " + removed + " blocks were removed.";
            return removed == 1 ? "1 other block was removed." : removed + " other blocks were removed.";
        }
        return report.Unblocked.Count + report.Blocked.Count + report.Updated.Count > 0 ? "The rest went through." : null;
    }

    static string WindowsSaid(List<RuleFailure> failures)
    {
        List<string> reasons = failures.Select(f => Explain(f.Error)).Distinct().ToList();
        string said = string.Join("; ", reasons.Take(3)) + (reasons.Count > 3 ? "; and " + (reasons.Count - 3) + " more errors" : "");
        return "Windows said: " + said.TrimEnd('.') + ".";
    }

    static string TurnedOffSentence(List<string> names)
    {
        bool one = names.Count == 1;
        return "Windows Firewall wouldn't delete the " + (one ? "rule" : "rules") + " for " + NameList(names) + ", so the app turned "
               + (one ? "it off instead. It doesn't" : "them off instead. They don't") + " block anything now.";
    }

    static string Advice(RuleChangeReport report)
    {
        int turnedOff = report.TurnedOff.Count;
        if (report.Failed.Count == 0)
        {
            return "This happens when Windows Firewall gets stuck. Restarting the PC clears it, and the app deletes the turned-off "
                   + (turnedOff == 1 ? "rule" : "rules") + " the next time it starts.";
        }
        if (report.Failed.Any(f => Com.IsNotFound(f.Error) || IsTurnOffFailure(f.Error)))
        {
            string then;
            int blockFailures = report.Failed.Count(f => f.Change == RuleChange.Block);
            if (report.Failed.Any(f => f.Change == RuleChange.Unblock))
                then = " Then click Unblock all again.";
            else if (blockFailures > 0)
                then = " Then block " + (blockFailures == 1 ? "it" : "them") + " again.";
            else
                then = " Then click Apply again.";
            return "Windows Firewall seems to be stuck. Restarting the PC clears it." + then;
        }
        if (report.Failed.Any(f => IsAccessDenied(f.Error)))
        {
            return "Check that no other security program manages Windows Firewall, then try again."
                   + (turnedOff > 0 ? " Restarting the PC clears the turned-off " + (turnedOff == 1 ? "rule." : "rules.") : "");
        }
        return "Try again. If it keeps failing, restart the PC, and if that doesn't help, click Copy report and send the report.";
    }

    static string Title(RuleChangeReport report)
    {
        if (report.Failed.Count == 0)
            return report.TurnedOff.Count == 1 ? "A stuck rule was turned off" : "Stuck rules were turned off";
        List<RuleChange> kinds = report.Failed.Select(f => f.Change).Distinct().ToList();
        if (kinds.Count > 1)
            return "Some changes didn't go through";
        switch (kinds[0])
        {
            case RuleChange.Unblock: return "Couldn't remove every block";
            case RuleChange.Block: return "Couldn't add every block";
            default: return "Couldn't update every block";
        }
    }

    // Turning a rule off is only tried after Windows refused to delete a rule it still lists, so whatever the
    // error, a failure there means Windows Firewall is stuck.
    static bool IsTurnOffFailure(Exception ex) =>
        Com.Unwrap(ex) is FirewallException firewallError && firewallError.Step == FirewallStep.TurnOff && !IsAccessDenied(ex);

    static bool IsAccessDenied(Exception ex) =>
        unchecked((uint)Com.Unwrap(ex).HResult) == 0x80070005 || Com.Unwrap(ex) is UnauthorizedAccessException;

    static string After(string text, string marker)
    {
        int at = text.IndexOf(marker, StringComparison.Ordinal);
        return at < 0 ? text : text.Substring(at + marker.Length);
    }
}
