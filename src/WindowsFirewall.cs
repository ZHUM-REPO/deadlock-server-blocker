using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

// Windows Defender Firewall through its COM API (HNetCfg.FwPolicy2 / HNetCfg.FWRule).
// Each blocked location gets one outbound Block rule listing its relay IPs. Only rules whose
// name starts with AppInfo.RulePrefix are ever read, replaced or deleted; the firewall itself
// is never reset, disabled or reconfigured. Call from an STA thread (see Sta.Run).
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

    public Dictionary<string, HashSet<string>> GetRules(IEnumerable<string> probeCodes)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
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
                try { AddRuleAddresses(result, code, rule); }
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
        object policy = Com.Create("HNetCfg.FwPolicy2");
        object rules = null;
        object rule = null;
        try
        {
            rules = Com.Get(policy, "Rules");
            RemoveAllNamed(rules, RuleName(pop.Code));   // replace, never duplicate

            rule = Com.Create("HNetCfg.FWRule");
            Com.Set(rule, "Name", RuleName(pop.Code));
            Com.Set(rule, "Description", "Blocks Valve relay location " + pop.Desc + " (" + pop.Code + ") so Deadlock matchmaking skips it. "
                                         + "Created by " + AppInfo.Name + " " + AppInfo.Version + ". Safe to delete.");
            Com.Set(rule, "Grouping", AppInfo.RuleGroup);
            Com.Set(rule, "Direction", DirectionOut);
            Com.Set(rule, "Action", ActionBlock);
            Com.Set(rule, "Protocol", ProtocolAny);
            Com.Set(rule, "RemoteAddresses", IpList.Format(pop.Relays));
            Com.Set(rule, "Profiles", AllProfiles);
            Com.Set(rule, "Enabled", true);
            Com.Call(rules, "Add", rule);
        }
        finally
        {
            Com.Release(rule);
            Com.Release(rules);
            Com.Release(policy);
        }
    }

    public void RemovePopRule(string code)
    {
        object policy = Com.Create("HNetCfg.FwPolicy2");
        object rules = null;
        try
        {
            rules = Com.Get(policy, "Rules");
            RemoveAllNamed(rules, RuleName(code));
        }
        finally
        {
            Com.Release(rules);
            Com.Release(policy);
        }
    }

    static string RuleName(string code)
    {
        return AppInfo.RulePrefix + code;
    }

    bool TryReadByEnumerating(object rules, Dictionary<string, HashSet<string>> result)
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
                            AddRuleAddresses(result, code, rule);   // a failure on one of our own rules is not skipped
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

    static void AddRuleAddresses(Dictionary<string, HashSet<string>> result, string code, object rule)
    {
        string addresses = Com.Get(rule, "RemoteAddresses") as string;
        if (!result.TryGetValue(code, out HashSet<string> ips))
        {
            ips = new HashSet<string>(StringComparer.Ordinal);
            result[code] = ips;
        }
        ips.UnionWith(IpList.Parse(addresses));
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

    // Rule names aren't unique in Windows Firewall, so keep removing until none is left.
    static void RemoveAllNamed(object rules, string name)
    {
        for (int i = 0; i < 50; i++)
        {
            object existing = TryGetRule(rules, name);
            if (existing == null)
                return;
            Com.Release(existing);
            Com.Call(rules, "Remove", name);
        }
        throw new InvalidOperationException("Windows kept the firewall rule \"" + name + "\" after repeated attempts to delete it.");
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
