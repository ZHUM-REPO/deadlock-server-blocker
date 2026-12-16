using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

// 1.11.0: updates that install themselves once Deadlock is closed and nobody has used the app for a minute.
static class AutoUpdateTests
{
    static Action<string, bool, string> check;

    static void Check(string name, bool ok, string detail = null) => check("auto-update: " + name, ok, detail);

    public static void Run(Action<string, bool, string> checker)
    {
        check = checker;
        Policy();
        Activity();
        Settings();
        Notes();
        Handover();
    }

    static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    static AutoUpdateState Ready() => new AutoUpdateState { Enabled = true, UpdateAvailable = true, IdleFor = TimeSpan.FromSeconds(75) };

    static void Policy()
    {
        Check("installs when everything is quiet", AutoUpdatePolicy.WhyNot(Ready(), Minute) == null);

        var cases = new (string Reason, Action<AutoUpdateState> Set)[]
        {
            ("automatic updates are off", s => s.Enabled = false),
            ("there's no new version", s => s.UpdateAvailable = false),
            ("it's already updating", s => s.Updating = true),
            ("the automatic try failed, so it waits for a click on Update or the next start", s => s.FailedThisSession = true),
            ("Deadlock is running", s => s.GameRunning = true),
            ("auto-unblock is about to remove the blocks", s => s.AutoUnblockPending = true),
            ("a change is in progress", s => s.Busy = true),
            ("a message is open", s => s.DialogOpen = true),
            ("another window of the app is open", s => s.OtherWindowOpen = true),
            ("the bufferbloat test is running", s => s.TestRunning = true),
            ("the app was used less than a minute ago", s => s.IdleFor = TimeSpan.FromSeconds(59)),
        };
        foreach (var c in cases)
        {
            AutoUpdateState state = Ready();
            c.Set(state);
            string why = AutoUpdatePolicy.WhyNot(state, Minute);
            Check("waits: " + c.Reason, why == c.Reason, why);
        }

        AutoUpdateState exactly = Ready();
        exactly.IdleFor = Minute;
        Check("a full minute of idle is enough", AutoUpdatePolicy.WhyNot(exactly, Minute) == null);

        AutoUpdateState matchAndBusy = Ready();
        matchAndBusy.GameRunning = true;
        matchAndBusy.IdleFor = TimeSpan.Zero;
        Check("a running match is the reason given first", AutoUpdatePolicy.WhyNot(matchAndBusy, Minute) == "Deadlock is running");

        Check("describe: a minute", AutoUpdatePolicy.Describe(Minute) == "a minute");
        Check("describe: minutes", AutoUpdatePolicy.Describe(TimeSpan.FromSeconds(150)) == "2 minutes");
        Check("describe: seconds", AutoUpdatePolicy.Describe(TimeSpan.FromSeconds(7.4)) == "7 seconds");
        Check("describe: one second", AutoUpdatePolicy.Describe(TimeSpan.FromSeconds(1)) == "a second");
    }

    static void Activity()
    {
        DateTime now = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
        Point pointer = new Point(100, 100);
        var activity = new UserActivity(() => now, () => pointer);

        now = now.AddSeconds(30);
        Check("idle counts from the start", activity.IdleFor == TimeSpan.FromSeconds(30), activity.IdleFor.ToString());

        Send(activity, 0x0200);   // WM_MOUSEMOVE with the pointer where it was
        Check("a mouse-move message without movement doesn't count", activity.IdleFor == TimeSpan.FromSeconds(30));

        pointer = new Point(140, 100);
        Send(activity, 0x0200);
        Check("moving the mouse counts", activity.IdleFor == TimeSpan.Zero);

        foreach (int message in new[] { 0x0201, 0x0204, 0x0207, 0x020A, 0x0100, 0x0104, 0x00A1 })
        {
            now = now.AddSeconds(10);
            bool kept = !Send(activity, message);
            Check("input 0x" + message.ToString("X4") + " counts and passes on", activity.IdleFor == TimeSpan.Zero && kept);
        }

        now = now.AddSeconds(10);
        Send(activity, 0x000F);   // WM_PAINT
        Send(activity, 0x0113);   // WM_TIMER
        Check("other messages don't count", activity.IdleFor == TimeSpan.FromSeconds(10));
    }

    static bool Send(UserActivity activity, int message)
    {
        Message m = Message.Create(IntPtr.Zero, message, IntPtr.Zero, IntPtr.Zero);
        return activity.PreFilterMessage(ref m);
    }

    static void Settings()
    {
        var fresh = new AppSettings();
        fresh.Read(new[] { "autoUnblock=true", "knownCodes=ams,fra" });
        Check("settings: automatic updates are on unless turned off", fresh.AutoUpdate);

        var off = new AppSettings();
        off.Read(new[] { "autoUpdate=false", "someFutureSetting=1" });
        Check("settings: turned off is read back", !off.AutoUpdate && off.AutoUnblock);

        var again = new AppSettings();
        again.Read(off.Lines());
        Check("settings: saved and read again", !again.AutoUpdate && off.Lines().Contains("autoUpdate=false"), string.Join("|", off.Lines()));
    }

    static void Notes()
    {
        string dir = Path.Combine(Path.GetTempPath(), "dsb notes " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string notes = "- **Automatic updates.**\n\n- Second paragraph after a blank line.";
            UpdateNotes.Save(dir, new Version(1, 11, 0), automatic: true, notes: notes);
            UpdateNoteData taken = UpdateNotes.Take(dir, new Version(1, 11, 0));
            Check("notes: handed to the new version", taken != null && taken.Automatic && taken.Notes == notes, taken?.Notes);
            Check("notes: shown once", !File.Exists(Path.Combine(dir, UpdateNotes.FileName)) && UpdateNotes.Take(dir, new Version(1, 11, 0)) == null);

            UpdateNotes.Save(dir, new Version(1, 11, 0), automatic: false, notes: "x");
            Check("notes: another version's notes aren't shown", UpdateNotes.Take(dir, new Version(1, 12, 0)) == null
                  && !File.Exists(Path.Combine(dir, UpdateNotes.FileName)));

            UpdateNotes.Save(dir, new Version(1, 11, 0), automatic: false, notes: null);
            UpdateNoteData manual = UpdateNotes.Take(dir, new Version(1, 11, 0));
            Check("notes: a manual update without notes", manual != null && !manual.Automatic && manual.Notes == "");

            UpdateNotes.Save(dir, new Version(1, 11, 0), automatic: true, notes: "x");
            UpdateNotes.Discard(dir);
            Check("notes: discarded", !File.Exists(Path.Combine(dir, UpdateNotes.FileName)));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    static void Handover()
    {
        string old = Path.Combine(Path.GetTempPath(), "DeadlockServerBlocker-1.10.0.exe");
        string args = UpdateHandover.Arguments(old, 4321, "1.10.0", minimized: true);
        Check("handover: minimized flag added", args == "--after-update \"" + old + "\" 4321 1.10.0 --minimized", args);
        UpdateHandover minimized = UpdateHandover.Parse(new[] { "--after-update", old, "4321", "1.10.0", "--minimized" });
        Check("handover: minimized flag read", minimized != null && minimized.StartMinimized && minimized.FromVersion == "1.10.0");
        UpdateHandover fromOlder = UpdateHandover.Parse(new[] { "--after-update", old, "4321", "1.10.0" });
        Check("handover: 1.10.0's arguments still work", fromOlder != null && !fromOlder.StartMinimized && fromOlder.OldProcessId == 4321);
        Check("handover: not minimized by default", UpdateHandover.Arguments(old, 1, "1.10.0") == "--after-update \"" + old + "\" 1 1.10.0");
    }
}
