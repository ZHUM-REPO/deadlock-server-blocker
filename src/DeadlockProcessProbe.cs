using System.Collections.Generic;
using System.Diagnostics;

// Deadlock runs as deadlock.exe (Steam\steamapps\common\Deadlock\game\bin\win64).
// project8.exe is the game's older name, checked just in case.
sealed class DeadlockProcessProbe : IProcessProbe
{
    static readonly string[] ProcessNames = { "deadlock", "project8" };

    public bool IsDeadlockRunning() => DeadlockProcessIds().Length > 0;

    public int[] DeadlockProcessIds()
    {
        var ids = new List<int>();
        foreach (string name in ProcessNames)
        {
            Process[] found = Process.GetProcessesByName(name);
            foreach (Process process in found)
            {
                ids.Add(process.Id);
                process.Dispose();
            }
        }
        return ids.ToArray();
    }
}
