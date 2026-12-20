using System.Globalization;

namespace Rill.Core;

internal sealed partial class Transfer
{
    internal static void ClearMediaFiles(Job job)
    {
        string folder = job.Temp + ".media";
        if (!Directory.Exists(folder)) return;
        if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("The video staging directory is a link.");
        var allowed = MediaBox.Continuations(job.Quality!);
        allowed.Add("media." + job.Quality!.Extension);
        foreach (var name in allowed)
        {
            File.Delete(Path.Combine(folder, name + ".resume"));
            File.Delete(Path.Combine(folder, name)); // Exact legacy names from 0.7.0 only.
        }
        if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }

    private async Task FetchYouTubeAsync(Job job, Preferences settings, CancellationToken token)
    {
        var quality = job.Quality!;
        string? url = YouTube.Canonical(job.Url);
        if (url == null || !quality.Valid) throw new InvalidDataException("Choose a valid YouTube quality.");
        lock (gate)
        {
            if (job.NameFixed && Path.HasExtension(job.Name) && !job.Name.EndsWith("." + quality.Extension, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The file name does not match the selected video format.");
            job.Name = Files.CleanName(Path.ChangeExtension(job.Name, quality.Extension));
            job.NameFixed = true;
        }
        var folder = job.Temp + ".media";
        var stage = Directory.CreateDirectory(folder);
        if (stage.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            stage.EnumerateFileSystemInfos().Any(f => f.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            throw new IOException("The video staging directory contains a link.");

        var parts = new Dictionary<string, long>();
        var progress = new Part { End = -1 };
        long prior;
        lock (gate)
        {
            prior = job.Parts.Sum(p => p.Done);
            progress.Done = prior;
            job.Parts = [progress];
            job.Message = $"Preparing YouTube video · {quality.Label}";
            job.Hash = null;
        }
        var args = new List<string>
        {
            "--no-simulate", "--quiet", "--progress", "--newline", "--continue", "--no-mtime",
            "--retries", settings.Retries.ToString(CultureInfo.InvariantCulture),
            "--fragment-retries", settings.Retries.ToString(CultureInfo.InvariantCulture), "--abort-on-unavailable-fragments",
            "--format", quality.Format, "--merge-output-format", quality.Extension,
            "--output", "media.%(ext)s",
            "--progress-template", "download:RILL|%(info.format_id)s|%(progress.downloaded_bytes)s|%(progress.status)s",
            "--progress-template", "postprocess:RILL-MERGE"
        };
        if (settings.LimitKiB > 0)
            args.AddRange(["--limit-rate", ((long)settings.LimitKiB * 1024).ToString(CultureInfo.InvariantCulture)]);
        args.AddRange(["--", url]);
        try
        {
            await YouTube.RunAsync(folder, args, line =>
            {
                if (line.StartsWith("RILL-MERGE", StringComparison.Ordinal))
                {
                    lock (gate)
                    {
                        job.Connections = 0;
                        job.Message = "Finishing video and audio…";
                    }
                    return;
                }
                var fields = line.Split('|');
                if (fields.Length != 4 || fields[0] != "RILL" || !long.TryParse(fields[2], out var received) || received < 0)
                    return;
                parts[fields[1]] = received;
                long sum = parts.Values.Sum();
                lock (gate)
                {
                    job.State = Phase.Downloading;
                    job.Connections = 1;
                    job.Received += Math.Max(0, sum - prior);
                    prior = Math.Max(prior, sum);
                    progress.Done = prior;
                    if (job.Size > 0 && prior > job.Size) job.Size = prior;
                    job.Message = $"YouTube · {quality.Label}";
                }
            }, token, quality);
        }
        finally { lock (gate) job.Connections = 0; }

        token.ThrowIfCancellationRequested();
        var result = new FileInfo(Path.Combine(folder, "media." + quality.Extension + ".resume"));
        if (!result.Exists || result.Length == 0 || result.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("YouTube did not return a complete video file.");
        long length = result.Length;
        File.Move(result.FullName, job.Temp, true);
        ClearMediaFiles(job);
        lock (gate)
        {
            job.Size = length;
            progress.Done = length;
            progress.Commit();
            job.Message = "Checking video file…";
        }
    }
}
