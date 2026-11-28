using System;
using System.Collections.Generic;
using System.Linq;

// What Apply has to do to make the firewall match the ticked rows.
sealed class BlockPlan
{
    public readonly List<RelayPop> ToAdd = new List<RelayPop>();
    public readonly List<RelayPop> ToUpdate = new List<RelayPop>();   // rule exists but Valve changed the relay IPs
    public readonly List<string> ToRemove = new List<string>();

    public int Count => ToAdd.Count + ToUpdate.Count + ToRemove.Count;
}

static class BlockPlanner
{
    // existing: location code -> IPs currently in that location's rule (only this app's rules).
    public static BlockPlan Plan(IEnumerable<RelayPop> pops, IEnumerable<string> wanted, IDictionary<string, HashSet<string>> existing)
    {
        var plan = new BlockPlan();
        var wantedSet = new HashSet<string>(wanted, StringComparer.OrdinalIgnoreCase);

        foreach (RelayPop pop in pops)
        {
            // Leftover rules for locations Valve dropped are kept or removed, never rewritten.
            if (pop.IsStale || !wantedSet.Contains(pop.Code))
                continue;

            if (!existing.TryGetValue(pop.Code, out HashSet<string> current))
                plan.ToAdd.Add(pop);
            else if (!IpList.SameSet(current, pop.Relays))
                plan.ToUpdate.Add(pop);
        }

        foreach (string code in existing.Keys.OrderBy(c => c, StringComparer.Ordinal))
        {
            if (!wantedSet.Contains(code))
                plan.ToRemove.Add(code);
        }
        return plan;
    }

    public static bool IsOutdated(RelayPop pop, IDictionary<string, HashSet<string>> existing)
    {
        return !pop.IsStale
            && existing.TryGetValue(pop.Code, out HashSet<string> current)
            && !IpList.SameSet(current, pop.Relays);
    }
}

// Firewall rules hold their addresses as one comma-separated string, and Windows hands single
// addresses back with a mask ("1.2.3.4/255.255.255.255", "2001:db8::1/128"). These helpers
// compare them as plain IP sets.
static class IpList
{
    public static HashSet<string> Parse(string remoteAddresses)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(remoteAddresses))
            return set;

        foreach (string raw in remoteAddresses.Split(','))
        {
            string item = raw.Trim();
            if (item.Length == 0 || item == "*")
                continue;

            int slash = item.IndexOf('/');
            if (slash >= 0)
            {
                string address = item.Substring(0, slash);
                string mask = item.Substring(slash + 1);
                bool ipv6 = address.IndexOf(':') >= 0;
                bool singleAddress = ipv6 ? mask == "128" : mask == "255.255.255.255" || mask == "32";
                if (singleAddress)
                    item = address;
            }

            // Same spelling as the relay list (IPv6 in particular can be written many ways), so sets compare cleanly.
            if (item.IndexOf('/') < 0 && item.IndexOf('-') < 0 && System.Net.IPAddress.TryParse(item, out System.Net.IPAddress parsed))
                item = parsed.ToString();
            set.Add(item);
        }
        return set;
    }

    public static string Format(IEnumerable<string> ips)
    {
        return string.Join(",", ips.Distinct(StringComparer.Ordinal).OrderBy(ip => ip, StringComparer.Ordinal));
    }

    public static bool SameSet(IEnumerable<string> a, IEnumerable<string> b)
    {
        return new HashSet<string>(a, StringComparer.Ordinal).SetEquals(b);
    }
}
