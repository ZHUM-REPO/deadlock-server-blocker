using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

// Tests for 1.9.0's updates from GitHub: reading the release, comparing versions, checking the download,
// the file swap and its undo, and the hand-over arguments. Run from TestRunner.
static class UpdaterTests
{
    static Action<string, bool, string> report;

    static void Check(string name, bool ok, string detail = null) => report("updater: " + name, ok, detail);

    const string Base = "https://github.com/ZHUM-REPO/deadlock-server-blocker/releases/download/";

    public static void Run(Action<string, bool, string> check)
    {
        report = check;
        Versions();
        Releases();
        Checksums();
        Summaries();
        FindingAndDownloading();
        Installing();
        Handover();
    }

    static string ReleaseJson(string tag, bool draft = false, bool prerelease = false, bool withExe = true, bool withSum = true, string host = null)
    {
        string version = tag.TrimStart('v');
        string prefix = host ?? Base + tag + "/";
        var assets = new List<string>();
        if (withExe)
            assets.Add("{\"name\":\"DeadlockServerBlocker-" + version + ".exe\",\"size\":198144,\"browser_download_url\":\"" + prefix + "DeadlockServerBlocker-" + version + ".exe\"}");
        if (withSum)
            assets.Add("{\"name\":\"DeadlockServerBlocker-" + version + ".exe.sha256\",\"size\":100,\"browser_download_url\":\"" + prefix + "DeadlockServerBlocker-" + version + ".exe.sha256\"}");
        assets.Add("{\"name\":\"DeadlockServerBlocker-" + version + "-source.zip\",\"size\":120000,\"browser_download_url\":\"" + prefix + "DeadlockServerBlocker-" + version + "-source.zip\"}");
        return "{\"tag_name\":\"" + tag + "\",\"draft\":" + (draft ? "true" : "false") + ",\"prerelease\":" + (prerelease ? "true" : "false")
               + ",\"html_url\":\"https://github.com/ZHUM-REPO/deadlock-server-blocker/releases/tag/" + tag + "\""
               + ",\"body\":\"## What's new\\r\\n- **Live route** shows the relay\\r\\n- Fixes `a bug` [details](https://example.com)\""
               + ",\"assets\":[" + string.Join(",", assets) + "]}";
    }

    static void Versions()
    {
        Check("version with v", VersionNumbers.TryParse("v1.10.0", out Version v) && v == new Version(1, 10, 0));
        Check("version without v", VersionNumbers.TryParse("1.9.0", out v) && v == new Version(1, 9, 0));
        foreach (string bad in new[] { "1.9", "1.9.0.1", "x1.9.0", "1.9.0-beta", "", null, " " })
            Check("rejects version '" + bad + "'", !VersionNumbers.TryParse(bad, out v));
        Check("1.10.0 is newer than 1.9.0", new Version(1, 10, 0) > new Version(1, 9, 0));
        Check("format", VersionNumbers.Format(new Version(1, 10, 0)) == "1.10.0" && VersionNumbers.Format(null) == "?");
        Check("exe name", UpdateFeed.ExeNameFor(new Version(1, 10, 0)) == "DeadlockServerBlocker-1.10.0.exe");
        Check("this build's version parses", VersionNumbers.TryParse(AppInfo.Version, out v) || AppInfo.Version == "0.0.0", AppInfo.Version);
    }

    static void Releases()
    {
        ReleaseInfo r = UpdateFeed.ParseRelease(ReleaseJson("v1.10.0"));
        Check("release: version", r != null && r.Version == new Version(1, 10, 0) && r.VersionText == "1.10.0");
        Check("release: exe and checksum found", r != null && r.ExeUrl == Base + "v1.10.0/DeadlockServerBlocker-1.10.0.exe"
              && r.ChecksumUrl == Base + "v1.10.0/DeadlockServerBlocker-1.10.0.exe.sha256" && r.ExeSize == 198144);
        Check("release: notes and page", r != null && r.Notes.Contains("Live route") && r.PageUrl.EndsWith("/releases/tag/v1.10.0"));
        Check("release: drafts ignored", UpdateFeed.ParseRelease(ReleaseJson("v1.10.0", draft: true)) == null);
        Check("release: pre-releases ignored", UpdateFeed.ParseRelease(ReleaseJson("v1.10.0", prerelease: true)) == null);
        Check("release: no exe yet means no update", UpdateFeed.ParseRelease(ReleaseJson("v1.10.0", withExe: false)) == null);
        Check("release: no checksum means no update", UpdateFeed.ParseRelease(ReleaseJson("v1.10.0", withSum: false)) == null);
        Check("release: files from anywhere else are ignored", UpdateFeed.ParseRelease(ReleaseJson("v1.10.0", host: "https://example.com/")) == null);
        Check("release: other repositories' files are ignored",
              UpdateFeed.ParseRelease(ReleaseJson("v1.10.0", host: "https://github.com/someone/else/releases/download/v1.10.0/")) == null);
        Check("release: odd tag ignored", UpdateFeed.ParseRelease(ReleaseJson("latest")) == null);
        bool threw = false;
        try { UpdateFeed.ParseRelease("[1,2]"); }
        catch (FormatException) { threw = true; }
        Check("release: non-object answer is an error", threw);
    }

    static void Checksums()
    {
        string hash = new string('a', 32) + new string('F', 32);
        Check("checksum: sha256sum format", UpdateFeed.ParseChecksum(hash + "  DeadlockServerBlocker-1.10.0.exe\n") == hash.ToLowerInvariant());
        Check("checksum: hash alone", UpdateFeed.ParseChecksum(hash) == hash.ToLowerInvariant());
        Check("checksum: too short", UpdateFeed.ParseChecksum("abc123  file") == null);
        Check("checksum: empty", UpdateFeed.ParseChecksum("") == null && UpdateFeed.ParseChecksum(null) == null);
    }

    static void Summaries()
    {
        string s = UpdateFeed.Summary("## What's new\r\n\r\n- **Live route** shows the relay\r\n- Fixes `a bug` [details](https://example.com)");
        Check("summary: plain text", s == "What's new\n• Live route shows the relay\n• Fixes a bug details", s);
        string many = string.Join("\n", Enumerable.Range(1, 20).Select(i => "- line " + i));
        string cut = UpdateFeed.Summary(many, 5);
        Check("summary: capped", cut.Split('\n').Length == 6 && cut.EndsWith("…"), cut);
        Check("summary: empty", UpdateFeed.Summary(null) == "" && UpdateFeed.Summary("") == "");
    }

    // A real .NET assembly with this app's name and a chosen version, so the identity check can be tested.
    static byte[] FakeAppBytes(string name, Version version)
    {
        string dir = Path.Combine(Path.GetTempPath(), "dsb-fakeapp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var assemblyName = new AssemblyName(name) { Version = version };
            AssemblyBuilder builder = AppDomain.CurrentDomain.DefineDynamicAssembly(assemblyName, AssemblyBuilderAccess.Save, dir);
            builder.DefineDynamicModule(name, name + ".dll");
            builder.Save(name + ".dll");
            return File.ReadAllBytes(Path.Combine(dir, name + ".dll"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    static void FindingAndDownloading()
    {
        var updater = new SelfUpdater { GetText = url => ReleaseJson("v1.10.0") };
        Check("find: newer release found", updater.FindNewer(new Version(1, 9, 0))?.Version == new Version(1, 10, 0));
        Check("find: same version isn't an update", updater.FindNewer(new Version(1, 10, 0)) == null);
        Check("find: older release isn't an update", updater.FindNewer(new Version(1, 11, 0)) == null);

        string dir = Path.Combine(Path.GetTempPath(), "dsb-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            byte[] good = FakeAppBytes("DeadlockServerBlocker", new Version(1, 10, 0, 0));
            string goodHash;
            string tmp = Path.Combine(dir, "x.bin");
            File.WriteAllBytes(tmp, good);
            goodHash = SelfUpdater.Sha256Of(tmp);
            File.Delete(tmp);

            ReleaseInfo release = UpdateFeed.ParseRelease(ReleaseJson("v1.10.0"));
            byte[] served = good;
            string servedSum = goodHash + "  DeadlockServerBlocker-1.10.0.exe";
            var progress = new List<int>();
            var downloader = new SelfUpdater
            {
                GetText = url => url == release.ChecksumUrl ? servedSum : ReleaseJson("v1.10.0"),
                DownloadFile = (url, target, percent) =>
                {
                    if (url != release.ExeUrl)
                        throw new InvalidOperationException("wrong url " + url);
                    File.WriteAllBytes(target, served);
                    percent?.Invoke(50);
                    percent?.Invoke(100);
                },
            };
            string path = downloader.Download(release, dir, progress.Add);
            Check("download: checked file kept", File.Exists(path) && path.EndsWith("DeadlockServerBlocker-1.10.0.exe.part") && progress.SequenceEqual(new[] { 50, 100 }));
            File.Delete(path);

            served = good.Concat(new byte[] { 0 }).ToArray();   // a byte too many: checksum no longer matches
            Check("download: wrong checksum rejected and deleted", Throws<InvalidDataException>(() => downloader.Download(release, dir, null), "checksum")
                  && !File.Exists(Path.Combine(dir, "DeadlockServerBlocker-1.10.0.exe.part")));

            served = FakeAppBytes("SomethingElse", new Version(1, 10, 0, 0));
            File.WriteAllBytes(tmp, served);
            servedSum = SelfUpdater.Sha256Of(tmp);
            File.Delete(tmp);
            Check("download: a different program is rejected", Throws<InvalidDataException>(() => downloader.Download(release, dir, null), "different program"));

            served = FakeAppBytes("DeadlockServerBlocker", new Version(1, 9, 0, 0));
            File.WriteAllBytes(tmp, served);
            servedSum = SelfUpdater.Sha256Of(tmp);
            File.Delete(tmp);
            Check("download: the wrong version is rejected", Throws<InvalidDataException>(() => downloader.Download(release, dir, null), "version"));

            served = new byte[] { 1, 2, 3 };
            File.WriteAllBytes(tmp, served);
            servedSum = SelfUpdater.Sha256Of(tmp);
            File.Delete(tmp);
            Check("download: not a program at all is rejected", Throws<InvalidDataException>(() => downloader.Download(release, dir, null), ".NET"));

            servedSum = "not a checksum";
            Check("download: unreadable checksum file", Throws<InvalidDataException>(() => downloader.Download(release, dir, null), "checksum"));
            Check("download: nothing left behind", !Directory.GetFiles(dir).Any(), string.Join(",", Directory.GetFiles(dir)));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    static bool Throws<T>(Action action, string messagePart) where T : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (T ex)
        {
            return ex.Message.IndexOf(messagePart, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }

    static void Installing()
    {
        string dir = Path.Combine(Path.GetTempPath(), "dsb-install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var v110 = new Version(1, 10, 0);

            // Versioned name: the new file gets the new version's name; the old one is deleted by the new version later.
            string current = Path.Combine(dir, "DeadlockServerBlocker-1.9.0.exe");
            File.WriteAllText(current, "old");
            UpdatePlan plan = UpdateInstaller.Plan(current, v110);
            Check("plan: versioned name follows the version", plan.NewExe == Path.Combine(dir, "DeadlockServerBlocker-1.10.0.exe")
                  && plan.Backup == null && plan.ToDeleteLater == current);
            string part = Path.Combine(dir, "DeadlockServerBlocker-1.10.0.exe.part");
            File.WriteAllText(part, "new");
            File.WriteAllText(plan.NewExe, "downloaded by hand earlier");
            UpdateInstaller.Install(plan, part);
            Check("install: new version in place", File.ReadAllText(plan.NewExe) == "new" && File.ReadAllText(current) == "old" && !File.Exists(part));
            UpdateInstaller.Rollback(plan);
            Check("rollback: new file removed, old untouched", !File.Exists(plan.NewExe) && File.ReadAllText(current) == "old");
            File.Delete(current);

            // Any other name stays: the running file is renamed out of the way first.
            current = Path.Combine(dir, "Blocker.exe");
            File.WriteAllText(current, "old");
            plan = UpdateInstaller.Plan(current, v110);
            Check("plan: own name kept", plan.NewExe == current && plan.Backup == current + ".old" && plan.ToDeleteLater == current + ".old");
            File.WriteAllText(current + ".old", "an older leftover");
            File.WriteAllText(part, "new");
            UpdateInstaller.Install(plan, part);
            Check("install: same name, old one moved aside", File.ReadAllText(current) == "new" && File.ReadAllText(current + ".old") == "old");
            UpdateInstaller.Rollback(plan);
            Check("rollback: old one back", File.ReadAllText(current) == "old" && !File.Exists(current + ".old"));

            // A failed move puts the running file back.
            plan = UpdateInstaller.Plan(current, v110);
            bool threw = false;
            try { UpdateInstaller.Install(plan, Path.Combine(dir, "missing.part")); }
            catch (Exception) { threw = true; }
            Check("install: failure undoes the rename", threw && File.ReadAllText(current) == "old" && !File.Exists(current + ".old"));

            // Same version name (reinstall): treated like an own name.
            current = Path.Combine(dir, "DeadlockServerBlocker-1.10.0.exe");
            plan = UpdateInstaller.Plan(current, v110);
            Check("plan: same versioned name moves the running file aside", plan.NewExe == current && plan.Backup == current + ".old");

            File.WriteAllText(Path.Combine(dir, "DeadlockServerBlocker-1.11.0.exe.part"), "x");
            File.WriteAllText(Path.Combine(dir, "other.exe.part"), "x");
            List<string> left = UpdateInstaller.LeftoverDownloads(dir);
            Check("leftovers: only this app's partial downloads", left.Count == 1 && left[0].EndsWith("DeadlockServerBlocker-1.11.0.exe.part"));
            Check("leftovers: missing folder", UpdateInstaller.LeftoverDownloads(Path.Combine(dir, "nope")).Count == 0);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    static void Handover()
    {
        string old = Path.Combine(Path.GetTempPath(), "dsb handover " + Guid.NewGuid().ToString("N"), "DeadlockServerBlocker-1.9.0.exe");
        string args = UpdateHandover.Arguments(old, 4321, "1.9.0");
        Check("handover: arguments quote the path", args == "--after-update \"" + old + "\" 4321 1.9.0", args);
        UpdateHandover h = UpdateHandover.Parse(new[] { "--after-update", old, "4321", "1.9.0" });
        Check("handover: parsed", h != null && h.OldExe == old && h.OldProcessId == 4321 && h.FromVersion == "1.9.0");
        Check("handover: no flag", UpdateHandover.Parse(new string[0]) == null && UpdateHandover.Parse(null) == null);
        Check("handover: missing values", UpdateHandover.Parse(new[] { "--after-update", old, "4321" }) == null);
        Check("handover: bad process id", UpdateHandover.Parse(new[] { "--after-update", old, "x", "1.9.0" }) == null
              && UpdateHandover.Parse(new[] { "--after-update", old, "-5", "1.9.0" }) == null);
        Check("handover: relative path refused", UpdateHandover.Parse(new[] { "--after-update", "DeadlockServerBlocker.exe", "1", "1.9.0" }) == null);

        string dir = Path.GetDirectoryName(old);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(old, "old");
            var handover = new UpdateHandover { OldExe = old, OldProcessId = int.MaxValue, FromVersion = "1.9.0" };
            DateTime start = DateTime.UtcNow;
            handover.WaitForOldVersion(TimeSpan.FromSeconds(5));
            Check("handover: no wait when the old copy is gone", (DateTime.UtcNow - start).TotalSeconds < 2);
            Check("handover: never deletes the running file", handover.DeleteOldExe(old) == null && File.Exists(old));
            Check("handover: old file deleted", handover.DeleteOldExe(Path.Combine(dir, "DeadlockServerBlocker-1.10.0.exe")) == null && !File.Exists(old));
            Check("handover: already gone is fine", handover.DeleteOldExe(Path.Combine(dir, "DeadlockServerBlocker-1.10.0.exe")) == null);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }
}
