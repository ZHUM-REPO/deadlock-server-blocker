using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Windows.Forms;

// Ping over a match: a line for the ping, red marks along the bottom for lost pings, and a dashed line
// wherever the game switched relay. The same drawing code makes the PNG saved with each match.
sealed class MatchGraph : Control
{
    MatchRecording recording;
    string emptyText = "No match recorded yet. The graph fills in while you play.";

    public MatchGraph()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
               | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        BackColor = Color.White;
    }

    public MatchRecording Recording
    {
        get { return recording; }
        set { recording = value; Invalidate(); }
    }

    public string EmptyText
    {
        get { return emptyText; }
        set { emptyText = value ?? ""; Invalidate(); }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Render(e.Graphics, ClientRectangle, recording, Font, emptyText);
    }

    static readonly Color LineColor = Color.FromArgb(31, 119, 180);
    static readonly Color LossColor = Color.FromArgb(214, 39, 40);
    static readonly Color GridColor = Color.FromArgb(225, 225, 225);
    static readonly Color AxisTextColor = Color.FromArgb(90, 90, 90);
    static readonly Color SwitchColor = Color.FromArgb(150, 150, 150);

    public static void Render(Graphics g, Rectangle bounds, MatchRecording rec, Font font, string emptyText)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var background = new SolidBrush(Color.White))
            g.FillRectangle(background, bounds);
        if (bounds.Width < 80 || bounds.Height < 60)
            return;
        if (rec == null || rec.Samples.Count == 0)
        {
            TextRenderer.DrawText(g, emptyText, font, bounds, AxisTextColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
            return;
        }

        MatchSummary summary = MatchSummary.Of(rec);
        long worst = summary.WorstMs ?? 0;
        int maxMs = NiceCeiling(Math.Max(100, worst * 1.15));
        int stepMs = maxMs <= 200 ? 50 : maxMs <= 500 ? 100 : maxMs <= 1000 ? 200 : 500;

        int lineHeight = TextRenderer.MeasureText(g, "Ag", font).Height;
        string header = TimeRange(rec) + "   " + summary.OneLine();
        var headerRect = new Rectangle(bounds.Left + 6, bounds.Top + 4, bounds.Width - 12, lineHeight);
        TextRenderer.DrawText(g, header, font, headerRect, Color.Black, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        int labelWidth = TextRenderer.MeasureText(g, maxMs.ToString(CultureInfo.InvariantCulture) + " ms", font).Width + 6;
        var plot = new Rectangle(bounds.Left + labelWidth, headerRect.Bottom + lineHeight / 2 + 4,
            bounds.Width - labelWidth - 12, bounds.Height - headerRect.Height - 2 * lineHeight - 14);
        if (plot.Width < 20 || plot.Height < 20)
            return;

        double totalSeconds = Math.Max(60, (rec.EndUtc - rec.StartUtc).TotalSeconds);
        Func<DateTime, float> x = t => plot.Left + (float)(Math.Max(0, (t - rec.StartUtc).TotalSeconds) / totalSeconds * plot.Width);
        Func<double, float> y = ms => plot.Bottom - (float)(Math.Min(ms, maxMs) / maxMs * plot.Height);

        // Grid and ping labels
        using (var grid = new Pen(GridColor))
        {
            for (int ms = 0; ms <= maxMs; ms += stepMs)
            {
                float gy = y(ms);
                g.DrawLine(grid, plot.Left, gy, plot.Right, gy);
                string label = ms.ToString(CultureInfo.InvariantCulture) + " ms";
                Size size = TextRenderer.MeasureText(g, label, font);
                TextRenderer.DrawText(g, label, font, new Point(plot.Left - size.Width - 2, (int)gy - size.Height / 2), AxisTextColor, TextFormatFlags.NoPrefix);
            }
        }

        // Minutes along the bottom
        int minutes = (int)Math.Ceiling(totalSeconds / 60);
        int minuteStep = minutes <= 10 ? 1 : minutes <= 30 ? 5 : minutes <= 90 ? 10 : 30;
        for (int m = 0; m <= minutes; m += minuteStep)
        {
            float gx = plot.Left + (float)(m * 60 / totalSeconds * plot.Width);
            if (gx > plot.Right + 1)
                break;
            string label = m.ToString(CultureInfo.InvariantCulture) + " min";
            Size size = TextRenderer.MeasureText(g, label, font);
            int lx = Math.Max(bounds.Left, Math.Min((int)gx - size.Width / 2, bounds.Right - size.Width));
            TextRenderer.DrawText(g, label, font, new Point(lx, plot.Bottom + 4), AxisTextColor, TextFormatFlags.NoPrefix);
        }

        // Relay switches
        using (var dashed = new Pen(SwitchColor) { DashStyle = DashStyle.Dash })
        {
            string previous = null;
            foreach (MatchSample s in rec.Samples)
            {
                if (string.IsNullOrEmpty(s.Relay))
                    continue;
                if (previous == null)
                    TextRenderer.DrawText(g, s.Relay, font, new Point(plot.Left + 3, plot.Top + 2), SwitchColor, TextFormatFlags.NoPrefix);
                else if (s.Relay != previous)
                {
                    float sx = x(s.TimeUtc);
                    g.DrawLine(dashed, sx, plot.Top, sx, plot.Bottom);
                    TextRenderer.DrawText(g, "→ " + s.Relay, font, new Point((int)sx + 3, plot.Top + 2), SwitchColor, TextFormatFlags.NoPrefix);
                }
                previous = s.Relay;
            }
        }

        // Ping line: broken at lost pings and at gaps longer than 3 seconds
        using (var line = new Pen(LineColor, 1.6f))
        using (var loss = new Pen(LossColor, 2f))
        {
            var run = new List<PointF>();
            DateTime? last = null;
            foreach (MatchSample s in rec.Samples)
            {
                bool gap = last.HasValue && (s.TimeUtc - last.Value).TotalSeconds > 3;
                if (!s.PingMs.HasValue || gap)
                {
                    DrawRun(g, line, run);
                    run.Clear();
                }
                if (s.PingMs.HasValue)
                    run.Add(new PointF(x(s.TimeUtc), y(s.PingMs.Value)));
                else
                {
                    float lx = x(s.TimeUtc);
                    g.DrawLine(loss, lx, plot.Bottom - 7, lx, plot.Bottom);
                }
                last = s.TimeUtc;
            }
            DrawRun(g, line, run);
        }

        using (var axis = new Pen(Color.FromArgb(160, 160, 160)))
            g.DrawRectangle(axis, plot);
    }

    static void DrawRun(Graphics g, Pen pen, List<PointF> run)
    {
        if (run.Count == 1)
        {
            using (var dot = new SolidBrush(pen.Color))
                g.FillEllipse(dot, run[0].X - 1.5f, run[0].Y - 1.5f, 3, 3);
        }
        else if (run.Count > 1)
            g.DrawLines(pen, run.ToArray());
    }

    // 100, 150, 200, 300, 400, 500, 600, 800, 1000, ...
    static int NiceCeiling(double value)
    {
        int[] steps = { 100, 150, 200, 300, 400, 500, 600, 800, 1000, 1500, 2000, 3000, 5000 };
        foreach (int s in steps)
            if (value <= s)
                return s;
        return (int)(Math.Ceiling(value / 1000) * 1000);
    }

    static string TimeRange(MatchRecording rec)
    {
        DateTime start = rec.StartUtc.ToLocalTime(), end = rec.EndUtc.ToLocalTime();
        return start.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + "–" + end.ToString("HH:mm", CultureInfo.InvariantCulture)
            + " (" + Math.Max(1, (int)Math.Round(rec.Duration.TotalMinutes)).ToString(CultureInfo.InvariantCulture) + " min)";
    }

    public static void SavePng(MatchRecording rec, string path, Font font)
    {
        using (var bitmap = new Bitmap(1000, 360))
        {
            using (Graphics g = Graphics.FromImage(bitmap))
                Render(g, new Rectangle(0, 0, bitmap.Width, bitmap.Height), rec, font, "");
            bitmap.Save(path, ImageFormat.Png);
        }
    }
}
