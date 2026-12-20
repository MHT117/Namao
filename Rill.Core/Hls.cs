using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Rill.Core;

internal sealed partial class Transfer
{
    private sealed record Segment(Uri Uri, long? From, long? To);
    private sealed record Playlist(List<Segment> Segments, bool FragmentedMp4);

    // A playlist is untrusted input. Only request resources on its own origin,
    // with no cookies, credentials, automatic redirects or alternate protocols.
    private static Uri Resolve(Uri parent, string relative)
    {
        if (!Uri.TryCreate(parent, relative, out var result) || result.Scheme != parent.Scheme ||
            result.Authority != parent.Authority || result.UserInfo.Length != 0)
            throw new InvalidDataException("This HLS playlist references a different server.");
        return Files.ParseUrl(result.AbsoluteUri);
    }

    private static string? Attribute(string tag, string key)
    {
        var match = Regex.Match(tag, "(?:^|[:,])" + key + "=(?:\"([^\"]*)\"|([^,]+))");
        return !match.Success ? null : match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
    }

    private static Segment ParseSegment(Uri uri, string? range, Segment? previous)
    {
        if (range == null) return new Segment(uri, null, null);
        var parts = range.Split('@');
        long start = previous?.Uri == uri && previous.To.HasValue ? previous.To.Value + 1 : -1;
        if (parts.Length > 2 || !long.TryParse(parts[0], out long length) || length < 1 ||
            (parts.Length == 2 && !long.TryParse(parts[1], out start)) || start < 0 || length > long.MaxValue - start)
            throw new InvalidDataException("Invalid HLS byte range.");
        return new Segment(uri, start, start + length - 1);
    }

    private async Task<Playlist> ReadPlaylistAsync(HttpClient client, Uri uri, int depth, CancellationToken token)
    {
        if (depth > 2) throw new InvalidDataException("Too many nested HLS playlists.");
        using var response = await GetAsync(uri.AbsoluteUri, null, null, null, token, client);
        CheckStatus(response);
        if (response.StatusCode != HttpStatusCode.OK) throw new InvalidDataException("Incomplete HLS playlist.");
        const int max = 2 * 1024 * 1024;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var buffer = new MemoryStream();
        try
        {
            using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
            var bytes = new byte[16384];
            int count;
            while ((count = await input.ReadAsync(bytes, timeout.Token)) > 0)
            {
                if (buffer.Length + count > max) throw new InvalidDataException("HLS playlist exceeds 2 MiB.");
                buffer.Write(bytes, 0, count);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out reading the HLS playlist.");
        }
        catch (IOException ex) { throw new Temporary(ex.Message); }

        var lines = Encoding.UTF8.GetString(buffer.ToArray()).TrimStart('\uFEFF')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.FirstOrDefault() != "#EXTM3U") throw new InvalidDataException("The server did not return an HLS playlist.");
        string? variant = null, best = null, range = null;
        long bestRate = -1;
        bool master = false, mapped = false, end = false, pending = false;
        var segments = new List<Segment>();
        foreach (var line in lines)
        {
            if (line.StartsWith("#EXT-X-KEY:") || line.StartsWith("#EXT-X-SESSION-KEY:"))
            {
                if (Attribute(line, "METHOD") != "NONE")
                    throw new InvalidDataException("Encrypted HLS video is unsupported.");
            }
            else if (line.StartsWith("#EXT-X-STREAM-INF:")) { master = true; variant = line; }
            else if (line.StartsWith("#EXT-X-MAP:"))
            {
                if (segments.Count != 0 || Attribute(line, "URI") is not string init)
                    throw new InvalidDataException("This HLS video changes format between segments.");
                mapped = true;
                segments.Add(ParseSegment(Resolve(uri, init), Attribute(line, "BYTERANGE"), null));
            }
            else if (line == "#EXT-X-ENDLIST") end = true;
            else if (line is "#EXT-X-GAP" or "#EXT-X-DISCONTINUITY" or "#EXT-X-I-FRAMES-ONLY")
                throw new InvalidDataException("This HLS playlist has missing or discontinuous video.");
            else if (line.StartsWith("#EXTINF:")) pending = true;
            else if (line.StartsWith("#EXT-X-BYTERANGE:")) range = line["#EXT-X-BYTERANGE:".Length..];
            else if (!line.StartsWith('#'))
            {
                if (variant != null)
                {
                    long.TryParse(Attribute(variant, "BANDWIDTH"), out long rate);
                    if (Attribute(variant, "AUDIO") == null && rate > bestRate) { best = line; bestRate = rate; }
                    variant = null;
                }
                else
                {
                    if (!pending || end || segments.Count >= 20000)
                        throw new InvalidDataException("Invalid or oversized HLS segment list.");
                    segments.Add(ParseSegment(Resolve(uri, line), range, segments.LastOrDefault()));
                    pending = false;
                    range = null;
                }
            }
        }
        if (master)
        {
            if (best == null) throw new InvalidDataException("HLS with separate audio tracks is unsupported.");
            return await ReadPlaylistAsync(client, Resolve(uri, best), depth + 1, token);
        }
        if (!end) throw new InvalidDataException("Live HLS streams are unsupported. Try a finished recording.");
        if (pending || segments.Count <= (mapped ? 1 : 0)) throw new InvalidDataException("Incomplete HLS playlist.");
        return new Playlist(segments, mapped);
    }

    private async Task FetchHlsAsync(Job job, Uri uri, CancellationToken token)
    {
        var client = http; // Passing an explicit client disables redirect following for HLS.
        var playlist = await ReadPlaylistAsync(client, uri, 0, token);
        var part = new Part { End = -1 };
        lock (gate)
        {
            if (job.NameFixed)
                job.Name = Files.VideoName(job.Name, playlist.FragmentedMp4 ? "video/mp4" : "video/mp2t", custom: true);
            if (!job.NameFixed)
            {
                var stem = Path.GetFileNameWithoutExtension(Files.NameFrom(uri));
                job.Name = Files.CleanName((string.IsNullOrWhiteSpace(stem) ? "video" : stem) +
                    (playlist.FragmentedMp4 ? ".mp4" : ".ts"));
                job.NameFixed = true;
            }
            job.Parts = [part];
            job.Validator = null;
            job.Hash = null;
            job.Ranges = false;
            job.Size = -1;
            job.State = Phase.Downloading;
            save();
        }
        Directory.CreateDirectory(job.Folder);
        var file = new FileInfo(job.Temp);
        if (file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("The temporary download path is a link.");
        using var handle = File.OpenHandle(job.Temp, FileMode.Create, FileAccess.ReadWrite, FileShare.Read,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        for (int i = 0; i < playlist.Segments.Count; i++)
        {
            var segment = playlist.Segments[i];
            lock (gate) job.Message = $"HLS part {i + 1} of {playlist.Segments.Count}. Resume restarts this video.";
            using var response = await GetAsync(segment.Uri.AbsoluteUri, segment.From, segment.To, null, token, client);
            CheckStatus(response);
            if (segment.From.HasValue ? !Matches(response, segment.From.Value, segment.To!.Value, null)
                : response.StatusCode != HttpStatusCode.OK)
                throw new InvalidDataException("The server returned an unexpected HLS segment range.");
            long start = part.Done;
            await WriteAsync(job, part, handle, response, token);
            long size = part.Done - start;
            if (size < 8 || (segment.From.HasValue && size != segment.To - segment.From + 1))
                throw new InvalidDataException("Incomplete HLS segment.");
            var header = new byte[8];
            if (await RandomAccess.ReadAsync(handle, header, start, token) != 8 ||
                (playlist.FragmentedMp4
                    ? Encoding.ASCII.GetString(header, 4, 4) is not ("ftyp" or "styp" or "moof" or "sidx" or "emsg")
                    : header[0] != 0x47 || size % 188 != 0))
                throw new InvalidDataException("The HLS video has an unsupported segment format.");
        }
        RandomAccess.FlushToDisk(handle);
        lock (gate) { part.Commit(); job.Size = part.Done; }
    }
}
