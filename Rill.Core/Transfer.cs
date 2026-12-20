using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Rill.Core;

// A single shared bucket bounds the aggregate speed across all jobs and connections.
internal sealed class Bandwidth
{
    private readonly object gate = new();
    private long rate;
    private double available;
    private long last = Stopwatch.GetTimestamp();

    public void SetLimit(int kib)
    {
        lock (gate)
        {
            rate = (long)kib * 1024;
            available = 0;
            last = Stopwatch.GetTimestamp();
        }
    }

    public async ValueTask<int> AllowAsync(int requested, CancellationToken token)
    {
        while (true)
        {
            int delay;
            lock (gate)
            {
                if (rate == 0) return requested;
                var now = Stopwatch.GetTimestamp();
                available = Math.Min(rate * 0.25, available + rate * Stopwatch.GetElapsedTime(last, now).TotalSeconds);
                last = now;
                var grant = (int)Math.Min(requested, available);
                if (grant >= Math.Min(requested, Math.Min(8192, rate / 20)))
                {
                    available -= grant;
                    return grant;
                }
                delay = (int)Math.Clamp(8192000 / rate, 5, 50);
            }
            await Task.Delay(delay, token);
        }
    }
}

internal sealed partial class Transfer(HttpClient http, object gate, Bandwidth bandwidth, Action save, Action<Job> publish,
    Func<string, string, CancellationToken, Task> scan)
{
    private sealed class RangeRejected : Exception;
    private sealed class Temporary(string message, TimeSpan? wait = null) : Exception(message)
    {
        public TimeSpan? Wait { get; } = wait;
    }

    public async Task RunAsync(Job job, Preferences settings, CancellationToken token)
    {
        bool plain = false;
        int retries = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            lock (gate)
            {
                job.State = Phase.Connecting;
                job.Attempt = retries;
                job.Message = plain ? "Using one connection" : "";
            }
            try
            {
                if (job.Quality != null) await FetchYouTubeAsync(job, settings, token);
                else await FetchAsync(job, settings.Connections, plain, token);
                break;
            }
            catch (RangeRejected) when (!plain)
            {
                // A server can accept the probe but ignore ranges on subsequent requests.
                plain = true;
            }
            catch (Exception e) when (e is HttpRequestException or Temporary or TimeoutException)
            {
                token.ThrowIfCancellationRequested();
                if (e.InnerException is InvalidDataException blocked) throw new InvalidDataException(blocked.Message, blocked);
                if (++retries > settings.Retries) throw;
                var delay = TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, retries - 1)));
                if (e is Temporary { Wait: { } requested } && requested > delay)
                    delay = requested > TimeSpan.FromMinutes(30) ? TimeSpan.FromMinutes(30) : requested;
                lock (gate)
                {
                    job.State = Phase.Retrying;
                    job.Message = $"{e.Message} Retry {retries}/{settings.Retries} in {Math.Ceiling(delay.TotalSeconds)}s.";
                }
                await Task.Delay(delay, token);
            }
        }

        lock (gate)
        {
            if (job.Video && Files.Category(job.Name) != "Video")
                throw new InvalidDataException("Refusing a non-video filename for this video.");
            job.State = Phase.Verifying;
        }
        string digest;
        await using (var file = new FileStream(job.Temp, FileMode.Open, FileAccess.Read, FileShare.Read,
            131072, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            if (file.Length != job.Size) throw new InvalidDataException("The file length changed before verification.");
            digest = Convert.ToHexString(await SHA256.HashDataAsync(file, token));
        }
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            job.Hash = digest;
            if (job.ExpectedHash != null && !digest.Equals(job.ExpectedHash, StringComparison.OrdinalIgnoreCase))
            {
                job.Validator = null;
                throw new InvalidDataException("SHA-256 mismatch. The file was not published. Retry starts from zero.");
            }
            job.Message = "Scanning with Microsoft Defender…";
        }
        await scan(job.Temp, digest, token);
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            publish(job);
        }
    }

    private async Task<HttpResponseMessage> GetAsync(string url, long? start, long? end, string? validator,
        CancellationToken token, HttpClient? client = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var uri = Files.ParseUrl(url);
        try
        {
            for (int hop = 0; ; hop++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                req.Headers.UserAgent.ParseAdd("Namao/0.7");
                req.Headers.AcceptEncoding.ParseAdd("identity");
                if (start.HasValue) req.Headers.Range = new RangeHeaderValue(start, end);
                if (validator != null) req.Headers.IfRange = RangeConditionHeaderValue.Parse(validator);
                var response = await (client ?? http).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (client != null || (int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
                if (validator != null) { response.Dispose(); throw new RangeRejected(); }
                using (response) uri = PublicNetwork.Redirect(uri, response.Headers.Location, hop);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out waiting for the server.");
        }
    }

    private static void CheckStatus(HttpResponseMessage response)
    {
        int status = (int)response.StatusCode;
        var message = $"HTTP {status} {response.ReasonPhrase}.";
        if (status is 408 or 425 or 429 or >= 500)
        {
            var retry = response.Headers.RetryAfter;
            throw new Temporary(message, retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow);
        }
        if (status is not (200 or 206)) throw new InvalidDataException(message);
        if (response.Content.Headers.ContentEncoding.Any(x => !x.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The server refused to send the original file without HTTP compression.");
    }

    private static string? Validator(HttpResponseMessage response) =>
        response.Headers.ETag is { IsWeak: false } tag && tag.Tag != "*" ? tag.ToString() : null;

    private static bool Matches(HttpResponseMessage response, long start, long end, long? total)
    {
        var range = response.Content.Headers.ContentRange;
        return response.StatusCode == HttpStatusCode.PartialContent && range != null &&
            range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) && range.From == start &&
            range.To == end && range.Length > end && (!total.HasValue || range.Length == total) &&
            (response.Content.Headers.ContentLength is not long length || length == end - start + 1);
    }

    private async Task FetchAsync(Job job, int connections, bool plain, CancellationToken token)
    {
        if (job.Video && new Uri(job.Url).AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            await FetchHlsAsync(job, new Uri(job.Url), token);
            return;
        }
        using var probe = await GetAsync(job.Url, plain ? null : 0, plain ? null : 0, null, token);
        if (!plain && (int)probe.StatusCode is 400 or 403 or 405 or 416 or 501) throw new RangeRejected();
        CheckStatus(probe);
        string? mime = probe.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        if (job.Video && (mime is "application/vnd.apple.mpegurl" or "application/x-mpegurl" or "audio/mpegurl" ||
            probe.RequestMessage!.RequestUri!.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)))
        {
            var playlist = probe.RequestMessage!.RequestUri!;
            probe.Dispose();
            await FetchHlsAsync(job, playlist, token);
            return;
        }
        if (job.Video && (mime is "text/html" or "application/xhtml+xml" or "application/json" or "application/dash+xml" ||
            new Uri(job.Url).AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The link returned a web page or unsupported stream instead of a video.");
        bool ranged = probe.StatusCode == HttpStatusCode.PartialContent;
        if (ranged && plain) throw new InvalidDataException("Unexpected partial response to a full request.");
        if (ranged && !Matches(probe, 0, 0, null)) throw new RangeRejected();

        var headers = probe.Content.Headers;
        long size = ranged ? headers.ContentRange!.Length!.Value : headers.ContentLength ?? -1;
        string? validator = Validator(probe);
        var final = probe.RequestMessage!.RequestUri!.AbsoluteUri;
        var resource = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(final)));
        // Without a version identifier two ranges may describe different files of the same size.
        if (ranged && validator == null) throw new RangeRejected();
        lock (gate)
        {
            if (job.NameFixed && job.Video) job.Name = Files.VideoName(job.Name, mime, custom: true);
            if (!job.NameFixed)
            {
                var file = headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName;
                job.Name = !string.IsNullOrWhiteSpace(file) ? Files.CleanName(file) :
                    Files.NameFrom(probe.RequestMessage!.RequestUri!);
                if (job.Video) job.Name = Files.VideoName(job.Name, mime);
                job.NameFixed = true;
            }
        }
        Directory.CreateDirectory(job.Folder);
        var existing = new FileInfo(job.Temp);
        if (existing.Exists && existing.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("The temporary download path is a link.");
        bool resume = ranged && job.Ranges && validator != null && validator == job.Validator && resource == job.ResourceDigest &&
            size == job.Size && existing.Exists && existing.Length == size && ValidParts(job.Parts, size);
        if (!resume && job.Parts.Count != 0)
        {
            lock (gate)
            {
                // Invalidate old offsets on disk before truncating the staging file.
                job.Parts = [];
                job.Validator = null;
                job.Hash = null;
                save();
            }
        }
        token.ThrowIfCancellationRequested();
        using var handle = File.OpenHandle(job.Temp, resume ? FileMode.Open : FileMode.Create, FileAccess.Write,
            FileShare.Read, FileOptions.Asynchronous | FileOptions.RandomAccess);
        if (!resume && size >= 0) RandomAccess.SetLength(handle, size);

        lock (gate)
        {
            if (!resume)
            {
                job.Parts = Split(size, ranged ? connections : 1);
                job.Hash = null;
            }
            job.Ranges = ranged;
            job.Validator = validator;
            job.ResourceDigest = resource;
            job.Size = size;
            job.Message = !ranged ? "Single connection. Resume restarts this file." : "";
            job.State = Phase.Downloading;
        }

        if (!ranged)
        {
            await WriteAsync(job, job.Parts[0], handle, probe, token);
            lock (gate) if (job.Size < 0) job.Size = job.Parts[0].Done;
        }
        else
        {
            probe.Dispose();
            // Small work units let a free connection take work from the rest of the file.
            await Parallel.ForEachAsync(job.Parts, new ParallelOptions
            {
                MaxDegreeOfParallelism = connections,
                CancellationToken = token
            }, async (part, ct) =>
            {
                long start = part.Start + part.Done;
                if (start == part.End) return;
                using var response = await GetAsync(final, start, part.End - 1, validator, ct);
                if ((int)response.StatusCode is 400 or 403 or 412 or 416) throw new RangeRejected();
                CheckStatus(response);
                if (!Matches(response, start, part.End - 1, size) || Validator(response) != validator)
                    throw new RangeRejected();
                await WriteAsync(job, part, handle, response, ct);
            });
        }
        RandomAccess.FlushToDisk(handle);
        lock (gate) foreach (var part in job.Parts) part.Commit();
    }

    private static bool ValidParts(List<Part> parts, long size)
    {
        long offset = 0;
        foreach (var part in parts)
        {
            if (part.Start != offset || part.End <= offset || part.End > size ||
                part.Done < 0 || part.Done > part.End - offset) return false;
            offset = part.End;
        }
        return offset == size;
    }

    private static List<Part> Split(long size, int connections)
    {
        if (connections == 1 || size <= 0) return [new Part { End = size }];
        long step = Math.Max(512 * 1024, size / (connections * 4));
        var result = new List<Part>();
        for (long offset = 0; offset < size;)
        {
            var end = offset + Math.Min(step, size - offset);
            result.Add(new Part { Start = offset, End = end });
            offset = end;
        }
        return result;
    }

    private async Task WriteAsync(Job job, Part part, SafeFileHandle handle, HttpResponseMessage response, CancellationToken token)
    {
        lock (gate) job.Connections++;
        try
        {
            using var stream = await response.Content.ReadAsStreamAsync(token);
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            var buffer = new byte[65536];
            long position = part.Start + part.Done;
            while (part.End < 0 || position < part.End)
            {
                token.ThrowIfCancellationRequested();
                var count = part.End < 0 ? buffer.Length : (int)Math.Min(buffer.Length, part.End - position);
                var grant = await bandwidth.AllowAsync(count, token);
                idle.CancelAfter(TimeSpan.FromSeconds(30));
                int n;
                try { n = await stream.ReadAsync(buffer.AsMemory(0, grant), idle.Token); }
                catch (IOException e) { throw new Temporary("Connection interrupted. " + e.Message); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException("No data received for 30 seconds.");
                }
                idle.CancelAfter(Timeout.Infinite);
                if (n == 0)
                {
                    if (part.End >= 0) throw new Temporary("The server closed the connection early.");
                    break;
                }
                await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, n), position, token);
                position += n;
                lock (gate)
                {
                    part.Done += n;
                    job.Received += n;
                }
            }
        }
        finally
        {
            lock (gate) job.Connections--;
            if (job.Ranges && part.Done != part.Saved)
            {
                // Each range has one writer, now stopped, including on pause or interruption.
                RandomAccess.FlushToDisk(handle);
                lock (gate) part.Commit();
            }
        }
    }
}
