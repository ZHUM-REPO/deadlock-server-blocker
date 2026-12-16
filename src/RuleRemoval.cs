using System;

// What happened to a location's rule when the app tried to delete it.
enum RuleRemoval
{
    NotThere,    // there was no rule
    Deleted,     // the rule is gone
    TurnedOff    // Windows wouldn't delete it, so it was switched off: it blocks nothing but is still listed
}

// The steps of a firewall change, so log lines and messages can say exactly which one failed.
enum FirewallStep
{
    Open,      // connecting to Windows Firewall
    LookUp,    // finding the rule by name
    Delete,
    TurnOff,
    Add,
    Update
}

// A firewall step that failed, with the location, the rule's name and Windows' error code (as HResult).
sealed class FirewallException : Exception
{
    public FirewallStep Step { get; }
    public string Code { get; }
    public string RuleName { get; }

    public FirewallException(FirewallStep step, string code, string ruleName, Exception inner)
        : base(StepText(step, ruleName) + " failed: " + Com.Describe(inner), inner)
    {
        Step = step;
        Code = code;
        RuleName = ruleName;
        HResult = Com.Unwrap(inner).HResult;
    }

    // For a failure that isn't an exception from Windows, e.g. a rule that keeps coming back.
    public FirewallException(FirewallStep step, string code, string ruleName, string problem)
        : base(StepText(step, ruleName) + " failed: " + problem)
    {
        Step = step;
        Code = code;
        RuleName = ruleName;
    }

    // "Deleting the rule "Deadlock Server Blocker - ams""
    public static string StepText(FirewallStep step, string ruleName)
    {
        string rule = "the rule \"" + ruleName + "\"";
        switch (step)
        {
            case FirewallStep.Open: return "Connecting to Windows Firewall for " + rule;
            case FirewallStep.LookUp: return "Looking up " + rule;
            case FirewallStep.Delete: return "Deleting " + rule;
            case FirewallStep.TurnOff: return "Turning off " + rule;
            case FirewallStep.Add: return "Adding " + rule;
            default: return "Updating " + rule;
        }
    }
}

// The firewall calls that deleting a rule needs, so the steps in RuleRemover can be tested without Windows.
// Methods throw Windows' own exceptions; RuleRemover adds which step and rule they belong to.
interface IRuleStore
{
    bool Exists(string name);      // false when Windows says there's no rule with that name
    void Delete(string name);      // deletes one rule with that name
    int TurnOffAll(string name);   // switches off every rule with that name; returns how many there are
    void Reopen();                 // a fresh connection to the firewall
}

// Deletes every rule with one name. On one PC Windows kept listing a rule but said it didn't exist
// whenever the app deleted it (HRESULT 0x80070002), until the PC was restarted. Windows' firewall service keeps
// its rules in memory and on disk, and a delete has to remove both, so the two copies had most likely fallen out
// of step. When that happens this asks again over a fresh connection, then switches the rule off so the location
// is unblocked anyway, then tries deleting once more, since saving the rule again can be enough to let it go.
static class RuleRemover
{
    // Rule names aren't unique in Windows Firewall, so deleting repeats until none is left.
    public const int MaxDeletes = 50;

    public static RuleRemoval RemoveAll(IRuleStore store, string name, string code, Action<string> log)
    {
        log = log ?? delegate { };
        bool sawRule = false;
        bool reopened = false;
        for (int i = 0; i < MaxDeletes; i++)
        {
            if (!Exists(store, name, code))
                return sawRule ? RuleRemoval.Deleted : RuleRemoval.NotThere;
            sawRule = true;

            Exception refusal = TryDelete(store, name, code);
            if (refusal == null)
                continue;

            if (!reopened)
            {
                log("Windows lists the rule \"" + name + "\" but said it doesn't exist when deleting it: " + Com.Describe(refusal)
                    + ". Trying again over a fresh connection.");
                reopened = true;
                Reopen(store, name, code);
                continue;   // looks it up again: it may really be gone now
            }

            log("Windows still won't delete the rule \"" + name + "\". Turning it off instead, so it doesn't block anything.");
            int? count = TurnOff(store, name, code);
            if (count == null)
            {
                log("The rule \"" + name + "\" is gone now.");
                return RuleRemoval.Deleted;
            }
            if (DeleteAfterTurningOff(store, name, code))
            {
                log("Deleting the rule \"" + name + "\" worked after turning it off.");
                return RuleRemoval.Deleted;
            }
            log(count == 1
                ? "Turned off the rule \"" + name + "\". Windows should let go of it after a restart."
                : "Turned off " + count + " rules named \"" + name + "\". Windows should let go of them after a restart.");
            return RuleRemoval.TurnedOff;
        }
        throw new FirewallException(FirewallStep.Delete, code, name, "Windows kept the rule after " + MaxDeletes + " deletions.");
    }

    // True when no rule with the name is left; false when Windows refuses again with "doesn't exist".
    static bool DeleteAfterTurningOff(IRuleStore store, string name, string code)
    {
        for (int i = 0; i < MaxDeletes; i++)
        {
            if (!Exists(store, name, code))
                return true;
            if (TryDelete(store, name, code) != null)
                return false;
        }
        return false;
    }

    static bool Exists(IRuleStore store, string name, string code)
    {
        try
        {
            return store.Exists(name);
        }
        catch (Exception ex)
        {
            throw new FirewallException(FirewallStep.LookUp, code, name, ex);
        }
    }

    // Null when the delete worked; the exception when Windows said the rule doesn't exist. Any other failure
    // (access denied, the firewall service not answering) is thrown, so it's never mistaken for success.
    static Exception TryDelete(IRuleStore store, string name, string code)
    {
        try
        {
            store.Delete(name);
            return null;
        }
        catch (Exception ex) when (Com.IsNotFound(ex))
        {
            return Com.Unwrap(ex);
        }
        catch (Exception ex)
        {
            throw new FirewallException(FirewallStep.Delete, code, name, ex);
        }
    }

    static void Reopen(IRuleStore store, string name, string code)
    {
        try
        {
            store.Reopen();
        }
        catch (Exception ex)
        {
            throw new FirewallException(FirewallStep.Open, code, name, ex);
        }
    }

    // How many rules were switched off; null when the rule turned out to be gone after all.
    static int? TurnOff(IRuleStore store, string name, string code)
    {
        try
        {
            return store.TurnOffAll(name);
        }
        catch (Exception ex)
        {
            if (Com.IsNotFound(ex) && !Exists(store, name, code))
                return null;
            throw new FirewallException(FirewallStep.TurnOff, code, name, ex);
        }
    }
}
