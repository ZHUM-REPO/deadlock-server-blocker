using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;

sealed class LoadCounter
{
    long bytes;
    Exception failure;

    public long Bytes => Interlocked.Read(ref bytes);
    public Exception Failure => Volatile.Read(ref failure);

    public void Add(long n) => Interlocked.Add(ref bytes, n);
    public void Fail(Exception e) => Interlocked.CompareExchange(ref failure, e, null);
}

// Keeps the connection as busy as it can in one direction until cancelled, counting the bytes moved.
interface ILoadGenerator
{
    Task SaturateAsync(bool upload, LoadCounter counter, CancellationToken ct);
}

enum BloatLevel
{
    Unknown,
    Low,        // ping rises less than 30 ms when the line is busy
    Moderate,   // 30–100 ms
    High        // 100 ms or more, or pings start getting lost
}

sealed class BufferbloatResult
{
    public long? IdleMs;            // median ping with the line quiet
    public long? DownloadMs;        // median ping while downloading (or the busy stretch, in manual mode)
    public long? UploadMs;          // median ping while uploading
    public double IdleLoss;         // percent
    public double DownloadLoss;
    public double UploadLoss;
    public double? DownloadMbps;
    public double? UploadMbps;
    public long BytesMoved;
    public bool Manual;             // you supplied the load (your own speed test) instead of the app
    public bool DownloadAllLost;    // every ping was lost while downloading
    public bool UploadAllLost;
    public string Error;

    public long? DownloadRiseMs => IdleMs.HasValue && DownloadMs.HasValue ? Math.Max(0, DownloadMs.Value - IdleMs.Value) : (long?)null;
    public long? UploadRiseMs => IdleMs.HasValue && UploadMs.HasValue ? Math.Max(0, UploadMs.Value - IdleMs.Value) : (long?)null;

    public BloatLevel Level
    {
        get
        {
            if (Error != null || !IdleMs.HasValue)
                return BloatLevel.Unknown;
            if (DownloadAllLost || UploadAllLost)
                return BloatLevel.High;
            if (!DownloadMs.HasValue && !UploadMs.HasValue)
                return BloatLevel.Unknown;
            long rise = Math.Max(DownloadRiseMs ?? 0, UploadRiseMs ?? 0);
            double loss = Math.Max(DownloadLoss, UploadLoss);
            if (rise >= 100 || loss >= 10)
                return BloatLevel.High;
            if (rise >= 30 || loss >= 3)
                return BloatLevel.Moderate;
            return BloatLevel.Low;
        }
    }

    public string Headline()
    {
        if (Error != null)
            return Error;
        string level = Level == BloatLevel.High ? "high" : Level == BloatLevel.Moderate ? "moderate" : Level == BloatLevel.Low ? "low" : "unknown";
        var parts = new List<string> { "Bufferbloat: " + level + "." };
        parts.Add("Quiet: " + Ms(IdleMs) + ".");
        if (Manual)
            parts.Add("Busy: " + Busy(DownloadMs, DownloadAllLost, DownloadLoss) + ".");
        else
        {
            parts.Add("Downloading: " + Busy(DownloadMs, DownloadAllLost, DownloadLoss) + Speed(DownloadMbps) + ".");
            parts.Add("Uploading: " + Busy(UploadMs, UploadAllLost, UploadLoss) + Speed(UploadMbps) + ".");
        }
        return string.Join(" ", parts);
    }

    public string Advice()
    {
        switch (Level)
        {
            case BloatLevel.Low:
                return "Your ping hardly changes when the connection is busy, so other apps' traffic isn't what makes your games lag.";
            case BloatLevel.Moderate:
            case BloatLevel.High:
                string start = Level == BloatLevel.High
                    ? "A busy connection makes your ping much worse, so a download, upload or stream during a match will make it lag. "
                    : "A busy connection adds noticeable ping, so heavy downloads or uploads during a match will make it lag. ";
                if (Manual)
                    return start + "The fix is your router's QoS (or SQM) setting, or pausing big transfers while you play.";
                bool uploadWorse = (UploadRiseMs ?? 0) > (DownloadRiseMs ?? 0) || (UploadAllLost && !DownloadAllLost);
                return uploadWorse
                    ? start + "Uploads are the bigger problem (cloud sync, streaming, sending files). Capping other apps' uploads while you play would fix most of it."
                    : start + "Downloads are the bigger problem. Windows can't slow other apps' downloads, so the fix is your router's QoS (or SQM) setting, or pausing big downloads while you play.";
            default:
                return "";
        }
    }

    // One line for Copy report and the log.
    public string ReportLine() => Headline() + (BytesMoved > 0 ? " Data used: " + (BytesMoved / 1000000.0).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " MB." : "");

    static string Ms(long? ms) => ms.HasValue ? PingStats.FormatMs(ms.Value) : "no replies";

    static string Busy(long? ms, bool allLost, double loss)
    {
        if (allLost)
            return "every ping lost";
        if (!ms.HasValue)
            return "not measured";
        return PingStats.FormatMs(ms.Value) + (loss >= 1 ? ", " + PingStats.FormatPercent(loss) + " lost" : "");
    }

    static string Speed(double? mbps) =>
        mbps.HasValue ? " at " + mbps.Value.ToString(mbps.Value < 10 ? "0.0" : "0", System.Globalization.CultureInfo.InvariantCulture) + " Mbps" : "";
}

// Measures ping with the line quiet, then while it downloads and uploads as fast as it can. Bufferbloat is
// how much ping rises when the line is busy: queues in the router or modem fill up and everything,
// including game packets, waits behind them.
sealed class BufferbloatTest
{
    public int IdleDurationMs = 5000;
    public int LoadDurationMs = 10000;
    public int RampUpMs = 1000;         // let the transfer reach full speed before measuring
    public int PauseMs = 2000;          // let queues drain between download and upload
    public int ManualDurationMs = 30000;
    public int PingIntervalMs = 250;
    public int PingTimeoutMs = 1500;

    readonly IProber prober;

    public BufferbloatTest(IProber prober)
    {
        this.prober = prober;
    }

    // load == null: manual mode, where you run your own speed test while this measures.
    public async Task<BufferbloatResult> RunAsync(IPAddress target, ILoadGenerator load, IProgress<string> progress, CancellationToken ct)
    {
        var result = new BufferbloatResult { Manual = load == null };
        progress?.Report("Measuring ping while the connection is quiet…");
        List<long?> idle = await SampleAsync(target, IdleDurationMs, ct).ConfigureAwait(false);
        result.IdleMs = Median(idle);
        result.IdleLoss = Loss(idle);
        if (!result.IdleMs.HasValue)
        {
            result.Error = "The relay didn't answer any pings, so there was nothing to compare against.";
            return result;
        }

        if (load == null)
        {
            progress?.Report("Start a speed test or a big download now. Measuring for " + ManualDurationMs / 1000 + " seconds…");
            List<long?> busy = await SampleAsync(target, ManualDurationMs, ct).ConfigureAwait(false);
            // We can't tell when your test ran, so the busiest stretch counts: the 90th percentile.
            result.DownloadMs = Percentile(busy, 0.9);
            result.DownloadLoss = Loss(busy);
            result.DownloadAllLost = busy.Count > 0 && busy.All(p => !p.HasValue);
            return result;
        }

        progress?.Report("Downloading as fast as the line allows, measuring ping…");
        Phase down = await LoadedPhaseAsync(target, load, false, ct).ConfigureAwait(false);
        if (down.Error != null)
        {
            result.Error = down.Error;
            return result;
        }
        result.DownloadMs = Median(down.Pings);
        result.DownloadLoss = Loss(down.Pings);
        result.DownloadAllLost = down.Pings.Count > 0 && down.Pings.All(p => !p.HasValue);
        result.DownloadMbps = down.Mbps;
        result.BytesMoved += down.Bytes;

        await Task.Delay(PauseMs, ct).ConfigureAwait(false);

        progress?.Report("Uploading as fast as the line allows, measuring ping…");
        Phase up = await LoadedPhaseAsync(target, load, true, ct).ConfigureAwait(false);
        if (up.Error != null)
        {
            result.Error = up.Error;
            return result;
        }
        result.UploadMs = Median(up.Pings);
        result.UploadLoss = Loss(up.Pings);
        result.UploadAllLost = up.Pings.Count > 0 && up.Pings.All(p => !p.HasValue);
        result.UploadMbps = up.Mbps;
        result.BytesMoved += up.Bytes;
        return result;
    }

    sealed class Phase
    {
        public List<long?> Pings = new List<long?>();
        public long Bytes;
        public double? Mbps;
        public string Error;
    }

    async Task<Phase> LoadedPhaseAsync(IPAddress target, ILoadGenerator load, bool upload, CancellationToken ct)
    {
        var phase = new Phase();
        var counter = new LoadCounter();
        using (var loadCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            Task loadTask = Task.Run(() => load.SaturateAsync(upload, counter, loadCts.Token));
            try
            {
                await Task.Delay(RampUpMs, ct).ConfigureAwait(false);
                if (loadTask.IsCompleted || (counter.Failure != null && counter.Bytes == 0))
                {
                    phase.Error = LoadError(counter, upload);
                    return phase;
                }
                long bytesAtStart = counter.Bytes;
                var measure = Stopwatch.StartNew();
                phase.Pings = await SampleAsync(target, LoadDurationMs, ct).ConfigureAwait(false);
                measure.Stop();
                long bytes = counter.Bytes - bytesAtStart;
                phase.Bytes = counter.Bytes;
                if (bytes < 100000)
                {
                    phase.Error = LoadError(counter, upload);
                    return phase;
                }
                phase.Mbps = bytes * 8 / 1000000.0 / Math.Max(0.1, measure.Elapsed.TotalSeconds);
            }
            finally
            {
                loadCts.Cancel();
                try
                {
                    await Task.WhenAny(loadTask, Task.Delay(5000)).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
                phase.Bytes = Math.Max(phase.Bytes, counter.Bytes);
            }
        }
        return phase;
    }

    static string LoadError(LoadCounter counter, bool upload)
    {
        string what = upload ? "upload to" : "download from";
        string why = counter.Failure != null ? " (" + counter.Failure.GetBaseException().Message + ")" : "";
        return "Couldn't " + what + " Cloudflare's speed test server" + why + ". You can run the test in manual mode instead, with your own speed test.";
    }

    // Starts a ping every PingIntervalMs for the given time (without waiting for replies in between), then collects the results.
    async Task<List<long?>> SampleAsync(IPAddress target, int durationMs, CancellationToken ct)
    {
        var pings = new List<Task<ProbeResult>>();
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < durationMs)
        {
            ct.ThrowIfCancellationRequested();
            pings.Add(prober.ProbeAsync(target, 128, PingTimeoutMs));
            await Task.Delay(PingIntervalMs, ct).ConfigureAwait(false);
        }
        ProbeResult[] results = await Task.WhenAll(pings).ConfigureAwait(false);
        return results.Select(r => r.Status == IPStatus.Success ? r.RoundTripMs : null).ToList();
    }

    public static long? Median(IList<long?> samples) => Percentile(samples, 0.5);

    public static long? Percentile(IList<long?> samples, double fraction)
    {
        var sorted = samples.Where(s => s.HasValue).Select(s => s.Value).OrderBy(v => v).ToList();
        if (sorted.Count == 0)
            return null;
        int index = (int)Math.Round(fraction * (sorted.Count - 1));
        return sorted[Math.Max(0, Math.Min(sorted.Count - 1, index))];
    }

    public static double Loss(IList<long?> samples) =>
        samples.Count == 0 ? 0 : 100.0 * samples.Count(s => !s.HasValue) / samples.Count;
}

// Uses speed.cloudflare.com's own test endpoints: GET /__down?bytes=N sends N bytes, POST /__up accepts
// and discards an upload. Several streams run at once, as speed tests do, to fill the line.
sealed class CloudflareLoad : ILoadGenerator
{
    public const string BaseUrl = "https://speed.cloudflare.com";
    public int Streams = 6;
    public long DownloadChunkBytes = 25000000;
    public long UploadChunkBytes = 10000000;

    readonly HttpClient client;

    public CloudflareLoad(string userAgent)
    {
        // .NET Framework allows only 2 connections per host unless told otherwise.
        ServicePointManager.FindServicePoint(new Uri(BaseUrl)).ConnectionLimit = Math.Max(16, Streams * 2);
        var handler = new HttpClientHandler { UseCookies = false, AutomaticDecompression = DecompressionMethods.None };
        client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
    }

    public Task SaturateAsync(bool upload, LoadCounter counter, CancellationToken ct)
    {
        var workers = new List<Task>();
        for (int i = 0; i < Streams; i++)
            workers.Add(upload ? UploadLoop(counter, ct) : DownloadLoop(counter, ct));
        return Task.WhenAll(workers);
    }

    async Task DownloadLoop(LoadCounter counter, CancellationToken ct)
    {
        var buffer = new byte[81920];
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using (HttpResponseMessage response = await client.GetAsync(BaseUrl + "/__down?bytes=" + DownloadChunkBytes,
                    HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                using (ct.Register(() => response.Dispose()))     // .NET Framework's ReadAsync ignores the token once reading
                {
                    response.EnsureSuccessStatusCode();
                    using (Stream stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    {
                        int n;
                        while ((n = await stream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                            counter.Add(n);
                    }
                }
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                counter.Fail(ex);
                return;
            }
        }
    }

    async Task UploadLoop(LoadCounter counter, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using (var content = new GeneratedContent(UploadChunkBytes, counter, ct))
                using (HttpResponseMessage response = await client.PostAsync(BaseUrl + "/__up", content, ct).ConfigureAwait(false))
                    response.EnsureSuccessStatusCode();
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                counter.Fail(ex);
                return;
            }
        }
    }

    // Upload body of random bytes, counted as it's written.
    sealed class GeneratedContent : HttpContent
    {
        static readonly byte[] Block = MakeBlock();
        readonly long length;
        readonly LoadCounter counter;
        readonly CancellationToken ct;

        public GeneratedContent(long length, LoadCounter counter, CancellationToken ct)
        {
            this.length = length;
            this.counter = counter;
            this.ct = ct;
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        }

        static byte[] MakeBlock()
        {
            var block = new byte[65536];
            new Random(12345).NextBytes(block);
            return block;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext context)
        {
            long left = length;
            while (left > 0)
            {
                ct.ThrowIfCancellationRequested();
                int n = (int)Math.Min(Block.Length, left);
                await stream.WriteAsync(Block, 0, n, ct).ConfigureAwait(false);
                counter.Add(n);
                left -= n;
            }
        }

        protected override bool TryComputeLength(out long len)
        {
            len = length;
            return true;
        }
    }
}
