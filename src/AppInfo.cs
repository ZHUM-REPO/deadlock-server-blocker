using System;
using System.IO;
using System.Linq;
using System.Reflection;

// Names shared by the UI, the firewall rules and the data folder.
static class AppInfo
{
    public const string Name = "Deadlock Server Blocker";

    // Comes from <Version> in the .csproj, so a release only needs the version changed in one place.
    public static readonly string Version = CleanVersion(
        typeof(AppInfo).Assembly
            .GetCustomAttributes(typeof(AssemblyInformationalVersionAttribute), false)
            .OfType<AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion);

    // Every rule this app creates is named "<RulePrefix><location code>" (e.g. "Deadlock Server Blocker - fra")
    // and grouped under RuleGroup, so the app only ever finds, changes or deletes its own rules.
    public const string RulePrefix = "Deadlock Server Blocker - ";
    public const string RuleGroup = "Deadlock Server Blocker";

    // %LOCALAPPDATA%\DeadlockServerBlocker: settings, the saved relay list and the log.
    public static string DataDir
    {
        get
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeadlockServerBlocker");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    // Newer SDKs can append the source revision ("1.1.0+3f2c9e1"); only the version number is shown.
    public static string CleanVersion(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "0.0.0";
        int plus = raw.IndexOf('+');
        return (plus >= 0 ? raw.Substring(0, plus) : raw).Trim();
    }
}
