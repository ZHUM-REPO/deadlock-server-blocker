using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

// Everything "Copy report" puts on the clipboard, gathered by the window.
sealed class ReportData
{
    public string AppVersion;
    public DateTimeOffset LocalTime;
    public string System;
    public string Firewall;
    public string RelayList;
    public string Game;
    public string SelfTest;
    public List<string> Blocks = new List<string>();    // one line per location with a rule
    public List<string> TurnedOff = new List<string>(); // location codes whose only rules are switched off
    public List<string> Waiting = new List<string>();   // ticked but not applied yet
    public int Pending;                                  // rows that differ from the firewall until Apply
    public List<string> BestPingByRegion = new List<string>();
    public List<string> Analyzer = new List<string>();      // city, Live route, last match, bufferbloat, updates
    public List<string> RecentLog = new List<string>();
}

// A short plain-text report to paste into a message when something isn't working. Windows user folders
// (which contain the account name) are masked before it leaves the app.
static class DiagnosticsReport
{
    public const int MaxLogLines = 60;

    public static string Build(ReportData data, string userProfilePath)
    {
        var sb = new StringBuilder();
        sb.AppendLine(AppInfo.Name + " " + data.AppVersion + " · report from "
                      + data.LocalTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                      + " (UTC" + data.LocalTime.ToString("zzz", CultureInfo.InvariantCulture) + ")");
        sb.AppendLine("System: " + Or(data.System, "unknown"));
        sb.AppendLine("Firewall: " + Or(data.Firewall, "not checked yet"));
        sb.AppendLine("Relay list: " + Or(data.RelayList, "not loaded"));
        sb.AppendLine("Deadlock: " + Or(data.Game, "unknown"));
        sb.AppendLine("Self-test: " + Or(data.SelfTest, "not run this session"));

        sb.AppendLine();
        AppendList(sb, "Blocks", data.Blocks);
        if (data.TurnedOff.Count > 0)
            sb.AppendLine("Turned off because Windows wouldn't delete them (they block nothing): " + string.Join(", ", data.TurnedOff));
        AppendList(sb, "Ticked, waiting for Apply", data.Waiting);
        sb.AppendLine("Pending changes: " + (data.Pending == 0 ? "none" : data.Pending.ToString(CultureInfo.InvariantCulture)));
        sb.AppendLine("Best ping by region: " + (data.BestPingByRegion.Count == 0 ? "none yet" : string.Join(" · ", data.BestPingByRegion)));
        if (data.Analyzer.Count > 0)
        {
            sb.AppendLine("Connection analyzer:");
            foreach (string line in data.Analyzer)
                sb.AppendLine("  " + line);
        }

        List<string> log = data.RecentLog.Skip(Math.Max(0, data.RecentLog.Count - MaxLogLines)).ToList();
        sb.AppendLine();
        sb.AppendLine("Recent log (last " + log.Count + (log.Count == 1 ? " line):" : " lines):"));
        foreach (string line in log)
            sb.AppendLine("  " + line);

        return Sanitize(sb.ToString(), userProfilePath);
    }

    static void AppendList(StringBuilder sb, string title, List<string> lines)
    {
        if (lines.Count == 0)
        {
            sb.AppendLine(title + ": none");
            return;
        }
        sb.AppendLine(title + " (" + lines.Count + "):");
        foreach (string line in lines)
            sb.AppendLine("  " + line);
    }

    // Replaces the user's profile folder (C:\Users\<name>) with %USERPROFILE%, and any other
    // \Users\<name> path with \Users\<user>.
    public static string Sanitize(string text, string userProfilePath)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        // Only whole folder names match, so C:\Users\Bob doesn't touch C:\Users\Bobby.
        string profile = (userProfilePath ?? "").TrimEnd('\\', '/');
        if (profile.Length > 3)
            text = Regex.Replace(text, Regex.Escape(profile) + @"(?=[\\/""'\r\n]|$)", "%USERPROFILE%", RegexOptions.IgnoreCase);
        return Regex.Replace(text, @"([\\/])Users([\\/])[^\\/\r\n]+", "$1Users$2<user>", RegexOptions.IgnoreCase);
    }

    static string Or(string value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
}
