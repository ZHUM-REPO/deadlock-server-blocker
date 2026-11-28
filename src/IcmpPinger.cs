using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;

interface IPinger
{
    // Location code -> best round-trip time in ms, or -1 when none of its relays answered.
    Task<Dictionary<string, int>> PingAsync(IList<RelayPop> pops);

    // The same round with every relay's own result kept, for jitter and packet loss.
    Task<Dictionary<string, PingRound>> PingRoundAsync(IList<RelayPop> pops);

    // Errors and unusual replies (not plain timeouts), each kind logged once.
    void SetLogger(Action<string> log);
}

// One location's results from one ping round.
sealed class PingRound
{
    public PingRound(int best, int[] replies)
    {
        Best = best;
        Replies = replies;
    }

    public int Best { get; }        // ms, or -1 when no relay answered
    public int[] Replies { get; }   // one per relay pinged: ms, or -1 for no reply

    public static PingRound From(int[] replies)
    {
        int best = replies.Where(t => t >= 0).DefaultIfEmpty(-1).Min();
        return new PingRound(best, replies);
    }
}

// Pings up to four relays per location. A blocked location stops answering, because the
// outbound block rule also drops the ping; that's how the list confirms a block works.
sealed class IcmpPinger : IPinger
{
    const int TimeoutMs = 1000;
    const int RelaysPerLocation = 4;
    readonly SemaphoreSlim gate = new SemaphoreSlim(32);
    readonly HashSet<string> logged = new HashSet<string>();
    Action<string> log = delegate { };

    public void SetLogger(Action<string> logger) => log = logger ?? delegate { };

    void LogOnce(string message)
    {
        lock (logged)
        {
            if (!logged.Add(message))
                return;
        }
        log(message);
    }

    public async Task<Dictionary<string, int>> PingAsync(IList<RelayPop> pops)
    {
        Dictionary<string, PingRound> rounds = await PingRoundAsync(pops).ConfigureAwait(false);
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, PingRound> round in rounds)
            map[round.Key] = round.Value.Best;
        return map;
    }

    public async Task<Dictionary<string, PingRound>> PingRoundAsync(IList<RelayPop> pops)
    {
        KeyValuePair<string, PingRound>[] results = await Task.WhenAll(pops.Select(PingLocationAsync)).ConfigureAwait(false);
        var map = new Dictionary<string, PingRound>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, PingRound> result in results)
            map[result.Key] = result.Value;
        return map;
    }

    async Task<KeyValuePair<string, PingRound>> PingLocationAsync(RelayPop pop)
    {
        int[] times = await Task.WhenAll(PingTargets(pop).Select(PingRelayAsync)).ConfigureAwait(false);
        return new KeyValuePair<string, PingRound>(pop.Code, PingRound.From(times));
    }

    // IPv4 relays are pinged whenever a location has any. IPv6 ones only when it has nothing else,
    // because many connections have no IPv6 and every location would look silent.
    public static List<string> PingTargets(RelayPop pop)
    {
        List<string> ipv4 = pop.Relays.Where(ip => ip.IndexOf(':') < 0).Take(RelaysPerLocation).ToList();
        return ipv4.Count > 0 ? ipv4 : pop.Relays.Take(RelaysPerLocation).ToList();
    }

    async Task<int> PingRelayAsync(string ip)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            using (var ping = new Ping())
            {
                PingReply reply = await ping.SendPingAsync(IPAddress.Parse(ip), TimeoutMs).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success)
                    return (int)Math.Min(reply.RoundtripTime, int.MaxValue);
                if (reply.Status != IPStatus.TimedOut)
                    LogOnce("Some pings got \"" + reply.Status + "\" back instead of a reply (logged once).");
                return -1;
            }
        }
        catch (Exception ex)
        {
            Exception cause = ex.GetBaseException();
            LogOnce("A ping failed with an error (logged once): " + cause.GetType().Name + ": " + cause.Message);
            return -1;
        }
        finally
        {
            gate.Release();
        }
    }
}
