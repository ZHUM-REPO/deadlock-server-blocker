using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

// Sorts Valve relay locations into regions: first from the place names in their description
// (e.g. "Frankfurt (Germany)"), then from well-known location codes when the description doesn't say.
static class RegionClassifier
{
    public const string Europe = "Europe";
    public const string MiddleEast = "Middle East";
    public const string Africa = "Africa";
    public const string Asia = "Asia";
    public const string China = "China";
    public const string Oceania = "Oceania";
    public const string NorthAmerica = "North America";
    public const string SouthAmerica = "South America";
    public const string Other = "Other";

    // Display order of the groups in the list.
    public static readonly string[] Order = { Europe, MiddleEast, Africa, Asia, China, Oceania, NorthAmerica, SouthAmerica, Other };

    // Checked top to bottom, first match wins. Names are matched as whole words, ignoring case and accents.
    // Middle East comes first so Dubai never lands anywhere else; Asia comes before China so Hong Kong stays in Asia.
    static readonly KeyValuePair<string, string[]>[] PlaceNames =
    {
        Places(MiddleEast, "united arab emirates", "uae", "dubai", "abu dhabi", "bahrain", "manama", "saudi arabia", "riyadh",
            "jeddah", "dammam", "qatar", "doha", "kuwait", "oman", "muscat", "israel", "tel aviv", "jordan", "amman", "iraq", "baghdad"),
        Places(Europe, "netherlands", "amsterdam", "germany", "frankfurt", "berlin", "munich", "united kingdom", "uk", "england",
            "london", "france", "paris", "marseille", "spain", "madrid", "barcelona", "sweden", "stockholm", "finland", "helsinki",
            "austria", "vienna", "poland", "warsaw", "luxembourg", "italy", "milan", "rome", "romania", "bucharest", "belgium",
            "brussels", "denmark", "copenhagen", "norway", "oslo", "ireland", "dublin", "portugal", "lisbon", "czech republic",
            "czechia", "prague", "switzerland", "zurich", "hungary", "budapest", "bulgaria", "sofia", "greece", "athens",
            "turkey", "istanbul", "ukraine", "kyiv", "russia", "moscow", "st petersburg"),
        Places(Africa, "south africa", "johannesburg", "cape town", "egypt", "cairo", "nigeria", "lagos", "kenya", "nairobi", "morocco"),
        Places(Oceania, "australia", "sydney", "melbourne", "perth", "brisbane", "new zealand", "auckland"),
        Places(SouthAmerica, "brazil", "sao paulo", "rio de janeiro", "chile", "santiago", "peru", "lima", "argentina",
            "buenos aires", "colombia", "bogota"),
        Places(NorthAmerica, "united states", "usa", "canada", "toronto", "montreal", "mexico", "virginia", "sterling", "ashburn",
            "california", "los angeles", "washington", "seattle", "moses lake", "georgia", "atlanta", "texas", "dallas",
            "illinois", "chicago", "oklahoma", "new york", "new jersey", "florida", "miami", "oregon", "arizona", "nevada",
            "colorado", "denver", "utah", "ohio"),
        Places(Asia, "hong kong", "singapore", "japan", "tokyo", "osaka", "korea", "seoul", "philippines", "manila", "taiwan",
            "taipei", "thailand", "bangkok", "malaysia", "kuala lumpur", "indonesia", "jakarta", "vietnam", "india", "mumbai",
            "chennai", "delhi", "bangalore", "hyderabad", "pune", "pakistan", "karachi", "kazakhstan", "almaty"),
        Places(China, "china", "guangzhou", "shanghai", "tianjin", "chengdu", "wuhan", "beijing", "shenzhen", "hangzhou",
            "zhejiang", "guangdong", "perfect world"),
    };

    // Fallback by the first three letters of the code (sto2 -> sto). "man" is left out on purpose: Valve uses it for Manila.
    static readonly Dictionary<string, string> CodePrefixes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        { "ams", Europe }, { "fra", Europe }, { "hel", Europe }, { "lhr", Europe }, { "lux", Europe }, { "mad", Europe },
        { "par", Europe }, { "sto", Europe }, { "vie", Europe }, { "waw", Europe }, { "ist", Europe },
        { "dxb", MiddleEast }, { "auh", MiddleEast }, { "bah", MiddleEast }, { "ruh", MiddleEast }, { "jed", MiddleEast }, { "doh", MiddleEast },
        { "jnb", Africa }, { "cpt", Africa },
        { "hkg", Asia }, { "sgp", Asia }, { "tyo", Asia }, { "seo", Asia }, { "icn", Asia }, { "bom", Asia }, { "maa", Asia }, { "del", Asia },
        { "can", China }, { "ctu", China }, { "sha", China }, { "tsn", China }, { "pek", China },
        { "syd", Oceania }, { "mel", Oceania },
        { "atl", NorthAmerica }, { "dfw", NorthAmerica }, { "eat", NorthAmerica }, { "iad", NorthAmerica }, { "lax", NorthAmerica },
        { "okc", NorthAmerica }, { "ord", NorthAmerica }, { "sea", NorthAmerica }, { "mia", NorthAmerica }, { "yyz", NorthAmerica },
        { "gru", SouthAmerica }, { "lim", SouthAmerica }, { "scl", SouthAmerica }, { "eze", SouthAmerica }, { "bog", SouthAmerica },
    };

    // Rough boxes, checked top to bottom: latitude min/max, then longitude min/max. Only used for locations
    // whose names aren't recognised. The Middle East comes first so the Gulf never lands in Europe or Asia.
    static readonly GeoBox[] Boxes =
    {
        new GeoBox(MiddleEast, 12, 38, 34, 63),
        new GeoBox(Europe, 34, 72, -25, 45),
        new GeoBox(Africa, -36, 38, -20, 52),
        new GeoBox(Oceania, -50, -10, 110, 180),
        new GeoBox(Asia, -11, 60, 60, 150),
        new GeoBox(SouthAmerica, -56, 13, -92, -30),
        new GeoBox(NorthAmerica, 7, 72, -170, -50),
    };

    sealed class GeoBox
    {
        public GeoBox(string region, double latMin, double latMax, double lonMin, double lonMax)
        {
            Region = region;
            LatMin = latMin;
            LatMax = latMax;
            LonMin = lonMin;
            LonMax = lonMax;
        }

        public readonly string Region;
        public readonly double LatMin, LatMax, LonMin, LonMax;

        public bool Contains(double lat, double lon) => lat >= LatMin && lat <= LatMax && lon >= LonMin && lon <= LonMax;
    }

    // By place name in the description, then by location code, then by any alias codes Valve lists.
    public static string Classify(string code, string desc, IEnumerable<string> aliases = null)
    {
        string words = " " + NormalizeWords(desc) + " ";
        foreach (KeyValuePair<string, string[]> region in PlaceNames)
        {
            foreach (string name in region.Value)
            {
                if (words.Contains(" " + name + " "))
                    return region.Key;
            }
        }

        string byCode = FromCode(code);
        if (byCode != null)
            return byCode;
        foreach (string alias in aliases ?? Enumerable.Empty<string>())
        {
            byCode = FromCode(alias);
            if (byCode != null)
                return byCode;
        }
        return Other;
    }

    static string FromCode(string code)
    {
        string lower = (code ?? "").ToLowerInvariant();
        if (lower.StartsWith("pw", StringComparison.Ordinal))   // Perfect World (China) locations: pwg, pwj, pwu, ...
            return China;
        if (lower.Length >= 3 && CodePrefixes.TryGetValue(lower.Substring(0, 3), out string region))
            return region;
        return null;
    }

    // The region whose box contains the point, or null for open sea and the gaps between boxes.
    public static string FromCoordinates(double latitude, double longitude)
    {
        foreach (GeoBox box in Boxes)
        {
            if (box.Contains(latitude, longitude))
                return box.Region;
        }
        return null;
    }

    // True when at least 70% of the locations whose region is known from their names also fall in that
    // region's box, i.e. Valve's coordinates are in the expected order and mostly right. (A few are known
    // to be wrong: swapped latitude/longitude, a flipped sign, one Stockholm entry placed on Moscow.)
    public static bool CoordinatesAgree(ICollection<KeyValuePair<string, GeoPoint>> known, int minimumSamples)
    {
        if (known.Count < minimumSamples)
            return false;

        int agree = 0;
        foreach (KeyValuePair<string, GeoPoint> location in known)
        {
            string byName = location.Key == China ? Asia : location.Key;   // the boxes don't split China from Asia
            if (FromCoordinates(location.Value.Latitude, location.Value.Longitude) == byName)
                agree++;
        }
        return agree >= known.Count * 0.7;
    }

    public static List<RelayPop> Sort(IEnumerable<RelayPop> pops)
    {
        return pops
            .OrderBy(p => RegionIndex(p.Region))
            .ThenBy(p => p.Desc, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Code, StringComparer.Ordinal)
            .ToList();
    }

    public static int RegionIndex(string region)
    {
        int index = Array.IndexOf(Order, region);
        return index < 0 ? Order.Length : index;
    }

    // "São Paulo (Brazil)" -> "sao paulo brazil"
    static string NormalizeWords(string text)
    {
        if (string.IsNullOrEmpty(text))
            return "";

        var sb = new StringBuilder(text.Length);
        foreach (char ch in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;
            sb.Append(char.IsLetter(ch) ? char.ToLowerInvariant(ch) : ' ');
        }
        return string.Join(" ", sb.ToString().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
    }

    static KeyValuePair<string, string[]> Places(string region, params string[] names)
    {
        return new KeyValuePair<string, string[]>(region, names);
    }
}
