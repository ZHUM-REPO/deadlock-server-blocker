using System;
using System.Collections.Generic;
using System.Drawing;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// Shows a traceroute to one relay as it runs, then highlights the hop where ping jumps.
sealed class TracerouteWindow : Form
{
    readonly IPAddress target;
    readonly string title;
    readonly IProber prober;
    readonly Action<string> log;
    readonly ListView list = new ListView();
    readonly WrappingLabel summary = new WrappingLabel();
    readonly Button copyButton = new Button();
    readonly Button stopButton = new Button();
    readonly Dictionary<TraceHop, ListViewItem> rows = new Dictionary<TraceHop, ListViewItem>();
    readonly WrappingLabel intro;
    CancellationTokenSource cts;
    TraceResult result;
    Font boldFont;

    public TracerouteWindow(IPAddress target, string title, IProber prober, Action<string> log, Font font)
    {
        this.target = target;
        this.title = title;
        this.prober = prober;
        this.log = log ?? (s => { });
        Font = font ?? SystemFonts.MessageBoxFont;
        Text = "Traceroute to " + title;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ShowIcon = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);

        intro = new WrappingLabel
        {
            Dock = DockStyle.Top,
            Padding = new Padding(2, 4, 2, 8),
            Text = "Each line is a router between you and " + title + " (" + target + "), tried three times. "
                 + "Ping normally climbs a little at each hop. The highlighted hop is where it rises most and stays high: "
                 + "that's where the route gets long. Router names often hint at the city they're in.",
        };

        list.Dock = DockStyle.Fill;
        list.View = View.Details;
        list.FullRowSelect = true;
        list.HideSelection = false;
        list.Columns.Add("Hop", 40, HorizontalAlignment.Right);
        list.Columns.Add("1st", 60, HorizontalAlignment.Right);
        list.Columns.Add("2nd", 60, HorizontalAlignment.Right);
        list.Columns.Add("3rd", 60, HorizontalAlignment.Right);
        list.Columns.Add("Router", 330);
        list.Columns.Add("Note", 220);

        summary.Dock = DockStyle.Bottom;
        summary.Padding = new Padding(2, 6, 2, 0);
        summary.Text = "Starting…";

        copyButton.Text = "Copy";
        copyButton.AutoSize = true;
        copyButton.Enabled = false;
        copyButton.Click += (s, e) => CopyResult();
        stopButton.Text = "Stop";
        stopButton.AutoSize = true;
        stopButton.Click += (s, e) => cts?.Cancel();
        var closeButton = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        CancelButton = closeButton;

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Padding = new Padding(0, 4, 0, 0),
        };
        buttons.Controls.Add(closeButton);
        buttons.Controls.Add(stopButton);
        buttons.Controls.Add(copyButton);

        Padding = new Padding(10);
        Controls.Add(list);
        Controls.Add(intro);
        Controls.Add(summary);
        Controls.Add(buttons);
        ClientSize = new Size(820, 480);
        MinimumSize = new Size(560, 360);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        // ListView columns don't follow display scaling on their own.
        float scale;
        using (Graphics g = CreateGraphics())
            scale = g.DpiX / 96f;
        if (scale > 1.01f)
            foreach (ColumnHeader column in list.Columns)
                column.Width = (int)(column.Width * scale);
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        await RunAsync();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        cts?.Cancel();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && boldFont != null)
            boldFont.Dispose();
        base.Dispose(disposing);
    }

    async Task RunAsync()
    {
        cts = new CancellationTokenSource();
        summary.Text = "Tracing… silent routers take a few seconds each.";
        log("Traceroute to " + title + " (" + target + ") started.");
        try
        {
            var progress = new Progress<TraceHop>(AddOrUpdate);
            result = await new Traceroute(prober).RunAsync(target, progress, cts.Token);
        }
        catch (Exception ex)
        {
            if (IsDisposed)
                return;
            summary.Text = "Traceroute failed: " + ex.Message;
            stopButton.Enabled = false;
            log("Traceroute to " + title + " failed: " + ex.Message);
            return;
        }
        if (IsDisposed)
            return;
        foreach (TraceHop hop in result.Hops)
            AddOrUpdate(hop);
        if (result.BiggestJump != null && rows.ContainsKey(result.BiggestJump))
        {
            ListViewItem row = rows[result.BiggestJump];
            row.BackColor = Color.FromArgb(255, 236, 179);
            boldFont = boldFont ?? new Font(list.Font, FontStyle.Bold);
            row.Font = boldFont;
            row.EnsureVisible();
        }
        summary.Text = Traceroute.Summary(result);
        stopButton.Enabled = false;
        copyButton.Enabled = true;
        log("Traceroute to " + title + ": " + Traceroute.Summary(result));
    }

    void AddOrUpdate(TraceHop hop)
    {
        if (IsDisposed)
            return;
        ListViewItem row;
        if (!rows.TryGetValue(hop, out row))
        {
            row = new ListViewItem(new string[6]);
            rows[hop] = row;
            list.Items.Add(row);
            row.EnsureVisible();
            if (hop.Address != null)
                ResolveName(hop, row);
        }
        row.SubItems[0].Text = hop.Ttl.ToString();
        for (int i = 0; i < 3; i++)
            row.SubItems[1 + i].Text = i < hop.Probes.Count ? Traceroute.ProbeText(hop.Probes[i]) : "";
        row.SubItems[4].Text = Traceroute.HopName(hop);
        row.SubItems[5].Text = result != null ? Traceroute.HopComment(result, hop) : hop.IsTarget ? "the relay" : hop.Note ?? "";
    }

    async void ResolveName(TraceHop hop, ListViewItem row)
    {
        string name = await ReverseDns.LookupAsync(hop.Address, 3000);
        if (IsDisposed || name == null)
            return;
        hop.HostName = name;
        row.SubItems[4].Text = Traceroute.HopName(hop);
    }

    void CopyResult()
    {
        if (result == null)
            return;
        try
        {
            Clipboard.SetText(Traceroute.Format(result, "Traceroute to " + title + " (" + target + ")"));
            copyButton.Text = "Copied ✓";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Couldn't copy: " + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
