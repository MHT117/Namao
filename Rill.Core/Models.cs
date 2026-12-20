using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Rill.Core;

public enum Phase { Queued, Connecting, Downloading, Retrying, Verifying, Paused, Failed, Completed }

public sealed record Preferences
{
    public string Directory { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    public int Connections { get; init; } = 8;
    public int Concurrent { get; init; } = 3;
    public int Retries { get; init; } = 5;
    public int LimitKiB { get; init; }
    public bool Categorize { get; init; }
    public bool Tray { get; init; }
    public bool Rain { get; init; } = true;
    public bool Notify { get; init; }
    public bool AutoUpdate { get; init; } = true;
    public string UpdateSource { get; init; } = "";
    public bool Schedule { get; init; }
    public TimeOnly From { get; init; } = new(0, 0);
    public TimeOnly Until { get; init; } = new(8, 0);

    public bool Allows(TimeOnly time) => !Schedule || (From < Until
        ? time >= From && time < Until : time >= From || time < Until);

    public void Validate()
    {
        if (!SecurityUpdates.ValidSource(UpdateSource))
            throw new ArgumentException("Use a public HTTPS folder ending in / with no credentials, query or fragment. Leave it blank for local updates.");
        if (!Path.IsPathFullyQualified(Directory)) throw new ArgumentException("Choose an absolute download folder.");
        if (Connections is < 1 or > 32 || Concurrent is < 1 or > 20 ||
            Retries is < 0 or > 20 || LimitKiB is < 0 or > 10000000)
            throw new ArgumentException("Check the numeric limits in settings.");
        if (Schedule && From == Until) throw new ArgumentException("Choose different start and stop times.");
    }
}

public sealed record Request(string Url, string Directory, string? Name = null,
    string? ExpectedHash = null, DateTimeOffset? StartAt = null, bool Paused = false, bool Categorize = false,
    bool Video = false, VideoQuality? Quality = null, bool Private = false);

public sealed record Download(Guid Id, string Url, string Name, string Folder, Phase State,
    long Size, long Done, double Speed, int Connections, bool Resumable, string Message,
    DateTimeOffset Added, DateTimeOffset? StartAt, string? Hash, string? ExpectedHash,
    DateTimeOffset? Finished, int Attempt, bool Video = false, VideoQuality? Quality = null, bool Private = false)
{
    public string Path => System.IO.Path.Combine(Folder, Name);
    public string Category => Files.Category(Name);
    public bool Active => State is Phase.Downloading or Phase.Connecting or Phase.Retrying or Phase.Verifying;
    public double Percent => State == Phase.Completed ? 100 : Size <= 0 ? 0 : Done * 100.0 / Size;
}

internal sealed class Part
{
    public long Start { get; init; }
    public long End { get; init; } // Exclusive. -1 denotes an unknown length.
    [JsonIgnore] public long Done { get; set; }
    private long durable;
    // Preserve the queue schema. Only post-flush progress goes to disk.
    [JsonPropertyName("Done")]
    public long Saved { get => durable; init => durable = Done = value; }
    internal void Commit() => durable = Done;
}

internal sealed class Job
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Url { get; set; }
    public required string Name { get; set; }
    public required string Root { get; init; }
    public bool Categorize { get; init; }
    public bool Video { get; init; }
    public VideoQuality? Quality { get; init; }
    public bool NameFixed { get; set; }
    public string? ExpectedHash { get; init; }
    public string? Hash { get; set; }
    public DateTimeOffset Added { get; init; } = DateTimeOffset.Now;
    public DateTimeOffset? StartAt { get; set; }
    public DateTimeOffset? Finished { get; set; }
    public long Size { get; set; } = -1;
    public string? Validator { get; set; }
    public string? ResourceDigest { get; set; }
    public bool Ranges { get; set; }
    public List<Part> Parts { get; set; } = [];
    public Phase State { get; set; }
    public string Message { get; set; } = "";
    public bool Publishing { get; set; }
    [JsonIgnore] public bool Private { get; init; }
    [JsonIgnore] public string Folder => Categorize ? Path.Combine(Root, Files.Category(Name)) : Root;
    [JsonIgnore] public string Temp => Path.Combine(Folder, $".rill-{Id:N}.part");
    [JsonIgnore] public string Output => Path.Combine(Folder, Name);
    [JsonIgnore] public int Connections { get; set; }
    [JsonIgnore] public int Attempt { get; set; }
    [JsonIgnore] public long Received { get; set; }
    [JsonIgnore] public double Speed { get; set; }
    [JsonIgnore] public long Previous { get; set; }

    public Download Snapshot() => new(Id, Url, Name, Folder, State, Size, Parts.Sum(p => p.Done), Speed,
        Connections, Quality != null || Ranges && Validator != null, Message, Added, StartAt, Hash, ExpectedHash, Finished, Attempt, Video, Quality, Private);
}

internal sealed class Library
{
    public Preferences Settings { get; set; } = new();
    public List<Job> Jobs { get; set; } = [];
    public bool Stopped { get; set; }
}

public static class Files
{
    public static Uri ParseUrl(string value)
    {
        if (value.Length > 32768 || value.Any(char.IsControl) ||
            !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 || uri.UserInfo.Length > 0)
            throw new ArgumentException("Enter a valid HTTP or HTTPS link without embedded credentials.");
        return uri.Fragment.Length == 0 ? uri : new Uri(uri.GetLeftPart(UriPartial.Query));
    }

    public static string NameFrom(Uri url) => CleanName(Uri.UnescapeDataString(url.AbsolutePath.Split('/')[^1]));

    internal static string VideoName(string name, string? mime, bool custom = false)
    {
        string? extension = mime switch
        {
            "video/mp4" or "video/x-m4v" => ".mp4", "video/webm" => ".webm", "video/ogg" => ".ogv",
            "video/quicktime" => ".mov", "video/x-matroska" => ".mkv", "video/mp2t" => ".ts",
            "video/x-msvideo" => ".avi", "video/x-ms-wmv" => ".wmv",
            null or "" or "application/octet-stream" or "binary/octet-stream" => null,
            _ => throw new InvalidDataException("The server did not return a supported video type.")
        };
        if (Category(name) == "Video" && (custom || extension == null)) return name;
        if (extension == null || (custom && Path.HasExtension(name)))
            throw new InvalidDataException("Choose a supported video file extension.");
        return CleanName(Path.ChangeExtension(name, extension));
    }

    public static string CleanName(string input)
    {
        string name = input.Trim('"').Replace('\\', '/').Split('/')[^1].Trim().TrimEnd('.', ' ');
        name = new string(name.Select(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ||
            char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? '_' : c).ToArray());
        if (string.IsNullOrWhiteSpace(name)) return "download";
        if (Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|CLOCK\$|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³])\s*(\.|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) name = "_" + name;
        var ext = Path.GetExtension(name);
        if (name.Length > 180)
        {
            int cut = char.IsHighSurrogate(name[149]) ? 149 : 150;
            name = name[..cut].TrimEnd('.', ' ') + (ext.Length <= 30 ? ext : "");
        }
        return name;
    }

    public static string Category(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" or ".m4v" or ".wmv" or ".ts" or ".ogv" => "Video",
        ".mp3" or ".aac" or ".m4a" or ".wav" or ".flac" or ".ogg" or ".opus" => "Music",
        ".zip" or ".7z" or ".rar" or ".tar" or ".gz" or ".xz" or ".bz2" or ".iso" => "Archives",
        ".exe" or ".msi" or ".msix" or ".apk" or ".dmg" or ".deb" or ".appx" => "Programs",
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".svg" or ".webp" or ".avif" or ".bmp" => "Pictures",
        ".pdf" or ".doc" or ".docx" or ".txt" or ".pptx" or ".xlsx" or ".csv" or ".epub" or ".rtf" => "Documents",
        _ => "Other"
    };

    internal static string Numbered(string name, int number)
    {
        if (number == 0) return name;
        string ext = Path.GetExtension(name);
        string suffix = $" ({number})";
        string stem = Path.GetFileNameWithoutExtension(name);
        if (ext.Length > 100) { stem = name; ext = ""; }
        int length = Math.Min(180 - ext.Length - suffix.Length, stem.Length);
        if (length > 0 && char.IsHighSurrogate(stem[length - 1])) length--;
        return stem[..length] + suffix + ext;
    }
}
