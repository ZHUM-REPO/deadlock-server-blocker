using System;
using System.Globalization;

struct LatLon
{
    public readonly double Lat;
    public readonly double Lon;

    public LatLon(double lat, double lon)
    {
        Lat = lat;
        Lon = lon;
    }

    public bool IsValid =>
        !double.IsNaN(Lat) && !double.IsNaN(Lon) && Lat >= -90 && Lat <= 90 && Lon >= -180 && Lon <= 180;

    public override string ToString() =>
        Lat.ToString("0.###", CultureInfo.InvariantCulture) + ", " + Lon.ToString("0.###", CultureInfo.InvariantCulture);

    // "24.71, 46.68" (latitude first, like map apps show it). Also accepts spaces or a semicolon between the two.
    public static bool TryParse(string text, out LatLon point)
    {
        point = default(LatLon);
        if (string.IsNullOrWhiteSpace(text))
            return false;
        string[] parts = text.Split(new[] { ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
            return false;
        double lat, lon;
        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out lat)
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out lon))
            return false;
        point = new LatLon(lat, lon);
        return point.IsValid;
    }
}

static class GeoMath
{
    public const double EarthRadiusKm = 6371.0;

    // Light in optical fibre covers about 200 km per millisecond, two thirds of its speed in a vacuum.
    public const double FibreKmPerMs = 200.0;

    // Great-circle (haversine) distance.
    public static double DistanceKm(LatLon a, LatLon b)
    {
        double lat1 = ToRadians(a.Lat), lat2 = ToRadians(b.Lat);
        double dLat = lat2 - lat1;
        double dLon = ToRadians(b.Lon - a.Lon);
        double h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
                 + Math.Cos(lat1) * Math.Cos(lat2) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * EarthRadiusKm * Math.Asin(Math.Min(1.0, Math.Sqrt(h)));
    }

    // The lowest ping physics allows: there and back along a straight fibre.
    public static double MinimumPingMs(double distanceKm) => 2 * distanceKm / FibreKmPerMs;

    static double ToRadians(double degrees) => degrees * Math.PI / 180.0;
}

enum RouteVerdict
{
    Unknown,    // no ping, or no city/coordinates to compare against
    Normal,     // about what this distance costs over real-world cables
    Long,       // noticeably more than the distance explains
    Detour      // far more than the distance explains: the route probably goes the long way round
}

struct DetourResult
{
    public RouteVerdict Verdict;
    public double DistanceKm;
    public double MinimumMs;    // straight-line fibre minimum
    public double ExtraMs;      // measured ping minus that minimum
}

// Where a relay location is, for the detour check. A known city's coordinates come first when the location's
// name starts with one ("Stockholm (Kista)" → Stockholm), because a few of Valve's own positions are wrong;
// otherwise Valve's position, which the parser only keeps where it can be trusted.
static class RelayPosition
{
    public static LatLon? For(RelayPop pop)
    {
        if (pop == null || pop.IsStale)
            return null;
        City city = Cities.Find(PlaceName(pop.Desc));
        if (city != null)
            return city.Point;
        if (pop.Geo != null)
        {
            var valve = new LatLon(pop.Geo.Latitude, pop.Geo.Longitude);
            if (valve.IsValid)
                return valve;
        }
        return null;
    }

    // "Dubai (United Arab Emirates)" → "Dubai"
    public static string PlaceName(string desc)
    {
        if (string.IsNullOrWhiteSpace(desc))
            return "";
        int paren = desc.IndexOf('(');
        return (paren > 0 ? desc.Substring(0, paren) : desc).Trim();
    }
}

// Compares a measured ping with the physical minimum for the distance.
// Real cables don't run in straight lines (long routes often cover 1.5 times the distance or more), and
// every connection adds some delay of its own (4G more than fibre). So a route counts as normal while the
// extra time stays within max(30 ms, 1.5 × the minimum), and more than twice that allowance counts as a
// detour. These are rules of thumb, not a guarantee either way.
static class DetourCheck
{
    public const double BaseAllowanceMs = 30;
    public const double ProportionalAllowance = 1.5;

    public static double AllowanceMs(double minimumMs) => Math.Max(BaseAllowanceMs, ProportionalAllowance * minimumMs);

    public static DetourResult Evaluate(LatLon home, LatLon relay, double? pingMs)
    {
        var result = new DetourResult { Verdict = RouteVerdict.Unknown };
        if (!home.IsValid || !relay.IsValid)
            return result;
        result.DistanceKm = GeoMath.DistanceKm(home, relay);
        result.MinimumMs = GeoMath.MinimumPingMs(result.DistanceKm);
        if (!pingMs.HasValue || pingMs.Value < 0)
            return result;
        result.ExtraMs = Math.Max(0, pingMs.Value - result.MinimumMs);
        double allowance = AllowanceMs(result.MinimumMs);
        if (result.ExtraMs <= allowance)
            result.Verdict = RouteVerdict.Normal;
        else if (result.ExtraMs <= 2 * allowance)
            result.Verdict = RouteVerdict.Long;
        else
            result.Verdict = RouteVerdict.Detour;
        return result;
    }

    // Text for the Route column: "Normal +12 ms", "Long +48 ms", "Detour +110 ms".
    public static string Describe(DetourResult r)
    {
        switch (r.Verdict)
        {
            case RouteVerdict.Normal: return "Normal +" + Ms(r.ExtraMs);
            case RouteVerdict.Long: return "Long +" + Ms(r.ExtraMs);
            case RouteVerdict.Detour: return "Detour +" + Ms(r.ExtraMs);
            default: return "–";
        }
    }

    static string Ms(double ms) => Math.Round(ms).ToString("0", CultureInfo.InvariantCulture) + " ms";
}
