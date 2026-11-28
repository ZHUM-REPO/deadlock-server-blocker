using System.Collections.Generic;

// One Valve relay location ("point of presence"), e.g. fra = Frankfurt, with the relay IPs to block.
sealed class RelayPop
{
    public RelayPop(string code, string desc, string region, List<string> relays, bool isStale = false, bool placedByCoordinates = false,
                    GeoPoint geo = null)
    {
        Code = code;
        Desc = desc;
        Region = region;
        Relays = relays;
        IsStale = isStale;
        PlacedByCoordinates = placedByCoordinates;
        Geo = geo;
    }

    public string Code { get; }
    public string Desc { get; }
    public string Region { get; }
    public List<string> Relays { get; }   // IPv4 and (if Valve ever lists them) IPv6 addresses

    // True for a rule this app made earlier for a location that Valve no longer lists.
    public bool IsStale { get; }

    // True when the name wasn't recognised and the region came from Valve's map coordinates.
    public bool PlacedByCoordinates { get; }

    // Valve's map position, only where it can be trusted (see SdrConfigParser.TrustedGeo); otherwise null.
    public GeoPoint Geo { get; }
}

// A latitude/longitude pair from Valve's "geo" field.
sealed class GeoPoint
{
    public GeoPoint(double latitude, double longitude)
    {
        Latitude = latitude;
        Longitude = longitude;
    }

    public double Latitude { get; }
    public double Longitude { get; }
}

// Valve's relay list as parsed from ISteamApps/GetSDRConfig.
sealed class SdrConfig
{
    public int AppId { get; set; }
    public string Revision { get; set; }
    public List<RelayPop> Pops { get; set; }
    public System.DateTime FetchedUtc { get; set; }
    public bool FromCache { get; set; }

    // Valve's entries that couldn't be used, with the reason, e.g. "nor (no relay addresses)". For the log.
    public List<string> Skipped { get; set; } = new List<string>();

    // Relay addresses dropped because they aren't public internet addresses. For the log.
    public int IgnoredAddresses { get; set; }
}
