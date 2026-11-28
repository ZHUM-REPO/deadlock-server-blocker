using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;

// Downloads Valve's public relay list (ISteamApps/GetSDRConfig) and keeps a copy on disk for when
// Steam's API can't be reached. Deadlock's own list is tried first; CS2's list is the fallback,
// since the CS2 server pickers report that the two games share relay addresses.
sealed class SdrConfigService
{
    public const int DeadlockAppId = 1422450;
    public const int Cs2AppId = 730;
    const string UrlFormat = "https://api.steampowered.com/ISteamApps/GetSDRConfig/v1/?appid={0}";

    public Action<string> Log { get; set; }

    static string CachePath => Path.Combine(AppInfo.DataDir, "relay-cache.json");
    static string CacheInfoPath => Path.Combine(AppInfo.DataDir, "relay-cache.txt");

    public SdrConfig Load()
    {
        foreach (int appId in new[] { DeadlockAppId, Cs2AppId })
        {
            string game = appId == DeadlockAppId ? "Deadlock" : "CS2";
            try
            {
                Write("Downloading Valve's relay list for " + game + " (app " + appId + ")…");
                Stopwatch timer = Stopwatch.StartNew();
                string json = Download(string.Format(CultureInfo.InvariantCulture, UrlFormat, appId));
                Write("Downloaded it in " + timer.ElapsedMilliseconds + " ms (" + ((json.Length + 512) / 1024) + " KB).");
                SdrConfig config = SdrConfigParser.Parse(json, appId);
                config.FetchedUtc = DateTime.UtcNow;
                SaveCache(json, appId, config.FetchedUtc);
                Write("Loaded " + game + "'s relay list: revision " + config.Revision + ", " + config.Pops.Count + " locations.");
                WriteParseNotes(config);
                return config;
            }
            catch (Exception ex)
            {
                Write("Couldn't get the relay list for " + game + " (app " + appId + "): " + ex.Message);
            }
        }

        Write("Trying the saved copy of the relay list instead.");
        SdrConfig cached = LoadCache();
        if (cached != null)
            return cached;
        throw new InvalidOperationException("Couldn't download Valve's relay list, and there's no saved copy yet. "
                                            + "Check your internet connection, then click Reload list.");
    }

    static string Download(string url)
    {
        var request = (HttpWebRequest)WebRequest.Create(url);
        request.Method = "GET";
        request.Timeout = 10000;
        request.ReadWriteTimeout = 10000;
        request.UserAgent = "DeadlockServerBlocker/" + AppInfo.Version;
        request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;

        using (var response = (HttpWebResponse)request.GetResponse())
        using (Stream stream = response.GetResponseStream())
        using (var reader = new StreamReader(stream, Encoding.UTF8))
            return reader.ReadToEnd();
    }

    void SaveCache(string json, int appId, DateTime fetchedUtc)
    {
        try
        {
            File.WriteAllText(CachePath, json);
            File.WriteAllText(CacheInfoPath, appId.ToString(CultureInfo.InvariantCulture) + "|" + fetchedUtc.Ticks.ToString(CultureInfo.InvariantCulture));
            Write("Saved a copy of the list for when Steam can't be reached.");
        }
        catch (Exception ex)
        {
            Write("Couldn't save a copy of the relay list: " + ex.Message);
        }
    }

    SdrConfig LoadCache()
    {
        try
        {
            if (!File.Exists(CachePath))
            {
                Write("There's no saved copy of the relay list yet.");
                return null;
            }

            int appId = DeadlockAppId;
            DateTime fetchedUtc = File.GetLastWriteTimeUtc(CachePath);
            if (File.Exists(CacheInfoPath))
            {
                string[] parts = File.ReadAllText(CacheInfoPath).Trim().Split('|');
                if (parts.Length == 2
                    && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int savedAppId)
                    && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long ticks)
                    && ticks > 0 && ticks < DateTime.MaxValue.Ticks)
                {
                    appId = savedAppId;
                    fetchedUtc = new DateTime(ticks, DateTimeKind.Utc);
                }
            }

            SdrConfig config = SdrConfigParser.Parse(File.ReadAllText(CachePath), appId);
            config.FetchedUtc = fetchedUtc;
            config.FromCache = true;
            Write("Using the saved relay list from " + fetchedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)
                  + ": revision " + config.Revision + ", " + config.Pops.Count + " locations.");
            WriteParseNotes(config);
            return config;
        }
        catch (Exception ex)
        {
            Write("The saved relay list couldn't be read: " + ex.Message);
            return null;
        }
    }

    // Valve's entries the app couldn't use, so a location missing from the list can be explained.
    void WriteParseNotes(SdrConfig config)
    {
        if (config.Skipped.Count > 0)
            Write("Skipped " + config.Skipped.Count + " of Valve's entries: " + LogText.CodeList(config.Skipped, 8) + ".");
        if (config.IgnoredAddresses > 0)
            Write("Ignored " + config.IgnoredAddresses + (config.IgnoredAddresses == 1 ? " relay address that isn't" : " relay addresses that aren't")
                  + " a public internet address.");
    }

    void Write(string message)
    {
        Log?.Invoke(message);
    }
}
