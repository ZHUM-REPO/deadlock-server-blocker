using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

// 1.10.0: deleting rules when Windows lists one but won't delete it (seen on one PC until a restart).
// The removal steps run against a scripted rule store; Unblock all and Apply must carry on past failures;
// and the messages, log lines and error descriptions must say what happened in plain words.
static class FirewallTests
{
    static Action<string, bool, string> check;

    static void Check(string name, bool ok, string detail = null) => check("firewall: " + name, ok, detail);

    public static void Run(Action<string, bool, string> checker)
    {
        check = checker;
        Removal();
        RemovalFailures();
        KeepGoingWhenUnblocking();
        KeepGoingWhenApplying();
        Messages();
        Descriptions();
        Summaries();
        RuleLists();
    }

    const string Name = "Deadlock Server Blocker - ams";

    static Exception NotFound() => new FileNotFoundException("The system cannot find the file specified. (Exception from HRESULT: 0x80070002)");

    static Exception AccessDenied() => new UnauthorizedAccessException("Access is denied.");

    // What Windows answered on GitHub's machine when asked to switch off a rule it couldn't delete.
    static Exception AlreadyExists() => new COMException("Cannot create a file when that file already exists.", unchecked((int)0x800700B7));

    static RuleRemoval Remove(ScriptedStore store, List<string> log) => RuleRemover.RemoveAll(store, Name, "ams", log.Add);

    static void Removal()
    {
        var log = new List<string>();
        var empty = new ScriptedStore();
        Check("no rule: nothing to delete", Remove(empty, log) == RuleRemoval.NotThere && empty.Calls.SequenceEqual(new[] { "exists" }),
              string.Join(",", empty.Calls));

        var normal = new ScriptedStore();
        normal.Add(Name);
        Check("a normal rule is deleted", Remove(normal, log) == RuleRemoval.Deleted && normal.Rules.Count == 0);
        Check("a normal delete doesn't reopen, turn off or log", normal.Reopens == 0 && !normal.Calls.Contains("turn off") && log.Count == 0,
              string.Join(" | ", log));

        var duplicates = new ScriptedStore();
        duplicates.Add(Name);
        duplicates.Add(Name);
        duplicates.Add(Name);
        Check("every rule with the name is deleted", Remove(duplicates, log) == RuleRemoval.Deleted && duplicates.Rules.Count == 0);

        // The 1.6.0 report's case, if switching the rule off lets Windows save it again and then delete it.
        log.Clear();
        var heals = new ScriptedStore();
        heals.Add(Name, stuck: true);
        RuleRemoval healed = Remove(heals, log);
        Check("stuck rule: deleted after turning it off", healed == RuleRemoval.Deleted && heals.Rules.Count == 0, healed.ToString());
        Check("stuck rule: tries a fresh connection first", heals.Reopens == 1 && heals.Calls.IndexOf("reopen") < heals.Calls.IndexOf("turn off"),
              string.Join(",", heals.Calls));
        Check("stuck rule: the log names the rule and the error code",
              log.Count > 0 && log[0].Contains(Name) && log[0].Contains("0x80070002") && log[0].Contains("fresh connection"), string.Join(" | ", log));
        Check("stuck rule: the log says turning it off worked", log.Any(l => l.Contains("worked after turning it off")), string.Join(" | ", log));

        // The 1.6.0 report's case, if Windows still won't delete it once it's off: unblocked anyway.
        log.Clear();
        var stays = new ScriptedStore();
        stays.Add(Name, stuck: true, stuckWhenOff: true);
        RuleRemoval kept = Remove(stays, log);
        Check("stuck rule that stays: turned off", kept == RuleRemoval.TurnedOff && stays.Rules.Count == 1 && !stays.Rules[0].Enabled, kept.ToString());
        Check("stuck rule that stays: the log says it's off and a restart clears it",
              log.Any(l => l.Contains("Turned off the rule \"" + Name + "\"") && l.Contains("restart")), string.Join(" | ", log));

        // What GitHub's Windows machine does: switching the rule off fails, but Windows saves the rule again, so it can be deleted.
        log.Clear();
        var resaves = new ScriptedStore();
        resaves.Add(Name, stuck: true, turnOffResaves: true);
        RuleRemoval resaved = Remove(resaves, log);
        Check("stuck rule, turn-off fails but re-saves: deleted", resaved == RuleRemoval.Deleted && resaves.Rules.Count == 0, resaved.ToString());
        Check("stuck rule, turn-off fails but re-saves: logged",
              log.Any(l => l.StartsWith("Windows wouldn't turn the rule \"" + Name + "\" off either: Cannot create a file when that file already exists (0x800700B7)."))
              && log.Last() == "Deleting the rule \"" + Name + "\" worked this time.", string.Join(" | ", log));

        // A second rule with the same name behind the stuck one must not keep blocking.
        var hidden = new ScriptedStore();
        hidden.Add(Name, stuck: true, stuckWhenOff: true);
        hidden.Add(Name);
        Check("stuck rule with a duplicate: both are off", Remove(hidden, log) == RuleRemoval.TurnedOff && hidden.Rules.All(r => !r.Enabled),
              string.Join(",", hidden.Rules.Select(r => r.Enabled)));

        // A fresh connection shows the rule is gone after all (another program deleted it, or the list was out of date).
        var vanishes = new ScriptedStore { VanishOnReopen = true };
        vanishes.Add(Name, stuck: true);
        Check("stuck rule gone on a fresh connection: deleted", Remove(vanishes, log) == RuleRemoval.Deleted && !vanishes.Calls.Contains("turn off"),
              string.Join(",", vanishes.Calls));

        var goneWhileTurningOff = new ScriptedStore { VanishOnTurnOff = true };
        goneWhileTurningOff.Add(Name, stuck: true);
        Check("rule gone while turning it off: deleted", Remove(goneWhileTurningOff, log) == RuleRemoval.Deleted);
    }

    static void RemovalFailures()
    {
        var log = new List<string>();

        // The 1.6.0 report's PC before its restart, if the rule can't even be switched off: an error that says exactly where.
        var hard = new ScriptedStore();
        hard.Add(Name, stuck: true, stuckWhenOff: true, cantTurnOff: true);
        FirewallException hardError = Catch(() => Remove(hard, log));
        Check("can't turn off: FirewallException", hardError != null);
        if (hardError != null)
        {
            Check("can't turn off: step, location and rule", hardError.Step == FirewallStep.TurnOff && hardError.Code == "ams" && hardError.RuleName == Name);
            Check("can't turn off: keeps Windows' error code", hardError.HResult == unchecked((int)0x80070002) && Com.IsNotFound(hardError));
            Check("can't turn off: message says which step and rule",
                  hardError.Message == "Turning off the rule \"" + Name + "\" failed: The system cannot find the file specified (0x80070002)", hardError.Message);
        }

        var refused = new ScriptedStore();
        refused.Add(Name, stuck: true, stuckWhenOff: true, turnOffRefused: true);
        FirewallException refusedError = Catch(() => Remove(refused, log));
        Check("turn-off refused and still stuck: error with Windows' code", refusedError != null && refusedError.Step == FirewallStep.TurnOff
              && refusedError.HResult == unchecked((int)0x800700B7)
              && refusedError.Message == "Turning off the rule \"" + Name + "\" failed: Cannot create a file when that file already exists (0x800700B7)",
              refusedError?.Message);
        Check("turn-off refused: deleting was tried once more", refused.Calls.Count(c => c == "delete") == 3, string.Join(",", refused.Calls));

        var denied = new ScriptedStore { DeleteError = AccessDenied() };
        denied.Add(Name);
        FirewallException deniedError = Catch(() => Remove(denied, log));
        Check("access denied: thrown as a delete failure, not retried",
              deniedError != null && deniedError.Step == FirewallStep.Delete && denied.Reopens == 0 && !denied.Calls.Contains("turn off"));
        Check("access denied: plain words", deniedError != null && deniedError.Message.EndsWith("Windows denied access (administrator rights are needed)"),
              deniedError?.Message);

        var unavailable = new ScriptedStore { LookUpError = new COMException("The RPC server is unavailable.", unchecked((int)0x800706BA)) };
        FirewallException lookUpError = Catch(() => Remove(unavailable, log));
        Check("look-up failure: thrown with the step",
              lookUpError != null && lookUpError.Step == FirewallStep.LookUp && lookUpError.Message.EndsWith("The RPC server is unavailable (0x800706BA)"),
              lookUpError?.Message);

        var immortal = new ScriptedStore { DeleteDoesNothing = true };
        immortal.Add(Name);
        FirewallException loopError = Catch(() => Remove(immortal, log));
        Check("a rule that keeps coming back: stops after " + RuleRemover.MaxDeletes + " tries",
              loopError != null && loopError.Message.Contains("kept the rule after " + RuleRemover.MaxDeletes) && immortal.Calls.Count(c => c == "delete") == RuleRemover.MaxDeletes,
              loopError?.Message);
    }

    static void KeepGoingWhenUnblocking()
    {
        var firewall = new ScriptedFirewall();
        firewall.Removals["ams"] = () => throw new FirewallException(FirewallStep.TurnOff, "ams", Name, NotFound());
        firewall.Removals["par"] = () => RuleRemoval.TurnedOff;
        firewall.Removals["lhr"] = () => throw new FirewallException(FirewallStep.Delete, "lhr", "x", AccessDenied());
        firewall.Removals["sto"] = () => RuleRemoval.TurnedOff;
        var log = new List<string>();
        RuleChangeReport report = RuleWork.Unblock(firewall, new[] { "ams", "par", "mad", "lhr" }, new[] { "fra", "sto" }, Labelled, log.Add);

        Check("unblock: every location is tried after a failure",
              firewall.Calls.SequenceEqual(new[] { "remove ams", "remove par", "remove mad", "remove lhr", "remove fra", "remove sto" }),
              string.Join(",", firewall.Calls));
        Check("unblock: outcomes sorted out",
              report.Unblocked.SequenceEqual(new[] { "mad" }) && report.TurnedOff.SequenceEqual(new[] { "par" })
              && report.Failed.Select(f => f.Code).SequenceEqual(new[] { "ams", "lhr" }) && report.Failed.All(f => f.Change == RuleChange.Unblock));
        Check("unblock: turned-off leftovers are cleaned up quietly",
              report.CleanedUp.SequenceEqual(new[] { "fra" }) && report.StillTurnedOff.SequenceEqual(new[] { "sto" }) && report.Failed.Count == 2);
        Check("unblock: a failure is logged with the location, step, rule and code",
              log.Contains("Couldn't unblock Amsterdam (ams). Turning off the rule \"" + Name + "\" failed: The system cannot find the file specified (0x80070002)."),
              string.Join(" | ", log));
        Check("unblock: a turned-off rule is logged as unblocked",
              log.Contains("Unblocked Paris (par): Windows wouldn't delete its rule, so it's turned off instead."), string.Join(" | ", log));
        Check("unblock: leftovers are logged", log.Contains("Deleted the turned-off rule for Frankfurt (fra).")
              && log.Any(l => l.StartsWith("Windows still won't delete the turned-off rule for Stockholm (sto)")), string.Join(" | ", log));
    }

    static void KeepGoingWhenApplying()
    {
        var firewall = new ScriptedFirewall();
        firewall.Removals["ams"] = () => throw new FirewallException(FirewallStep.TurnOff, "ams", Name, NotFound());
        firewall.AddErrors["par"] = new FirewallException(FirewallStep.Add, "par", "x", AccessDenied());
        firewall.AddErrors["lhr"] = new FirewallException(FirewallStep.Add, "lhr", "x", AccessDenied());
        var plan = new BlockPlan();
        plan.ToRemove.Add("ams");
        plan.ToUpdate.Add(Pop("par", "Paris"));
        plan.ToAdd.Add(Pop("mad", "Madrid"));
        plan.ToAdd.Add(Pop("lhr", "London"));
        var log = new List<string>();
        RuleChangeReport report = RuleWork.Apply(firewall, plan, Labelled, log.Add);

        Check("apply: every change is tried after a failure",
              firewall.Calls.SequenceEqual(new[] { "remove ams", "add par", "add mad", "add lhr" }), string.Join(",", firewall.Calls));
        Check("apply: outcomes sorted out", report.Blocked.SequenceEqual(new[] { "mad" })
              && report.Failed.Select(f => f.Code + ":" + f.Change).SequenceEqual(new[] { "ams:Unblock", "par:Update", "lhr:Block" }),
              string.Join(",", report.Failed.Select(f => f.Code + ":" + f.Change)));
        Check("apply: successes keep their log lines", log.Contains("Blocked Madrid (mad), 1 relay address."), string.Join(" | ", log));
        Check("apply: failures are logged", log.Any(l => l.StartsWith("Couldn't update Paris (par). Adding the rule"))
              && log.Any(l => l.StartsWith("Couldn't block London (lhr).")), string.Join(" | ", log));
    }

    static void Messages()
    {
        var fine = new RuleChangeReport();
        fine.Unblocked.AddRange(new[] { "ams", "par" });
        Check("message: none when everything went through", RuleMessages.After(fine, Label) == null);

        var oneOff = new RuleChangeReport();
        oneOff.TurnedOff.Add("ams");
        oneOff.Unblocked.Add("par");
        UserMessage single = RuleMessages.After(oneOff, Label);
        Check("message: one turned off is information, not an error", single != null && !single.IsError && single.Title == "A stuck rule was turned off");
        Check("message: one turned off, in plain words", single != null && single.Text ==
              "Windows Firewall wouldn't delete the rule for Amsterdam, so the app turned it off instead. It doesn't block anything now.\n\n"
              + "This happens when Windows Firewall gets stuck. Restarting the PC clears it, and the app deletes the turned-off rule the next time it starts.",
              single?.Text);

        var twoOff = new RuleChangeReport();
        twoOff.TurnedOff.AddRange(new[] { "ams", "par" });
        UserMessage both = RuleMessages.After(twoOff, Label);
        Check("message: several turned off", both != null && both.Title == "Stuck rules were turned off"
              && both.Text.StartsWith("Windows Firewall wouldn't delete the rules for Amsterdam and Paris, so the app turned them off instead. They don't block anything now.")
              && both.Text.EndsWith("the app deletes the turned-off rules the next time it starts."), both?.Text);

        // The 1.6.0 report's PC, if even turning the rule off fails, with the other blocks removed.
        var oneStuck = new RuleChangeReport();
        oneStuck.Failed.Add(Failure("ams", RuleChange.Unblock, new FirewallException(FirewallStep.TurnOff, "ams", Name, NotFound())));
        for (int i = 0; i < 31; i++)
            oneStuck.Unblocked.Add("x" + i);
        UserMessage stuck = RuleMessages.After(oneStuck, Label);
        Check("message: a block that stays on is an error", stuck != null && stuck.IsError && stuck.Title == "Couldn't remove every block");
        Check("message: a block that stays on, in plain words", stuck != null && stuck.Text ==
              "Windows Firewall wouldn't remove the block on Amsterdam, so it's still blocked. The other 31 blocks were removed.\n\n"
              + "Windows said: the rule doesn't exist, even though it still lists it (0x80070002).\n\n"
              + "Windows Firewall seems to be stuck. Restarting the PC clears it. Then click Unblock all again.",
              stuck?.Text);

        var turnOffRefused = new RuleChangeReport();
        turnOffRefused.Failed.Add(Failure("ams", RuleChange.Unblock, new FirewallException(FirewallStep.TurnOff, "ams", Name, AlreadyExists())));
        UserMessage refusedMessage = RuleMessages.After(turnOffRefused, Label);
        Check("message: a rule that couldn't be turned off reads as a stuck firewall", refusedMessage != null && refusedMessage.Text ==
              "Windows Firewall wouldn't remove the block on Amsterdam, so it's still blocked.\n\n"
              + "Windows said: the rule doesn't exist, even though it still lists it, and it couldn't be turned off (0x800700B7).\n\n"
              + "Windows Firewall seems to be stuck. Restarting the PC clears it. Then click Unblock all again.", refusedMessage?.Text);

        var allStuck = new RuleChangeReport();
        foreach (string code in new[] { "ams", "fra", "lhr", "mad", "par" })
            allStuck.Failed.Add(Failure(code, RuleChange.Unblock, new FirewallException(FirewallStep.TurnOff, code, "x", NotFound())));
        UserMessage all = RuleMessages.After(allStuck, Label);
        Check("message: many names are shortened, and nothing else claimed", all != null
              && all.Text.StartsWith("Windows Firewall wouldn't remove the blocks on Amsterdam, Frankfurt, London and 2 more, so they're still blocked.\n\n"), all?.Text);

        var blockDenied = new RuleChangeReport();
        blockDenied.Failed.Add(Failure("par", RuleChange.Block, new FirewallException(FirewallStep.Add, "par", "x", AccessDenied())));
        UserMessage denied = RuleMessages.After(blockDenied, Label);
        Check("message: a block that couldn't be added", denied != null && denied.Title == "Couldn't add every block" && denied.Text ==
              "Windows Firewall wouldn't add the block for Paris, so it isn't blocked.\n\n"
              + "Windows said: access denied (0x80070005).\n\n"
              + "Check that no other security program manages Windows Firewall, then try again.", denied?.Text);

        var mixed = new RuleChangeReport();
        mixed.Failed.Add(Failure("ams", RuleChange.Unblock, new FirewallException(FirewallStep.TurnOff, "ams", "x", NotFound())));
        mixed.Failed.Add(Failure("par", RuleChange.Block, new FirewallException(FirewallStep.Add, "par", "x",
            new COMException("The RPC server is unavailable.", unchecked((int)0x800706BA)))));
        mixed.Blocked.Add("mad");
        UserMessage mix = RuleMessages.After(mixed, Label);
        Check("message: mixed failures", mix != null && mix.Title == "Some changes didn't go through"
              && mix.Text.Contains("still blocked. Windows Firewall wouldn't add the block for Paris, so it isn't blocked. The rest went through.")
              && mix.Text.Contains("Windows said: the rule doesn't exist, even though it still lists it (0x80070002); The RPC server is unavailable (0x800706BA).")
              && mix.Text.EndsWith("Then click Unblock all again."), mix?.Text);

        var other = new RuleChangeReport();
        other.Failed.Add(Failure("ams", RuleChange.Update, new FirewallException(FirewallStep.Add, "ams", "x", new COMException("Catastrophic failure", unchecked((int)0x8000FFFF)))));
        UserMessage generic = RuleMessages.After(other, Label);
        Check("message: an unexpected error gets general advice", generic != null && generic.Title == "Couldn't update every block"
              && generic.Text.EndsWith("Try again. If it keeps failing, restart the PC, and if that doesn't help, click Copy report and send the report."), generic?.Text);

        var failedAndOff = new RuleChangeReport();
        failedAndOff.Failed.Add(Failure("ams", RuleChange.Unblock, new FirewallException(FirewallStep.TurnOff, "ams", "x", NotFound())));
        failedAndOff.TurnedOff.Add("par");
        failedAndOff.Unblocked.Add("mad");
        UserMessage both2 = RuleMessages.After(failedAndOff, Label);
        Check("message: a failure and a turned-off rule together", both2 != null && both2.IsError
              && both2.Text.StartsWith("Windows Firewall wouldn't remove the block on Amsterdam, so it's still blocked. 1 other block was removed.")
              && both2.Text.Contains("\n\nWindows Firewall wouldn't delete the rule for Paris, so the app turned it off instead."), both2?.Text);

        Check("names: one", RuleMessages.NameList(new[] { "A" }) == "A");
        Check("names: two", RuleMessages.NameList(new[] { "A", "B" }) == "A and B");
        Check("names: four", RuleMessages.NameList(new[] { "A", "B", "C", "D" }) == "A, B, C and D");
        Check("names: many", RuleMessages.NameList(Enumerable.Range(1, 32).Select(i => "L" + i).ToList()) == "L1, L2, L3 and 29 more");
        Check("explain: a rule that keeps coming back",
              RuleMessages.Explain(new FirewallException(FirewallStep.Delete, "ams", Name, "Windows kept the rule after 50 deletions.")) == "Windows kept the rule after 50 deletions.");
    }

    static void Descriptions()
    {
        Check("describe: Windows' not-found error",
              Com.Describe(NotFound()) == "The system cannot find the file specified (0x80070002)", Com.Describe(NotFound()));
        Check("describe: unwraps late-bound calls",
              Com.Describe(new TargetInvocationException(NotFound())) == "The system cannot find the file specified (0x80070002)");
        Check("describe: COM error gets its code",
              Com.Describe(new COMException("Class not registered", unchecked((int)0x80040154))) == "Class not registered (0x80040154)");
        Check("describe: code isn't repeated",
              Com.Describe(new COMException("Failed (0x80004005)", unchecked((int)0x80004005))) == "Failed (0x80004005)");
        Check("describe: access denied in plain words", Com.Describe(AccessDenied()) == "Windows denied access (administrator rights are needed)"
              && Com.Describe(new COMException("Access is denied.", unchecked((int)0x80070005))) == "Windows denied access (administrator rights are needed)");
        Check("describe: other errors keep their message", Com.Describe(new InvalidOperationException("Something odd.")) == "Something odd.");
        var wrapped = new FirewallException(FirewallStep.Delete, "ams", Name, new TargetInvocationException(NotFound()));
        Check("describe: a firewall step failure is described once",
              Com.Describe(wrapped) == "Deleting the rule \"" + Name + "\" failed: The system cannot find the file specified (0x80070002)", Com.Describe(wrapped));
        Check("not found: seen through the firewall step", Com.IsNotFound(wrapped) && Com.IsNotFound(new TargetInvocationException(NotFound())));
        Check("not found: not for other errors", !Com.IsNotFound(new FirewallException(FirewallStep.Add, "ams", Name, AccessDenied())));
    }

    static void Summaries()
    {
        Check("summary: nothing to remove", LogText.UnblockSummary(new RuleChangeReport(), null) == "There were no blocks to remove.");

        var fine = new RuleChangeReport();
        for (int i = 0; i < 32; i++)
            fine.Unblocked.Add("x" + i);
        Check("summary: everything removed", LogText.UnblockSummary(fine, "auto-unblock") == "Removed 32 blocks (auto-unblock).",
              LogText.UnblockSummary(fine, "auto-unblock"));

        var mixed = new RuleChangeReport();
        mixed.Unblocked.AddRange(new[] { "fra", "lhr" });
        mixed.TurnedOff.Add("ams");
        mixed.Failed.Add(Failure("par", RuleChange.Unblock, NotFound()));
        string text = LogText.UnblockSummary(mixed, null);
        Check("summary: turned off and still blocked",
              text == "Removed 3 blocks; 1 rule turned off instead, because Windows wouldn't delete it: ams; still blocked: par.", text);
    }

    static void RuleLists()
    {
        var rules = new FirewallRules();
        rules.AddBlock("ams", new[] { "192.0.2.1" });
        rules.AddBlock("AMS", new[] { "192.0.2.2" });
        rules.TurnedOff.Add("ams");
        rules.TurnedOff.Add("par");
        Check("rules: a location's addresses are merged", rules.Blocks.Count == 1 && rules.Blocks["ams"].SetEquals(new[] { "192.0.2.1", "192.0.2.2" }));
        Check("rules: a turned-off duplicate of a block isn't a leftover", rules.TurnedOffOnly.SequenceEqual(new[] { "par" }));
        rules.Clear();
        Check("rules: cleared", rules.Blocks.Count == 0 && rules.TurnedOff.Count == 0);

        var data = new ReportData { AppVersion = "1.10.0", LocalTime = DateTimeOffset.Now };
        Check("report: no turned-off line normally", !DiagnosticsReport.Build(data, null).Contains("Turned off"));
        data.TurnedOff.AddRange(new[] { "ams", "par" });
        Check("report: turned-off rules are listed",
              DiagnosticsReport.Build(data, null).Contains("Turned off because Windows wouldn't delete them (they block nothing): ams, par"));
    }

    static string Label(string code)
    {
        switch (code)
        {
            case "ams": return "Amsterdam";
            case "par": return "Paris";
            case "mad": return "Madrid";
            case "lhr": return "London";
            case "fra": return "Frankfurt";
            case "sto": return "Stockholm";
            default: return code;
        }
    }

    // RuleWork's log uses "Amsterdam (ams)", like PopName in the window.
    static string Labelled(string code) => Label(code) + " (" + code + ")";

    static RelayPop Pop(string code, string desc) => new RelayPop(code, desc, RegionClassifier.Europe, new List<string> { "192.0.2.10" });

    static RuleFailure Failure(string code, RuleChange change, Exception error) => new RuleFailure { Code = code, Change = change, Error = error };

    static FirewallException Catch(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (FirewallException ex)
        {
            return ex;
        }
    }

    // Rules with one name, some of which Windows refuses to delete.
    sealed class ScriptedStore : IRuleStore
    {
        public sealed class Rule
        {
            public string Name;
            public bool Enabled = true;
            public bool Stuck;          // deleting says "doesn't exist" while it's on
            public bool StuckWhenOff;   // ... and still once it's off
            public bool CantTurnOff;    // switching it off says "doesn't exist" too
            public bool TurnOffResaves; // switching it off fails with "already exists" but saves the rule again (GitHub's Windows)
            public bool TurnOffRefused; // switching it off fails with "already exists", and nothing changes
        }

        public readonly List<Rule> Rules = new List<Rule>();
        public readonly List<string> Calls = new List<string>();
        public Exception DeleteError;
        public Exception LookUpError;
        public bool DeleteDoesNothing;
        public bool VanishOnReopen;
        public bool VanishOnTurnOff;
        public int Reopens;

        public void Add(string name, bool stuck = false, bool stuckWhenOff = false, bool cantTurnOff = false,
                        bool turnOffResaves = false, bool turnOffRefused = false) =>
            Rules.Add(new Rule { Name = name, Stuck = stuck, StuckWhenOff = stuckWhenOff, CantTurnOff = cantTurnOff,
                                 TurnOffResaves = turnOffResaves, TurnOffRefused = turnOffRefused });

        Rule First(string name) => Rules.FirstOrDefault(r => r.Name == name);

        public bool Exists(string name)
        {
            Calls.Add("exists");
            if (LookUpError != null)
                throw LookUpError;
            return First(name) != null;
        }

        public void Delete(string name)
        {
            Calls.Add("delete");
            if (DeleteError != null)
                throw new TargetInvocationException(DeleteError);   // late-bound COM calls arrive wrapped
            Rule rule = First(name);
            if (rule == null || rule.Stuck && (rule.Enabled || rule.StuckWhenOff))
                throw new TargetInvocationException(NotFound());
            if (!DeleteDoesNothing)
                Rules.Remove(rule);
        }

        public int TurnOffAll(string name)
        {
            Calls.Add("turn off");
            List<Rule> matches = Rules.Where(r => r.Name == name).ToList();
            if (VanishOnTurnOff)
            {
                Rules.RemoveAll(r => r.Name == name);
                throw NotFound();
            }
            if (matches.Count == 0 || matches.Any(r => r.CantTurnOff))
                throw NotFound();
            if (matches.Any(r => r.TurnOffResaves))
            {
                foreach (Rule rule in matches)
                    rule.Stuck = false;
                throw new TargetInvocationException(AlreadyExists());
            }
            if (matches.Any(r => r.TurnOffRefused))
                throw new TargetInvocationException(AlreadyExists());
            foreach (Rule rule in matches)
                rule.Enabled = false;
            return matches.Count;
        }

        public void Reopen()
        {
            Calls.Add("reopen");
            Reopens++;
            if (VanishOnReopen)
                Rules.RemoveAll(r => r.Stuck);
        }
    }

    sealed class ScriptedFirewall : IFirewall
    {
        public readonly Dictionary<string, Func<RuleRemoval>> Removals = new Dictionary<string, Func<RuleRemoval>>();
        public readonly Dictionary<string, Exception> AddErrors = new Dictionary<string, Exception>();
        public readonly List<string> Calls = new List<string>();

        public void SetLogger(Action<string> logger) { }
        public FirewallStatus GetStatus() => new FirewallStatus { Available = true, Enforcing = true, Summary = "on" };
        public FirewallRules GetRules(IEnumerable<string> probeCodes) => new FirewallRules();

        public void AddPopRule(RelayPop pop)
        {
            Calls.Add("add " + pop.Code);
            if (AddErrors.TryGetValue(pop.Code, out Exception error))
                throw error;
        }

        public RuleRemoval RemovePopRule(string code)
        {
            Calls.Add("remove " + code);
            return Removals.TryGetValue(code, out Func<RuleRemoval> outcome) ? outcome() : RuleRemoval.Deleted;
        }
    }
}
