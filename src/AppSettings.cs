using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

// Saved in %LOCALAPPDATA%\DeadlockServerBlocker\settings.txt as plain key=value lines.
sealed class AppSettings
{
    public bool AutoUnblock { get; set; } = true;

    // 1.11.0: install new versions without asking, once Deadlock is closed and the app isn't in use.
    public bool AutoUpdate { get; set; } = true;

    // Every location this app has ever blocked; used to find its rules by name if listing them fails.
    public HashSet<string> KnownCodes { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    static string FilePath => Path.Combine(AppInfo.DataDir, "settings.txt");

    // Why the saved settings couldn't be read (defaults are used then), for the log.
    public string LoadProblem { get; private set; }

    public static AppSettings Load()
    {
        var settings = new AppSettings();
        try
        {
            if (File.Exists(FilePath))
                settings.Read(File.ReadAllLines(FilePath));
        }
        catch (Exception ex)
        {
            settings.LoadProblem = ex.Message;
        }
        return settings;
    }

    // Unknown keys are skipped, so older and newer versions can share the file.
    public void Read(IEnumerable<string> lines)
    {
        foreach (string line in lines)
        {
            int eq = line.IndexOf('=');
            if (eq <= 0)
                continue;

            string key = line.Substring(0, eq).Trim();
            string value = line.Substring(eq + 1).Trim();
            if (key == "autoUnblock")
            {
                AutoUnblock = !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
            }
            else if (key == "autoUpdate")
            {
                AutoUpdate = !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
            }
            else if (key == "knownCodes")
            {
                foreach (string code in value.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (SdrConfigParser.IsSafeCode(code.Trim()))
                        KnownCodes.Add(code.Trim());
                }
            }
        }
    }

    public string[] Lines() => new[]
    {
        "autoUnblock=" + (AutoUnblock ? "true" : "false"),
        "autoUpdate=" + (AutoUpdate ? "true" : "false"),
        "knownCodes=" + string.Join(",", KnownCodes.OrderBy(c => c, StringComparer.Ordinal))
    };

    public bool Save(out string problem)
    {
        problem = null;
        try
        {
            File.WriteAllLines(FilePath, Lines());
            return true;
        }
        catch (Exception ex)
        {
            problem = ex.Message;
            return false;
        }
    }
}

// Everything the app logs, at %LOCALAPPDATA%\DeadlockServerBlocker\log.txt, one stamped line per entry.
// Past about 1 MB the file becomes log.old.txt (replacing the one before) and a new log.txt starts.
static class FileLog
{
    const long MaxBytes = 1000000;
    static readonly object Gate = new object();

    public static string PathName => Path.Combine(AppInfo.DataDir, "log.txt");
    public static string OldPathName => Path.Combine(AppInfo.DataDir, "log.old.txt");

    // "2026-11-25 13:00:16", the start of every line in the file.
    public static string Stamp(DateTime when) => when.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public static void Write(string message) => Write(DateTime.Now, message);

    public static void Write(DateTime when, string message) => Append(PathName, OldPathName, Stamp(when) + "  " + message, MaxBytes);

    // The file work behind Write, taking paths so tests can use a temporary folder.
    public static void Append(string path, string oldPath, string line, long maxBytes)
    {
        try
        {
            lock (Gate)
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length > maxBytes)
                {
                    File.Delete(oldPath);
                    File.Move(path, oldPath);
                }
                File.AppendAllText(path, line + Environment.NewLine);
            }
        }
        catch (Exception)
        {
            // Logging must never take the app down.
        }
    }
}
