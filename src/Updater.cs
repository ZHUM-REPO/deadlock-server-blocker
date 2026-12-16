using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

// A version published on GitHub.
sealed class ReleaseInfo
{
    public Version Version;
    public string Tag;          // "v1.10.0"
    public string Notes;        // the release notes as written on GitHub
    public string PageUrl;
    public string ExeName;      // "DeadlockServerBlocker-1.10.0.exe"
    public string ExeUrl;
    public long ExeSize;
    public string ChecksumUrl;  // "<exe name>.sha256": the SHA-256 of the exe, made by the build

    public string VersionText => VersionNumbers.Format(Version);
}

static class VersionNumbers
{
    // "1.10.0" or "v1.10.0" (three numbers). Version compares numerically, so 1.10.0 comes after 1.9.0.
    public static bool TryParse(string text, out Version version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        Match m = Regex.Match(text.Trim(), @"^v?(\d{1,5})\.(\d{1,5})\.(\d{1,5})$");
        if (!m.Success)
            return false;
        version = new Version(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                              int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                              int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture));
        return true;
    }

    public static string Format(Version v) => v == null ? "?" : v.Major + "." + v.Minor + "." + v.Build;
}

// Updates come from the latest release of github.com/ZHUM-REPO/deadlock-server-blocker. Each release is built
// and tested on Windows by GitHub Actions, which attaches the exe and its SHA-256.
static class UpdateFeed
{
    public const string Repository = "ZHUM-REPO/deadlock-server-blocker";
    public static string LatestReleaseApi => "https://api.github.com/repos/" + Repository + "/releases/latest";
    public static string ReleasesPage => "https://github.com/" + Repository + "/releases";

    public static string ExeNameFor(Version v) => "DeadlockServerBlocker-" + VersionNumbers.Format(v) + ".exe";

    // GitHub's "latest release" answer. Null when it isn't a usable release (a draft, a pre-release, an
    // unexpected tag, or no exe and checksum attached yet, e.g. while the build is still uploading them).
    public static ReleaseInfo ParseRelease(string json)
    {
        var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        if (!(serializer.DeserializeObject(json) is Dictionary<string, object> root))
            throw new FormatException("GitHub's answer isn't a JSON object.");
        if (IsTrue(root, "draft") || IsTrue(root, "prerelease"))
            return null;
        string tag = root.TryGetValue("tag_name", out object tagValue) ? tagValue as string : null;
        if (!VersionNumbers.TryParse(tag, out Version version))
            return null;

        var release = new ReleaseInfo
        {
            Version = version,
            Tag = tag,
            Notes = root.TryGetValue("body", out object body) ? body as string ?? "" : "",
            PageUrl = root.TryGetValue("html_url", out object page) ? page as string : null,
            ExeName = ExeNameFor(version),
        };
        if (root.TryGetValue("assets", out object assetsValue) && assetsValue is IEnumerable assets && !(assetsValue is string))
        {
            foreach (object item in assets)
            {
                if (!(item is Dictionary<string, object> asset))
                    continue;
                string name = asset.TryGetValue("name", out object n) ? n as string : null;
                string url = asset.TryGetValue("browser_download_url", out object u) ? u as string : null;
                if (name == null || !IsGitHubDownload(url))
                    continue;
                if (string.Equals(name, release.ExeName, StringComparison.OrdinalIgnoreCase))
                {
                    release.ExeUrl = url;
                    release.ExeSize = asset.TryGetValue("size", out object size) ? Convert.ToInt64(size, CultureInfo.InvariantCulture) : 0;
                }
                else if (string.Equals(name, release.ExeName + ".sha256", StringComparison.OrdinalIgnoreCase))
                {
                    release.ChecksumUrl = url;
                }
            }
        }
        return release.ExeUrl != null && release.ChecksumUrl != null ? release : null;
    }

    // Only files GitHub itself serves for this repository are ever downloaded.
    static bool IsGitHubDownload(string url) =>
        url != null && url.StartsWith("https://github.com/" + Repository + "/releases/download/", StringComparison.OrdinalIgnoreCase);

    static bool IsTrue(Dictionary<string, object> root, string key) => root.TryGetValue(key, out object v) && v is bool b && b;

    // The hash from a "<sha256>  <file name>" line (the format sha256sum writes).
    public static string ParseChecksum(string text)
    {
        Match m = Regex.Match(text ?? "", @"\b([0-9a-fA-F]{64})\b");
        return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
    }

    // The release notes as plain text for the update question: no Markdown markers, at most maxLines lines.
    public static string Summary(string notes, int maxLines = 8)
    {
        var lines = new List<string>();
        foreach (string raw in (notes ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0)
                continue;
            line = Regex.Replace(line, @"^#+\s*", "");
            line = Regex.Replace(line, @"^[-*]\s+", "• ");
            line = line.Replace("**", "").Replace("`", "");
            line = Regex.Replace(line, @"\[([^\]]+)\]\([^)]+\)", "$1");   // [text](link) -> text
            if (line.Length > 160)
                line = line.Substring(0, 157) + "…";
            lines.Add(line);
        }
        if (lines.Count > maxLines)
            return string.Join("\n", lines.Take(maxLines)) + "\n…";
        return string.Join("\n", lines);
    }
}

// Checks for, downloads and verifies a newer version. Runs on a worker thread.
sealed class SelfUpdater
{
    // Replaceable in tests.
    public Func<string, string> GetText = Http.GetText;
    public Action<string, string, Action<int>> DownloadFile = Http.Download;

    // The newest release when it's newer than `current`; null when there's nothing newer.
    public ReleaseInfo FindNewer(Version current)
    {
        ReleaseInfo latest = UpdateFeed.ParseRelease(GetText(UpdateFeed.LatestReleaseApi));
        return latest != null && latest.Version > current ? latest : null;
    }

    // Downloads the exe next to the running one (same drive, so it can be moved into place) and checks it:
    // the SHA-256 must match the one published with it, and it must be this app at the expected version.
    // Returns the path of the checked file.
    public string Download(ReleaseInfo release, string folder, Action<int> percent)
    {
        string expected = UpdateFeed.ParseChecksum(GetText(release.ChecksumUrl));
        if (expected == null)
            throw new InvalidDataException("The release's checksum file is unreadable.");

        string part = Path.Combine(folder, release.ExeName + ".part");
        DeleteIfThere(part);
        DownloadFile(release.ExeUrl, part, percent);
        try
        {
            string actual = Sha256Of(part);
            if (actual != expected)
                throw new InvalidDataException("The download doesn't match its published checksum, so it wasn't used. Try again later.");
            VerifyIsThisApp(part, release.Version);
            return part;
        }
        catch
        {
            DeleteIfThere(part);
            throw;
        }
    }

    public static string Sha256Of(string path)
    {
        using (SHA256 sha = SHA256.Create())
        using (FileStream stream = File.OpenRead(path))
            return string.Concat(sha.ComputeHash(stream).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
    }

    // Reads the file's .NET identity without running it.
    public static void VerifyIsThisApp(string path, Version expected)
    {
        AssemblyName name;
        try
        {
            name = AssemblyName.GetAssemblyName(path);
        }
        catch (Exception ex)
        {
            throw new InvalidDataException("The download isn't a .NET program (" + ex.Message + ").");
        }
        if (!string.Equals(name.Name, "DeadlockServerBlocker", StringComparison.Ordinal))
            throw new InvalidDataException("The download is a different program (" + name.Name + ").");
        if (name.Version == null || name.Version.Major != expected.Major || name.Version.Minor != expected.Minor || name.Version.Build != expected.Build)
            throw new InvalidDataException("The download is version " + name.Version + ", not " + VersionNumbers.Format(expected) + ".");
    }

    static void DeleteIfThere(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception)
        {
            // A leftover partial download is cleaned up next time.
        }
    }
}

// The file moves of an update, apart from the window so they can be tested with plain files.
sealed class UpdatePlan
{
    public string CurrentExe;       // the running exe
    public string NewExe;           // where the new version goes
    public string Backup;           // the running exe renamed out of the way when the new one takes its name; else null
    public string ToDeleteLater;    // what the new version deletes once this one has exited
}

static class UpdateInstaller
{
    static readonly Regex VersionedName = new Regex(@"^DeadlockServerBlocker-\d+\.\d+\.\d+\.exe$", RegexOptions.IgnoreCase);

    // "DeadlockServerBlocker-1.9.0.exe" becomes "DeadlockServerBlocker-1.10.0.exe" in the same folder, so the
    // file name keeps saying which version it is. Any other name (e.g. one you chose) is kept as it is.
    public static UpdatePlan Plan(string currentExe, Version newVersion)
    {
        string folder = Path.GetDirectoryName(currentExe);
        string name = Path.GetFileName(currentExe);
        var plan = new UpdatePlan { CurrentExe = currentExe };
        if (VersionedName.IsMatch(name))
        {
            plan.NewExe = Path.Combine(folder, UpdateFeed.ExeNameFor(newVersion));
            if (string.Equals(plan.NewExe, currentExe, StringComparison.OrdinalIgnoreCase))
            {
                plan.Backup = currentExe + ".old";
                plan.ToDeleteLater = plan.Backup;
            }
            else
            {
                plan.ToDeleteLater = currentExe;
            }
        }
        else
        {
            plan.NewExe = currentExe;
            plan.Backup = currentExe + ".old";
            plan.ToDeleteLater = plan.Backup;
        }
        return plan;
    }

    // Windows lets a running exe be renamed but not overwritten, so when the new version takes the same name the
    // running one is renamed first. If any step fails, what was done is undone before the error is passed on.
    public static void Install(UpdatePlan plan, string downloaded)
    {
        bool movedAside = false;
        try
        {
            if (plan.Backup != null)
            {
                if (File.Exists(plan.Backup))
                    File.Delete(plan.Backup);
                File.Move(plan.CurrentExe, plan.Backup);
                movedAside = true;
            }
            else if (File.Exists(plan.NewExe))
            {
                File.Delete(plan.NewExe);   // a copy of the new version downloaded by hand earlier
            }
            File.Move(downloaded, plan.NewExe);
        }
        catch
        {
            if (movedAside && !File.Exists(plan.CurrentExe))
            {
                try { File.Move(plan.Backup, plan.CurrentExe); }
                catch (Exception) { /* nothing more can be done; the error below explains */ }
            }
            throw;
        }
    }

    // Puts things back when the new version couldn't be started.
    public static void Rollback(UpdatePlan plan)
    {
        if (plan.Backup != null && File.Exists(plan.Backup))
        {
            if (File.Exists(plan.CurrentExe))
                File.Delete(plan.CurrentExe);
            File.Move(plan.Backup, plan.CurrentExe);
        }
        else if (!string.Equals(plan.NewExe, plan.CurrentExe, StringComparison.OrdinalIgnoreCase) && File.Exists(plan.NewExe))
        {
            File.Delete(plan.NewExe);
        }
    }

    // Partial downloads left by an update that was interrupted. Only this app's own ".exe.part" files.
    public static List<string> LeftoverDownloads(string folder)
    {
        try
        {
            return Directory.GetFiles(folder, "DeadlockServerBlocker-*.exe.part").ToList();
        }
        catch (Exception)
        {
            return new List<string>();
        }
    }
}

// How the new version learns what to clean up: "--after-update <old exe path> <old process id> <old version>".
sealed class UpdateHandover
{
    public const string Flag = "--after-update";
    public const string MinimizedFlag = "--minimized";   // 1.11.0: an automatic update while the window was out of sight
    public string OldExe;
    public int OldProcessId;
    public string FromVersion;
    public bool StartMinimized;

    // 1.9.0 and 1.10.0 pass only the first three values, so the flag after them stays optional.
    public static string Arguments(string oldExe, int processId, string fromVersion, bool minimized = false) =>
        Flag + " \"" + oldExe + "\" " + processId.ToString(CultureInfo.InvariantCulture) + " " + fromVersion + (minimized ? " " + MinimizedFlag : "");

    public static UpdateHandover Parse(string[] args)
    {
        if (args == null)
            return null;
        int i = Array.IndexOf(args, Flag);
        if (i < 0 || args.Length < i + 4)   // the flag plus its three values
            return null;
        if (!int.TryParse(args[i + 2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) || pid <= 0)
            return null;
        string oldExe = args[i + 1];
        if (string.IsNullOrWhiteSpace(oldExe) || !Path.IsPathRooted(oldExe))
            return null;
        return new UpdateHandover
        {
            OldExe = oldExe, OldProcessId = pid, FromVersion = args[i + 3],
            StartMinimized = Array.IndexOf(args, MinimizedFlag, i + 4) >= 0
        };
    }

    // The old version closes right after starting this one; wait for it so the two never run at once.
    public void WaitForOldVersion(TimeSpan limit)
    {
        try
        {
            using (Process old = Process.GetProcessById(OldProcessId))
                old.WaitForExit((int)limit.TotalMilliseconds);
        }
        catch (ArgumentException)
        {
            // Already gone.
        }
        catch (InvalidOperationException)
        {
            // Already gone.
        }
    }

    // Deletes the old version's file, retrying briefly in case Windows or an antivirus still has it open.
    // Returns null on success, otherwise why it couldn't.
    public string DeleteOldExe(string runningExe)
    {
        if (string.Equals(Path.GetFullPath(OldExe), Path.GetFullPath(runningExe), StringComparison.OrdinalIgnoreCase))
            return null;   // never delete the version that's running
        string lastError = null;
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (File.Exists(OldExe))
                    File.Delete(OldExe);
                return null;
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
                Thread.Sleep(500);
            }
        }
        return lastError;
    }
}

// Plain HTTPS GETs with the app's name as User-Agent, which GitHub's API requires.
static class Http
{
    public static string GetText(string url)
    {
        HttpWebRequest request = Create(url);
        request.Accept = "application/vnd.github+json, text/plain, */*";
        using (var response = (HttpWebResponse)request.GetResponse())
        using (Stream stream = response.GetResponseStream())
        using (var reader = new StreamReader(stream, Encoding.UTF8))
            return reader.ReadToEnd();
    }

    public static void Download(string url, string path, Action<int> percent)
    {
        HttpWebRequest request = Create(url);
        using (var response = (HttpWebResponse)request.GetResponse())
        using (Stream input = response.GetResponseStream())
        using (FileStream output = File.Create(path))
        {
            long total = response.ContentLength;
            long done = 0;
            int lastPercent = -1;
            var buffer = new byte[81920];
            int n;
            while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                output.Write(buffer, 0, n);
                done += n;
                if (total > 0 && percent != null)
                {
                    int p = (int)(done * 100 / total);
                    if (p != lastPercent)
                    {
                        lastPercent = p;
                        percent(p);
                    }
                }
            }
        }
    }

    static HttpWebRequest Create(string url)
    {
        var request = (HttpWebRequest)WebRequest.Create(url);
        request.Method = "GET";
        request.Timeout = 30000;
        request.ReadWriteTimeout = 30000;
        request.UserAgent = "DeadlockServerBlocker/" + AppInfo.Version;
        request.AllowAutoRedirect = true;   // release files redirect to GitHub's download servers
        return request;
    }
}

// The new version's release notes, left in the data folder by the update so the restarted app can show what's new.
sealed class UpdateNoteData
{
    public bool Automatic;
    public string Notes;
}

static class UpdateNotes
{
    public const string FileName = "update-notes.txt";

    public static void Save(string folder, Version version, bool automatic, string notes)
    {
        File.WriteAllText(Path.Combine(folder, FileName),
                          "version=" + VersionNumbers.Format(version) + "\nautomatic=" + (automatic ? "true" : "false") + "\n\n" + (notes ?? ""),
                          new UTF8Encoding(false));
    }

    // The notes left for `version`, or null when there are none for it. The file is removed either way, so
    // notes never show up for the wrong version.
    public static UpdateNoteData Take(string folder, Version version)
    {
        string path = Path.Combine(folder, FileName);
        if (!File.Exists(path))
            return null;
        string text;
        try
        {
            text = File.ReadAllText(path).Replace("\r\n", "\n");
        }
        finally
        {
            Discard(folder);
        }

        int split = text.IndexOf("\n\n", StringComparison.Ordinal);
        string header = split < 0 ? text : text.Substring(0, split);
        string savedVersion = null;
        bool automatic = false;
        foreach (string line in header.Split('\n'))
        {
            if (line.StartsWith("version=", StringComparison.Ordinal))
                savedVersion = line.Substring("version=".Length).Trim();
            else if (line.StartsWith("automatic=", StringComparison.Ordinal))
                automatic = line.Substring("automatic=".Length).Trim() == "true";
        }
        if (!VersionNumbers.TryParse(savedVersion, out Version saved) || saved != version)
            return null;
        return new UpdateNoteData { Automatic = automatic, Notes = split < 0 ? "" : text.Substring(split + 2) };
    }

    public static void Discard(string folder)
    {
        try
        {
            File.Delete(Path.Combine(folder, FileName));
        }
        catch (Exception)
        {
            // gone already, or removed next time
        }
    }
}
