using System;
using System.Drawing;
using System.Windows.Forms;

// When someone last used one of the app's windows with the mouse or the keyboard, so an automatic update never
// restarts the app under someone's hands. Messages are only looked at, never swallowed.
sealed class UserActivity : IMessageFilter
{
    const int WM_NCMOUSEMOVE = 0x00A0;
    const int WM_NCLBUTTONDOWN = 0x00A1;
    const int WM_NCRBUTTONDOWN = 0x00A4;
    const int WM_KEYDOWN = 0x0100;
    const int WM_SYSKEYDOWN = 0x0104;
    const int WM_MOUSEMOVE = 0x0200;
    const int WM_LBUTTONDOWN = 0x0201;
    const int WM_RBUTTONDOWN = 0x0204;
    const int WM_MBUTTONDOWN = 0x0207;
    const int WM_MOUSEWHEEL = 0x020A;

    readonly Func<DateTime> clock;
    readonly Func<Point> cursor;
    Point lastCursor;

    public UserActivity(Func<DateTime> clock, Func<Point> cursor)
    {
        this.clock = clock;
        this.cursor = cursor;
        LastInputUtc = clock();
        lastCursor = cursor();
    }

    public DateTime LastInputUtc { get; private set; }

    public TimeSpan IdleFor => clock() - LastInputUtc;

    public bool PreFilterMessage(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_MOUSEMOVE:
            case WM_NCMOUSEMOVE:
                // Windows also sends these when something changes under a pointer that hasn't moved.
                Point now = cursor();
                if (now != lastCursor)
                {
                    lastCursor = now;
                    LastInputUtc = clock();
                }
                break;
            case WM_KEYDOWN:
            case WM_SYSKEYDOWN:
            case WM_LBUTTONDOWN:
            case WM_RBUTTONDOWN:
            case WM_MBUTTONDOWN:
            case WM_MOUSEWHEEL:
            case WM_NCLBUTTONDOWN:
            case WM_NCRBUTTONDOWN:
                LastInputUtc = clock();
                break;
        }
        return false;
    }
}

// What decides whether a version found on GitHub may install itself right now.
sealed class AutoUpdateState
{
    public bool Enabled;              // "Update automatically" is ticked
    public bool UpdateAvailable;
    public bool Updating;
    public bool FailedThisSession;    // an automatic try failed: wait for a click on Update or the next start
    public bool GameRunning;
    public bool AutoUnblockPending;   // Deadlock just closed and auto-unblock is about to remove the blocks
    public bool Busy;                 // the relay list is loading or rules are changing
    public bool DialogOpen;
    public bool OtherWindowOpen;      // Connection analyzer, a traceroute
    public bool TestRunning;          // the bufferbloat test
    public TimeSpan IdleFor;          // since anyone last used the app's windows
}

static class AutoUpdatePolicy
{
    // Null when the update may install now; otherwise why it waits, worded for the log: "Deadlock is running".
    public static string WhyNot(AutoUpdateState s, TimeSpan idleNeeded)
    {
        if (!s.Enabled)
            return "automatic updates are off";
        if (!s.UpdateAvailable)
            return "there's no new version";
        if (s.Updating)
            return "it's already updating";
        if (s.FailedThisSession)
            return "the automatic try failed, so it waits for a click on Update or the next start";
        if (s.GameRunning)
            return "Deadlock is running";
        if (s.AutoUnblockPending)
            return "auto-unblock is about to remove the blocks";
        if (s.Busy)
            return "a change is in progress";
        if (s.DialogOpen)
            return "a message is open";
        if (s.OtherWindowOpen)
            return "another window of the app is open";
        if (s.TestRunning)
            return "the bufferbloat test is running";
        if (s.IdleFor < idleNeeded)
            return "the app was used less than " + Describe(idleNeeded) + " ago";
        return null;
    }

    // "a minute", "2 minutes", "30 seconds"
    public static string Describe(TimeSpan span)
    {
        int seconds = (int)Math.Round(span.TotalSeconds);
        if (seconds < 60)
            return seconds == 1 ? "a second" : seconds + " seconds";
        int minutes = seconds / 60;
        return minutes == 1 ? "a minute" : minutes + " minutes";
    }
}
