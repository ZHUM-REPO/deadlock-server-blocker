using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Windows.Forms;

// The Connection analyzer window: your city for the detour check, Live route, the match graph and the bufferbloat test.
sealed class AnalyzerWindow : Form
{
    const string CurrentMatchItem = "This match (live)";

    readonly ConnectionAnalyzer analyzer;
    readonly IAnalyzerHost host;
    readonly ComboBox city = new ComboBox();
    readonly Label cityStatus = new Label();
    readonly Label liveStatus = new Label();
    readonly Button traceLive = new Button();
    readonly ComboBox matchPicker = new ComboBox();
    readonly Button openFolder = new Button();
    readonly MatchGraph graph = new MatchGraph();
    readonly Button bloatRun = new Button();
    readonly Button bloatManual = new Button();
    readonly Label bloatResult = new Label();
    CancellationTokenSource bloatCts;
    bool refreshingMatches;

    // True while the bufferbloat test runs (the update question waits for it).
    public bool TestRunning => bloatCts != null;

    public AnalyzerWindow(ConnectionAnalyzer analyzer)
    {
        this.analyzer = analyzer;
        host = analyzer.Host;
        Font = host.UiFont ?? SystemFonts.MessageBoxFont;
        Text = "Connection analyzer";
        StartPosition = FormStartPosition.CenterParent;
        ShowIcon = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        Padding = new Padding(10);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(BuildCitySection(), 0, 0);
        layout.Controls.Add(BuildLiveSection(), 0, 1);
        layout.Controls.Add(BuildMatchSection(), 0, 2);
        layout.Controls.Add(BuildBloatSection(), 0, 3);
        Controls.Add(layout);

        ClientSize = new Size(860, 680);
        MinimumSize = new Size(620, 560);

        analyzer.Updated += OnAnalyzerUpdated;
        analyzer.MatchSaved += OnMatchSaved;
        RefreshLive();
        RefreshMatchList(null);
        if (analyzer.LastBufferbloat != null)
            ShowBloat(analyzer.LastBufferbloat);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            analyzer.Updated -= OnAnalyzerUpdated;
            analyzer.MatchSaved -= OnMatchSaved;
            bloatCts?.Cancel();
        }
        base.Dispose(disposing);
    }

    // A box that's as tall as its content. (A docked-fill child inside an auto-sizing box makes WinForms
    // size the box from the window instead, so the content is docked to the top.)
    static GroupBox Section(string title, Control content)
    {
        var box = new GroupBox
        {
            Text = title,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top,
            Padding = new Padding(8, 6, 8, 8),
            Margin = new Padding(0, 0, 0, 8),
        };
        content.Dock = DockStyle.Top;
        box.Controls.Add(content);
        return box;
    }

    readonly List<Label> wrapping = new List<Label>();

    Label Note(string text)
    {
        var label = new Label { Text = text, AutoSize = true, MaximumSize = new Size(800, 0), Padding = new Padding(0, 2, 0, 2) };
        wrapping.Add(label);
        return label;
    }

    // Wrap long text to the window's width.
    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        int width = Math.Max(200, ClientSize.Width - Padding.Horizontal - 40);
        foreach (Label label in wrapping)
            label.MaximumSize = new Size(width, 0);
    }

    Control BuildCitySection()
    {
        city.DropDownStyle = ComboBoxStyle.DropDown;
        city.AutoCompleteMode = AutoCompleteMode.SuggestAppend;
        city.AutoCompleteSource = AutoCompleteSource.ListItems;
        city.Width = 320;
        city.MaxDropDownItems = 20;
        city.Items.AddRange(Cities.All.Cast<object>().ToArray());
        city.Text = analyzer.Settings.HomeName;
        city.SelectionChangeCommitted += (s, e) => BeginInvoke(new Action(ApplyCity));
        city.Leave += (s, e) => ApplyCity();
        city.KeyDown += (s, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                ApplyCity();
                e.SuppressKeyPress = true;
            }
        };
        cityStatus.AutoSize = true;
        cityStatus.Padding = new Padding(6, 4, 0, 0);
        UpdateCityStatus(null);

        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        row.Controls.Add(city);
        row.Controls.Add(cityStatus);
        var panel = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        panel.Controls.Add(Note("The Route column compares each location's ping with the lowest ping possible over that distance, so a route that goes "
            + "the long way round stands out. Pick your city, or type latitude, longitude (for example 24.71, 46.68)."));
        panel.Controls.Add(row);
        return Section("Your city", panel);
    }

    void ApplyCity()
    {
        string text = city.Text.Trim();
        if (text.Length == 0)
        {
            analyzer.SetHome("", null);
            UpdateCityStatus(null);
            return;
        }
        City c = Cities.Find(text);
        LatLon p;
        if (c != null)
        {
            if (city.Text != c.Display)
                city.Text = c.Display;
            analyzer.SetHome(c.Display, c.Point);
            UpdateCityStatus(null);
        }
        else if (LatLon.TryParse(text, out p))
        {
            analyzer.SetHome(text, p);
            UpdateCityStatus(null);
        }
        else
        {
            UpdateCityStatus("Not in the list. Pick a city, or type latitude, longitude.");
        }
    }

    void UpdateCityStatus(string error)
    {
        if (error != null)
        {
            cityStatus.ForeColor = Color.Firebrick;
            cityStatus.Text = error;
        }
        else
        {
            cityStatus.ForeColor = SystemColors.GrayText;
            cityStatus.Text = analyzer.Settings.Home.HasValue ? "Using " + analyzer.Settings.Home.Value + "." : "Not set: the Route column stays empty.";
        }
    }

    Control BuildLiveSection()
    {
        liveStatus.AutoSize = true;
        liveStatus.MinimumSize = new Size(0, Font.Height * 2 + 4);
        liveStatus.MaximumSize = new Size(800, 0);
        wrapping.Add(liveStatus);
        traceLive.Text = "Traceroute this relay…";
        traceLive.AutoSize = true;
        traceLive.Click += (s, e) =>
        {
            ActiveRelay p = analyzer.Live.Primary;
            if (p != null)
                new TracerouteWindow(p.Address, p.Label, analyzer.Prober, host.Log, Font).Show(this);
        };
        var panel = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        panel.Controls.Add(liveStatus);
        panel.Controls.Add(traceLive);
        return Section("Live route", panel);
    }

    Control BuildMatchSection()
    {
        matchPicker.DropDownStyle = ComboBoxStyle.DropDownList;
        matchPicker.Width = 260;
        matchPicker.SelectedIndexChanged += (s, e) =>
        {
            if (!refreshingMatches)
                ShowSelectedMatch();
        };
        openFolder.Text = "Open folder";
        openFolder.AutoSize = true;
        openFolder.Click += (s, e) => OpenMatchFolder();
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        top.Controls.Add(matchPicker);
        top.Controls.Add(openFolder);
        top.Controls.Add(Note("Each match is saved as a CSV and a picture, next to log.txt."));

        graph.Dock = DockStyle.Fill;
        graph.Font = Font;
        graph.MinimumSize = new Size(200, 160);
        var panel = new Panel { Dock = DockStyle.Fill };
        panel.Controls.Add(graph);
        panel.Controls.Add(top);
        var box = new GroupBox { Text = "Match graph", Dock = DockStyle.Fill, Padding = new Padding(8, 6, 8, 8), Margin = new Padding(0, 0, 0, 8) };
        box.Controls.Add(panel);
        return box;
    }

    Control BuildBloatSection()
    {
        bloatRun.Text = "Run test";
        bloatRun.AutoSize = true;
        bloatRun.Click += (s, e) => StartOrStopBloat(manual: false);
        bloatManual.Text = "Test with my own speed test…";
        bloatManual.AutoSize = true;
        bloatManual.Click += (s, e) => StartOrStopBloat(manual: true);
        bloatResult.AutoSize = true;
        bloatResult.MaximumSize = new Size(800, 0);
        bloatResult.Padding = new Padding(0, 4, 0, 0);
        wrapping.Add(bloatResult);
        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        buttons.Controls.Add(bloatRun);
        buttons.Controls.Add(bloatManual);
        var panel = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        panel.Controls.Add(Note("Checks how much your ping rises when the connection is busy. It downloads, then uploads, as fast as your line allows "
            + "for about 12 seconds each, using Cloudflare's speed test servers. Don't run it during a match."));
        panel.Controls.Add(buttons);
        panel.Controls.Add(bloatResult);
        return Section("Bufferbloat test", panel);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        // Keep the window on the screen it opens on (small laptops, high display scaling).
        Rectangle area = Screen.FromControl(Owner ?? this).WorkingArea;
        if (Height > area.Height)
            Height = area.Height;
        if (Width > area.Width)
            Width = area.Width;
    }

    void OnAnalyzerUpdated()
    {
        if (IsDisposed)
            return;
        RefreshLive();
        if (matchPicker.SelectedItem as string == CurrentMatchItem)
            graph.Recording = analyzer.CurrentMatch ?? analyzer.LastMatch;
    }

    void OnMatchSaved(MatchRecording rec)
    {
        if (!IsDisposed)
            RefreshMatchList((matchPicker.SelectedItem as SavedMatch)?.BaseName);
    }

    void RefreshLive()
    {
        liveStatus.Text = analyzer.StatusText();
        traceLive.Enabled = analyzer.Live.InGame;
    }

    // A saved match in the picker: "2026-11-28 19:04" instead of the file name.
    sealed class SavedMatch
    {
        public readonly string BaseName;
        public SavedMatch(string baseName) { BaseName = baseName; }
        public override string ToString()
        {
            DateTime t;
            return DateTime.TryParseExact(BaseName, "'match-'yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t)
                ? "Match at " + t.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                : BaseName;
        }
    }

    void RefreshMatchList(string keepSelected)
    {
        refreshingMatches = true;
        try
        {
            matchPicker.Items.Clear();
            matchPicker.Items.Add(CurrentMatchItem);
            int index = 0;
            foreach (string name in MatchStore.List(host.DataDir))
            {
                int at = matchPicker.Items.Add(new SavedMatch(name));
                if (name == keepSelected)
                    index = at;
            }
            matchPicker.SelectedIndex = index;
        }
        catch (Exception ex)
        {
            host.Log("Couldn't list saved matches: " + ex.Message);
        }
        finally
        {
            refreshingMatches = false;
        }
        ShowSelectedMatch();
    }

    void ShowSelectedMatch()
    {
        var saved = matchPicker.SelectedItem as SavedMatch;
        if (saved == null)
        {
            graph.EmptyText = analyzer.DeadlockRunning
                ? "No match yet. The graph fills in while you play."
                : "No match recorded yet. Start Deadlock and play a match: the graph fills in as you play.";
            graph.Recording = analyzer.CurrentMatch ?? analyzer.LastMatch;
            return;
        }
        MatchRecording rec = null;
        try
        {
            rec = MatchStore.Load(host.DataDir, saved.BaseName);
        }
        catch (Exception ex)
        {
            host.Log("Couldn't open " + saved.BaseName + ": " + ex.Message);
        }
        graph.EmptyText = "Couldn't read " + saved.BaseName + ".csv.";
        graph.Recording = rec;
    }

    void OpenMatchFolder()
    {
        string folder = MatchStore.Folder(host.DataDir);
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start("explorer.exe", "\"" + folder + "\"");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Couldn't open " + folder + ": " + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    async void StartOrStopBloat(bool manual)
    {
        if (bloatCts != null)
        {
            bloatCts.Cancel();
            return;
        }
        if (analyzer.Live.InGame)
        {
            MessageBox.Show(this, "You're in a match. Finish it first: the test would make it lag.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        IPAddress target = host.BestUnblockedRelay();
        if (target == null)
        {
            MessageBox.Show(this, "No unblocked location is answering pings right now, so there's nothing to measure against.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        string question = manual
            ? "This measures your ping for 30 seconds. After you press OK, start a speed test in your browser (or a big download) straight away, and let it run until this finishes."
            : "This downloads and then uploads as fast as your connection allows, for about 12 seconds each, from Cloudflare's speed test servers. "
              + "On a 100 Mbps line that's roughly 150 MB of data. Close other downloads and calls first.\r\n\r\nRun it now?";
        if (MessageBox.Show(this, question, Text, manual ? MessageBoxButtons.OKCancel : MessageBoxButtons.YesNo, MessageBoxIcon.Question)
            != (manual ? DialogResult.OK : DialogResult.Yes))
            return;

        bloatCts = new CancellationTokenSource();
        Button active = manual ? bloatManual : bloatRun;
        Button other = manual ? bloatRun : bloatManual;
        string activeText = active.Text;
        active.Text = "Stop";
        other.Enabled = false;
        bloatResult.ForeColor = SystemColors.ControlText;
        host.Log("Bufferbloat test started" + (manual ? " (manual)" : "") + ", pinging " + target + ".");
        try
        {
            var test = new BufferbloatTest(analyzer.Prober);
            ILoadGenerator load = manual ? null : analyzer.LoadFactory();
            var progress = new Progress<string>(text => { if (!IsDisposed) bloatResult.Text = text; });
            BufferbloatResult result = await test.RunAsync(target, load, progress, bloatCts.Token);
            analyzer.LastBufferbloat = result;
            host.Log("Bufferbloat test: " + result.ReportLine());
            if (!IsDisposed)
                ShowBloat(result);
        }
        catch (OperationCanceledException)
        {
            host.Log("Bufferbloat test stopped.");
            if (!IsDisposed)
                bloatResult.Text = "Stopped.";
        }
        catch (Exception ex)
        {
            host.Log("Bufferbloat test failed: " + ex.Message);
            if (!IsDisposed)
            {
                bloatResult.ForeColor = Color.Firebrick;
                bloatResult.Text = "The test failed: " + ex.Message;
            }
        }
        finally
        {
            bloatCts = null;
            if (!IsDisposed)
            {
                active.Text = activeText;
                other.Enabled = true;
            }
        }
    }

    void ShowBloat(BufferbloatResult r)
    {
        bloatResult.ForeColor = r.Error != null ? Color.Firebrick : SystemColors.ControlText;
        bloatResult.Text = r.Error != null ? r.Error : r.Headline() + "\r\n" + r.Advice();
    }
}
