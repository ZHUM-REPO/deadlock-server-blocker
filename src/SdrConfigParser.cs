using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Web.Script.Serialization;

// Turns the GetSDRConfig JSON into RelayPop objects. Only "pops" entries that list "relays" with
// public addresses are kept; everything else in the file (certificates, keys, ping tables) is ignored.
static class SdrConfigParser
{
    // Locations whose region is known from their names must mostly sit inside that region's box
    // before Valve's coordinates are trusted to place the rest.
    const int MinCoordinateSamples = 5;

    sealed class ParsedPop
    {
        public string Code;
        public string Desc;
        public List<string> Relays;
        public string Region;
        public GeoPoint Geo;
    }

    public static SdrConfig Parse(string json, int appId)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new FormatException("The relay list was empty.");

        var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 512 };
        if (!(serializer.DeserializeObject(json) is Dictionary<string, object> root))
            throw new FormatException("The relay list isn't a JSON object.");

        if (root.TryGetValue("success", out object success) && success is bool succeeded && !succeeded)
            throw new FormatException("Valve's API answered with success = false.");

        if (!root.TryGetValue("pops", out object popsValue) || !(popsValue is Dictionary<string, object> popsObject) || popsObject.Count == 0)
            throw new FormatException("The relay list has no locations in it.");

        var parsed = new List<ParsedPop>();
        var skipped = new List<string>();
        int ignoredAddresses = 0;
        foreach (KeyValuePair<string, object> entry in popsObject)
        {
            string code = (entry.Key ?? "").Trim().ToLowerInvariant();
            if (!IsSafeCode(code))
            {
                skipped.Add("\"" + Printable(entry.Key) + "\" (not a usable location code)");
                continue;
            }
            if (!(entry.Value is Dictionary<string, object> pop))
            {
                skipped.Add(code + " (no details)");
                continue;
            }

            int ignored = 0;
            List<string> relays = ReadRelayIps(pop, ref ignored);
            ignoredAddresses += ignored;
            if (relays.Count == 0)
            {
                skipped.Add(code + (ignored > 0 ? " (no public relay addresses)" : " (no relay addresses)"));
                continue;
            }

            string desc = pop.TryGetValue("desc", out object descValue) ? (descValue as string)?.Trim() : null;
            if (string.IsNullOrEmpty(desc))
                desc = code.ToUpperInvariant();

            parsed.Add(new ParsedPop
            {
                Code = code,
                Desc = desc,
                Relays = relays,
                Region = RegionClassifier.Classify(code, desc, ReadAliases(pop)),
                Geo = ReadGeo(pop)
            });
        }

        if (parsed.Count == 0)
            throw new FormatException("The relay list has no relay addresses in it.");

        // Names come first. Coordinates only place locations whose names aren't recognised, and only when
        // they line up with the named ones, because a few of Valve's coordinates are known to be wrong.
        bool coordinatesUsable = RegionClassifier.CoordinatesAgree(
            parsed.Where(p => p.Geo != null && p.Region != RegionClassifier.Other)
                  .Select(p => new KeyValuePair<string, GeoPoint>(p.Region, p.Geo))
                  .ToList(),
            MinCoordinateSamples);

        var pops = new List<RelayPop>();
        foreach (ParsedPop p in parsed)
        {
            string byMap = coordinatesUsable && p.Region == RegionClassifier.Other && p.Geo != null
                ? RegionClassifier.FromCoordinates(p.Geo.Latitude, p.Geo.Longitude)
                : null;
            GeoPoint geo = TrustedGeo(p, byMap, coordinatesUsable);
            pops.Add(byMap != null
                ? new RelayPop(p.Code, p.Desc, byMap, p.Relays, placedByCoordinates: true, geo: geo)
                : new RelayPop(p.Code, p.Desc, p.Region, p.Relays, geo: geo));
        }

        string revision = root.TryGetValue("revision", out object revisionValue) && revisionValue != null
            ? Convert.ToString(revisionValue, CultureInfo.InvariantCulture)
            : "?";

        return new SdrConfig
        {
            AppId = appId, Revision = revision, Pops = RegionClassifier.Sort(pops), Skipped = skipped, IgnoredAddresses = ignoredAddresses
        };
    }

    // The detour check needs each location's real position. Valve's is only kept when its coordinates as a whole
    // line up with the named locations, and this one either was placed by its position or falls inside the region
    // its name says. That rules out swapped or sign-flipped entries; a wrong city in the right region (one
    // Stockholm entry sits on Moscow) is caught later by RelayPosition, which prefers a known city's coordinates.
    static GeoPoint TrustedGeo(ParsedPop p, string byMap, bool coordinatesUsable)
    {
        if (p.Geo == null || !coordinatesUsable)
            return null;
        if (byMap != null)
            return p.Geo;
        string boxRegion = RegionClassifier.FromCoordinates(p.Geo.Latitude, p.Geo.Longitude);
        string nameRegion = p.Region == RegionClassifier.China ? RegionClassifier.Asia : p.Region;   // the boxes don't split China from Asia
        return boxRegion != null && boxRegion == nameRegion ? p.Geo : null;
    }

    // A location code from Valve as it can safely appear in the log: no control characters, at most 20 characters.
    static string Printable(string text)
    {
        if (text == null)
            return "";
        var chars = text.Where(c => !char.IsControl(c)).Take(21).ToArray();
        string shown = new string(chars);
        return shown.Length > 20 ? shown.Substring(0, 20) + "…" : shown;
    }

    // Location codes become part of firewall rule names, so only short plain codes like "fra" or "sto2" are accepted.
    public static bool IsSafeCode(string code)
    {
        if (string.IsNullOrEmpty(code) || code.Length > 16)
            return false;
        foreach (char c in code)
        {
            bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_';
            if (!ok)
                return false;
        }
        return true;
    }

    // Guards against ever writing a LAN, loopback or otherwise special address into a block rule.
    public static bool IsPublicIPv4(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Count(c => c == '.') != 3)
            return false;
        if (!IPAddress.TryParse(text, out IPAddress address) || address.AddressFamily != AddressFamily.InterNetwork)
            return false;

        // Plain dotted-decimal only. .NET reads "010.1.2.3" as octal (8.1.2.3), but the text itself is
        // what goes into the firewall rule, so anything that doesn't round-trip exactly is rejected.
        if (address.ToString() != text)
            return false;

        byte[] b = address.GetAddressBytes();
        if (b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224) return false;   // this-network, private, loopback, multicast/reserved
        if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false;                // carrier-grade NAT
        if (b[0] == 169 && b[1] == 254) return false;                              // link-local
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;                 // private
        if (b[0] == 192 && b[1] == 168) return false;                              // private
        return true;
    }

    // Global unicast IPv6 only (2000::/3), which rules out loopback, link-local, unique-local, multicast
    // and IPv4-mapped addresses. Returned in .NET's standard spelling, which is what goes into the rule.
    public static bool TryNormalizePublicIPv6(string text, out string normalized)
    {
        normalized = null;
        if (string.IsNullOrEmpty(text) || text.IndexOf(':') < 0 || text.IndexOf('%') >= 0 || text.IndexOf('/') >= 0)
            return false;
        if (!IPAddress.TryParse(text, out IPAddress address) || address.AddressFamily != AddressFamily.InterNetworkV6)
            return false;

        byte[] b = address.GetAddressBytes();
        if ((b[0] & 0xE0) != 0x20)
            return false;

        normalized = address.ToString();
        return true;
    }

    // ignored counts addresses that were there but aren't usable public addresses.
    static List<string> ReadRelayIps(Dictionary<string, object> pop, ref int ignored)
    {
        var ips = new List<string>();
        if (!pop.TryGetValue("relays", out object relaysValue) || relaysValue is string || !(relaysValue is IEnumerable relays))
            return ips;

        foreach (object relay in relays)
        {
            if (!(relay is Dictionary<string, object> fields))
                continue;

            if (fields.TryGetValue("ipv4", out object ipv4Value) && ipv4Value is string rawIpv4)
            {
                string ip = rawIpv4.Trim();
                if (!IsPublicIPv4(ip))
                    ignored++;
                else if (!ips.Contains(ip))
                    ips.Add(ip);
            }

            // Valve lists IPv4 only today. If it adds IPv6 relays, presumably as "ipv6" next to "ipv4",
            // they're blocked too, so a PC with IPv6 can't slip around the block.
            if (fields.TryGetValue("ipv6", out object ipv6Value) && ipv6Value is string rawIpv6)
            {
                if (!TryNormalizePublicIPv6(rawIpv6.Trim(), out string ipv6))
                    ignored++;
                else if (!ips.Contains(ipv6))
                    ips.Add(ipv6);
            }
        }
        return ips;
    }

    // Other codes Valve uses for the same location; they help when the main code isn't recognised.
    static List<string> ReadAliases(Dictionary<string, object> pop)
    {
        var aliases = new List<string>();
        if (!pop.TryGetValue("aliases", out object value) || value is string || !(value is IEnumerable items))
            return aliases;

        foreach (object item in items)
        {
            string alias = (item as string)?.Trim().ToLowerInvariant();
            if (IsSafeCode(alias))
                aliases.Add(alias);
        }
        return aliases;
    }

    // Valve sends "geo" as [longitude, latitude]; whole degrees arrive as integers.
    static GeoPoint ReadGeo(Dictionary<string, object> pop)
    {
        if (!pop.TryGetValue("geo", out object value) || value is string || !(value is IEnumerable items))
            return null;

        var numbers = new List<double>();
        foreach (object item in items)
        {
            if (item == null || item is string || item is bool)
                return null;
            try
            {
                numbers.Add(Convert.ToDouble(item, CultureInfo.InvariantCulture));
            }
            catch (Exception)
            {
                return null;
            }
        }
        if (numbers.Count != 2)
            return null;

        double longitude = numbers[0];
        double latitude = numbers[1];
        if (double.IsNaN(latitude) || double.IsNaN(longitude) || Math.Abs(latitude) > 90 || Math.Abs(longitude) > 180)
            return null;
        if (latitude == 0 && longitude == 0)
            return null;   // a placeholder, not a position
        return new GeoPoint(latitude, longitude);
    }
}
