using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

sealed class MatchSample
{
    public DateTime TimeUtc;
    public long? PingMs;            // null: that ping got no reply
    public string Relay;            // relay label at that moment
    public double PacketsPerSec;    // game traffic through it
}

sealed class MatchRecording
{
    public DateTime StartUtc;
    public DateTime EndUtc;
    public readonly List<MatchSample> Samples = new List<MatchSample>();
    public string FileName;         // base name once saved or loaded, without extension

    public TimeSpan Duration => EndUtc > StartUtc ? EndUtc - StartUtc : TimeSpan.Zero;
}

sealed class MatchSummary
{
    public double? AverageMs;
    public double? JitterMs;
    public double? LossPercent;
    public long? BestMs;
    public long? WorstMs;
    public int Spikes;              // separate moments when ping shot well above its usual level
    public readonly List<string> Relays = new List<string>();   // in the order they were used

    // A spike is a ping at least max(30 ms, half the median) above the match's median ping.
    public static long SpikeThreshold(long medianMs) => medianMs + Math.Max(30, medianMs / 2);

    public static MatchSummary Of(MatchRecording rec)
    {
        var s = new MatchSummary();
        if (rec == null || rec.Samples.Count == 0)
            return s;
        var pings = rec.Samples.Where(x => x.PingMs.HasValue).Select(x => x.PingMs.Value).ToList();
        s.LossPercent = 100.0 * (rec.Samples.Count - pings.Count) / rec.Samples.Count;
        if (pings.Count > 0)
        {
            s.AverageMs = pings.Average();
            s.BestMs = pings.Min();
            s.WorstMs = pings.Max();
            s.JitterMs = PingStats.Jitter(rec.Samples.Select(x => x.PingMs).ToList());
            var sorted = pings.OrderBy(p => p).ToList();
            long threshold = SpikeThreshold(sorted[sorted.Count / 2]);
            bool inSpike = false;
            foreach (MatchSample x in rec.Samples)
            {
                bool high = x.PingMs.HasValue && x.PingMs.Value >= threshold;
                if (high && !inSpike)
                    s.Spikes++;
                if (x.PingMs.HasValue)
                    inSpike = high;     // a lost ping in the middle doesn't split one spike into two
            }
        }
        foreach (MatchSample x in rec.Samples)
            if (!string.IsNullOrEmpty(x.Relay) && (s.Relays.Count == 0 || s.Relays[s.Relays.Count - 1] != x.Relay))
                s.Relays.Add(x.Relay);
        return s;
    }

    // "avg 48 ms · jitter 3 ms · loss 0.4% · worst 160 ms · 2 spikes"
    public string OneLine()
    {
        if (!AverageMs.HasValue)
            return LossPercent.HasValue ? "no ping replies" : "no data";
        var parts = new List<string>
        {
            "avg " + PingStats.FormatMs(AverageMs.Value),
            "jitter " + (JitterMs.HasValue ? PingStats.FormatMs(JitterMs.Value) : "–"),
            "loss " + PingStats.FormatPercent(LossPercent ?? 0),
            "worst " + PingStats.FormatMs(WorstMs ?? 0),
            Spikes == 1 ? "1 spike" : Spikes.ToString(CultureInfo.InvariantCulture) + " spikes",
        };
        return string.Join(" · ", parts);
    }
}

// Decides when a match starts and ends from Live route, and collects one ping sample a second meanwhile.
// A match starts with game traffic and ends after 30 seconds without it (or when Deadlock closes).
// Anything shorter than a minute (loading, a quick disconnect) isn't kept.
sealed class MatchRecorder
{
    public const int EndAfterQuietSeconds = 30;
    public const int MinimumSeconds = 60;
    public const int MaximumSamples = 6 * 3600;     // six hours at one a second

    DateTime lastGameUtc;

    public MatchRecording Current { get; private set; }
    public event Action<MatchRecording> Finished;
    public event Action<MatchRecording> TooShort;      // game traffic that stopped within a minute: not kept

    public void Observe(DateTime nowUtc, bool inGame)
    {
        if (inGame)
        {
            if (Current == null)
                Current = new MatchRecording { StartUtc = nowUtc, EndUtc = nowUtc };
            lastGameUtc = nowUtc;
        }
        else if (Current != null && (nowUtc - lastGameUtc).TotalSeconds >= EndAfterQuietSeconds)
        {
            Finish();
        }
    }

    public void AddSample(MatchSample sample)
    {
        if (Current == null || sample == null || Current.Samples.Count >= MaximumSamples || sample.TimeUtc < Current.StartUtc)
            return;
        Current.Samples.Add(sample);
        if (sample.TimeUtc > Current.EndUtc)
            Current.EndUtc = sample.TimeUtc;
    }

    // Deadlock closed: the match is over now.
    public void Stop()
    {
        if (Current != null)
            Finish();
    }

    void Finish()
    {
        MatchRecording done = Current;
        Current = null;
        if (lastGameUtc > done.EndUtc)
            done.EndUtc = lastGameUtc;
        if (done.Duration.TotalSeconds >= MinimumSeconds && done.Samples.Count > 0)
            Finished?.Invoke(done);
        else
            TooShort?.Invoke(done);
    }
}

// Saves matches as CSV (for spreadsheets) plus a PNG of the graph, in a "matches" folder next to log.txt.
// Keeps the newest 30.
static class MatchStore
{
    public const int Keep = 30;
    const string Header = "time_utc,seconds,relay,ping_ms,packets_per_sec";

    public static string Folder(string dataDir) => Path.Combine(dataDir, "matches");

    // File names use local time so they match the clock in your games. Invariant digits and the Gregorian
    // calendar are used whatever the PC's region settings are.
    public static string BaseName(MatchRecording rec) =>
        "match-" + rec.StartUtc.ToLocalTime().ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);

    public static string ToCsv(MatchRecording rec)
    {
        var sb = new StringBuilder();
        sb.Append(Header).Append("\r\n");
        foreach (MatchSample s in rec.Samples)
        {
            sb.Append(s.TimeUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(((long)Math.Max(0, (s.TimeUtc - rec.StartUtc).TotalSeconds)).ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(Quote(s.Relay ?? "")).Append(',');
            sb.Append(s.PingMs.HasValue ? s.PingMs.Value.ToString(CultureInfo.InvariantCulture) : "").Append(',');
            sb.Append(s.PacketsPerSec.ToString("0.#", CultureInfo.InvariantCulture)).Append("\r\n");
        }
        return sb.ToString();
    }

    // Reads what ToCsv wrote. Returns null if the text isn't a match recording.
    public static MatchRecording ParseCsv(string text)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != Header)
            return null;
        var rec = new MatchRecording();
        for (int i = 1; i < lines.Length; i++)
        {
            if (lines[i].Trim().Length == 0)
                continue;
            List<string> f = SplitCsvLine(lines[i]);
            if (f.Count < 5)
                continue;
            DateTime time;
            if (!DateTime.TryParseExact(f[0], "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out time))
                continue;
            long ping;
            double pps;
            var sample = new MatchSample
            {
                TimeUtc = time,
                Relay = f[2],
                PingMs = long.TryParse(f[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out ping) ? ping : (long?)null,
                PacketsPerSec = double.TryParse(f[4], NumberStyles.Float, CultureInfo.InvariantCulture, out pps) ? pps : 0,
            };
            rec.Samples.Add(sample);
        }
        if (rec.Samples.Count == 0)
            return null;
        rec.StartUtc = rec.Samples[0].TimeUtc;
        rec.EndUtc = rec.Samples[rec.Samples.Count - 1].TimeUtc;
        return rec;
    }

    // Writes the CSV and, if renderPng is given, the PNG. Returns the base path (without extension).
    public static string Save(MatchRecording rec, string dataDir, Action<MatchRecording, string> renderPng)
    {
        string folder = Folder(dataDir);
        Directory.CreateDirectory(folder);
        string name = BaseName(rec);
        string basePath = Path.Combine(folder, name);
        File.WriteAllText(basePath + ".csv", ToCsv(rec), new UTF8Encoding(false));
        rec.FileName = name;
        if (renderPng != null)
            renderPng(rec, basePath + ".png");
        Prune(dataDir);
        return basePath;
    }

    // Saved matches, newest first, as base names.
    public static List<string> List(string dataDir)
    {
        string folder = Folder(dataDir);
        if (!Directory.Exists(folder))
            return new List<string>();
        return Directory.GetFiles(folder, "match-*.csv")
            .Select(Path.GetFileNameWithoutExtension)
            .OrderByDescending(n => n, StringComparer.Ordinal)
            .ToList();
    }

    public static MatchRecording Load(string dataDir, string baseName)
    {
        string path = Path.Combine(Folder(dataDir), baseName + ".csv");
        if (!File.Exists(path))
            return null;
        MatchRecording rec = ParseCsv(File.ReadAllText(path, Encoding.UTF8));
        if (rec != null)
            rec.FileName = baseName;
        return rec;
    }

    public static void Prune(string dataDir)
    {
        List<string> names = List(dataDir);
        foreach (string old in names.Skip(Keep))
        {
            foreach (string ext in new[] { ".csv", ".png" })
            {
                try
                {
                    File.Delete(Path.Combine(Folder(dataDir), old + ext));
                }
                catch (Exception)
                {
                    // In use or already gone: try again next time.
                }
            }
        }
    }

    static string Quote(string field)
    {
        if (field.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0)
            return field;
        return "\"" + field.Replace("\"", "\"\"") + "\"";
    }

    static List<string> SplitCsvLine(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else if (c == '"')
                    quoted = false;
                else
                    current.Append(c);
            }
            else if (c == '"')
                quoted = true;
            else if (c == ',')
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
                current.Append(c);
        }
        fields.Add(current.ToString());
        return fields;
    }
}
