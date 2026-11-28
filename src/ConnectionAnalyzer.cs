using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Threading.Tasks;

// What the analyzer needs from the main window.
interface IAnalyzerHost
{
    string DataDir { get; }
    void Log(string message);
    RelayInfo FindRelay(IPAddress address);     // null if it isn't one of Valve's relays
    bool IsBlocked(IPAddress address);          // this app's firewall rules block it
    IPAddress BestUnblockedRelay();             // lowest ping among unblocked locations, or null
    Font UiFont { get; }
}

// The home location for the detour check, kept in analyzer.ini next to the app's other files.
sealed class AnalyzerSettings
{
    public string HomeName = "";                // what you picked or typed, shown back to you
    public LatLon? Home;

    public static string PathIn(string dataDir) => Path.Combine(dataDir, "analyzer.ini");

    public static AnalyzerSettings Load(string dataDir)
    {
        var s = new AnalyzerSettings();
        try
        {
            string path = PathIn(dataDir);
            if (!File.Exists(path))
                return s;
            foreach (string line in File.ReadAllLines(path))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0)
                    continue;
                string key = line.Substring(0, eq).Trim(), value = line.Substring(eq + 1).Trim();
                LatLon p;
                if (key == "home_name")
                    s.HomeName = value;
                else if (key == "home" && LatLon.TryParse(value, out p))
                    s.Home = p;
            }
        }
        catch (Exception)
        {
            // Unreadable settings: start without a city.
        }
        return s;
    }

    public void Save(string dataDir)
    {
        var lines = new List<string> { "home_name=" + (HomeName ?? "").Replace("\r", "").Replace("\n", "") };
        if (Home.HasValue)
            lines.Add("home=" + Home.Value.Lat.ToString("0.#####", CultureInfo.InvariantCulture) + "," + Home.Value.Lon.ToString("0.#####", CultureInfo.InvariantCulture));
        File.WriteAllLines(PathIn(dataDir), lines);
    }
}

// Runs Live route while Deadlock is open: Windows' network tracing finds the relay carrying the match,
// that relay is pinged once a second, and each match is recorded and saved with its graph.
// Everything except the tracing thread runs on the UI thread.
sealed class ConnectionAnalyzer : IDisposable
{
    readonly IAnalyzerHost host;
    readonly IUdpEventSource source;
    readonly IProber prober;
    readonly LiveRouteTracker tracker = new LiveRouteTracker();
    readonly MatchRecorder recorder = new MatchRecorder();
    readonly PingStats livePing = new PingStats(30);
    readonly HashSet<int> watched = new HashSet<int>();
    System.Windows.Forms.Timer timer;
    bool pingInFlight;
    string tracingError;
    string lastRouteLabel;
    bool reportedReversal;
    bool disposed;

    public AnalyzerSettings Settings { get; private set; }
    public LiveRouteSnapshot Live { get; private set; } = LiveRouteSnapshot.Empty;
    public PingStats LivePing => livePing;
    public MatchRecording CurrentMatch => recorder.Current;
    public MatchRecording LastMatch { get; private set; }
    public BufferbloatResult LastBufferbloat { get; set; }
    public bool DeadlockRunning => watched.Count > 0;
    public IProber Prober => prober;
    public IAnalyzerHost Host => host;

    public event Action Updated;            // live route, ping or match changed
    public event Action HomeChanged;        // the city changed: the Route column needs redoing
    public event Action<MatchRecording> MatchSaved;

    // Replaceable so tests can run minutes of traffic in milliseconds.
    public Func<DateTime> Clock = () => DateTime.UtcNow;

    // What the bufferbloat test uses to fill the connection (the demo build swaps in a fake).
    public Func<ILoadGenerator> LoadFactory = () => new CloudflareLoad("DeadlockServerBlocker/" + AppInfo.Version);

    public ConnectionAnalyzer(IAnalyzerHost host, IUdpEventSource source, IProber prober)
    {
        this.host = host;
        this.source = source;
        this.prober = prober;
        Settings = AnalyzerSettings.Load(host.DataDir);
        tracker.SetRelayLookup(host.FindRelay);
        source.Packet += e => tracker.OnPacket(e, Clock());
        recorder.Finished += OnMatchFinished;
        recorder.TooShort += rec => host.Log("Live route: the game's traffic stopped after "
            + Math.Max(1, (int)Math.Round(rec.Duration.TotalSeconds)).ToString(CultureInfo.InvariantCulture)
            + " seconds. Under a minute isn't a match, so it wasn't kept.");
    }

    // Starts the once-a-second updates. Tests call Tick directly instead.
    public void StartTimer()
    {
        if (timer != null)
            return;
        timer = new System.Windows.Forms.Timer { Interval = 1000 };
        timer.Tick += (s, e) => Tick(Clock());
        timer.Start();
    }

    public void SetHome(string name, LatLon? point)
    {
        if (Settings.Home.Equals(point) && Settings.HomeName == name)
            return;
        Settings.HomeName = name ?? "";
        Settings.Home = point;
        try
        {
            Settings.Save(host.DataDir);
        }
        catch (Exception ex)
        {
            host.Log("Couldn't save your city: " + ex.Message);
        }
        host.Log(point.HasValue ? "City for the detour check: " + name + " (" + point.Value + ")." : "City for the detour check cleared.");
        HomeChanged?.Invoke();
    }

    // Called by the main window's Deadlock watcher with the IDs of running deadlock.exe processes (empty when it's closed).
    public void SetDeadlockProcesses(ICollection<int> ids)
    {
        if (disposed)
            return;
        bool wasRunning = watched.Count > 0;
        bool same = ids.Count == watched.Count;
        if (same)
            foreach (int id in ids)
                same &= watched.Contains(id);
        if (same)
            return;
        watched.Clear();
        foreach (int id in ids)
            watched.Add(id);
        tracker.SetProcessIds(watched);

        if (watched.Count > 0 && !wasRunning)
        {
            string error;
            if (source.Start(out error))
            {
                tracingError = null;
                host.Log("Live route: watching Deadlock's network traffic.");
            }
            else
            {
                tracingError = error;
                host.Log("Live route isn't available: " + error);
            }
        }
        else if (watched.Count == 0 && wasRunning)
        {
            recorder.Stop();
            source.Stop();
            Live = LiveRouteSnapshot.Empty;
            lastRouteLabel = null;
            host.Log("Live route: Deadlock closed, stopped watching.");
        }
        Updated?.Invoke();
    }

    public void Tick(DateTime nowUtc)
    {
        if (disposed || watched.Count == 0)
            return;
        // Windows can end a tracing session on its own (low memory, another tool stopping it): say so instead of
        // waiting for a match forever. It starts again the next time Deadlock starts.
        if (tracingError == null && !source.Running)
        {
            tracingError = "Windows stopped the network tracing. It starts again with Deadlock's next launch.";
            host.Log("Live route stopped: " + tracingError);
        }
        Live = tracker.Snapshot(nowUtc);
        bool wasInMatch = recorder.Current != null;
        recorder.Observe(nowUtc, Live.InGame);

        if (tracker.SawReversedAddresses && !reportedReversal)
        {
            reportedReversal = true;
            host.Log("Live route: Windows reported addresses in reverse byte order; corrected.");
        }

        if (Live.InGame)
        {
            ActiveRelay primary = Live.Primary;
            if (!wasInMatch && recorder.Current != null)
            {
                livePing.Clear();
                host.Log("Live route: match started through " + primary.Label + ".");
            }
            else if (lastRouteLabel != null && lastRouteLabel != primary.Label)
            {
                livePing.Clear();
                host.Log("Live route: Deadlock switched from " + lastRouteLabel + " to " + primary.Label + ".");
            }
            lastRouteLabel = primary.Label;
            if (!pingInFlight)
                PingLive(primary, nowUtc);
        }
        else if (recorder.Current == null)
        {
            lastRouteLabel = null;
        }
        Updated?.Invoke();
    }

    async void PingLive(ActiveRelay primary, DateTime nowUtc)
    {
        pingInFlight = true;
        long? rtt = null;
        try
        {
            ProbeResult r = await prober.ProbeAsync(primary.Address, 128, 1000);
            if (r.Status == System.Net.NetworkInformation.IPStatus.Success)
                rtt = r.RoundTripMs;
        }
        catch (Exception)
        {
            // Counts as a lost ping.
        }
        finally
        {
            pingInFlight = false;
        }
        if (disposed)
            return;
        livePing.Add(rtt);
        recorder.AddSample(new MatchSample { TimeUtc = nowUtc, PingMs = rtt, Relay = primary.Label, PacketsPerSec = primary.PacketsPerSec });
        Updated?.Invoke();
    }

    void OnMatchFinished(MatchRecording rec)
    {
        LastMatch = rec;
        string summary = MatchSummary.Of(rec).OneLine();
        try
        {
            Font font = host.UiFont;
            string basePath = MatchStore.Save(rec, host.DataDir, (r, png) => MatchGraph.SavePng(r, png, font));
            host.Log("Live route: match ended after " + Minutes(rec.Duration) + " (" + summary + "). Saved as " + Path.GetFileName(basePath) + ".csv and .png.");
        }
        catch (Exception ex)
        {
            host.Log("Live route: match ended (" + summary + ") but couldn't be saved: " + ex.Message);
        }
        MatchSaved?.Invoke(rec);
    }

    static string Minutes(TimeSpan t)
    {
        int m = Math.Max(1, (int)Math.Round(t.TotalMinutes));
        return m == 1 ? "1 minute" : m.ToString(CultureInfo.InvariantCulture) + " minutes";
    }

    // One or two lines for the analyzer window and Copy report.
    public string StatusText()
    {
        if (watched.Count == 0)
            return "Deadlock isn't running. Live route starts when it does.";
        if (tracingError != null)
            return "Live route isn't available: " + tracingError;
        if (!Live.InGame)
            return "Watching Deadlock. The route shows up here once a match starts.";
        ActiveRelay p = Live.Primary;
        string ping = livePing.LastMs.HasValue ? PingStats.FormatMs(livePing.LastMs.Value) : livePing.Attempts > 0 ? "no reply" : "measuring…";
        return "In a match through " + p.Label + "\r\n"
            + "Ping " + ping + " · jitter " + livePing.JitterText() + " · loss " + livePing.LossText()
            + " · " + Math.Round(p.PacketsPerSec).ToString(CultureInfo.InvariantCulture) + " packets/s";
    }

    // One line for the main window while Deadlock runs.
    public string ShortStatus()
    {
        if (tracingError != null)
            return "Live route isn't available: " + tracingError;
        if (!Live.InGame)
            return "Live route: waiting for a match.";
        ActiveRelay p = Live.Primary;
        string ping = livePing.LastMs.HasValue ? PingStats.FormatMs(livePing.LastMs.Value) : livePing.Attempts > 0 ? "no reply" : "measuring…";
        return "Live route: in a match through " + p.Label + "  ·  " + ping + "  ·  jitter " + livePing.JitterText() + "  ·  loss " + livePing.LossText();
    }

    // Lines for Copy report.
    public List<string> ReportLines()
    {
        var lines = new List<string>
        {
            "City: " + (Settings.Home.HasValue ? Settings.HomeName + " (" + Settings.Home.Value + ")" : "not set"),
            LogText.OneLine(StatusText()),
        };
        MatchRecording last = CurrentMatch ?? LastMatch;
        if (last != null)
        {
            MatchSummary summary = MatchSummary.Of(last);
            lines.Add((CurrentMatch != null ? "This match: " : "Last match: ") + summary.OneLine()
                      + (summary.Relays.Count > 0 ? " via " + string.Join(" → ", summary.Relays) : ""));
        }
        if (LastBufferbloat != null)
            lines.Add(LastBufferbloat.ReportLine());
        return lines;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        if (timer != null)
        {
            timer.Stop();
            timer.Dispose();
        }
        recorder.Stop();    // saves a match that's still going when the app closes
        source.Dispose();
    }
}
