using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Windows.Forms;

// The window: relay locations grouped by region with live ping, jitter, loss and route, the Block Europe preset,
// Apply / Unblock all, the firewall banner, the auto-unblock watcher for Deadlock, Live route and updates.
sealed class MainForm : Form, IAnalyzerHost
{
    static readonly Color GoodColor = Color.FromArgb(0, 122, 61);
    static readonly Color BadColor = Color.FromArgb(196, 32, 32);
    static readonly Color PendingColor = Color.FromArgb(176, 96, 0);
    static readonly Color AccentColor = Color.FromArgb(0, 95, 184);

    const int SideWidth = 215;
    const int PingIntervalMs = 15000;
    const int GamePollIntervalMs = 3000;
    const int ClosedPollsBeforeUnblock = 2;   // about 6 seconds without deadlock.exe before blocks come off
    const int FirstUpdateCheckDelayMs = 20000;
    const int UpdateCheckIntervalMs = 6 * 60 * 60 * 1000;

    // Columns of the list
    const int PingColumn = 3, JitterColumn = 4, LossColumn = 5, RouteColumn = 6, StatusColumn = 7;

    readonly IFirewall firewall;
    readonly IPinger pinger;
    readonly IProcessProbe gameProbe;
    readonly SdrConfigService configService;
    readonly AppSettings settings;
    readonly ConnectionAnalyzer analyzer;
    readonly UpdateHandover handover;   // set when this copy was started by the previous version's update
    readonly SelfUpdater updater = new SelfUpdater();

    // Every firewall read or write goes through this gate, one at a time.
    readonly System.Threading.SemaphoreSlim firewallGate = new System.Threading.SemaphoreSlim(1, 1);

    SdrConfig config;
    List<RelayPop> pops = new List<RelayPop>();
    Dictionary<string, HashSet<string>> blocked = NewCodeMap();   // this app's rules that are on: location code -> IPs
    List<string> turnedOff = new List<string>();                   // locations whose only rules are switched off (block nothing)
    Dictionary<string, int> pings = NewPingMap();                 // location code -> ms, -1 = no reply
    readonly Dictionary<string, LocationStats> stats = new Dictionary<string, LocationStats>(StringComparer.OrdinalIgnoreCase);
    Dictionary<string, RelayInfo> relayByIp = new Dictionary<string, RelayInfo>(StringComparer.OrdinalIgnoreCase);   // for Live route
    FirewallStatus firewallStatus;

    int busyCount;              // > 0 while the relay list loads or rules are being changed
    bool changingRules;         // true only while rules are actually being added or removed
    string lastFirewallError;   // a read error that repeats every refresh is logged once
    bool pinging;
    bool pingAgain;
    int pingGeneration;
    bool suppressCheckEvents;
    bool updatingRows;
    bool closeConfirmed;
    bool gameSeenRunning;
    int gameClosedPolls;
    int dialogDepth;            // > 0 while one of this window's message boxes is open

    // Updates
    ReleaseInfo availableUpdate;
    bool updateOffered;         // already asked about availableUpdate this session
    bool updating;
    bool loggedUpToDate;
    string loggedUpdateProblem;
    bool autoUpdateFailed;      // the automatic try failed this session: it waits for a click on Update or the next start
    string loggedUpdateWait;    // why the automatic update is waiting, as logged last
    string whatsNew;            // after an update: the new version's notes, behind the button at the top
    readonly UserActivity activity = new UserActivity(() => DateTime.UtcNow, () => Cursor.Position);

    Label sourceLabel;
    Label firewallLabel;
    Label gameLabel;
    Label liveLabel;
    Label pendingLabel;
    BufferedListView list;
    Button blockEuropeButton;
    Button applyButton;
    Button blockAllButton;
    Button unblockAllButton;
    Button refreshPingButton;
    Button reloadButton;
    Button testButton;
    Button copyReportButton;
    Button analyzerButton;
    Button updateButton;
    CheckBox autoUnblockCheck;
    CheckBox autoUpdateCheck;
    ContextMenuStrip rowMenu;
    ToolStripMenuItem traceMenuItem;
    ToolStripMenuItem copyAddressMenuItem;
    RelayPop menuPop;           // the row the context menu was opened on
    AnalyzerWindow analyzerWindow;
    TextBox logBox;
    readonly List<string> recentLog = new List<string>();   // last log lines, for Copy report
    int copyClicks;                                          // so an earlier click can't reset "Copied ✓" early

    // What the log last said, so background checks only add a line when something changes.
    string loggedFirewall;                 // firewall summary
    HashSet<string> loggedRules;           // this app's rules (null until the first read)
    string loggedTurnedOff;                // turned-off rules, as logged last (null until the first read)
    string loggedPingState;                // which locations were silent or leaking
    bool logNextPing = true;               // the next ping round is logged whatever it finds
    bool? loggedGameRunning;
    string loggedGameProbeError;
    string lastSelfTest = "not run this session";
    readonly Timer pingTimer = new Timer { Interval = PingIntervalMs };
    readonly Timer gameTimer = new Timer { Interval = GamePollIntervalMs };
    readonly Timer updateTimer = new Timer { Interval = UpdateCheckIntervalMs };
    readonly ToolTip tips = new ToolTip();

    public MainForm(IFirewall firewall, IPinger pinger, IProcessProbe gameProbe, SdrConfigService configService, AppSettings settings,
                    IUdpEventSource udpSource, IProber prober, Func<ILoadGenerator> loadFactory, UpdateHandover handover)
    {
        this.firewall = firewall;
        this.pinger = pinger;
        this.gameProbe = gameProbe;
        this.configService = configService;
        this.settings = settings;
        this.handover = handover;
        PlatformServices.ConfigureUpdater(updater);
        BuildUi();
        analyzer = new ConnectionAnalyzer(this, udpSource, prober) { LoadFactory = loadFactory };
        // An automatic update while the window was minimized or behind other windows doesn't pop it up.
        if (handover != null && handover.StartMinimized)
            WindowState = FormWindowState.Minimized;
    }

    // ---------------------------------------------------------------- layout

    void BuildUi()
    {
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = SystemFonts.MessageBoxFont;
        Text = AppInfo.Name + " " + AppInfo.Version;
        ClientSize = new Size(1180, 720);   // wide enough for the Jitter, Loss and Route columns without a horizontal scrollbar
        MinimumSize = new Size(800, 600);
        StartPosition = FormStartPosition.CenterScreen;
        Padding = new Padding(12);
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
        catch (Exception) { /* keep the default icon */ }

        var title = new Label { Text = AppInfo.Name, AutoSize = true, Font = new Font(Font.FontFamily, 14f, FontStyle.Bold), Margin = new Padding(0, 0, 0, 6) };
        sourceLabel = InfoLabel("Loading Valve's relay list…");
        firewallLabel = InfoLabel("Checking Windows Firewall…");
        firewallLabel.Font = new Font(Font, FontStyle.Bold);
        gameLabel = InfoLabel("Deadlock: checking…");
        liveLabel = InfoLabel("");
        liveLabel.Visible = false;   // only while Deadlock runs, so the window is no taller than before otherwise
        var header = new FlowLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(0, 0, 0, 10)
        };
        header.Controls.AddRange(new Control[] { title, sourceLabel, firewallLabel, gameLabel, liveLabel });

        list = new BufferedListView
        {
            Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true, FullRowSelect = true, HideSelection = false, ShowGroups = true, MultiSelect = true,
            ShowItemToolTips = true
        };
        list.Columns.Add("Location", 225);
        list.Columns.Add("Code", 52);
        list.Columns.Add("Relays", 55, HorizontalAlignment.Right);
        list.Columns.Add("Ping", 70, HorizontalAlignment.Right);
        list.Columns.Add("Jitter", 62, HorizontalAlignment.Right);
        list.Columns.Add("Loss", 56, HorizontalAlignment.Right);
        list.Columns.Add("Route", 124);
        list.Columns.Add("Status", 240);

        traceMenuItem = new ToolStripMenuItem("Traceroute…");
        copyAddressMenuItem = new ToolStripMenuItem("Copy relay address");
        rowMenu = new ContextMenuStrip();
        rowMenu.Items.AddRange(new ToolStripItem[] { traceMenuItem, copyAddressMenuItem });
        list.ContextMenuStrip = rowMenu;

        blockEuropeButton = SideButton("Block Europe", "Ticks every European relay location and applies it right away.");
        blockEuropeButton.UseVisualStyleBackColor = false;
        blockEuropeButton.BackColor = AccentColor;
        blockEuropeButton.ForeColor = Color.White;
        blockEuropeButton.FlatStyle = FlatStyle.Flat;
        blockEuropeButton.FlatAppearance.BorderSize = 0;
        blockEuropeButton.Font = new Font(Font, FontStyle.Bold);
        applyButton = SideButton("Apply ticks", "Adds or removes firewall rules so they match the ticked rows.");
        pendingLabel = SideNote("No pending changes");
        blockAllButton = SideButton("Block all",
            "Blocks every location right away. Deadlock then has no servers to use until you unblock some: untick them and Apply, or use Unblock all.",
            half: true);
        unblockAllButton = SideButton("Unblock all", "Removes every rule this app created. Other firewall rules are never touched.", half: true);
        autoUnblockCheck = new CheckBox
        {
            Text = "Auto-unblock when Deadlock closes", AutoSize = false, Size = new Size(SideWidth, 40),
            Checked = settings.AutoUnblock, Margin = new Padding(3, 8, 3, 8)
        };
        tips.SetToolTip(autoUnblockCheck, "While this window is open, blocks are removed a few seconds after deadlock.exe exits.");
        refreshPingButton = SideButton("Refresh ping", "Pings every location again.", half: true);
        reloadButton = SideButton("Reload list", "Downloads Valve's relay list again.", half: true);
        testButton = SideButton("Test this PC",
            "Briefly blocks one far-away relay to check that this PC can add, enforce and remove firewall rules. Your own blocks aren't touched.",
            half: true);
        copyReportButton = SideButton("Copy report",
            "Copies a short report (firewall state, blocks, ping, recent log) to paste into a message. Your Windows user folder is masked.",
            half: true);
        analyzerButton = SideButton("Connection analyzer…",
            "Live route (which relay Deadlock uses right now), match graphs, the bufferbloat test, and your city for the Route column.");
        autoUpdateCheck = new CheckBox
        {
            Text = "Update automatically", AutoSize = false, Size = new Size(SideWidth, 24),
            Checked = settings.AutoUpdate, Margin = new Padding(3, 6, 3, 2)
        };
        tips.SetToolTip(autoUpdateCheck, "Installs new versions from GitHub by itself once Deadlock is closed and nobody has used this window "
                                         + "for a minute. Never during a match, and your blocks stay on. Untick to be asked first.");
        updateButton = SideButton("Update", UpdateButtonTip);
        updateButton.UseVisualStyleBackColor = false;
        updateButton.BackColor = GoodColor;
        updateButton.ForeColor = Color.White;
        updateButton.FlatStyle = FlatStyle.Flat;
        updateButton.FlatAppearance.BorderSize = 0;
        updateButton.Font = new Font(Font, FontStyle.Bold);
        updateButton.Visible = false;
        // Blocking mid-match is covered by the question the app asks whenever Deadlock is running.
        Label tip = SideNote("Click a region's heading, like Asia, to block all of it. Right-click a location to traceroute it.\n\n"
                             + "\"Blocked ✓\" means those relays stopped answering ping, so the block works.");
        tip.Margin = new Padding(3, 12, 3, 0);

        // Extra width for a vertical scrollbar, so a small window never also gets a horizontal one.
        var side = new FlowLayoutPanel
        {
            Dock = DockStyle.Right, Width = SideWidth + 22 + SystemInformation.VerticalScrollBarWidth, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, AutoScroll = true, Padding = new Padding(14, 0, 0, 0)
        };
        side.Controls.AddRange(new Control[]
        {
            updateButton, blockEuropeButton, applyButton, pendingLabel, ButtonPair(blockAllButton, unblockAllButton), autoUnblockCheck,
            ButtonPair(refreshPingButton, reloadButton), ButtonPair(testButton, copyReportButton), analyzerButton, autoUpdateCheck, tip
        });

        logBox = new TextBox
        {
            Dock = DockStyle.Bottom, Height = 118, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
            BackColor = SystemColors.Window, Font = new Font("Consolas", 8.5f)
        };
        var gap = new Panel { Dock = DockStyle.Bottom, Height = 10 };

        // Docking runs in reverse order of adding: header and log span the full width,
        // the side panel sits between them, and the list fills what's left.
        Controls.Add(list);
        Controls.Add(side);
        Controls.Add(gap);
        Controls.Add(logBox);
        Controls.Add(header);
        ResumeLayout(false);
        PerformLayout();
    }

    Button SideButton(string text, string tooltip, bool half = false)
    {
        int width = half ? (SideWidth - 6) / 2 : SideWidth;   // two half buttons plus margins fit the width of one full one
        var button = new Button { Text = text, Width = width, Height = 32, Margin = new Padding(3, 3, 3, 6), UseVisualStyleBackColor = true };
        tips.SetToolTip(button, tooltip);
        return button;
    }

    static FlowLayoutPanel ButtonPair(Button left, Button right)
    {
        var row = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight, WrapContents = false, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty, Padding = Padding.Empty
        };
        row.Controls.Add(left);
        row.Controls.Add(right);
        return row;
    }

    static Label SideNote(string text) =>
        new Label { Text = text, AutoSize = true, MaximumSize = new Size(SideWidth, 0), ForeColor = SystemColors.GrayText, Margin = new Padding(3, 0, 3, 10) };

    static Label InfoLabel(string text) =>
        new Label { Text = text, AutoSize = true, Margin = new Padding(0, 2, 0, 2) };

    // ---------------------------------------------------------------- lifecycle

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        bool shrunk = FitToScreen();
        blockEuropeButton.Click += OnBlockEuropeClick;
        applyButton.Click += OnApplyClick;
        blockAllButton.Click += OnBlockAllClick;
        unblockAllButton.Click += OnUnblockAllClick;
        refreshPingButton.Click += OnRefreshPingClick;
        reloadButton.Click += OnReloadClick;
        testButton.Click += OnTestClick;
        copyReportButton.Click += OnCopyReportClick;
        analyzerButton.Click += OnAnalyzerClick;
        updateButton.Click += OnUpdateClick;
        autoUnblockCheck.CheckedChanged += OnAutoUnblockChanged;
        autoUpdateCheck.CheckedChanged += OnAutoUpdateChanged;
        Application.AddMessageFilter(activity);
        list.ItemChecked += OnItemChecked;
        list.MouseDown += OnListMouseDown;
        list.MouseMove += OnListMouseMove;
        list.Resize += OnListResize;
        rowMenu.Opening += OnRowMenuOpening;
        traceMenuItem.Click += OnTraceMenuClick;
        copyAddressMenuItem.Click += OnCopyAddressClick;
        pingTimer.Tick += OnPingTimerTick;
        gameTimer.Tick += OnGameTimerTick;
        updateTimer.Tick += OnUpdateTimerTick;
        analyzer.Updated += OnAnalyzerUpdated;
        analyzer.HomeChanged += OnHomeChanged;
        firewall.SetLogger(Log);
        pinger.SetLogger(Log);
        configService.Log = Log;

        ScaleColumnsForDpi();
        Log(AppInfo.Name + " " + AppInfo.Version + " started. Log file: " + FileLog.PathName);
        Log("System: " + SafeDescribeSystem() + ".");
        Log("Settings: auto-unblock " + (settings.AutoUnblock ? "on" : "off") + ", automatic updates " + (settings.AutoUpdate ? "on" : "off") + ", "
            + Plural(settings.KnownCodes.Count, "remembered location code") + ".");
        if (settings.LoadProblem != null)
            Log("Couldn't read the saved settings, so the defaults are used: " + settings.LoadProblem);
        Log("City for the Route column: " + (analyzer.Settings.Home.HasValue ? analyzer.Settings.HomeName + "." : "not set (set it in Connection analyzer)."));
        if (shrunk)
            Log("Shrank the window to fit the screen: " + Width + "×" + Height + ".");
        RemoveLeftoverDownloads();
        try
        {
            await ReloadAsync();
            await CleanUpTurnedOffRulesAsync();
            // Before the timers start, so nothing changes underneath the question. After an update the blocks
            // were simply carried over, so there's nothing to ask.
            if (handover != null)
                await FinishUpdateAsync();
            else
                await OfferToRemoveLeftoverBlocksAsync();
        }
        finally
        {
            // Even if loading hit an error, keep watching Deadlock and pinging: otherwise auto-unblock would be
            // off for the whole session without any sign of it.
            if (!IsDisposed)
            {
                pingTimer.Start();
                gameTimer.Start();
                updateTimer.Start();
                analyzer.StartTimer();
            }
        }
        await PollGameAsync();
        await Task.Delay(FirstUpdateCheckDelayMs);
        if (!IsDisposed)
            await CheckForUpdatesAsync();
    }

    // The window is laid out at 960×720 and Windows scales it with the display scaling, so at 150 % on a 1080p
    // laptop, or on a 1366×768 screen, it's taller than the screen and the log ends up under the taskbar.
    // Shrink it to the screen it opens on (the one under the mouse, as CenterScreen uses) and centre it.
    bool FitToScreen()
    {
        Rectangle area = Screen.FromPoint(MousePosition).WorkingArea;
        if (Width <= area.Width && Height <= area.Height)
            return false;
        MinimumSize = new Size(Math.Min(MinimumSize.Width, area.Width), Math.Min(MinimumSize.Height, area.Height));
        Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
        CenterToScreen();
        return true;
    }

    protected override async void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.Cancel || closeConfirmed)
            return;
        if (e.CloseReason == CloseReason.WindowsShutDown || e.CloseReason == CloseReason.TaskManagerClosing)
        {
            Log((e.CloseReason == CloseReason.WindowsShutDown ? "Windows is shutting down" : "Task Manager is closing the app")
                + (blocked.Count > 0 ? ", so the blocks stay on until the next start." : "."));
            return;
        }
        if (changingRules)
        {
            e.Cancel = true;
            Log("Asked to close while changing firewall rules: staying open. Close again in a moment.");
            return;
        }
        if (blocked.Count == 0 || !autoUnblockCheck.Checked)
        {
            Log("Closing" + (blocked.Count > 0 ? " with " + Plural(blocked.Count, "block") + " still on (auto-unblock is off)." : "."));
            return;
        }

        DialogResult answer = Ask("Blocks are still active, and auto-unblock only works while this window is open.\n\nRemove the blocks before closing?",
                                  MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
        if (answer == DialogResult.No)
        {
            Log("Closing with " + Plural(blocked.Count, "block") + " still on.");
            return;
        }

        e.Cancel = true;
        if (answer == DialogResult.Yes)
        {
            await UnblockAllAsync("closing the app");
            if (blocked.Count == 0)
            {
                Log("Closing.");
                closeConfirmed = true;
                Close();
            }
            else
            {
                Log("Staying open because the blocks couldn't all be removed.");
            }
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        Log("Closed.");
        pingTimer.Stop();
        gameTimer.Stop();
        blockEuropeButton.Click -= OnBlockEuropeClick;
        applyButton.Click -= OnApplyClick;
        blockAllButton.Click -= OnBlockAllClick;
        unblockAllButton.Click -= OnUnblockAllClick;
        refreshPingButton.Click -= OnRefreshPingClick;
        reloadButton.Click -= OnReloadClick;
        testButton.Click -= OnTestClick;
        copyReportButton.Click -= OnCopyReportClick;
        analyzerButton.Click -= OnAnalyzerClick;
        updateButton.Click -= OnUpdateClick;
        autoUnblockCheck.CheckedChanged -= OnAutoUnblockChanged;
        autoUpdateCheck.CheckedChanged -= OnAutoUpdateChanged;
        Application.RemoveMessageFilter(activity);
        list.ItemChecked -= OnItemChecked;
        list.MouseDown -= OnListMouseDown;
        list.MouseMove -= OnListMouseMove;
        list.Resize -= OnListResize;
        rowMenu.Opening -= OnRowMenuOpening;
        traceMenuItem.Click -= OnTraceMenuClick;
        copyAddressMenuItem.Click -= OnCopyAddressClick;
        pingTimer.Tick -= OnPingTimerTick;
        gameTimer.Tick -= OnGameTimerTick;
        updateTimer.Stop();
        updateTimer.Tick -= OnUpdateTimerTick;
        analyzer.Updated -= OnAnalyzerUpdated;
        analyzer.HomeChanged -= OnHomeChanged;
        analyzer.Dispose();   // stops Live route and saves a match that's still being recorded
        firewall.SetLogger(null);
        pinger.SetLogger(null);
        configService.Log = null;
        SaveSettings();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            pingTimer.Dispose();
            gameTimer.Dispose();
            updateTimer.Dispose();
            rowMenu.Dispose();
            tips.Dispose();
        }
        base.Dispose(disposing);
    }

    // ---------------------------------------------------------------- event handlers

    async void OnBlockEuropeClick(object sender, EventArgs e)
    {
        Log("Clicked Block Europe.");
        await BlockLocationsAsync(pop => pop.Region == RegionClassifier.Europe, RegionClassifier.Europe);
    }

    async void OnBlockAllClick(object sender, EventArgs e)
    {
        Log("Clicked Block all.");
        await BlockLocationsAsync(pop => true, null);
    }

    // A left click on a region's heading blocks that whole region.
    void OnListMouseDown(object sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || e.Clicks != 1 || Busy)
            return;
        string region = RegionHeadingAt(e.Location);
        if (region == null)
            return;
        // Windows handles the click itself right after this event (it selects the region's rows), so block once
        // it's done: applying rebuilds the list.
        BeginInvoke(new Action<string>(BlockRegionFromHeading), region);
    }

    async void BlockRegionFromHeading(string region)
    {
        if (IsDisposed)
            return;
        Log("Clicked the " + region + " heading.");
        await BlockLocationsAsync(pop => pop.Region == region, region);
    }

    // A hand over the headings shows they can be clicked.
    void OnListMouseMove(object sender, MouseEventArgs e)
    {
        Cursor cursor = RegionHeadingAt(e.Location) != null ? Cursors.Hand : Cursors.Default;
        if (list.Cursor != cursor)
            list.Cursor = cursor;
    }

    string RegionHeadingAt(Point point)
    {
        if (list.Items.Count == 0 || list.HitTest(point).Item != null)
            return null;
        var rows = new List<RegionHeadings.Row>(list.Items.Count);
        foreach (ListViewItem item in list.Items)
        {
            Rectangle bounds = item.Bounds;
            rows.Add(new RegionHeadings.Row(item.Group?.Name, bounds.Top, bounds.Bottom));
        }
        return RegionHeadings.GroupAt(rows, point.Y);
    }

    async void OnApplyClick(object sender, EventArgs e)
    {
        Log("Clicked Apply ticks.");
        await ApplyAsync();
    }

    async void OnUnblockAllClick(object sender, EventArgs e)
    {
        Log("Clicked Unblock all.");
        await UnblockAllAsync(null);
    }

    async void OnReloadClick(object sender, EventArgs e)
    {
        Log("Clicked Reload list.");
        await ReloadAsync();
    }

    async void OnTestClick(object sender, EventArgs e)
    {
        Log("Clicked Test this PC.");
        await RunSelfTestAsync();
    }

    async void OnCopyReportClick(object sender, EventArgs e)
    {
        Log("Clicked Copy report.");
        string report;
        try
        {
            report = BuildReport();
            // Retries cover another program holding the clipboard for a moment.
            Clipboard.SetDataObject(report, true, 5, 100);
        }
        catch (Exception ex)
        {
            ShowError("Couldn't copy the report", ex.Message);
            return;
        }
        Log("Report copied to the clipboard (" + report.Length + " characters).");
        int click = ++copyClicks;
        copyReportButton.Text = "Copied ✓";
        await Task.Delay(2000);
        if (!IsDisposed && click == copyClicks)
            copyReportButton.Text = "Copy report";
    }

    async void OnRefreshPingClick(object sender, EventArgs e)
    {
        Log("Clicked Refresh ping.");
        logNextPing = true;
        InvalidatePings();
        await RefreshPingsAsync();
    }

    async void OnPingTimerTick(object sender, EventArgs e)
    {
        if (Busy || WindowState == FormWindowState.Minimized || firewallGate.CurrentCount == 0)
            return;
        await RefreshFirewallAsync(rebuildList: false);
        await RefreshPingsAsync();
    }

    async void OnGameTimerTick(object sender, EventArgs e) => await PollGameAsync();

    void OnItemChecked(object sender, ItemCheckedEventArgs e)
    {
        // Only the user's own ticks count: not ticks the app sets itself, and not the ones Windows replays while
        // it rebuilds the list's window, when only some rows are back (that's what crashed 1.4.0).
        if (suppressCheckEvents || updatingRows || list.RebuildingWindow)
            return;
        if (e.Item?.Tag is RelayPop pop)
            Log((e.Item.Checked ? "Ticked " : "Unticked ") + PopName(pop.Code) + ".");
        UpdateRows();
    }

    void OnListResize(object sender, EventArgs e) => FitStatusColumn();

    void OnAutoUnblockChanged(object sender, EventArgs e)
    {
        settings.AutoUnblock = autoUnblockCheck.Checked;
        SaveSettings();
        gameClosedPolls = 0;
        Log(autoUnblockCheck.Checked ? "Auto-unblock is on." : "Auto-unblock is off: blocks stay until you remove them.");
    }

    void OnAutoUpdateChanged(object sender, EventArgs e)
    {
        settings.AutoUpdate = autoUpdateCheck.Checked;
        SaveSettings();
        loggedUpdateWait = null;
        Log(autoUpdateCheck.Checked
            ? "Automatic updates are on: a new version installs itself once Deadlock is closed and the app hasn't been used for "
              + AutoUpdatePolicy.Describe(PlatformServices.AutoUpdateIdle) + "."
            : "Automatic updates are off: the app asks before installing a new version.");
    }

    // ---------------------------------------------------------------- operations

    async Task ReloadAsync()
    {
        if (Busy)
            return;
        SetBusy(true);
        sourceLabel.Text = "Loading Valve's relay list…";
        try
        {
            SdrConfig loaded = await Task.Run(() => configService.Load());
            if (IsDisposed)
                return;   // the window was closed while downloading
            config = loaded;
            sourceLabel.Text = DescribeSource(config);
            logNextPing = true;
            List<RelayPop> placed = config.Pops.Where(p => p.PlacedByCoordinates).ToList();
            if (placed.Count > 0)
            {
                Log("Grouped by map position because the name wasn't recognised: "
                    + string.Join(", ", placed.Select(p => p.Desc + " → " + p.Region)) + ".");
            }
        }
        catch (Exception ex)
        {
            if (IsDisposed)
                return;
            if (config == null)
                sourceLabel.Text = "Valve's relay list isn't available. Click Reload list to try again.";
            Log(ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
        await RefreshFirewallAsync(rebuildList: true);
        InvalidatePings();
        await RefreshPingsAsync();
    }

    // afterOwnChange: this app just changed rules and already logged each change, so differences aren't
    // reported as changes made outside the app.
    async Task RefreshFirewallAsync(bool rebuildList, bool afterOwnChange = false)
    {
        HashSet<string> codes = ProbeCodes();
        FirewallSnapshot snapshot;
        try
        {
            snapshot = await WithFirewall(() =>
            {
                FirewallStatus status = firewall.GetStatus();
                return new FirewallSnapshot { Status = status, Rules = status.Available ? firewall.GetRules(codes) : new FirewallRules() };
            });
        }
        catch (Exception ex)
        {
            if (IsDisposed)
                return;
            string error = "Couldn't read Windows Firewall: " + Com.Describe(ex);
            firewallLabel.Text = error;
            firewallLabel.ForeColor = BadColor;
            if (error != lastFirewallError)
                Log(error);
            lastFirewallError = error;
            if (rebuildList)
                RebuildList();
            return;
        }
        if (IsDisposed)
            return;

        if (lastFirewallError != null)
            Log("Windows Firewall can be read again.");
        lastFirewallError = null;
        firewallStatus = snapshot.Status;
        blocked = snapshot.Rules.Blocks;
        turnedOff = snapshot.Rules.TurnedOffOnly;
        firewallLabel.Text = firewallStatus.Summary;
        firewallLabel.ForeColor = firewallStatus.Enforcing ? GoodColor : BadColor;
        LogFirewallChanges(afterOwnChange);

        int knownBefore = settings.KnownCodes.Count;
        settings.KnownCodes.UnionWith(blocked.Keys);
        if (settings.KnownCodes.Count != knownBefore)
            SaveSettings();

        bool ruleWithoutRow = blocked.Keys.Any(code => !pops.Any(p => string.Equals(p.Code, code, StringComparison.OrdinalIgnoreCase)));
        if (rebuildList)
            RebuildList();
        else if (ruleWithoutRow || GroupTitlesOutOfDate())
            RebuildList(keepTicks: true);
        else
            UpdateRows();
    }

    // The firewall's state when it changes, and this app's rules on the first read and whenever something
    // outside the app changes them (a rule deleted by hand, another program).
    void LogFirewallChanges(bool afterOwnChange)
    {
        if (firewallStatus.Summary != loggedFirewall)
        {
            Log(LogText.OneLine(firewallStatus.Summary));
            loggedFirewall = firewallStatus.Summary;
        }

        var now = new HashSet<string>(blocked.Keys, StringComparer.OrdinalIgnoreCase);
        if (loggedRules == null)
        {
            Log(now.Count == 0
                ? "No blocks from this app are on."
                : Plural(now.Count, "block") + " already on: " + LogText.CodeList(now.OrderBy(c => c, StringComparer.Ordinal)) + ".");
        }
        else if (!afterOwnChange)
        {
            string changes = LogText.RuleChanges(loggedRules, now);
            if (changes != null)
                Log("This app's firewall rules were changed outside the app: " + changes + ".");
        }
        loggedRules = now;

        string off = LogText.CodeList(turnedOff);
        if (off != loggedTurnedOff)
        {
            if (turnedOff.Count > 0)
                Log("Rules turned off because Windows wouldn't delete them (they block nothing): " + off + ".");
            else if (loggedTurnedOff != null)
                Log("No turned-off rules are left.");
            loggedTurnedOff = off;
        }
    }

    // Ticks every current location that `which` picks and applies at once: Block Europe, a click on a region's
    // heading, and Block all. region names the region in messages; null means every location.
    async Task BlockLocationsAsync(Func<RelayPop, bool> which, string region)
    {
        if (Busy)
            return;
        List<ListViewItem> rows = list.Items.Cast<ListViewItem>()
            .Where(item => item.Tag is RelayPop pop && !pop.IsStale && which(pop))
            .ToList();
        if (rows.Count == 0)
        {
            Log(region != null ? "Valve's relay list has no locations in " + region + "." : "Valve's relay list isn't loaded yet.");
            return;
        }

        var wanted = new HashSet<string>(
            list.Items.Cast<ListViewItem>().Where(item => item.Checked).Select(item => ((RelayPop)item.Tag).Code),
            StringComparer.OrdinalIgnoreCase);
        wanted.UnionWith(rows.Select(item => ((RelayPop)item.Tag).Code));
        BlockPlan preview = BlockPlanner.Plan(pops, wanted, blocked);
        if (preview.Count == 0)
        {
            Log(region != null ? "All of " + region + " is already blocked." : "Every location is already blocked.");
            return;
        }

        // Ask about a running game before ticking anything, so "No" leaves the list exactly as it was.
        if (preview.ToAdd.Count + preview.ToUpdate.Count > 0 && !ConfirmBlockingWhileGameRuns())
        {
            Log("Blocking cancelled while Deadlock is running.");
            return;
        }

        Log(region != null ? "Blocking all of " + region + "." : "Blocking every location.");
        suppressCheckEvents = true;
        try
        {
            foreach (ListViewItem item in rows)
                item.Checked = true;
        }
        finally
        {
            suppressCheckEvents = false;
        }
        await ApplyAsync(gameWarningShown: true);
    }

    async Task ApplyAsync(bool gameWarningShown = false)
    {
        if (Busy)
            return;
        List<string> wanted = list.Items.Cast<ListViewItem>()
            .Where(item => item.Checked)
            .Select(item => ((RelayPop)item.Tag).Code)
            .ToList();
        BlockPlan plan = BlockPlanner.Plan(pops, wanted, blocked);
        if (plan.Count == 0)
        {
            Log("Nothing to change: the firewall already matches the ticks.");
            UpdateRows();
            return;
        }
        bool addsBlocks = plan.ToAdd.Count + plan.ToUpdate.Count > 0;
        if (addsBlocks && !gameWarningShown && !ConfirmBlockingWhileGameRuns())
        {
            Log("Blocking cancelled while Deadlock is running. The ticks are kept: Apply them from the main menu or after the match.");
            return;
        }
        if (addsBlocks && !ConfirmFirewallUsable())
            return;

        Func<string, string> names = NameLookup(plan.ToRemove);
        Log("Applying: " + LogText.PlanSummary(plan) + ".");
        Stopwatch timer = Stopwatch.StartNew();
        RuleChangeReport report = null;
        SetBusy(true);
        changingRules = true;
        try
        {
            report = await WithFirewall(() => RuleWork.Apply(firewall, plan, names, Log));
            Log("Applied in " + timer.ElapsedMilliseconds + " ms"
                + (report.Failed.Count > 0 ? "; didn't go through: " + LogText.CodeList(report.Failed.Select(f => f.Code)) : "") + ".");
        }
        catch (Exception ex)
        {
            ShowError("Couldn't change the firewall rules", "Applying stopped: " + Com.Describe(ex));
        }
        finally
        {
            changingRules = false;
            SetBusy(false);
        }

        // Blocks added while Deadlock is closed are meant for the next game. Without this, a game that closed
        // a few seconds earlier would still trigger auto-unblock and take the new blocks straight back off.
        if (addsBlocks && !IsGameRunning())
        {
            gameSeenRunning = false;
            gameClosedPolls = 0;
        }

        foreach (RelayPop pop in plan.ToAdd)
            settings.KnownCodes.Add(pop.Code);
        SaveSettings();
        logNextPing = true;
        InvalidatePings();
        await RefreshFirewallAsync(rebuildList: false, afterOwnChange: true);
        if (report != null)
            ShowMessage(RuleMessages.After(report, PopLabel));   // after the refresh, so the list behind it is up to date
        await RefreshPingsAsync();
    }

    // Only blocked by another rule change, not by the relay list loading, so auto-unblock and
    // the close prompt still work while a download is slow. Every block is tried, even after one fails.
    async Task UnblockAllAsync(string reason)
    {
        if (changingRules)
            return;
        HashSet<string> codes = ProbeCodes();
        Func<string, string> names = NameLookup(codes);
        Stopwatch timer = Stopwatch.StartNew();
        RuleChangeReport report = null;
        SetBusy(true);
        changingRules = true;
        try
        {
            report = await WithFirewall(() =>
            {
                FirewallRules current = firewall.GetRules(codes);
                // Turned-off rules block nothing, but Windows may let them go by now, so they're tried quietly.
                return RuleWork.Unblock(firewall, current.Blocks.Keys.ToList(), current.TurnedOffOnly, names, Log);
            });
            Log(LogText.UnblockSummary(report, reason) + " Took " + timer.ElapsedMilliseconds + " ms.");
        }
        catch (Exception ex)
        {
            // Only reading the rules can fail here, before anything was changed.
            ShowError("Couldn't remove the blocks", "Couldn't read Windows Firewall's rules, so nothing was removed. " + Com.Describe(ex));
        }
        finally
        {
            changingRules = false;
            SetBusy(false);
        }
        logNextPing = true;
        InvalidatePings();
        await RefreshFirewallAsync(rebuildList: true, afterOwnChange: true);
        if (report != null)
            ShowMessage(RuleMessages.After(report, PopLabel));
        await RefreshPingsAsync();
    }

    // Rules Windows wouldn't delete were switched off instead. Windows usually lets them go after a restart,
    // so each start tries again, quietly: they block nothing either way.
    async Task CleanUpTurnedOffRulesAsync()
    {
        if (turnedOff.Count == 0 || changingRules || IsDisposed)
            return;
        List<string> codes = turnedOff.ToList();
        Func<string, string> names = NameLookup(codes);
        Log("Deleting " + Plural(codes.Count, "turned-off rule") + " left from before: " + LogText.CodeList(codes) + ".");
        SetBusy(true);
        changingRules = true;
        try
        {
            await WithFirewall(() => RuleWork.Unblock(firewall, new string[0], codes, names, Log));
        }
        catch (Exception ex)
        {
            Log("Couldn't delete the turned-off rules: " + Com.Describe(ex));
        }
        finally
        {
            changingRules = false;
            SetBusy(false);
        }
        await RefreshFirewallAsync(rebuildList: false, afterOwnChange: true);
    }

    // "Amsterdam (ams)" for each code, worked out here on the window's thread so the firewall thread can use it.
    Func<string, string> NameLookup(IEnumerable<string> codes)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string code in codes)
            map[code] = PopName(code);
        return code => map.TryGetValue(code, out string name) ? name : code;
    }

    void ShowMessage(UserMessage message)
    {
        if (message == null || IsDisposed)
            return;
        if (message.IsError)
            ShowError(message.Title, message.Text);
        else
            ShowInfo(message.Title, message.Text);
    }

    async Task RefreshPingsAsync()
    {
        if (pops.Count == 0)
            return;
        if (pinging)
        {
            pingAgain = true;   // the round in flight started before a change; run another one after it
            return;
        }

        pinging = true;
        try
        {
            do
            {
                pingAgain = false;
                int generation = pingGeneration;
                Dictionary<string, PingRound> rounds = await pinger.PingRoundAsync(pops.ToList());
                if (IsDisposed)
                    return;
                if (generation == pingGeneration)
                {
                    pings = rounds.ToDictionary(r => r.Key, r => r.Value.Best, StringComparer.OrdinalIgnoreCase);
                    AddToStats(rounds);
                    UpdateRows();
                    LogPingRound();
                }
                else
                {
                    pingAgain = true;   // blocks changed while pinging; these results are stale
                }
            }
            while (pingAgain);
        }
        catch (Exception ex)
        {
            Log("Pinging failed: " + ex.Message);
        }
        finally
        {
            pinging = false;
        }
    }

    // A ping round is logged when it was asked for (startup, Refresh ping, after a change) or when the set of
    // silent or still-answering-while-blocked locations changes, so steady rounds every 15 s don't fill the log.
    void LogPingRound()
    {
        string state = LogText.PingState(pings, blocked.Keys);
        if (!logNextPing && state == loggedPingState)
            return;
        Log("Ping: " + LogText.PingSummary(pops, pings, blocked.Keys));
        loggedPingState = state;
        logNextPing = false;
    }

    void InvalidatePings()
    {
        pingGeneration++;
        pings = NewPingMap();
        UpdateRows();
    }

    // Jitter and loss only count rounds where the location was open: a blocked location is silent on purpose,
    // so its numbers are cleared and start again once it's unblocked.
    void AddToStats(Dictionary<string, PingRound> rounds)
    {
        foreach (RelayPop pop in pops)
        {
            if (pop.IsStale || blocked.ContainsKey(pop.Code))
            {
                if (stats.TryGetValue(pop.Code, out LocationStats old))
                    old.Clear();
                continue;
            }
            if (!rounds.TryGetValue(pop.Code, out PingRound round))
                continue;
            if (!stats.TryGetValue(pop.Code, out LocationStats s))
                stats[pop.Code] = s = new LocationStats();
            s.Add(round);
        }
    }

    // Auto-unblock: once deadlock.exe has been seen running, blocks come off a few seconds after it exits.
    async Task PollGameAsync()
    {
        int[] gameIds = GameProcessIds();
        bool running = gameIds.Length > 0;
        analyzer.SetDeadlockProcesses(gameIds);
        bool armed = autoUnblockCheck.Checked && blocked.Count > 0;
        if (running != loggedGameRunning)
        {
            if (loggedGameRunning == null)
                Log(running ? "Deadlock is running." : "Deadlock isn't running.");
            else if (running)
                Log("Deadlock started.");
            else
                Log(armed && gameSeenRunning ? "Deadlock closed. Auto-unblock removes the blocks in a few seconds." : "Deadlock closed.");
            loggedGameRunning = running;
        }

        if (running)
        {
            gameSeenRunning = true;
            gameClosedPolls = 0;
        }
        else if (!armed)
        {
            gameSeenRunning = false;
            gameClosedPolls = 0;
        }

        string text = "Deadlock: " + (running ? "running" : "not running");
        if (armed)
            text += gameSeenRunning ? "  ·  blocks come off when it closes" : "  ·  blocks come off after you play and close it";
        gameLabel.Text = text;

        if (!armed || running || !gameSeenRunning)
        {
            MaybeUpdate(running);
            return;
        }
        gameClosedPolls++;
        if (gameClosedPolls < ClosedPollsBeforeUnblock || changingRules)
            return;

        gameSeenRunning = false;
        gameClosedPolls = 0;
        Log("Auto-unblock is removing the blocks now.");
        await UnblockAllAsync("auto-unblock");
    }

    // ---------------------------------------------------------------- Test this PC

    // Blocks one far-away relay for a few seconds to check that Windows takes, lists and enforces the rule,
    // then removes it. Nothing else in the firewall is touched.
    async Task RunSelfTestAsync()
    {
        if (Busy)
            return;
        if (pops.Count == 0)
        {
            ShowInfo("Test this PC", "Valve's relay list isn't loaded yet. Click Reload list first.");
            return;
        }
        if (firewallStatus != null && !firewallStatus.Available)
        {
            ShowError("Windows Firewall isn't available", firewallStatus.Summary);
            return;
        }
        if (IsGameRunning())
        {
            ShowInfo("Test this PC", "Close Deadlock first. The test briefly blocks one relay, which could disturb a match.");
            return;
        }

        var notes = new SelfTestNotes();
        RelayPop target = null;
        SetBusy(true);
        changingRules = true;
        testButton.Text = "Testing…";
        try
        {
            Log("Test this PC: looking for a far-away relay that answers ping…");
            List<RelayPop> open = pops.Where(p => !p.IsStale && !blocked.ContainsKey(p.Code)).ToList();
            Dictionary<string, int> before = open.Count > 0 ? await pinger.PingAsync(open) : NewPingMap();
            List<RelayPop> candidates = SelfTest.PickTargets(open, blocked, before);
            target = candidates.FirstOrDefault() ?? open.FirstOrDefault(p => p.Relays.Any(ip => ip.IndexOf(':') < 0));
            if (target == null)
                notes.Skip("Every location is blocked, so there's nothing to test with. Unblock one and try again.");
            else
                await TestRuleAsync(target, candidates.Count > 0, notes);
        }
        catch (Exception ex)
        {
            notes.Fail("The test stopped: " + Com.Describe(ex), null);
        }
        finally
        {
            changingRules = false;
            SetBusy(false);
            if (!IsDisposed)
                testButton.Text = "Test this PC";
        }
        if (IsDisposed)
            return;

        lastSelfTest = notes.Verdict + " at " + DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture)
                       + (target != null ? " (using " + target.Desc + ")" : "");
        foreach (string line in notes.Lines)
            Log("Test: " + line);
        Log("Test " + notes.Verdict + "." + (notes.Failed && notes.Advice != null ? " " + LogText.OneLine(notes.Advice) : ""));
        dialogDepth++;
        try
        {
            MessageBox.Show(this, notes.Message(), AppInfo.Name + ": test " + notes.Verdict, MessageBoxButtons.OK,
                notes.Failed ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }
        finally
        {
            dialogDepth--;
        }

        logNextPing = true;
        InvalidatePings();
        await RefreshFirewallAsync(rebuildList: false, afterOwnChange: true);
        await RefreshPingsAsync();
    }

    // Add the rule, read it back, check the relay goes quiet, remove the rule, check the relay answers again.
    async Task TestRuleAsync(RelayPop target, bool pingWorks, SelfTestNotes notes)
    {
        RelayPop rule = SelfTest.RuleFor(target);
        bool added = false;
        bool quietWithRule = false;
        string removalProblem = null;
        try
        {
            try
            {
                await WithFirewall(() => { firewall.AddPopRule(rule); return true; });
                added = true;
            }
            catch (Exception ex)
            {
                notes.Fail("Couldn't add a firewall rule: " + Com.Describe(ex),
                    "Windows refused the change. Check that the app runs as administrator and that no other security program manages Windows Firewall.");
                return;
            }
            notes.Pass("Added a test rule that blocks " + target.Desc + ".");

            FirewallRules rules = await WithFirewall(() => firewall.GetRules(new[] { SelfTest.RuleCode }));
            if (rules.Blocks.TryGetValue(SelfTest.RuleCode, out HashSet<string> listed) && IpList.SameSet(listed, rule.Relays))
                notes.Pass("Windows lists the rule with the right addresses.");
            else
                notes.Fail("Windows doesn't list the rule as expected, so statuses in this app may be wrong.",
                    "Click Copy report and send the report, so the cause can be found.");

            if (!pingWorks)
            {
                notes.Skip("Couldn't check that Windows enforces the rule: no relay answers ping on this network.");
            }
            else if (await SettleThenAnswersPingAsync(target))
            {
                notes.Fail(target.Desc + " still answers ping, so Windows isn't enforcing the rule.", EnforcementAdvice());
            }
            else
            {
                quietWithRule = true;
                notes.Pass("Windows enforces it: " + target.Desc + " stopped answering ping.");
            }
        }
        catch (Exception ex)
        {
            notes.Fail("The test stopped: " + Com.Describe(ex), null);
        }
        finally
        {
            // Always take the test rule back out, whatever happened above (even a half-made rule).
            TestRuleRemoval removal = await RemoveTestRuleAsync();
            removalProblem = removal.Problem;
            if (removalProblem != null)
                notes.Fail(removalProblem, removal.Advice);
            else if (added)
                notes.Pass("Removed the test rule.");
        }

        // Answering again once the rule is gone shows the silence came from the rule, not from a network hiccup.
        if (quietWithRule && removalProblem == null)
        {
            if (await AnswersPingAsync(target, tries: 3))
                notes.Pass(target.Desc + " answers ping again.");
            else
                notes.Skip(target.Desc + " didn't answer again after the rule came off, so a network hiccup can't be ruled out. Run the test again.");
        }
    }

    sealed class TestRuleRemoval
    {
        public string Problem;   // null when the test rule is gone
        public string Advice;
    }

    async Task<TestRuleRemoval> RemoveTestRuleAsync()
    {
        string deleteByHand = "Click Unblock all, or delete \"" + AppInfo.RulePrefix + SelfTest.RuleCode
                              + "\" under Outbound Rules in Windows Defender Firewall.";
        try
        {
            RuleRemoval removal = await WithFirewall(() => firewall.RemovePopRule(SelfTest.RuleCode));
            if (removal == RuleRemoval.TurnedOff)
            {
                return new TestRuleRemoval
                {
                    Problem = "Windows wouldn't delete the test rule, so it was turned off instead. Windows Firewall seems to be stuck on this PC.",
                    Advice = "Restart the PC, then run the test again. The app deletes the turned-off rule when it starts."
                };
            }
            FirewallRules left = await WithFirewall(() => firewall.GetRules(new[] { SelfTest.RuleCode }));
            return left.Blocks.ContainsKey(SelfTest.RuleCode)
                ? new TestRuleRemoval { Problem = "The test rule is still there after removing it.", Advice = deleteByHand }
                : new TestRuleRemoval();
        }
        catch (Exception ex)
        {
            return new TestRuleRemoval { Problem = "Couldn't remove the test rule: " + Com.Describe(ex), Advice = deleteByHand };
        }
    }

    // Waits a second first, in case Windows takes a moment to apply a new rule, so a ping sent just before
    // the rule took effect can't be mistaken for a rule that's ignored.
    async Task<bool> SettleThenAnswersPingAsync(RelayPop target)
    {
        await Task.Delay(1000);
        return await AnswersPingAsync(target, tries: 2);
    }

    // Up to `tries` rounds, a second apart; true as soon as any of the location's relays replies.
    async Task<bool> AnswersPingAsync(RelayPop pop, int tries)
    {
        for (int attempt = 0; attempt < tries; attempt++)
        {
            if (attempt > 0)
                await Task.Delay(1000);
            Dictionary<string, int> result = await pinger.PingAsync(new List<RelayPop> { pop });
            if (result.TryGetValue(pop.Code, out int ms) && ms >= 0)
                return true;
        }
        return false;
    }

    string EnforcementAdvice()
    {
        if (firewallStatus != null && !firewallStatus.Enforcing)
            return firewallStatus.Summary;
        return "Windows kept the rule, but something on this PC lets traffic past it. Possible causes: another firewall or "
               + "security suite that filters traffic itself, or a VPN or network tool with its own filter driver. "
               + "Turn it off, run the test again, and if it passes, that was the cause.";
    }

    // ---------------------------------------------------------------- Copy report

    string BuildReport()
    {
        bool anyRelayAnswers = pings.Values.Any(ms => ms >= 0);
        var data = new ReportData
        {
            AppVersion = AppInfo.Version,
            LocalTime = DateTimeOffset.Now,
            System = SafeDescribeSystem(),
            Firewall = firewallLabel.Text,
            RelayList = sourceLabel.Text,
            Game = gameLabel.Text.Replace("Deadlock: ", "") + "  ·  auto-unblock " + (autoUnblockCheck.Checked ? "on" : "off"),
            SelfTest = lastSelfTest
        };

        foreach (ListViewItem item in list.Items)
        {
            var pop = (RelayPop)item.Tag;
            RowState state = DescribeRow(pop, item.Checked, anyRelayAnswers);
            string line = pop.Code + "  " + pop.Desc + ": " + state.Status + " (ping " + state.Ping
                          + (state.Jitter != "–" && state.Jitter != "…" ? ", jitter " + state.Jitter + ", loss " + state.Loss : "")
                          + (state.Route != "–" ? ", route " + state.Route : "") + ")";
            if (blocked.ContainsKey(pop.Code))
                data.Blocks.Add(line);
            else if (state.Pending)
                data.Waiting.Add(line);
            if (state.Pending)
                data.Pending++;
        }
        data.TurnedOff.AddRange(turnedOff);

        // Best reply per region; "no reply" when every location there was pinged and none answered.
        foreach (string region in RegionClassifier.Order)
        {
            List<RelayPop> inRegion = pops.Where(p => p.Region == region && !p.IsStale && pings.ContainsKey(p.Code)).ToList();
            if (inRegion.Count == 0)
                continue;
            RelayPop best = inRegion.Where(p => pings[p.Code] >= 0).OrderBy(p => pings[p.Code]).FirstOrDefault();
            data.BestPingByRegion.Add(best == null ? region + " no reply" : region + " " + pings[best.Code] + " ms (" + best.Code + ")");
        }

        data.Analyzer.AddRange(analyzer.ReportLines());
        data.Analyzer.Add((availableUpdate != null ? "Update available: " + availableUpdate.VersionText
                           + (autoUpdateCheck.Checked && loggedUpdateWait != null ? " (waiting: " + loggedUpdateWait + ")" : "")
                           : loggedUpdateProblem != null ? LogText.OneLine(loggedUpdateProblem)
                           : loggedUpToDate ? "Updates: this is the latest version" : "Updates: not checked yet")
                          + " · automatic updates " + (autoUpdateCheck.Checked ? "on" : "off"));
        data.RecentLog.AddRange(recentLog);
        return DiagnosticsReport.Build(data, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    }

    static string SafeDescribeSystem()
    {
        try { return PlatformServices.DescribeSystem(); }
        catch (Exception) { return "unknown"; }
    }

    async Task<T> WithFirewall<T>(Func<T> work)
    {
        await firewallGate.WaitAsync();
        try
        {
            return await Sta.Run(work);
        }
        finally
        {
            firewallGate.Release();
        }
    }

    // ---------------------------------------------------------------- list

    // Fills the list from scratch. Group titles are only ever set here, on new groups: on .NET Framework,
    // changing a ListViewGroup.Header that's already in the list makes the ListView destroy and re-create its
    // window, and the rows it re-ticks meanwhile fire ItemChecked into a half-built list. When the counts in
    // the titles change, the list is rebuilt instead. keepTicks keeps unapplied ticks and the scroll position;
    // without it, the ticks match the firewall.
    void RebuildList(bool keepTicks = false)
    {
        Dictionary<string, bool> ticks = null;
        string topCode = null;
        if (keepTicks)
        {
            ticks = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (ListViewItem item in list.Items)
            {
                if (item.Tag is RelayPop row)
                    ticks[row.Code] = item.Checked;
            }
            try { topCode = (list.TopItem?.Tag as RelayPop)?.Code; }
            catch (Exception) { /* scroll position is a nicety */ }
        }

        var all = new List<RelayPop>();
        if (config != null)
            all.AddRange(config.Pops);

        // Rules for locations Valve no longer lists still show up, so they can be removed.
        var listed = new HashSet<string>(all.Select(p => p.Code), StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, HashSet<string>> rule in blocked)
        {
            if (!listed.Contains(rule.Key))
            {
                string desc = string.Equals(rule.Key, SelfTest.RuleCode, StringComparison.OrdinalIgnoreCase)
                    ? "Leftover rule from Test this PC"
                    : config == null
                        ? "Rule for " + rule.Key.ToUpperInvariant() + " (Valve's list isn't loaded)"
                        : "Old rule for " + rule.Key.ToUpperInvariant() + " (no longer in Valve's list)";
                all.Add(new RelayPop(rule.Key, desc, RegionClassifier.Other, rule.Value.ToList(), isStale: true));
            }
        }
        pops = RegionClassifier.Sort(all);

        // Relay address -> location, so Live route can name the relay a match runs through.
        var byIp = new Dictionary<string, RelayInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (RelayPop pop in pops.Where(p => !p.IsStale))
        {
            foreach (string ip in pop.Relays)
                byIp[ip] = new RelayInfo(pop.Code, pop.Desc);
        }
        relayByIp = byIp;

        suppressCheckEvents = true;
        list.BeginUpdate();
        try
        {
            list.Items.Clear();
            list.Groups.Clear();
            var groups = new Dictionary<string, ListViewGroup>();
            foreach (string region in RegionClassifier.Order)
            {
                if (!pops.Any(p => p.Region == region))
                    continue;
                var group = new ListViewGroup(region, GroupTitle(region));
                list.Groups.Add(group);
                groups[region] = group;
            }

            foreach (RelayPop pop in pops)
            {
                string location = pop.PlacedByCoordinates ? pop.Desc + "  (by map position)" : pop.Desc;
                var item = new ListViewItem(location, groups[pop.Region]) { Tag = pop, UseItemStyleForSubItems = false };
                if (pop.PlacedByCoordinates)
                {
                    item.ToolTipText = "Valve's name for this location wasn't recognised, so it's grouped by its map position. "
                                       + "Untick it if it's in the wrong group.";
                }
                item.SubItems.Add(pop.Code);
                item.SubItems.Add(pop.Relays.Count.ToString(CultureInfo.InvariantCulture));
                item.SubItems.Add("…");   // ping
                item.SubItems.Add("");    // jitter
                item.SubItems.Add("");    // loss
                item.SubItems.Add("");    // route
                item.SubItems.Add("");    // status
                item.Checked = ticks != null && ticks.TryGetValue(pop.Code, out bool ticked) ? ticked : blocked.ContainsKey(pop.Code);
                list.Items.Add(item);
            }
        }
        finally
        {
            list.EndUpdate();
            suppressCheckEvents = false;
        }

        if (topCode != null)
        {
            ListViewItem top = list.Items.Cast<ListViewItem>().FirstOrDefault(item => ((RelayPop)item.Tag).Code == topCode);
            try
            {
                if (top != null)
                    list.TopItem = top;
            }
            catch (Exception)
            {
                // scroll position is a nicety
            }
        }
        UpdateRows();
        FitStatusColumn();
    }

    // "Europe  ·  13 locations  ·  13 blocked"
    string GroupTitle(string region)
    {
        int locations = 0;
        int blockedHere = 0;
        foreach (RelayPop pop in pops)
        {
            if (pop.Region != region)
                continue;
            locations++;
            if (blocked.ContainsKey(pop.Code))
                blockedHere++;
        }
        return region + "  ·  " + Plural(locations, "location") + (blockedHere > 0 ? "  ·  " + blockedHere + " blocked" : "");
    }

    bool GroupTitlesOutOfDate() => list.Groups.Cast<ListViewGroup>().Any(group => group.Header != GroupTitle(group.Name));

    // Ping, status and pending count for every row, plus which buttons are usable. Changes only cell text and
    // colours; group titles are left to RebuildList.
    void UpdateRows()
    {
        if (list == null || IsDisposed || updatingRows)
            return;
        updatingRows = true;
        try
        {
            UpdateRowsCore();
        }
        finally
        {
            updatingRows = false;
        }
    }

    void UpdateRowsCore()
    {
        bool anyRelayAnswers = pings.Values.Any(ms => ms >= 0);
        int pending = 0;

        list.BeginUpdate();
        try
        {
            foreach (ListViewItem item in list.Items)
            {
                if (!(item?.Tag is RelayPop pop))
                    continue;
                RowState state = DescribeRow(pop, item.Checked, anyRelayAnswers);
                SetCell(item, PingColumn, state.Ping, SystemColors.WindowText);
                SetCell(item, JitterColumn, state.Jitter, SystemColors.WindowText);
                SetCell(item, LossColumn, state.Loss, state.LossColor);
                SetCell(item, RouteColumn, state.Route, state.RouteColor);
                SetCell(item, StatusColumn, state.Status, state.Color);
                if (state.Pending)
                    pending++;
            }
        }
        finally
        {
            list.EndUpdate();
        }

        // Column titles can change without upsetting the list (unlike group titles).
        string routeTitle = analyzer != null && analyzer.Settings.Home.HasValue ? "Route" : "Route (set city)";
        if (list.Columns[RouteColumn].Text != routeTitle)
            list.Columns[RouteColumn].Text = routeTitle;

        pendingLabel.Text = pending == 0 ? "No pending changes" : Plural(pending, "change") + " not applied yet";
        pendingLabel.ForeColor = pending == 0 ? SystemColors.GrayText : PendingColor;
        applyButton.Enabled = !Busy && pending > 0;
        unblockAllButton.Enabled = !Busy && blocked.Count > 0;
        blockAllButton.Enabled = !Busy && pops.Any(p => !p.IsStale);
        blockEuropeButton.Enabled = !Busy && pops.Any(p => p.Region == RegionClassifier.Europe);
        refreshPingButton.Enabled = !Busy && pops.Count > 0;
        reloadButton.Enabled = !Busy;
        testButton.Enabled = !Busy && pops.Count > 0;
    }

    sealed class RowState
    {
        public string Status;
        public Color Color;
        public string Ping;
        public string Jitter;
        public string Loss;
        public Color LossColor;
        public string Route;
        public Color RouteColor;
        public bool Pending;   // differs from the firewall until Apply
    }

    // One row's text. Used by the list and by Copy report, so both always agree.
    RowState DescribeRow(RelayPop pop, bool ticked, bool anyRelayAnswers)
    {
        bool hasRule = blocked.ContainsKey(pop.Code);
        bool havePing = pings.TryGetValue(pop.Code, out int ms);
        var state = new RowState { Ping = !havePing ? "…" : ms >= 0 ? ms + " ms" : hasRule ? "blocked" : "no reply" };
        DescribeQuality(pop, hasRule, havePing && ms >= 0 ? ms : (int?)null, state);

        if (hasRule && !ticked) { state.Status = "Unblocks when you Apply"; state.Color = PendingColor; state.Pending = true; }
        else if (!hasRule && pop.IsStale) { state.Status = "Old rule removed"; state.Color = SystemColors.GrayText; }
        else if (!hasRule && ticked) { state.Status = "Blocks when you Apply"; state.Color = PendingColor; state.Pending = true; }
        else if (hasRule && BlockPlanner.IsOutdated(pop, blocked)) { state.Status = "Relays changed · Apply to update"; state.Color = PendingColor; state.Pending = true; }
        else if (hasRule && !havePing) { state.Status = "Blocked · checking…"; state.Color = GoodColor; }
        else if (hasRule && ms >= 0) { state.Status = "Not working: still answers ping"; state.Color = BadColor; }
        else if (hasRule && !anyRelayAnswers) { state.Status = "Blocked (ping can't confirm)"; state.Color = GoodColor; }
        else if (hasRule) { state.Status = "Blocked ✓"; state.Color = GoodColor; }
        else if (turnedOff.Contains(pop.Code, StringComparer.OrdinalIgnoreCase)) { state.Status = "Open · stuck rule turned off"; state.Color = SystemColors.GrayText; }
        else { state.Status = "Open"; state.Color = SystemColors.GrayText; }
        return state;
    }

    // Jitter, loss and route. Blocked locations are silent on purpose, so they get dashes.
    void DescribeQuality(RelayPop pop, bool hasRule, int? ms, RowState state)
    {
        state.LossColor = SystemColors.WindowText;
        state.RouteColor = SystemColors.WindowText;
        if (pop.IsStale || hasRule)
        {
            state.Jitter = state.Loss = state.Route = "–";
            return;
        }
        if (stats.TryGetValue(pop.Code, out LocationStats s))
        {
            state.Jitter = s.JitterText();
            state.Loss = s.LossText();
            if (s.Enough && (s.Replies.LossPercent ?? 0) >= 5)
                state.LossColor = BadColor;
        }
        else
        {
            state.Jitter = state.Loss = "…";
        }

        LatLon? home = analyzer?.Settings.Home;
        LatLon? where = RelayPosition.For(pop);
        if (!home.HasValue || !where.HasValue || !ms.HasValue)
        {
            state.Route = "–";
            return;
        }
        DetourResult route = DetourCheck.Evaluate(home.Value, where.Value, ms.Value);
        state.Route = DetourCheck.Describe(route);
        state.RouteColor = route.Verdict == RouteVerdict.Detour ? BadColor : route.Verdict == RouteVerdict.Long ? PendingColor : SystemColors.WindowText;
    }

    static void SetCell(ListViewItem item, int index, string text, Color color)
    {
        ListViewItem.ListViewSubItem cell = item.SubItems[index];
        if (cell.Text != text)
            cell.Text = text;
        if (cell.ForeColor != color)
            cell.ForeColor = color;
    }

    // WinForms auto-scaling doesn't resize ListView columns, so do it here on high-DPI screens.
    void ScaleColumnsForDpi()
    {
        float dpi;
        using (Graphics graphics = CreateGraphics())
            dpi = graphics.DpiX;
        if (dpi <= 96f)
            return;
        foreach (ColumnHeader column in list.Columns)
            column.Width = (int)Math.Round(column.Width * dpi / 96f);
        FitStatusColumn();
    }

    void FitStatusColumn()
    {
        if (list.Columns.Count <= StatusColumn)
            return;
        int used = 0;
        for (int i = 0; i < StatusColumn; i++)
            used += list.Columns[i].Width;
        // Leave room for the vertical scrollbar even before it appears, so no horizontal one shows up.
        int width = list.ClientSize.Width - used - SystemInformation.VerticalScrollBarWidth - 4;
        if (width > 160)
            list.Columns[StatusColumn].Width = width;
    }

    // ---------------------------------------------------------------- Connection analyzer

    void OnAnalyzerClick(object sender, EventArgs e)
    {
        Log("Clicked Connection analyzer.");
        if (analyzerWindow == null || analyzerWindow.IsDisposed)
        {
            analyzerWindow = new AnalyzerWindow(analyzer);
            analyzerWindow.FormClosed += (s, args) => analyzerWindow = null;
            analyzerWindow.Show(this);
        }
        else
        {
            if (analyzerWindow.WindowState == FormWindowState.Minimized)
                analyzerWindow.WindowState = FormWindowState.Normal;
            analyzerWindow.Activate();
        }
    }

    // Live route's line under the Deadlock line, shown while the game runs.
    void OnAnalyzerUpdated()
    {
        if (IsDisposed)
            return;
        bool show = analyzer.DeadlockRunning;
        if (show)
        {
            string text = analyzer.ShortStatus();
            if (liveLabel.Text != text)
                liveLabel.Text = text;
        }
        if (liveLabel.Visible != show)
            liveLabel.Visible = show;
    }

    void OnHomeChanged() => UpdateRows();

    // Right-click on a location: traceroute it, or copy the relay address that's pinged.
    void OnRowMenuOpening(object sender, CancelEventArgs e)
    {
        ListViewItem item = list.HitTest(list.PointToClient(Cursor.Position)).Item;
        if (item == null && list.FocusedItem != null && list.FocusedItem.Selected)
            item = list.FocusedItem;   // opened from the keyboard
        menuPop = item?.Tag as RelayPop;
        if (menuPop == null || menuPop.IsStale || IcmpPinger.PingTargets(menuPop).Count == 0)
        {
            e.Cancel = true;
            return;
        }
        if (!item.Selected)
        {
            list.SelectedItems.Clear();
            item.Selected = true;
        }
        bool isBlocked = blocked.ContainsKey(menuPop.Code);
        traceMenuItem.Text = isBlocked ? "Traceroute… (unblock it first)" : "Traceroute " + menuPop.Desc + "…";
        traceMenuItem.Enabled = !isBlocked;
    }

    void OnTraceMenuClick(object sender, EventArgs e)
    {
        RelayPop pop = menuPop;
        if (pop == null)
            return;
        Log("Clicked Traceroute for " + PopName(pop.Code) + ".");
        if (blocked.ContainsKey(pop.Code))
        {
            ShowInfo("Traceroute", pop.Desc + " is blocked, so traceroute can't reach it. Unblock it first.");
            return;
        }
        if (!IPAddress.TryParse(IcmpPinger.PingTargets(pop).First(), out IPAddress target))
            return;
        new TracerouteWindow(target, pop.Desc + " (" + pop.Code + ")", analyzer.Prober, Log, Font).Show(this);
    }

    void OnCopyAddressClick(object sender, EventArgs e)
    {
        RelayPop pop = menuPop;
        if (pop == null)
            return;
        string ip = IcmpPinger.PingTargets(pop).First();
        try
        {
            Clipboard.SetDataObject(ip, true, 5, 100);
            Log("Copied " + PopName(pop.Code) + "'s relay address " + ip + ".");
        }
        catch (Exception ex)
        {
            ShowError("Couldn't copy", ex.Message);
        }
    }

    // What the analyzer needs from this window.
    string IAnalyzerHost.DataDir => AppInfo.DataDir;
    Font IAnalyzerHost.UiFont => Font;
    void IAnalyzerHost.Log(string message) => Log(message);

    RelayInfo IAnalyzerHost.FindRelay(IPAddress address) =>
        address != null && relayByIp.TryGetValue(address.ToString(), out RelayInfo relay) ? relay : null;

    bool IAnalyzerHost.IsBlocked(IPAddress address)
    {
        string ip = address?.ToString();
        return ip != null && blocked.Values.Any(set => set.Contains(ip));
    }

    // The bufferbloat test pings the open location with the lowest ping.
    IPAddress IAnalyzerHost.BestUnblockedRelay()
    {
        RelayPop best = pops.Where(p => !p.IsStale && !blocked.ContainsKey(p.Code) && pings.TryGetValue(p.Code, out int ms) && ms >= 0)
                            .OrderBy(p => pings[p.Code])
                            .FirstOrDefault();
        string ip = best == null ? null : IcmpPinger.PingTargets(best).FirstOrDefault();
        return ip != null && IPAddress.TryParse(ip, out IPAddress address) ? address : null;
    }

    // ---------------------------------------------------------------- updates

    const string UpdateButtonTip = "Downloads the new version from GitHub, checks it, and restarts the app. Your blocks stay on.";

    async void OnUpdateTimerTick(object sender, EventArgs e) => await CheckForUpdatesAsync();

    async void OnUpdateClick(object sender, EventArgs e)
    {
        Log("Clicked " + updateButton.Text + ".");
        if (availableUpdate == null && whatsNew != null)
        {
            string notes = whatsNew;
            whatsNew = null;
            updateButton.Visible = false;
            ShowInfo("What's new in " + AppInfo.Version, notes);
            return;
        }
        await InstallUpdateAsync();
    }

    // Asks GitHub for the latest release. A newer one shows the Update button, then installs itself when the app
    // is idle (or, with automatic updates off, the app asks). Problems are logged once and checked again in six hours.
    async Task CheckForUpdatesAsync()
    {
        if (updating || IsDisposed)
            return;
        ReleaseInfo found;
        Version current;
        if (!VersionNumbers.TryParse(AppInfo.Version, out current))
            return;
        try
        {
            found = await Task.Run(() => updater.FindNewer(current));
        }
        catch (Exception ex)
        {
            if (IsDisposed)
                return;
            string problem = "Couldn't check for updates: " + DescribeUpdateError(ex);
            if (problem != loggedUpdateProblem)
                Log(problem);
            loggedUpdateProblem = problem;
            return;
        }
        if (IsDisposed)
            return;
        loggedUpdateProblem = null;
        if (found == null)
        {
            if (!loggedUpToDate)
                Log("Checked for updates: " + AppInfo.Version + " is the latest version.");
            loggedUpToDate = true;
            return;
        }
        if (availableUpdate == null || found.Version > availableUpdate.Version)
        {
            availableUpdate = found;
            updateOffered = false;
            autoUpdateFailed = false;   // a failed try was for an older version
            whatsNew = null;
            tips.SetToolTip(updateButton, UpdateButtonTip);
            updateButton.Text = "Update to " + found.VersionText;
            updateButton.Enabled = true;
            updateButton.Visible = true;
            Log("Version " + found.VersionText + " is available (this is " + AppInfo.Version + ")."
                + (autoUpdateCheck.Checked
                    ? " It installs itself once Deadlock is closed and the app hasn't been used for " + AutoUpdatePolicy.Describe(PlatformServices.AutoUpdateIdle) + "."
                    : ""));
        }
        MaybeUpdate(IsGameRunning());
    }

    static string DescribeUpdateError(Exception ex)
    {
        if (ex is WebException web && web.Response is HttpWebResponse response)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
                return "no version has been published on GitHub yet.";
            if ((int)response.StatusCode == 403 || (int)response.StatusCode == 429)
                return "GitHub is limiting requests right now; it'll try again later.";
            return "GitHub answered " + (int)response.StatusCode + " " + response.StatusDescription + ".";
        }
        return LogText.OneLine(ex.GetBaseException().Message);
    }

    // Called every few seconds. With "Update automatically" ticked, a new version installs itself once nothing is
    // going on and nobody has used the app for a minute; otherwise the app asks once.
    void MaybeUpdate(bool gameRunning)
    {
        if (availableUpdate == null || IsDisposed)
            return;
        if (!autoUpdateCheck.Checked)
        {
            MaybeOfferUpdate(gameRunning);
            return;
        }

        TimeSpan idle = activity.IdleFor;
        string whyNot = AutoUpdatePolicy.WhyNot(new AutoUpdateState
        {
            Enabled = true,
            UpdateAvailable = true,
            Updating = updating,
            FailedThisSession = autoUpdateFailed,
            GameRunning = gameRunning,
            AutoUnblockPending = autoUnblockCheck.Checked && blocked.Count > 0 && gameSeenRunning,
            Busy = Busy || changingRules,
            DialogOpen = dialogDepth > 0,
            OtherWindowOpen = Application.OpenForms.Cast<Form>().Any(form => !ReferenceEquals(form, this) && form.Visible),
            TestRunning = analyzerWindow != null && analyzerWindow.TestRunning,
            IdleFor = idle
        }, PlatformServices.AutoUpdateIdle);
        if (whyNot != null)
        {
            // Logged when the reason changes, so the log shows why an update hasn't happened yet.
            if (whyNot != loggedUpdateWait && !updating)
                Log("The update to " + availableUpdate.VersionText + " is waiting: " + whyNot + ".");
            loggedUpdateWait = whyNot;
            return;
        }
        loggedUpdateWait = null;
        Log("Installing " + availableUpdate.VersionText + " automatically: Deadlock is closed and the app hasn't been used for "
            + AutoUpdatePolicy.Describe(idle) + ".");
        updating = true;   // so the next poll can't start a second install before this one begins
        BeginInvoke(new Action(StartAutomaticUpdate));
    }

    async void StartAutomaticUpdate()
    {
        updating = false;
        await InstallUpdateAsync(automatic: true);
    }

    // Asks once per new version, only when nothing else is going on: not in a match, no other question open,
    // no rule change running, no auto-unblock about to happen and no bufferbloat test running.
    void MaybeOfferUpdate(bool gameRunning)
    {
        if (availableUpdate == null || updateOffered || updating || Busy || dialogDepth > 0 || gameRunning || IsDisposed)
            return;
        if (autoUnblockCheck.Checked && blocked.Count > 0 && gameSeenRunning)
            return;
        if (analyzerWindow != null && analyzerWindow.TestRunning)
            return;
        updateOffered = true;
        string notes = UpdateFeed.Summary(availableUpdate.Notes);
        DialogResult answer = Ask("Version " + availableUpdate.VersionText + " of " + AppInfo.Name + " is out (you have " + AppInfo.Version + ").\n\n"
                                  + (notes.Length > 0 ? "What's new:\n" + notes + "\n\n" : "")
                                  + "Update now? The app restarts by itself in a few seconds"
                                  + (blocked.Count > 0 ? ", and your blocks stay on." : "."),
                                  MessageBoxButtons.YesNo, MessageBoxIcon.Information);
        if (answer == DialogResult.Yes)
            BeginInvoke(new Action(StartUpdateFromQuestion));
        else
            Log("The Update button stays at the top of the side panel for when you want it.");
    }

    async void StartUpdateFromQuestion() => await InstallUpdateAsync();

    // Downloads and checks the new exe, puts it in place, starts it and closes this copy. The new copy waits for
    // this one to close, takes over the blocks as they are, and deletes the old file. `automatic`: started by
    // MaybeUpdate rather than a click, so nothing pops up, and a failure is only logged.
    async Task InstallUpdateAsync(bool automatic = false)
    {
        ReleaseInfo release = availableUpdate;
        if (updating || release == null || IsDisposed)
            return;
        if (IsGameRunning())
        {
            if (automatic)
                Log("The automatic update stopped before it began: Deadlock started.");
            else
                ShowInfo("Update", "Close Deadlock first: updating restarts this app, and it's better not to during a match.");
            return;
        }
        if (Busy || changingRules)
        {
            if (automatic)
                Log("The automatic update stopped before it began: a change started.");
            else
                ShowInfo("Update", "Wait for the current change to finish, then click Update again.");
            return;
        }

        // Out of sight (minimized, or another program in front): the new copy starts minimized too.
        bool startMinimized = automatic && (WindowState == FormWindowState.Minimized || ActiveForm == null);
        updating = true;
        updateButton.Enabled = false;
        updateButton.Text = "Downloading…";
        Log("Downloading version " + release.VersionText + " from GitHub…");
        string exe = Application.ExecutablePath;
        string folder = Path.GetDirectoryName(exe);
        UpdatePlan plan = null;
        try
        {
            string downloaded = await Task.Run(() => updater.Download(release, folder, percent => SetUpdateProgress(percent)));
            Log("Downloaded " + release.ExeName + ": its SHA-256 matches the published one and it's " + AppInfo.Name + " " + release.VersionText + ".");
            plan = UpdateInstaller.Plan(exe, release.Version);
            UpdateInstaller.Install(plan, downloaded);
            try
            {
                UpdateNotes.Save(AppInfo.DataDir, release.Version, automatic, release.Notes);
            }
            catch (Exception notesError)
            {
                Log("Couldn't keep the release notes for after the restart: " + notesError.Message);
            }
            int pid;
            using (Process self = Process.GetCurrentProcess())
                pid = self.Id;
            var start = new ProcessStartInfo(plan.NewExe, UpdateHandover.Arguments(plan.ToDeleteLater, pid, AppInfo.Version, startMinimized))
            {
                UseShellExecute = false,
                WorkingDirectory = folder,
            };
            // An antivirus often scans a new exe the moment it appears and holds it for a second or two.
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    Process.Start(start)?.Dispose();
                    break;
                }
                catch (Exception) when (attempt < 5)
                {
                    await Task.Delay(1000);
                }
            }
        }
        catch (Exception ex)
        {
            string why = ex is WebException ? "The download failed: " + DescribeUpdateError(ex) : LogText.OneLine(ex.Message);
            bool rolledBack = true;
            if (plan != null)
            {
                try
                {
                    UpdateInstaller.Rollback(plan);
                }
                catch (Exception rollbackError)
                {
                    rolledBack = false;
                    Log("Couldn't put the old version back in place: " + rollbackError.Message);
                }
            }
            UpdateNotes.Discard(AppInfo.DataDir);
            updating = false;
            if (!IsDisposed)
            {
                updateButton.Enabled = true;
                updateButton.Text = "Update to " + release.VersionText;
                if (automatic && rolledBack)
                {
                    // Nothing changed, so there's no need to interrupt: the log says what happened, and the button stays.
                    autoUpdateFailed = true;
                    Log("The automatic update to " + release.VersionText + " didn't work: " + why.TrimEnd('.') + ". Nothing was changed. "
                        + "Click Update to try again; otherwise it tries again the next time the app starts.");
                }
                else
                {
                    ShowError("Couldn't update", why + "\n\n" + (rolledBack ? "Nothing was changed. " : "")
                              + "You can try again, or download it yourself from " + UpdateFeed.ReleasesPage);
                }
            }
            return;
        }

        Log("Restarting into version " + release.VersionText + (blocked.Count > 0 ? "; the blocks stay on." : ".")
            + (startMinimized ? " It starts minimized, as this window was out of sight." : ""));
        closeConfirmed = true;   // no "remove blocks?" question: the new version takes them over
        Close();
    }

    void SetUpdateProgress(int percent)
    {
        if (IsDisposed)
            return;
        try
        {
            BeginInvoke(new Action(() =>
            {
                if (!IsDisposed && updating)
                    updateButton.Text = "Downloading… " + percent.ToString(CultureInfo.InvariantCulture) + "%";
            }));
        }
        catch (InvalidOperationException)
        {
            // window closing
        }
    }

    // This copy was started by the previous version's update: say so, show what's new, and remove the old version's file.
    async Task FinishUpdateAsync()
    {
        UpdateNoteData notes = null;
        try
        {
            if (VersionNumbers.TryParse(AppInfo.Version, out Version current))
                notes = UpdateNotes.Take(AppInfo.DataDir, current);
        }
        catch (Exception ex)
        {
            Log("Couldn't read the release notes the update left: " + ex.Message);
        }
        Log("Updated " + (notes != null && notes.Automatic ? "automatically " : "") + "from " + handover.FromVersion + " to " + AppInfo.Version + "."
            + (blocked.Count > 0 ? " Kept " + Plural(blocked.Count, "block") + " from before the update." : ""));
        string summary = notes == null ? "" : UpdateFeed.Summary(notes.Notes, maxLines: 12);
        if (summary.Length > 0)
        {
            Log("What's new in " + AppInfo.Version + ":");
            foreach (string line in summary.Split('\n'))
                Log("  " + line);
            // A notice rather than a message box, so an automatic update never interrupts anyone.
            whatsNew = summary;
            tips.SetToolTip(updateButton, "Shows what's new in this version.");
            updateButton.Text = "Updated to " + AppInfo.Version + " · what's new";
            updateButton.Visible = true;
        }
        string exe = Application.ExecutablePath;
        string problem = await Task.Run(() => handover.DeleteOldExe(exe));
        Log(problem == null
            ? "Removed the old version's file (" + Path.GetFileName(handover.OldExe) + ")."
            : "Couldn't remove the old version's file " + handover.OldExe + ": " + problem + " It's safe to delete it yourself.");
    }

    // Partial downloads from an update that was interrupted, and the previous version's ".old" copy if an
    // update couldn't delete it.
    void RemoveLeftoverDownloads()
    {
        var leftovers = UpdateInstaller.LeftoverDownloads(Path.GetDirectoryName(Application.ExecutablePath));
        if (handover == null && File.Exists(Application.ExecutablePath + ".old"))
            leftovers.Add(Application.ExecutablePath + ".old");
        if (handover == null)
            UpdateNotes.Discard(AppInfo.DataDir);   // notes from an update that never started its new version
        foreach (string part in leftovers)
        {
            try
            {
                File.Delete(part);
                Log("Removed an unfinished update download: " + Path.GetFileName(part) + ".");
            }
            catch (Exception)
            {
                // still in use; next start
            }
        }
    }

    // ---------------------------------------------------------------- helpers

    HashSet<string> ProbeCodes()
    {
        var codes = new HashSet<string>(settings.KnownCodes, StringComparer.OrdinalIgnoreCase);
        codes.UnionWith(blocked.Keys);
        codes.UnionWith(turnedOff);
        if (config != null)
            codes.UnionWith(config.Pops.Select(p => p.Code));
        codes.Add(SelfTest.RuleCode);
        return codes;
    }

    // Windows re-checks open connections whenever firewall rules change, so a new block on a relay a match
    // is using drops that match. Asked only when blocks would be added while deadlock.exe is running.
    bool ConfirmBlockingWhileGameRuns()
    {
        if (!IsGameRunning())
            return true;

        return Ask("Deadlock is running.\n\n"
                   + "If you're in a match or searching for one, blocking now can drop you, because Windows re-checks open "
                   + "connections when firewall rules change. That could count as leaving the match.\n\n"
                   + "From the main menu it's normally fine. Block now?",
                   MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    }

    // Blocks outlive the app (a crash, a restart, or "No" on the close question). With auto-unblock on they're
    // meant to be temporary, so offer to clear them. If Deadlock is already running they're likely in use.
    async Task OfferToRemoveLeftoverBlocksAsync()
    {
        if (blocked.Count == 0 || !autoUnblockCheck.Checked || IsDisposed)
            return;
        if (IsGameRunning())
            return;

        List<string> names = blocked.Keys.Select(PopLabel).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        string summary = string.Join(", ", names.Take(4)) + (names.Count > 4 ? " and " + (names.Count - 4) + " more" : "");
        DialogResult answer = Ask("Blocks from an earlier session are still on: " + summary + ".\n\n"
                                  + "While they're on, Deadlock and other Valve games can't use those servers, solo games included.\n\n"
                                  + "Remove them now? Choose No if you're about to play with them.",
                                  MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer == DialogResult.Yes)
            await UnblockAllAsync("left over from an earlier session");
        else
            Log("Kept " + Plural(blocked.Count, "block") + " from an earlier session. Auto-unblock removes "
                + (blocked.Count == 1 ? "it" : "them") + " after your next game.");
    }

    string PopLabel(string code)
    {
        if (string.Equals(code, SelfTest.RuleCode, StringComparison.OrdinalIgnoreCase))
            return "a leftover test rule";
        RelayPop pop = pops.FirstOrDefault(p => string.Equals(p.Code, code, StringComparison.OrdinalIgnoreCase));
        return pop == null || pop.IsStale ? code.ToUpperInvariant() : pop.Desc;
    }

    string PopName(string code)
    {
        RelayPop pop = pops.FirstOrDefault(p => string.Equals(p.Code, code, StringComparison.OrdinalIgnoreCase));
        return pop == null || pop.IsStale ? code : pop.Desc + " (" + code + ")";
    }

    bool ConfirmFirewallUsable()
    {
        if (firewallStatus == null || firewallStatus.Enforcing)
            return true;
        if (!firewallStatus.Available)
        {
            ShowError("Windows Firewall isn't available", firewallStatus.Summary);
            return false;
        }
        return Ask(firewallStatus.Summary + "\n\nThe rules will be saved, but they won't block anything until that's fixed. Continue?",
                   MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
    }

    // A question that changes what happens next. The timers pause while it's open, so an auto-unblock or
    // refresh can't change the rules underneath it and leave the answer acting on an outdated plan.
    DialogResult Ask(string text, MessageBoxButtons buttons, MessageBoxIcon icon,
                     MessageBoxDefaultButton defaultButton = MessageBoxDefaultButton.Button1)
    {
        bool pingWasOn = pingTimer.Enabled;
        bool gameWasOn = gameTimer.Enabled;
        pingTimer.Stop();
        gameTimer.Stop();
        DialogResult answer = DialogResult.None;
        dialogDepth++;
        try
        {
            answer = MessageBox.Show(this, text, AppInfo.Name, buttons, icon, defaultButton);
            return answer;
        }
        finally
        {
            dialogDepth--;
            Log("Asked \"" + LogText.OneLine(text.Split('\n')[0]) + "\": " + answer + ".");
            if (!IsDisposed)
            {
                if (pingWasOn)
                    pingTimer.Start();
                if (gameWasOn)
                    gameTimer.Start();
            }
        }
    }

    void ShowError(string title, string message)
    {
        Log("Error shown: " + title + ". " + LogText.OneLine(message));
        dialogDepth++;
        try { MessageBox.Show(this, message, AppInfo.Name + ": " + title, MessageBoxButtons.OK, MessageBoxIcon.Error); }
        finally { dialogDepth--; }
    }

    void ShowInfo(string title, string message)
    {
        Log("Message shown: " + title + ". " + LogText.OneLine(message));
        dialogDepth++;
        try { MessageBox.Show(this, message, AppInfo.Name + ": " + title, MessageBoxButtons.OK, MessageBoxIcon.Information); }
        finally { dialogDepth--; }
    }

    void SaveSettings()
    {
        if (!settings.Save(out string problem))
            Log("Couldn't save the settings: " + problem);
    }

    // A crash, as one line in the window's log (Program writes the full details to log.txt itself).
    internal void LogCrash(string summary) => Log(summary, toFile: false);

    bool IsGameRunning()
    {
        try
        {
            return gameProbe.IsDeadlockRunning();
        }
        catch (Exception ex)
        {
            if (ex.Message != loggedGameProbeError)
                Log("Couldn't check whether Deadlock is running: " + ex.Message);
            loggedGameProbeError = ex.Message;
            return false;
        }
    }

    int[] GameProcessIds()
    {
        try
        {
            return gameProbe.DeadlockProcessIds() ?? new int[0];
        }
        catch (Exception ex)
        {
            if (ex.Message != loggedGameProbeError)
                Log("Couldn't check whether Deadlock is running: " + ex.Message);
            loggedGameProbeError = ex.Message;
            return new int[0];
        }
    }

    bool Busy => busyCount > 0;

    // A counter, so an auto-unblock that runs while the relay list is loading doesn't
    // clear the busy state the loading still needs.
    void SetBusy(bool value)
    {
        busyCount = Math.Max(0, busyCount + (value ? 1 : -1));
        if (IsDisposed)
            return;
        UseWaitCursor = Busy;
        UpdateRows();
    }

    // Safe to call from any thread.
    void Log(string message) => Log(message, toFile: true);

    void Log(string message, bool toFile)
    {
        if (string.IsNullOrEmpty(message) || IsDisposed)
            return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action<string, bool>(Log), message, toFile); }
            catch (InvalidOperationException) { /* window is closing */ }
            return;
        }

        DateTime now = DateTime.Now;
        string stamp = now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        logBox.AppendText(stamp + "  " + message + Environment.NewLine);
        recentLog.Add(stamp + "  " + message);
        if (recentLog.Count > 200)
            recentLog.RemoveRange(0, recentLog.Count - 200);
        if (toFile)
            FileLog.Write(now, message);
    }

    static string DescribeSource(SdrConfig c)
    {
        string source = c.AppId == SdrConfigService.DeadlockAppId ? "Deadlock's relay list" : "CS2's relay list (Deadlock's own wasn't available)";
        string age = c.FromCache
            ? "saved copy from " + c.FetchedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)
            : "downloaded at " + c.FetchedUtc.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);
        return source + "  ·  revision " + c.Revision + "  ·  " + Plural(c.Pops.Count, "location") + "  ·  " + age;
    }

    static string Plural(int count, string word) => count + " " + word + (count == 1 ? "" : "s");

    static Dictionary<string, HashSet<string>> NewCodeMap() => new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

    static Dictionary<string, int> NewPingMap() => new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
}

// Native double buffering (LVS_EX_DOUBLEBUFFER) so ping updates don't flicker.
// The location list. Double-buffered against flicker. RebuildingWindow is true while Windows builds or
// rebuilds the list's window: .NET Framework puts the rows back then and replays their ticks as ItemChecked
// events before every row is back, so those events must not be treated as the user's clicks.
sealed class BufferedListView : ListView
{
    bool creatingWindow;

    public BufferedListView()
    {
        DoubleBuffered = true;
    }

    public bool RebuildingWindow => creatingWindow || RecreatingHandle;

    protected override void OnHandleCreated(EventArgs e)
    {
        creatingWindow = true;
        try
        {
            base.OnHandleCreated(e);
        }
        finally
        {
            creatingWindow = false;
        }
    }
}
