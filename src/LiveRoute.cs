using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;

struct UdpPacketEvent
{
    public int ProcessId;
    public IPAddress Remote;    // the other end: a relay, a server, a DNS resolver, ...
    public int Bytes;
    public bool Outgoing;
}

// Something that reports UDP packets as they happen: Windows' event tracing in the real app, a fake in the demo and tests.
interface IUdpEventSource : IDisposable
{
    // Raised on a background thread.
    event Action<UdpPacketEvent> Packet;
    bool Running { get; }
    bool Start(out string error);
    void Stop();
}

// What the app knows about a relay address.
sealed class RelayInfo
{
    public readonly string Code;    // "dxb"
    public readonly string Name;    // "Dubai (United Arab Emirates)"

    public RelayInfo(string code, string name)
    {
        Code = code;
        Name = name;
    }

    public string Label => string.IsNullOrEmpty(Name) ? Code : Name + " (" + Code + ")";
}

sealed class ActiveRelay
{
    public IPAddress Address;
    public RelayInfo Relay;         // null when the address isn't one of Valve's relays
    public double SentPerSec;
    public double ReceivedPerSec;
    public double KbitOutPerSec;
    public double KbitInPerSec;

    public double PacketsPerSec => SentPerSec + ReceivedPerSec;
    public string Label => Relay != null ? Relay.Label : Address + " (not one of Valve's relays)";
}

sealed class LiveRouteSnapshot
{
    public static readonly LiveRouteSnapshot Empty = new LiveRouteSnapshot(new List<ActiveRelay>(), null);

    public readonly IReadOnlyList<ActiveRelay> Talkers;     // busiest first
    public readonly ActiveRelay Primary;                    // the one carrying game traffic, or null outside a match

    public LiveRouteSnapshot(IReadOnlyList<ActiveRelay> talkers, ActiveRelay primary)
    {
        Talkers = talkers;
        Primary = primary;
    }

    public bool InGame => Primary != null;
}

// Counts Deadlock's UDP packets per remote address and works out which relay carries the match.
// In a match the game exchanges dozens of packets a second with one relay. Outside a match it only
// pings relays now and then, so busy traffic in both directions marks the route in use.
// Thread-safe: packets arrive on the tracing thread, snapshots are taken on the UI thread.
sealed class LiveRouteTracker
{
    public const double GameSentPerSec = 10;
    public const double GameReceivedPerSec = 5;
    public const int WindowSeconds = 3;     // rates are averaged over the last 3 complete seconds
    const int Buckets = 8;                  // per-second buckets kept per address (must exceed WindowSeconds)
    const int ForgetAfterSeconds = 30;
    const int MaxAddresses = 1024;

    sealed class Counter
    {
        public readonly long[] Second = new long[Buckets];
        public readonly int[] Sent = new int[Buckets];
        public readonly int[] Received = new int[Buckets];
        public readonly long[] BytesOut = new long[Buckets];
        public readonly long[] BytesIn = new long[Buckets];
        public long LastSecond;
    }

    readonly object gate = new object();
    readonly Dictionary<IPAddress, Counter> counters = new Dictionary<IPAddress, Counter>();
    readonly HashSet<int> processIds = new HashSet<int>();
    Func<IPAddress, RelayInfo> lookup = ip => null;

    // True once an IPv4 address only matched a relay with its bytes reversed (see Resolve).
    public bool SawReversedAddresses { get; private set; }

    // The Deadlock processes to watch. Packets from anything else are ignored.
    public void SetProcessIds(IEnumerable<int> ids)
    {
        lock (gate)
        {
            processIds.Clear();
            foreach (int id in ids)
                processIds.Add(id);
            if (processIds.Count == 0)
                counters.Clear();
        }
    }

    public void SetRelayLookup(Func<IPAddress, RelayInfo> relayLookup)
    {
        lookup = relayLookup ?? (ip => null);
    }

    public void Reset()
    {
        lock (gate)
            counters.Clear();
    }

    public void OnPacket(UdpPacketEvent e, DateTime nowUtc)
    {
        if (e.Remote == null)
            return;
        long second = ToSecond(nowUtc);
        lock (gate)
        {
            if (!processIds.Contains(e.ProcessId))
                return;
            Counter c;
            if (!counters.TryGetValue(e.Remote, out c))
            {
                if (counters.Count >= MaxAddresses)
                    return;
                c = new Counter();
                counters[e.Remote] = c;
            }
            int slot = (int)(second % Buckets);
            if (c.Second[slot] != second)
            {
                c.Second[slot] = second;
                c.Sent[slot] = 0;
                c.Received[slot] = 0;
                c.BytesOut[slot] = 0;
                c.BytesIn[slot] = 0;
            }
            if (e.Outgoing)
            {
                c.Sent[slot]++;
                c.BytesOut[slot] += Math.Max(0, e.Bytes);
            }
            else
            {
                c.Received[slot]++;
                c.BytesIn[slot] += Math.Max(0, e.Bytes);
            }
            if (second > c.LastSecond)
                c.LastSecond = second;
        }
    }

    public LiveRouteSnapshot Snapshot(DateTime nowUtc)
    {
        long now = ToSecond(nowUtc);
        var talkers = new List<ActiveRelay>();
        lock (gate)
        {
            List<IPAddress> stale = null;
            foreach (KeyValuePair<IPAddress, Counter> pair in counters)
            {
                Counter c = pair.Value;
                if (now - c.LastSecond > ForgetAfterSeconds)
                {
                    (stale ?? (stale = new List<IPAddress>())).Add(pair.Key);
                    continue;
                }
                int sent = 0, received = 0;
                long bytesOut = 0, bytesIn = 0;
                for (long s = now - WindowSeconds; s < now; s++)
                {
                    int slot = (int)(s % Buckets);
                    if (s < 0 || c.Second[slot] != s)
                        continue;
                    sent += c.Sent[slot];
                    received += c.Received[slot];
                    bytesOut += c.BytesOut[slot];
                    bytesIn += c.BytesIn[slot];
                }
                if (sent + received == 0)
                    continue;
                talkers.Add(new ActiveRelay
                {
                    Address = pair.Key,
                    SentPerSec = sent / (double)WindowSeconds,
                    ReceivedPerSec = received / (double)WindowSeconds,
                    KbitOutPerSec = bytesOut * 8 / 1000.0 / WindowSeconds,
                    KbitInPerSec = bytesIn * 8 / 1000.0 / WindowSeconds,
                });
            }
            if (stale != null)
                foreach (IPAddress ip in stale)
                    counters.Remove(ip);
        }

        foreach (ActiveRelay t in talkers)
            Resolve(t);
        talkers.Sort((a, b) => b.PacketsPerSec.CompareTo(a.PacketsPerSec));
        ActiveRelay primary = talkers.FirstOrDefault(t => t.SentPerSec >= GameSentPerSec && t.ReceivedPerSec >= GameReceivedPerSec);
        return new LiveRouteSnapshot(talkers, primary);
    }

    // Windows' trace stores IPv4 addresses in network byte order, which is what the tracer assumes. If an
    // address only matches a relay with its bytes reversed, the reversed form is the real one, and is what
    // gets pinged and shown. Relay addresses are specific enough that a false match isn't a concern.
    void Resolve(ActiveRelay t)
    {
        t.Relay = lookup(t.Address);
        if (t.Relay != null || t.Address.AddressFamily != AddressFamily.InterNetwork)
            return;
        byte[] bytes = t.Address.GetAddressBytes();
        Array.Reverse(bytes);
        var reversed = new IPAddress(bytes);
        RelayInfo relay = lookup(reversed);
        if (relay != null)
        {
            t.Address = reversed;
            t.Relay = relay;
            SawReversedAddresses = true;
        }
    }

    static long ToSecond(DateTime utc) => utc.Ticks / TimeSpan.TicksPerSecond;
}
