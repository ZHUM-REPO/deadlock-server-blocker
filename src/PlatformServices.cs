using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using System.Windows.Forms;
using Microsoft.Win32;

// The Windows-only pieces. tests/demo replaces this file with fakes to run the UI on Linux.
static class PlatformServices
{
    public static bool IsElevated()
    {
        using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    // Starts a second copy through UAC. Returns false if the person declines the prompt.
    public static bool TryRelaunchElevated()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Application.ExecutablePath) { UseShellExecute = true, Verb = "runas" });
            return true;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    public static IFirewall CreateFirewall() => new WindowsFirewall();
    public static IPinger CreatePinger() => new IcmpPinger();
    public static IProcessProbe CreateProcessProbe() => new DeadlockProcessProbe();

    // Live route reads Windows' own network events; the analyzer's pings and traceroute use ICMP.
    public static IUdpEventSource CreateUdpEventSource() => new EtwUdpEventSource();
    public static IProber CreateProber() => new IcmpProber();
    public static ILoadGenerator CreateLoadGenerator() => new CloudflareLoad("DeadlockServerBlocker/" + AppInfo.Version);

    // How long nobody must have used the app before a new version installs itself.
    public static TimeSpan AutoUpdateIdle => TimeSpan.FromMinutes(1);

    // The real app asks GitHub; tests/demo swaps in a pretend release.
    public static void ConfigureUpdater(SelfUpdater updater) { }

    // For the report, e.g. "Windows 11 23H2 (build 22631.4460), 64-bit, .NET Framework 4.8.1 (release 533325)".
    public static string DescribeSystem()
    {
        string windows;
        try
        {
            using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (RegistryKey key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
            {
                string build = key?.GetValue("CurrentBuild") as string;
                string display = (key?.GetValue("DisplayVersion") ?? key?.GetValue("ReleaseId")) as string;   // ReleaseId before 20H2
                object ubr = key?.GetValue("UBR");
                int.TryParse(build, NumberStyles.Integer, CultureInfo.InvariantCulture, out int buildNumber);
                windows = (buildNumber >= 22000 ? "Windows 11" : "Windows 10")   // Windows 11 still reports "Windows 10" as its product name
                          + (string.IsNullOrEmpty(display) ? "" : " " + display)
                          + (string.IsNullOrEmpty(build) ? "" : " (build " + build + (ubr == null ? "" : "." + ubr) + ")");
            }
        }
        catch (Exception)
        {
            windows = Environment.OSVersion.VersionString;
        }
        return windows + ", " + (Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit") + ", " + DescribeDotNet();
    }

    static string DescribeDotNet()
    {
        try
        {
            using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (RegistryKey key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full"))
            {
                if (key?.GetValue("Release") is int release)
                {
                    string version = release >= 533320 ? "4.8.1" : release >= 528040 ? "4.8" : release >= 461808 ? "4.7.2" : "older than 4.7.2";
                    return ".NET Framework " + version + " (release " + release.ToString(CultureInfo.InvariantCulture) + ")";
                }
            }
        }
        catch (Exception)
        {
            // fall through
        }
        return ".NET Framework (version unknown)";
    }
}
