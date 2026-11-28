using System;
using System.Collections.Generic;
using System.Globalization;

// Rolling ping statistics for one location: average, jitter and packet loss over its last N attempts.
// Not thread-safe: the window updates and reads it on the UI thread.
sealed class PingStats
{
    readonly long?[] samples;   // round-trip time in ms, or null when no reply came back
    int count;                  // samples stored so far (at most the capacity)
    int next;                   // slot the next sample goes into

    public PingStats(int capacity)
    {
        if (capacity < 2)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        samples = new long?[capacity];
    }

    public int Capacity => samples.Length;
    public int Attempts => count;

    public void Add(long? rttMs)
    {
        if (rttMs.HasValue && rttMs.Value < 0)
            rttMs = 0;
        samples[next] = rttMs;
        next = (next + 1) % samples.Length;
        if (count < samples.Length)
            count++;
    }

    public void Clear()
    {
        Array.Clear(samples, 0, samples.Length);
        count = 0;
        next = 0;
    }

    // Oldest first.
    public List<long?> Ordered()
    {
        var list = new List<long?>(count);
        int start = count < samples.Length ? 0 : next;
        for (int i = 0; i < count; i++)
            list.Add(samples[(start + i) % samples.Length]);
        return list;
    }

    public int Replies
    {
        get
        {
            int n = 0;
            for (int i = 0; i < count; i++)
                if (samples[i].HasValue)
                    n++;
            return n;
        }
    }

    public double? LossPercent => count == 0 ? (double?)null : 100.0 * (count - Replies) / count;

    public double? AverageMs
    {
        get
        {
            long sum = 0;
            int n = 0;
            for (int i = 0; i < count; i++)
                if (samples[i].HasValue)
                {
                    sum += samples[i].Value;
                    n++;
                }
            return n == 0 ? (double?)null : (double)sum / n;
        }
    }

    // Average change between consecutive replies (lost pings are skipped). Needs two replies.
    public double? JitterMs => Jitter(Ordered());

    public static double? Jitter(IList<long?> ordered)
    {
        long? previous = null;
        double total = 0;
        int steps = 0;
        foreach (long? s in ordered)
        {
            if (!s.HasValue)
                continue;
            if (previous.HasValue)
            {
                total += Math.Abs(s.Value - previous.Value);
                steps++;
            }
            previous = s;
        }
        return steps == 0 ? (double?)null : total / steps;
    }

    // Result of the most recent attempt (null if it got no reply or nothing was sent yet).
    public long? LastMs => count == 0 ? null : samples[(next - 1 + samples.Length) % samples.Length];

    public long? BestMs
    {
        get
        {
            long? best = null;
            for (int i = 0; i < count; i++)
                if (samples[i].HasValue && (!best.HasValue || samples[i].Value < best.Value))
                    best = samples[i];
            return best;
        }
    }

    // Shown as "–" until there are enough attempts for jitter and loss to mean something.
    public const int MinimumForStats = 4;

    public string JitterText()
    {
        double? j = JitterMs;
        return count < MinimumForStats || !j.HasValue ? "–" : FormatMs(j.Value);
    }

    public string LossText()
    {
        double? loss = LossPercent;
        if (count < MinimumForStats || !loss.HasValue)
            return "–";
        return FormatPercent(loss.Value);
    }

    public static string FormatMs(double ms) => Math.Round(ms).ToString("0", CultureInfo.InvariantCulture) + " ms";


    // 0%, 0.4%, 12%: one decimal below 10% so a little loss doesn't round to 0%.
    public static string FormatPercent(double percent)
    {
        if (percent <= 0)
            return "0%";
        if (percent < 10)
            return Math.Max(0.1, Math.Round(percent, 1)).ToString("0.#", CultureInfo.InvariantCulture) + "%";
        return Math.Round(percent).ToString("0", CultureInfo.InvariantCulture) + "%";
    }
}

// One location's jitter and packet loss for the main list, from the 15-second ping rounds. Jitter comes from each
// round's best reply (how much the location's ping moves from round to round); loss counts every single relay
// ping, so one relay of four not answering counts as 25% for that round.
sealed class LocationStats
{
    public readonly PingStats Rounds = new PingStats(20);      // about 5 minutes of rounds
    public readonly PingStats Replies = new PingStats(80);     // the same rounds' individual relay pings

    public void Add(PingRound round)
    {
        Rounds.Add(round.Best >= 0 ? round.Best : (long?)null);
        foreach (int reply in round.Replies)
            Replies.Add(reply >= 0 ? reply : (long?)null);
    }

    public void Clear()
    {
        Rounds.Clear();
        Replies.Clear();
    }

    public bool Enough => Rounds.Attempts >= PingStats.MinimumForStats;

    public string JitterText()
    {
        if (!Enough)
            return "…";
        double? jitter = Rounds.JitterMs;
        return jitter.HasValue ? PingStats.FormatMs(jitter.Value) : "–";
    }

    public string LossText() => Enough ? PingStats.FormatPercent(Replies.LossPercent ?? 0) : "…";
}
