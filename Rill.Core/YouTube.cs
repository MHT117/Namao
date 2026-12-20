using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rill.Core;

public sealed record VideoQuality(string Format, string Extension, int Resolution, int Fps, long Bytes)
{
    public string Label => $"{Resolution}p{(Fps > 30 ? Fps.ToString() : "")}  ·  {Extension.ToUpperInvariant()}" +
        (Bytes <= 0 ? "" : Bytes < 1073741824 ? $"  ·  ≈ {Bytes / 1048576d:0.#} MiB" : $"  ·  ≈ {Bytes / 1073741824d:0.##} GiB");
    public override string ToString() => Label;
    internal bool Valid => Extension is "mp4" or "webm" && Resolution is > 0 and <= 16384 &&
        Regex.IsMatch(Format, @"\A[0-9][a-zA-Z0-9_-]{0,48}(\+[0-9][a-zA-Z0-9_-]{0,48})?\z");
}

public sealed record VideoInfo(string Url, string Title, VideoQuality[] Choices);

public static class YouTube
{
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, (DateTimeOffset Expiry, VideoInfo Info)> Cache = [];
    private static readonly SemaphoreSlim Probes = new(2);
    internal static string Tools { get; set; } = Path.Combine(AppContext.BaseDirectory, "media");

    public static bool IsSite(Uri uri) => uri.Host is "youtu.be" or "www.youtu.be" or "youtube.com" or
        "www.youtube.com" or "m.youtube.com" or "music.youtube.com" or "youtube-nocookie.com" or "www.youtube-nocookie.com";

    public static string? Canonical(string input)
    {
        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length > 0 || !uri.IsDefaultPort || !IsSite(uri)) return null;
        var path = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string? id = null;
        if (uri.Host is "youtu.be" or "www.youtu.be") id = path.FirstOrDefault();
        else if (path is ["watch"])
            id = uri.Query.TrimStart('?').Split('&').FirstOrDefault(k => k.StartsWith("v=", StringComparison.Ordinal))?[2..];
        else if (path is ["shorts" or "live" or "embed" or "v", var video]) id = video;
        return id != null && Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{11}\z") ? "https://www.youtube.com/watch?v=" + id : null;
    }

    public static async Task<VideoInfo> InspectAsync(string url, CancellationToken token, bool isPrivate = false)
    {
        var canonical = Canonical(url) ?? throw new ArgumentException("Use the link to one public YouTube video.");
        await Probes.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (CacheLock)
                if (!isPrivate && Cache.TryGetValue(canonical, out var item) && item.Expiry > DateTimeOffset.UtcNow)
                    return item.Info;

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            string? json = null;
            try
            {
                await RunAsync(Tools, ["--skip-download", "--dump-single-json", "--no-progress", "--", canonical],
                    line => json = line, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("YouTube took too long to return video qualities. Try again.");
            }
            var info = Parse(canonical, json ?? throw new InvalidDataException("No video information was returned."));
            if (isPrivate) return info;
            lock (CacheLock)
            {
                if (Cache.Count >= 24) Cache.Remove(Cache.MinBy(p => p.Value.Expiry).Key);
                Cache[canonical] = (DateTimeOffset.UtcNow.AddMinutes(3), info);
            }
            return info;
        }
        finally { Probes.Release(); }
    }

    private sealed record Track(string Id, string Ext, string Video, string Audio, int Width, int Height,
        int Fps, int Channels, long Bytes, double Rate, double Language, bool Direct);

    internal static VideoInfo Parse(string canonical, string json)
    {
        using var document = JsonDocument.Parse(json);
        var data = document.RootElement;
        static string Str(JsonElement node, string key) => node.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()! : "";
        static double Num(JsonElement node, string key) => node.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.Number
            ? prop.GetDouble() : 0;
        if (Str(data, "live_status") is "is_live" or "is_upcoming" or "post_live")
            throw new InvalidDataException("Use a finished YouTube recording. Live streams are unsupported.");
        if (!data.TryGetProperty("formats", out var formats) || formats.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("No downloadable formats are available for this video.");
        var tracks = new List<Track>();
        foreach (var f in formats.EnumerateArray())
        {
            if ((f.TryGetProperty("has_drm", out var drm) && drm.ValueKind is not (JsonValueKind.False or JsonValueKind.Null))
                || Str(f, "protocol") is not ("https" or "http" or "m3u8_native")) continue;
            string id = Str(f, "format_id");
            if (!Regex.IsMatch(id, @"\A[0-9][a-zA-Z0-9_-]{0,48}\z")) continue;
            tracks.Add(new Track(id, Str(f, "ext"), Str(f, "vcodec"), Str(f, "acodec"), (int)Num(f, "width"),
                (int)Num(f, "height"), (int)Math.Round(Num(f, "fps")), (int)Num(f, "audio_channels"),
                (long)Math.Max(Num(f, "filesize"), Num(f, "filesize_approx")), Num(f, "tbr"),
                Num(f, "language_preference"), Str(f, "protocol") != "m3u8_native"));
        }
        // Prefer compatible stereo audio, and the original/default language over dubbed tracks.
        Track? Audio(string ext) => tracks.Where(t => t.Video == "none" && t.Audio is not ("none" or "") &&
                (ext == "webm" ? t.Ext == "webm" : t.Ext is "m4a" or "mp4"))
            .OrderByDescending(t => t.Language).ThenByDescending(t => t.Direct)
            .ThenByDescending(t => t.Channels is 1 or 2).ThenByDescending(t => !t.Id.Contains("drc"))
            .ThenByDescending(t => t.Rate).FirstOrDefault();
        var aac = Audio("mp4");
        var opus = Audio("webm");
        var picks = new List<(VideoQuality Quality, int Score)>();
        foreach (var v in tracks.Where(t => t.Height > 0 && t.Video is not ("none" or "") && t.Ext is "mp4" or "webm"))
        {
            bool separate = v.Audio is "none" or "";
            var audio = separate ? v.Ext == "webm" ? opus : aac : null;
            if (separate && audio == null) continue;
            int resolution = v.Width > 0 ? Math.Min(v.Height, v.Width) : v.Height;
            var quality = new VideoQuality(audio == null ? v.Id : v.Id + "+" + audio.Id, v.Ext,
                resolution, v.Fps, v.Bytes > 0 && (audio == null || audio.Bytes > 0) ? v.Bytes + (audio?.Bytes ?? 0) : 0);
            int score = (v.Direct ? 100 : 0) + (v.Ext == "mp4" ? 20 : 0) +
                (v.Video.StartsWith("avc") ? 10 : 0) + (separate ? 0 : 5);
            if (quality.Valid) picks.Add((quality, score));
        }
        var choices = picks.GroupBy(p => (p.Quality.Resolution, HighFrameRate: p.Quality.Fps > 30))
            .Select(g => g.OrderByDescending(p => p.Score).ThenByDescending(p => p.Quality.Fps).First().Quality)
            .OrderByDescending(q => q.Resolution).ThenByDescending(q => q.Fps).ToArray();
        if (choices.Length == 0) throw new InvalidDataException("No public, unprotected video with audio was available.");
        var title = Str(data, "title");
        return new VideoInfo(canonical, string.IsNullOrWhiteSpace(title) ? "YouTube video" : title, choices);
    }

    internal static async Task RunAsync(string folder, IEnumerable<string> arguments, Action<string> output, CancellationToken token,
        VideoQuality? quality = null)
    {
        token.ThrowIfCancellationRequested();
        foreach (var tool in new[] { "yt-dlp_win.zip", "ffmpeg.exe", "ffprobe.exe", "deno.exe" })
            if (!File.Exists(Path.Combine(Tools, tool)))
                throw new FileNotFoundException("Missing YouTube tools. Open the complete Namao release with its media folder.");
        using var box = new MediaBox(Tools);
        var args = new[] { "--ignore-config", "--no-plugin-dirs", "--no-playlist", "--no-cache-dir",
            "--no-colors", "--no-warnings", "--encoding", "utf-8", "--socket-timeout", "15", "--extractor-retries", "1",
            "--ffmpeg-location", box.Tools, "--js-runtimes", "deno:" + Path.Combine(box.Tools, "deno.exe") }.Concat(arguments);
        if (quality != null) MediaBox.Exchange(box.Work, folder, quality, importing: false);
        int code = -1;
        string error;
        try { (code, error) = await box.ExecuteAsync("yt-dlp.exe", args, output, token); }
        finally
        {
            if (quality != null)
                MediaBox.Exchange(box.Work, folder, quality, importing: true, finished: code == 0);
        }
        error = error.Trim();
        if (code != 0)
        {
            if (error.Contains("Sign in", StringComparison.OrdinalIgnoreCase))
                error = "YouTube requires sign-in or verification. Namao only uses publicly available videos.";
            else if (error.Contains("Requested format", StringComparison.OrdinalIgnoreCase))
                error = "This quality is no longer available. Add the link again and choose a different quality.";
            else if (error.Length == 0) error = "YouTube could not provide this video.";
            else error = Regex.Replace(error.Split('\n').Last(), @"https?://\S+", "[link]");
            throw new InvalidDataException(error[..Math.Min(350, error.Length)]);
        }
    }
}
