using System;
using System.Net;
using System.Threading;
using System.Windows.Forms;

static class Program
{
    static MainForm mainForm;   // so a crash also shows up in the window's log

    [STAThread]
    static int Main(string[] args)
    {
        // Steam's API needs TLS 1.2 or newer. On .NET Framework 4.8 the OS picks the version (1.2 or 1.3),
        // so TLS 1.2 is only switched on when an old runtime default is in place; forcing it would rule out 1.3.
        if (ServicePointManager.SecurityProtocol != SecurityProtocolType.SystemDefault)
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        if (!PlatformServices.IsElevated())
        {
            // The manifest already asks Windows for admin rights; this covers the case where it was skipped.
            FileLog.Write(AppInfo.Name + " " + AppInfo.Version + " was started without administrator rights, so it's asking Windows to restart it with them.");
            if (PlatformServices.TryRelaunchElevated())
                return 0;
            FileLog.Write("Administrator rights weren't given, so it closed.");
            MessageBox.Show(AppInfo.Name + " needs administrator rights to add firewall rules.\n\nRight-click it and choose \"Run as administrator\".",
                AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }

        // Started by the previous version's updater: it closes itself right after starting this one, so wait for
        // it here, before the single-copy check below would turn this copy away.
        UpdateHandover handover = UpdateHandover.Parse(args);
        if (handover != null)
        {
            FileLog.Write(AppInfo.Name + " " + AppInfo.Version + " was started by the update from " + handover.FromVersion + "; waiting for it to close.");
            handover.WaitForOldVersion(TimeSpan.FromSeconds(20));
        }

        bool firstInstance;
        using (var instance = new Mutex(true, @"Local\DeadlockServerBlocker", out firstInstance))
        {
            if (!firstInstance)
            {
                FileLog.Write("Another copy is already open, so this one closed.");
                MessageBox.Show(AppInfo.Name + " is already open.", AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }

            Application.ThreadException += (sender, e) => ReportCrash(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (sender, e) => ReportCrash(e.ExceptionObject as Exception);

            AppSettings settings = AppSettings.Load();
            using (var form = new MainForm(PlatformServices.CreateFirewall(), PlatformServices.CreatePinger(),
                                           PlatformServices.CreateProcessProbe(), new SdrConfigService(), settings,
                                           PlatformServices.CreateUdpEventSource(), PlatformServices.CreateProber(),
                                           PlatformServices.CreateLoadGenerator, handover))
            {
                mainForm = form;
                Application.Run(form);
                mainForm = null;
            }
            GC.KeepAlive(instance);
        }
        return 0;
    }

    static void ReportCrash(Exception ex)
    {
        FileLog.Write("CRASH " + (ex == null ? "(no details)" : ex.ToString()));
        mainForm?.LogCrash("Something went wrong: " + LogText.OneLine(ex == null ? "unknown error" : ex.Message) + " Full details are in log.txt.");
        MessageBox.Show("Something went wrong: " + (ex == null ? "unknown error" : ex.Message) + "\n\nDetails were written to " + FileLog.PathName,
            AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
