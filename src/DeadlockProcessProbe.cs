using System.Diagnostics;

// Deadlock runs as deadlock.exe (Steam\steamapps\common\Deadlock\game\bin\win64).
// project8.exe is the game's older name, checked just in case.
sealed class DeadlockProcessProbe : IProcessProbe
{
    static readonly string[] ProcessNames = { "deadlock", "project8" };

    public bool IsDeadlockRunning()
    {
        foreach (string name in ProcessNames)
        {
            Process[] found = Process.GetProcessesByName(name);
            bool any = found.Length > 0;
            foreach (Process process in found)
                process.Dispose();
            if (any)
                return true;
        }
        return false;
    }
}
