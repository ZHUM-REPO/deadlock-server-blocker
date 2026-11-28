using System;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading.Tasks;

struct ProbeResult
{
    public IPStatus Status;     // Success, TtlExpired, TimedOut, ...
    public IPAddress From;      // who answered: the target, or the router where the TTL ran out
    public long? RoundTripMs;   // null when nothing answered

    // A reply came back from the target or from a router on the way.
    public bool Answered => Status == IPStatus.Success || Status == IPStatus.TtlExpired;

    public static ProbeResult NoReply(IPStatus status) => new ProbeResult { Status = status };
}

// One ICMP echo with a chosen TTL. Behind an interface so traceroute and the bufferbloat test can be tested without a network.
interface IProber
{
    Task<ProbeResult> ProbeAsync(IPAddress target, int ttl, int timeoutMs);
}

sealed class IcmpProber : IProber
{
    static readonly byte[] Payload = new byte[32];

    public async Task<ProbeResult> ProbeAsync(IPAddress target, int ttl, int timeoutMs)
    {
        using (var ping = new Ping())
        {
            var watch = Stopwatch.StartNew();
            PingReply reply;
            try
            {
                reply = await ping.SendPingAsync(target, timeoutMs, Payload, new PingOptions(ttl, false)).ConfigureAwait(false);
            }
            catch (Exception)   // PingException (no network, blocked), InvalidOperationException, ...
            {
                return ProbeResult.NoReply(IPStatus.Unknown);
            }
            watch.Stop();
            var result = new ProbeResult { Status = reply.Status };
            if (reply.Address != null && !IPAddress.Any.Equals(reply.Address) && !IPAddress.IPv6Any.Equals(reply.Address))
                result.From = reply.Address;
            if (result.Answered)
            {
                // .NET Framework only fills RoundtripTime for Success replies; for a router's "TTL expired"
                // reply it stays 0, so those are timed here.
                result.RoundTripMs = reply.Status == IPStatus.Success
                    ? reply.RoundtripTime
                    : Math.Max(0, watch.ElapsedMilliseconds);
            }
            return result;
        }
    }
}
