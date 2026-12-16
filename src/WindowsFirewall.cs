using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

// Windows Defender Firewall through its COM API (HNetCfg.FwPolicy2 / HNetCfg.FWRule).
// Each blocked location gets one outbound Block rule listing its relay IPs. Only rules whose
// name starts with AppInfo.RulePrefix are ever read, replaced, switched off or deleted; the firewall
// itself is never reset, disabled or reconfigured. Call from an STA thread (see Sta.Run).
sealed class WindowsFirewall : IFirewall
{
    const int DirectionOut = 2;            // NET_FW_RULE_DIR_OUT
    const int ActionBlock = 0;             // NET_FW_ACTION_BLOCK
    const int ProtocolAny = 256;           // NET_FW_IP_PROTOCOL_ANY
    const int AllProfiles = 0x7FFFFFFF;    // NET_FW_PROFILE2_ALL
    const int ModifyStateGpOverride = 1;   // NET_FW_MODIFY_STATE_GP_OVERRIDE

    static readonly int[] ProfileBits = { 1, 2, 4 };   // NET_FW_PROFILE2_DOMAIN, _PRIVATE, _PUBLIC

    Action<string> log = delegate { };
    readonly HashSet<string> loggedNotes = new HashSet<string>(StringComparer.Ordinal);

    public void SetLogger(Action<string> logger)
    {
        log = logger ?? delegate { };
    }

    // Fallback notes would otherwise repeat on every 15-second refresh, so each is logged once per session.
    void LogOnce(string message)
    {
        lock (loggedNotes)
        {
            if (!loggedNotes.Add(message))
                return;
        }
        log(message);
    }

    public FirewallStatus GetStatus()
    {
        object policy;
        try
        {
            policy = Com.Create("HNetCfg.FwPolicy2");
        }
        catch (Exception ex)
        {
            return new FirewallStatus
            {
                Available = false,
                Enforcing = false,
                Summary = "Can't reach Windows Firewall (" + Com.Describe(ex) + "), so blocks can't be added."
            };
        }

        try
        {
            int active = Convert.ToInt32(Com.Get(policy, "CurrentProfileTypes"));
            if (active == 0)
                active = 1 | 2 | 4;   // no network connected yet: check every profile

            var on = new List<string>();
            var off = new List<string>();
            foreach (int bit in ProfileBits)
            {
                if ((active & bit) == 0)
                    continue;
                if (IsProfileEnabled(policy, bit))
                    on.Add(ProfileName(bit));
                else
                    off.Add(ProfileName(bit));
            }

            bool gpOverride = false;
            try
            {
                gpOverride = Convert.ToInt32(Com.Get(policy, "LocalPolicyModifyState")) == ModifyStateGpOverride;
            }
            catch (Exception ex)
            {
                LogOnce("Couldn't check whether Group Policy controls the firewall: " + Com.Describe(ex));
            }

            if (off.Count > 0)
            {
                return new FirewallStatus
                {
                    Available = true,
                    Enforcing = false,
                    Summary = "Windows Firewall is OFF for the " + string.Join(" and ", off) + " network, so blocks won't work. "
                            + "Turn it on in Windows Security > Firewall & network protection."
                };
            }
            if (gpOverride)
            {
                return new FirewallStatus
                {
                    Available = true,
                    Enforcing = false,
                    Summary = "Group Policy controls this PC's firewall, so Windows may ignore the block rules."
                };
            }
            return new FirewallStatus
            {
                Available = true,
                Enforcing = true,
                Summary = "Windows Firewall is on (" + string.Join(", ", on) + " network)."
            };
        }
        catch (Exception ex)
        {
            return new FirewallStatus
            {
                Available = true,
                Enforcing = false,
                Summary = "Couldn't read Windows Firewall's state (" + Com.Describe(ex) + ")."
            };
        }
        finally
        {
            Com.Release(policy);
        }
    }

    public FirewallRules GetRules(IEnumerable<string> probeCodes)
    {
        var result = new FirewallRules();
        object policy = Com.Create("HNetCfg.FwPolicy2");
        object rules = null;
        try
        {
            rules = Com.Get(policy, "Rules");
            if (TryReadByEnumerating(rules, result))
                return result;

            // Fallback: look each known location's rule up by name.
            foreach (string code in probeCodes)
            {
                object rule = TryGetRule(rules, RuleName(code));
                if (rule == null)
                    continue;
                try { AddRule(result, code, rule); }
                finally { Com.Release(rule); }
            }
            return result;
        }
        finally
        {
            Com.Release(rules);
            Com.Release(policy);
        }
    }

    public void AddPopRule(RelayPop pop)
    {
        string name = RuleName(pop.Code);
        using (ComRuleStore store = OpenStore(pop.Code, name))
        {
            // Replace, never duplicate.
            if (RuleRemover.RemoveAll(store, name, pop.Code, log) == RuleRemoval.TurnedOff)
            {
                // Windows won't delete the old rule. Reuse it rather than add a second rule with the same name.
                UpdateInPlace(store, name, pop);
                log("Windows wouldn't delete the old rule \"" + name + "\", so it was updated and switched back on instead.");
                return;
            }

            object rule = null;
            try
            {
                rule = Com.Create("HNetCfg.FWRule");
                Com.Set(rule, "Name", name);
                Com.Set(rule, "Description", Description(pop));
                Com.Set(rule, "Grouping", AppInfo.RuleGroup);
                Com.Set(rule, "Direction", DirectionOut);
                Com.Set(rule, "Action", ActionBlock);
                Com.Set(rule, "Protocol", ProtocolAny);
                Com.Set(rule, "RemoteAddresses", IpList.Format(pop.Relays));
                Com.Set(rule, "Profiles", AllProfiles);
                Com.Set(rule, "Enabled", true);
                Com.Call(store.Rules, "Add", rule);
            }
            catch (Exception ex)
            {
                throw new FirewallException(FirewallStep.Add, pop.Code, name, ex);
            }
            finally
            {
                Com.Release(rule);
            }
        }
    }

    public RuleRemoval RemovePopRule(string code)
    {
        string name = RuleName(code);
        using (ComRuleStore store = OpenStore(code, name))
            return RuleRemover.RemoveAll(store, name, code, log);
    }

    static string RuleName(string code)
    {
        return AppInfo.RulePrefix + code;
    }

    static string Description(RelayPop pop)
    {
        return "Blocks Valve relay location " + pop.Desc + " (" + pop.Code + ") so Deadlock matchmaking skips it. "
               + "Created by " + AppInfo.Name + " " + AppInfo.Version + ". Safe to delete.";
    }

    static ComRuleStore OpenStore(string code, string name)
    {
        try
        {
            return new ComRuleStore();
        }
        catch (Exception ex)
        {
            throw new FirewallException(FirewallStep.Open, code, name, ex);
        }
    }

    // The rule Windows wouldn't delete, given the location's current relays and switched back on. Its name,
    // direction, action and protocol are this app's already.
    static void UpdateInPlace(ComRuleStore store, string name, RelayPop pop)
    {
        object rule = null;
        try
        {
            rule = Com.Call(store.Rules, "Item", name);
            Com.Set(rule, "Description", Description(pop));
            Com.Set(rule, "RemoteAddresses", IpList.Format(pop.Relays));
            Com.Set(rule, "Enabled", true);
        }
        catch (Exception ex)
        {
            throw new FirewallException(FirewallStep.Update, pop.Code, name, ex);
        }
        finally
        {
            Com.Release(rule);
        }
    }

    bool TryReadByEnumerating(object rules, FirewallRules result)
    {
        if (!(rules is IEnumerable all))
        {
            LogOnce("The firewall's rule list can't be enumerated here, so rules are checked by name.");
            return false;
        }

        int seen = 0;
        int unreadable = 0;
        try
        {
            foreach (object rule in all)
            {
                seen++;
                try
                {
                    string name;
                    try
                    {
                        name = Com.Get(rule, "Name") as string;
                    }
                    catch (Exception)
                    {
                        unreadable++;   // some other program's odd rule: skip it rather than abandon the whole list
                        continue;
                    }

                    if (name != null && name.StartsWith(AppInfo.RulePrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        string code = name.Substring(AppInfo.RulePrefix.Length).Trim();
                        if (SdrConfigParser.IsSafeCode(code))
                            AddRule(result, code, rule);   // a failure on one of our own rules is not skipped
                    }
                }
                finally
                {
                    Com.Release(rule);
                }
            }
        }
        catch (Exception ex)
        {
            LogOnce("Listing firewall rules failed (" + Com.Describe(ex) + "), so rules are checked by name instead.");
            result.Clear();
            return false;
        }

        if (seen > 0 && unreadable == seen)
        {
            LogOnce("No firewall rule could be read while listing them, so rules are checked by name instead.");
            result.Clear();
            return false;
        }
        return true;
    }

    // A switched-off rule blocks nothing, so it's listed as turned off rather than as a block.
    static void AddRule(FirewallRules result, string code, object rule)
    {
        if (!Convert.ToBoolean(Com.Get(rule, "Enabled")))
        {
            result.TurnedOff.Add(code);
            return;
        }
        result.AddBlock(code, IpList.Parse(Com.Get(rule, "RemoteAddresses") as string));
    }

    // Null only when the rule doesn't exist. Any other failure (access denied, firewall service trouble)
    // is thrown, so it can never be mistaken for "not blocked" or "already removed".
    static object TryGetRule(object rules, string name)
    {
        try
        {
            return Com.Call(rules, "Item", name);
        }
        catch (Exception ex) when (Com.IsNotFound(ex))
        {
            return null;
        }
    }

    // One connection to Windows Firewall's rule list, for RuleRemover.
    sealed class ComRuleStore : IRuleStore, IDisposable
    {
        object policy;
        object rules;

        public ComRuleStore()
        {
            Open();
        }

        public object Rules => rules;

        void Open()
        {
            policy = Com.Create("HNetCfg.FwPolicy2");
            rules = Com.Get(policy, "Rules");
        }

        public bool Exists(string name)
        {
            object rule = TryGetRule(rules, name);
            Com.Release(rule);
            return rule != null;
        }

        public void Delete(string name) => Com.Call(rules, "Remove", name);

        public int TurnOffAll(string name)
        {
            // Every rule with the name, so a second one hiding behind the first can't keep blocking. Item finds only
            // one, so it's the fallback when the list can't be walked.
            List<object> matches = FindAll(name);
            if (matches == null || matches.Count == 0)
                matches = new List<object> { Com.Call(rules, "Item", name) };
            try
            {
                foreach (object rule in matches)
                {
                    if (Convert.ToBoolean(Com.Get(rule, "Enabled")))
                        Com.Set(rule, "Enabled", false);
                }
                return matches.Count;
            }
            finally
            {
                foreach (object rule in matches)
                    Com.Release(rule);
            }
        }

        // Null when the rule list can't be walked.
        List<object> FindAll(string name)
        {
            if (!(rules is IEnumerable all))
                return null;
            var found = new List<object>();
            try
            {
                foreach (object rule in all)
                {
                    string ruleName = null;
                    try { ruleName = Com.Get(rule, "Name") as string; }
                    catch (Exception) { /* some other program's odd rule */ }
                    if (ruleName != null && string.Equals(ruleName.Trim(), name, StringComparison.OrdinalIgnoreCase))
                        found.Add(rule);
                    else
                        Com.Release(rule);
                }
                return found;
            }
            catch (Exception)
            {
                foreach (object rule in found)
                    Com.Release(rule);
                return null;
            }
        }

        public void Reopen()
        {
            Release();
            Open();
        }

        void Release()
        {
            Com.Release(rules);
            Com.Release(policy);
            rules = null;
            policy = null;
        }

        public void Dispose() => Release();
    }

    bool IsProfileEnabled(object policy, int profileBit)
    {
        try
        {
            return Convert.ToBoolean(Com.GetIndexed(policy, "FirewallEnabled", profileBit));
        }
        catch (Exception ex)
        {
            LogOnce("Reading the firewall state through COM failed (" + Com.Describe(ex) + "), so the registry is checked instead.");
            return RegistrySaysEnabled(profileBit);
        }
    }

    // Group Policy settings win over the local ones, same as Windows itself.
    static bool RegistrySaysEnabled(int profileBit)
    {
        string policyName = profileBit == 1 ? "DomainProfile" : profileBit == 2 ? "PrivateProfile" : "PublicProfile";
        string localName = profileBit == 1 ? "DomainProfile" : profileBit == 2 ? "StandardProfile" : "PublicProfile";
        using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        {
            object fromPolicy = ReadValue(hklm, @"SOFTWARE\Policies\Microsoft\WindowsFirewall\" + policyName, "EnableFirewall");
            if (fromPolicy != null)
                return Convert.ToInt32(fromPolicy) != 0;

            object local = ReadValue(hklm, @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\" + localName, "EnableFirewall");
            return local == null || Convert.ToInt32(local) != 0;
        }
    }

    static object ReadValue(RegistryKey root, string path, string name)
    {
        using (RegistryKey key = root.OpenSubKey(path))
            return key?.GetValue(name);
    }

    static string ProfileName(int profileBit)
    {
        return profileBit == 1 ? "Domain" : profileBit == 2 ? "Private" : "Public";
    }
}
