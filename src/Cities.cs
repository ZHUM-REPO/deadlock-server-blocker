using System;
using System.Collections.Generic;
using System.Linq;

sealed class City
{
    public readonly string Name;
    public readonly string Country;
    public readonly LatLon Point;

    public City(string name, string country, double lat, double lon)
    {
        Name = name;
        Country = country;
        Point = new LatLon(lat, lon);
    }

    public string Display => Name + ", " + Country;

    public override string ToString() => Display;
}

// Cities for the detour check, so nobody has to look up coordinates. City-centre coordinates are close
// enough: 20 km of error moves the minimum ping by 0.2 ms. Anywhere else can be typed as "lat, lon".
static class Cities
{
    public static readonly IReadOnlyList<City> All = Build();

    // Exact match on "City, Country" or on the city name alone (case-insensitive).
    public static City Find(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        string t = text.Trim();
        return All.FirstOrDefault(c => string.Equals(c.Display, t, StringComparison.OrdinalIgnoreCase))
            ?? All.FirstOrDefault(c => string.Equals(c.Name, t, StringComparison.OrdinalIgnoreCase));
    }

    static IReadOnlyList<City> Build()
    {
        var list = new List<City>
        {
            // Saudi Arabia
            new City("Riyadh", "Saudi Arabia", 24.714, 46.675),
            new City("Jeddah", "Saudi Arabia", 21.486, 39.193),
            new City("Mecca", "Saudi Arabia", 21.420, 39.830),
            new City("Medina", "Saudi Arabia", 24.470, 39.610),
            new City("Dammam", "Saudi Arabia", 26.421, 50.089),
            new City("Khobar", "Saudi Arabia", 26.217, 50.197),
            new City("Jubail", "Saudi Arabia", 27.005, 49.646),
            new City("Hofuf", "Saudi Arabia", 25.383, 49.587),
            new City("Tabuk", "Saudi Arabia", 28.384, 36.555),
            new City("Abha", "Saudi Arabia", 18.216, 42.505),
            new City("Buraidah", "Saudi Arabia", 26.326, 43.975),
            new City("Hail", "Saudi Arabia", 27.511, 41.721),
            new City("Taif", "Saudi Arabia", 21.270, 40.416),
            new City("Jazan", "Saudi Arabia", 16.889, 42.551),
            new City("Najran", "Saudi Arabia", 17.492, 44.128),
            new City("Yanbu", "Saudi Arabia", 24.090, 38.062),
            new City("Sakaka", "Saudi Arabia", 29.970, 40.206),
            new City("Arar", "Saudi Arabia", 30.975, 41.038),

            // Rest of the Gulf
            new City("Dubai", "United Arab Emirates", 25.205, 55.271),
            new City("Abu Dhabi", "United Arab Emirates", 24.454, 54.377),
            new City("Sharjah", "United Arab Emirates", 25.346, 55.421),
            new City("Al Ain", "United Arab Emirates", 24.208, 55.745),
            new City("Fujairah", "United Arab Emirates", 25.129, 56.327),
            new City("Ras Al Khaimah", "United Arab Emirates", 25.801, 55.976),
            new City("Doha", "Qatar", 25.285, 51.531),
            new City("Manama", "Bahrain", 26.224, 50.588),
            new City("Kuwait City", "Kuwait", 29.376, 47.977),
            new City("Muscat", "Oman", 23.588, 58.383),
            new City("Salalah", "Oman", 17.015, 54.092),
            new City("Sohar", "Oman", 24.347, 56.709),
            new City("Sanaa", "Yemen", 15.369, 44.191),
            new City("Aden", "Yemen", 12.786, 45.019),

            // Levant, Iraq, Iran, Egypt, Türkiye
            new City("Amman", "Jordan", 31.945, 35.928),
            new City("Beirut", "Lebanon", 33.894, 35.502),
            new City("Damascus", "Syria", 33.514, 36.277),
            new City("Aleppo", "Syria", 36.202, 37.134),
            new City("Baghdad", "Iraq", 33.315, 44.366),
            new City("Basra", "Iraq", 30.509, 47.780),
            new City("Erbil", "Iraq", 36.190, 44.009),
            new City("Mosul", "Iraq", 36.346, 43.158),
            new City("Tehran", "Iran", 35.689, 51.389),
            new City("Mashhad", "Iran", 36.261, 59.617),
            new City("Isfahan", "Iran", 32.655, 51.668),
            new City("Shiraz", "Iran", 29.592, 52.584),
            new City("Tabriz", "Iran", 38.096, 46.274),
            new City("Jerusalem", "Palestine", 31.768, 35.214),
            new City("Ramallah", "Palestine", 31.904, 35.203),
            new City("Gaza", "Palestine", 31.502, 34.467),
            new City("Tel Aviv", "Israel", 32.085, 34.782),
            new City("Cairo", "Egypt", 30.044, 31.236),
            new City("Alexandria", "Egypt", 31.200, 29.919),
            new City("Istanbul", "Türkiye", 41.008, 28.978),
            new City("Ankara", "Türkiye", 39.933, 32.860),
            new City("Izmir", "Türkiye", 38.424, 27.143),
            new City("Antalya", "Türkiye", 36.897, 30.713),
            new City("Bursa", "Türkiye", 40.189, 29.061),
            new City("Gaziantep", "Türkiye", 37.066, 37.383),
            new City("Nicosia", "Cyprus", 35.186, 33.382),

            // Africa
            new City("Casablanca", "Morocco", 33.573, -7.590),
            new City("Rabat", "Morocco", 34.021, -6.842),
            new City("Marrakesh", "Morocco", 31.630, -7.981),
            new City("Algiers", "Algeria", 36.754, 3.059),
            new City("Oran", "Algeria", 35.697, -0.631),
            new City("Tunis", "Tunisia", 36.807, 10.182),
            new City("Tripoli", "Libya", 32.887, 13.191),
            new City("Benghazi", "Libya", 32.117, 20.067),
            new City("Khartoum", "Sudan", 15.501, 32.560),
            new City("Djibouti", "Djibouti", 11.572, 43.146),
            new City("Mogadishu", "Somalia", 2.047, 45.318),
            new City("Addis Ababa", "Ethiopia", 9.005, 38.764),
            new City("Nairobi", "Kenya", -1.292, 36.822),
            new City("Lagos", "Nigeria", 6.524, 3.379),
            new City("Accra", "Ghana", 5.604, -0.187),
            new City("Johannesburg", "South Africa", -26.204, 28.047),
            new City("Cape Town", "South Africa", -33.925, 18.424),

            // Europe
            new City("London", "United Kingdom", 51.507, -0.128),
            new City("Manchester", "United Kingdom", 53.481, -2.243),
            new City("Birmingham", "United Kingdom", 52.486, -1.890),
            new City("Edinburgh", "United Kingdom", 55.953, -3.188),
            new City("Dublin", "Ireland", 53.350, -6.260),
            new City("Paris", "France", 48.857, 2.352),
            new City("Marseille", "France", 43.297, 5.370),
            new City("Lyon", "France", 45.764, 4.836),
            new City("Toulouse", "France", 43.605, 1.444),
            new City("Brussels", "Belgium", 50.850, 4.352),
            new City("Amsterdam", "Netherlands", 52.368, 4.904),
            new City("Luxembourg", "Luxembourg", 49.612, 6.132),
            new City("Frankfurt", "Germany", 50.111, 8.682),
            new City("Berlin", "Germany", 52.520, 13.405),
            new City("Munich", "Germany", 48.135, 11.582),
            new City("Hamburg", "Germany", 53.551, 9.994),
            new City("Cologne", "Germany", 50.938, 6.960),
            new City("Düsseldorf", "Germany", 51.228, 6.774),
            new City("Stuttgart", "Germany", 48.776, 9.183),
            new City("Zurich", "Switzerland", 47.377, 8.542),
            new City("Geneva", "Switzerland", 46.204, 6.143),
            new City("Vienna", "Austria", 48.208, 16.374),
            new City("Prague", "Czechia", 50.076, 14.438),
            new City("Warsaw", "Poland", 52.230, 21.012),
            new City("Kraków", "Poland", 50.065, 19.945),
            new City("Budapest", "Hungary", 47.498, 19.040),
            new City("Bratislava", "Slovakia", 48.149, 17.108),
            new City("Ljubljana", "Slovenia", 46.057, 14.506),
            new City("Zagreb", "Croatia", 45.815, 15.982),
            new City("Belgrade", "Serbia", 44.787, 20.449),
            new City("Sarajevo", "Bosnia and Herzegovina", 43.856, 18.413),
            new City("Bucharest", "Romania", 44.427, 26.103),
            new City("Sofia", "Bulgaria", 42.698, 23.322),
            new City("Athens", "Greece", 37.984, 23.728),
            new City("Thessaloniki", "Greece", 40.640, 22.944),
            new City("Skopje", "North Macedonia", 41.998, 21.425),
            new City("Tirana", "Albania", 41.328, 19.819),
            new City("Rome", "Italy", 41.903, 12.496),
            new City("Milan", "Italy", 45.464, 9.190),
            new City("Naples", "Italy", 40.852, 14.268),
            new City("Palermo", "Italy", 38.116, 13.362),
            new City("Valletta", "Malta", 35.899, 14.515),
            new City("Madrid", "Spain", 40.417, -3.704),
            new City("Barcelona", "Spain", 41.387, 2.169),
            new City("Valencia", "Spain", 39.470, -0.376),
            new City("Seville", "Spain", 37.389, -5.985),
            new City("Lisbon", "Portugal", 38.722, -9.139),
            new City("Porto", "Portugal", 41.158, -8.629),
            new City("Copenhagen", "Denmark", 55.676, 12.568),
            new City("Stockholm", "Sweden", 59.329, 18.069),
            new City("Gothenburg", "Sweden", 57.709, 11.975),
            new City("Oslo", "Norway", 59.914, 10.752),
            new City("Helsinki", "Finland", 60.170, 24.938),
            new City("Tallinn", "Estonia", 59.437, 24.754),
            new City("Riga", "Latvia", 56.950, 24.105),
            new City("Vilnius", "Lithuania", 54.687, 25.280),
            new City("Kyiv", "Ukraine", 50.450, 30.523),
            new City("Odesa", "Ukraine", 46.483, 30.723),
            new City("Minsk", "Belarus", 53.901, 27.559),
            new City("Chișinău", "Moldova", 47.011, 28.864),
            new City("Moscow", "Russia", 55.756, 37.617),
            new City("Saint Petersburg", "Russia", 59.931, 30.361),
            new City("Reykjavík", "Iceland", 64.147, -21.943),

            // Caucasus and Central Asia
            new City("Baku", "Azerbaijan", 40.409, 49.867),
            new City("Tbilisi", "Georgia", 41.715, 44.827),
            new City("Yerevan", "Armenia", 40.179, 44.499),
            new City("Almaty", "Kazakhstan", 43.222, 76.851),
            new City("Astana", "Kazakhstan", 51.169, 71.449),
            new City("Tashkent", "Uzbekistan", 41.300, 69.240),
            new City("Bishkek", "Kyrgyzstan", 42.875, 74.570),
            new City("Dushanbe", "Tajikistan", 38.560, 68.787),
            new City("Ashgabat", "Turkmenistan", 37.960, 58.326),
            new City("Kabul", "Afghanistan", 34.555, 69.208),

            // South Asia
            new City("Karachi", "Pakistan", 24.861, 67.001),
            new City("Lahore", "Pakistan", 31.520, 74.359),
            new City("Islamabad", "Pakistan", 33.684, 73.048),
            new City("Peshawar", "Pakistan", 34.015, 71.525),
            new City("Mumbai", "India", 19.076, 72.878),
            new City("Delhi", "India", 28.614, 77.209),
            new City("Bengaluru", "India", 12.972, 77.595),
            new City("Chennai", "India", 13.083, 80.271),
            new City("Hyderabad", "India", 17.385, 78.487),
            new City("Kolkata", "India", 22.573, 88.364),
            new City("Pune", "India", 18.520, 73.857),
            new City("Ahmedabad", "India", 23.023, 72.571),
            new City("Kochi", "India", 9.931, 76.267),
            new City("Dhaka", "Bangladesh", 23.810, 90.413),
            new City("Colombo", "Sri Lanka", 6.927, 79.861),
            new City("Kathmandu", "Nepal", 27.717, 85.324),
            new City("Malé", "Maldives", 4.176, 73.509),

            // East and Southeast Asia
            new City("Singapore", "Singapore", 1.352, 103.820),
            new City("Kuala Lumpur", "Malaysia", 3.139, 101.687),
            new City("Jakarta", "Indonesia", -6.209, 106.846),
            new City("Bangkok", "Thailand", 13.756, 100.502),
            new City("Manila", "Philippines", 14.600, 120.984),
            new City("Ho Chi Minh City", "Vietnam", 10.823, 106.630),
            new City("Hanoi", "Vietnam", 21.028, 105.834),
            new City("Hong Kong", "China", 22.319, 114.169),
            new City("Shanghai", "China", 31.230, 121.474),
            new City("Beijing", "China", 39.904, 116.407),
            new City("Guangzhou", "China", 23.129, 113.264),
            new City("Shenzhen", "China", 22.543, 114.058),
            new City("Chengdu", "China", 30.573, 104.067),
            new City("Taipei", "Taiwan", 25.033, 121.565),
            new City("Seoul", "South Korea", 37.567, 126.978),
            new City("Busan", "South Korea", 35.180, 129.076),
            new City("Tokyo", "Japan", 35.676, 139.650),
            new City("Osaka", "Japan", 34.694, 135.502),

            // Oceania
            new City("Sydney", "Australia", -33.869, 151.209),
            new City("Melbourne", "Australia", -37.814, 144.963),
            new City("Brisbane", "Australia", -27.470, 153.025),
            new City("Perth", "Australia", -31.951, 115.861),
            new City("Adelaide", "Australia", -34.929, 138.601),
            new City("Auckland", "New Zealand", -36.849, 174.763),

            // Americas
            new City("New York", "United States", 40.713, -74.006),
            new City("Washington, D.C.", "United States", 38.907, -77.037),
            new City("Boston", "United States", 42.360, -71.059),
            new City("Atlanta", "United States", 33.749, -84.388),
            new City("Miami", "United States", 25.762, -80.192),
            new City("Chicago", "United States", 41.878, -87.630),
            new City("Dallas", "United States", 32.777, -96.797),
            new City("Houston", "United States", 29.760, -95.370),
            new City("Denver", "United States", 39.739, -104.990),
            new City("Phoenix", "United States", 33.448, -112.074),
            new City("Los Angeles", "United States", 34.052, -118.244),
            new City("San Francisco", "United States", 37.775, -122.419),
            new City("Seattle", "United States", 47.606, -122.332),
            new City("Toronto", "Canada", 43.653, -79.383),
            new City("Montreal", "Canada", 45.502, -73.567),
            new City("Vancouver", "Canada", 49.283, -123.121),
            new City("Mexico City", "Mexico", 19.433, -99.133),
            new City("Bogotá", "Colombia", 4.711, -74.072),
            new City("Lima", "Peru", -12.046, -77.043),
            new City("Santiago", "Chile", -33.449, -70.669),
            new City("Buenos Aires", "Argentina", -34.604, -58.382),
            new City("São Paulo", "Brazil", -23.551, -46.633),
            new City("Rio de Janeiro", "Brazil", -22.907, -43.173),
        };
        return list.OrderBy(c => c.Display, StringComparer.OrdinalIgnoreCase).ToList().AsReadOnly();
    }
}
