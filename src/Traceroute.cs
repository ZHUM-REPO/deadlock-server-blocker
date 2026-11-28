using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

sealed class TraceHop
{
    public int Ttl;
    public IPAddress Address;                       // first router (or the target) that answered at this TTL
    public readonly List<long?> Probes = new List<long?>();
    public bool IsTarget;                           // the target itself answered
    public string HostName;                         // reverse DNS, filled in later when it arrives
    public string Note;                             // e.g. "Destination host unreachable"
    public long? FloorMs;                           // lowest ping at this hop or any later hop: delay that persists
    public long JumpMs;                             // how much FloorMs rose since the previous answering hop

    public long? BestMs
    {
        get
        {
            long? best = null;
            foreach (long? p in Probes)
                if (p.HasValue && (!best.HasValue || p.Value < best.Value))
                    best = p;
            return best;
        }
    }
}

sealed class TraceResult
{
    public IPAddress Target;
    public readonly List<TraceHop> Hops = new List<TraceHop>();
    public bool ReachedTarget;
    public bool Cancelled;
    public bool GaveUp;             // stopped after too many hops in a row stayed silent
    public TraceHop BiggestJump;    // where ping rose most, if by at least Traceroute.JumpThresholdMs
}

// ICMP traceroute: probes with TTL 1, 2, 3, ... so each router on the way reports back.
// Routers often answer traceroute slowly (it's low priority for them), so one slow hop on its own means
// little. What counts is delay that persists: a hop's "floor" is the lowest ping at it or any later hop,
// and the biggest rise in that floor is where the route gets long, for example where it leaves the country.
sealed class Traceroute
{
    public const int JumpThresholdMs = 20;

    readonly IProber prober;
    public int MaxHops = 30;
    public int ProbesPerHop = 3;
    public int TimeoutMs = 1000;
    public int GiveUpAfterSilentHops = 8;

    public Traceroute(IProber prober)
    {
        this.prober = prober;
    }

    public async Task<TraceResult> RunAsync(IPAddress target, IProgress<TraceHop> progress, CancellationToken ct)
    {
        var result = new TraceResult { Target = target };
        int silent = 0;
        try
        {
            for (int ttl = 1; ttl <= MaxHops; ttl++)
            {
                var hop = new TraceHop { Ttl = ttl };
                bool unreachable = false;
                for (int p = 0; p < ProbesPerHop; p++)
                {
                    ct.ThrowIfCancellationRequested();
                    ProbeResult r = await prober.ProbeAsync(target, ttl, TimeoutMs).ConfigureAwait(false);
                    if (r.Answered)
                    {
                        if (hop.Address == null)
                            hop.Address = r.From;
                        hop.Probes.Add(r.RoundTripMs);
                        if (r.Status == IPStatus.Success)
                            hop.IsTarget = true;
                    }
                    else if (IsUnreachable(r.Status) && r.From != null)
                    {
                        // A router says the target can't be reached, so nothing further will answer.
                        if (hop.Address == null)
                            hop.Address = r.From;
                        hop.Probes.Add(null);
                        hop.Note = Describe(r.Status);
                        unreachable = true;
                        break;
                    }
                    else
                    {
                        hop.Probes.Add(null);
                    }
                }
                ct.ThrowIfCancellationRequested();
                result.Hops.Add(hop);
                progress?.Report(hop);
                if (hop.IsTarget)
                {
                    result.ReachedTarget = true;
                    break;
                }
                if (unreachable)
                    break;
                silent = hop.Address == null ? silent + 1 : 0;
                if (silent >= GiveUpAfterSilentHops)
                {
                    result.GaveUp = true;
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            result.Cancelled = true;
        }
        Analyze(result);
        return result;
    }

    public static void Analyze(TraceResult result)
    {
        long? floor = null;
        for (int i = result.Hops.Count - 1; i >= 0; i--)
        {
            TraceHop hop = result.Hops[i];
            long? best = hop.BestMs;
            if (best.HasValue && (!floor.HasValue || best.Value < floor.Value))
                floor = best;
            hop.FloorMs = best.HasValue ? floor : null;
            hop.JumpMs = 0;
        }

        // The first answering hop is skipped: its delay is your own line (router, Wi-Fi, the provider's first hop), not the route.
        result.BiggestJump = null;
        TraceHop previous = null;
        foreach (TraceHop hop in result.Hops)
        {
            if (!hop.FloorMs.HasValue)
                continue;
            if (previous != null)
            {
                hop.JumpMs = Math.Max(0, hop.FloorMs.Value - previous.FloorMs.Value);
                if (hop.JumpMs >= JumpThresholdMs && (result.BiggestJump == null || hop.JumpMs > result.BiggestJump.JumpMs))
                    result.BiggestJump = hop;
            }
            previous = hop;
        }
    }

    static bool IsUnreachable(IPStatus status)
    {
        switch (status)
        {
            case IPStatus.DestinationHostUnreachable:
            case IPStatus.DestinationNetworkUnreachable:
            case IPStatus.DestinationUnreachable:
            case IPStatus.DestinationProtocolUnreachable:     // same value as DestinationProhibited (IPv6)
            case IPStatus.DestinationPortUnreachable:
            case IPStatus.BadRoute:
                return true;
            default:
                return false;
        }
    }

    static string Describe(IPStatus status)
    {
        switch (status)
        {
            case IPStatus.DestinationHostUnreachable: return "Says the relay can't be reached";
            case IPStatus.DestinationNetworkUnreachable: return "Says the relay's network can't be reached";
            default: return "Says the relay can't be reached (" + status + ")";
        }
    }

    public static string HopName(TraceHop hop)
    {
        if (hop.Address == null)
            return "*";
        return string.IsNullOrEmpty(hop.HostName) ? hop.Address.ToString() : hop.HostName + " (" + hop.Address + ")";
    }

    public static string ProbeText(long? ms) =>
        ms.HasValue ? ms.Value.ToString("0", CultureInfo.InvariantCulture) + " ms" : "*";

    public static string HopComment(TraceResult result, TraceHop hop)
    {
        var parts = new List<string>();
        if (hop.IsTarget)
            parts.Add("the relay");
        if (hop == result.BiggestJump)
            parts.Add("ping rises +" + hop.JumpMs.ToString(CultureInfo.InvariantCulture) + " ms here");
        if (!string.IsNullOrEmpty(hop.Note))
            parts.Add(hop.Note);
        return string.Join("; ", parts);
    }

    // One-paragraph reading of the result, for the window and for copying.
    public static string Summary(TraceResult result)
    {
        if (result.Cancelled)
            return "Stopped.";
        string reached = result.ReachedTarget
            ? "Reached the relay in " + result.Hops.Count + " hops."
            : result.GaveUp
                ? "Gave up after " + result.Hops.Count + " hops: the last ones didn't answer. The relay or a router on the way may ignore traceroute."
                : "Didn't reach the relay.";
        if (result.BiggestJump != null)
            return reached + " The biggest rise is at hop " + result.BiggestJump.Ttl + " (+" + result.BiggestJump.JumpMs.ToString(CultureInfo.InvariantCulture)
                + " ms), so that's where the route gets long. The router's name there often hints at the city it's in.";
        return reached + " Ping rises gradually with no single big jump.";
    }

    public static string Format(TraceResult result, string title)
    {
        var sb = new StringBuilder();
        sb.AppendLine(title);
        foreach (TraceHop hop in result.Hops)
        {
            sb.Append(hop.Ttl.ToString(CultureInfo.InvariantCulture).PadLeft(2)).Append("  ");
            foreach (long? p in hop.Probes)
                sb.Append(ProbeText(p).PadLeft(7)).Append(' ');
            sb.Append(' ').Append(HopName(hop));
            string comment = HopComment(result, hop);
            if (comment.Length > 0)
                sb.Append("   <- ").Append(comment);
            sb.AppendLine();
        }
        sb.AppendLine(Summary(result));
        return sb.ToString();
    }
}

static class ReverseDns
{
    // Host name for an address, or null if there's none or it takes longer than timeoutMs.
    public static async Task<string> LookupAsync(IPAddress address, int timeoutMs)
    {
        if (address == null)
            return null;
        try
        {
            Task<IPHostEntry> lookup = Dns.GetHostEntryAsync(address);
            Task first = await Task.WhenAny(lookup, Task.Delay(timeoutMs)).ConfigureAwait(false);
            if (first != lookup)
            {
                // Let it finish in the background without an unobserved exception.
                Task ignored = lookup.ContinueWith(t => { var e = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                return null;
            }
            string name = lookup.Result.HostName;
            return string.IsNullOrWhiteSpace(name) || name == address.ToString() ? null : name.TrimEnd('.');
        }
        catch (Exception)
        {
            return null;
        }
    }
}
