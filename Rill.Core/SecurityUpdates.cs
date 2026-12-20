using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rill.Core;

public sealed class SecurityUpdates(string dataFolder)
{
    internal sealed record Release(
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("bytes")] long Bytes,
        [property: JsonPropertyName("sha256")] string Digest,
        [property: JsonPropertyName("expires")] long Expires);

    public static string Status { get; private set; } = "Checking signed releases…";
    private const string Installer = "Namao-Setup-x64.exe";
    private const string Manifest = "Namao-update.json";
    private const string Signature = "Namao-update.sig";
    private readonly string inbox = Path.Combine(dataFolder, "Updates");
    private readonly string cache = Path.Combine(dataFolder, "UpdateCache");
    internal sealed record Pending(string Folder, string Source, Release Scanned)
    {
        internal bool IsCurrent(Preferences current) =>
            current.AutoUpdate && Source == current.UpdateSource && Scanned.Expires > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        internal bool Matches(Preferences current, Release? metadata) =>
            IsCurrent(current) && Scanned == metadata;
    }
    private readonly object gate = new();
    private Pending? ready;
    private CancellationTokenSource? active;
    private readonly SemaphoreSlim busy = new(1);

    public static bool ValidSource(string text) => text == "" ||
        (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
        uri.IsDefaultPort && uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "" &&
        uri.AbsolutePath.EndsWith('/') && PublicNetwork.PublicName(uri.IdnHost));

    internal static Release? Validate(byte[] bytes, byte[] signature, Version current)
    {
        ReleaseTrust.VerifyUpdateWindow();
        ReleaseTrust.VerifySignature(bytes, signature);
        var info = JsonSerializer.Deserialize<Release>(bytes) ?? throw new InvalidDataException();
        if (!Version.TryParse(info.Version, out var version) || info.Bytes is < 1 or > 1073741824 ||
            info.Digest?.Length != 64 || !info.Digest.All(Uri.IsHexDigit)) throw new InvalidDataException();
        if (version <= current) return null;
        if (info.Expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) throw new InvalidDataException("Expired release.");
        return info;
    }

    private async Task ReadAsync(HttpClient web, Uri? remote, string name, Stream output, long limit, CancellationToken token)
    {
        using var response = remote == null ? null : await web.GetAsync(new Uri(remote, name),
            HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response != null && (response.StatusCode != System.Net.HttpStatusCode.OK || response.Content.Headers.ContentLength > limit))
            throw new InvalidDataException("Invalid update response.");
        await using Stream input = response == null ? File.OpenRead(Path.Combine(inbox, name)) :
            await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[81920];
        int length;
        while ((length = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (output.Position + length > limit) throw new InvalidDataException("Oversized update.");
            await output.WriteAsync(buffer.AsMemory(0, length), token).ConfigureAwait(false);
        }
    }

    private static void CheckFile(Stream file, Release info)
    {
        if (file.Length != info.Bytes || Convert.ToHexString(SHA256.HashData(file)) != info.Digest)
            throw new InvalidDataException("Unexpected update contents.");
    }

    public async Task MonitorAsync(Manager manager, CancellationToken token)
    {
        if (!ReleaseTrust.SignedBuild) { Status = "Development build. Automatic updates are unavailable."; return; }
        using var timer = new PeriodicTimer(TimeSpan.FromHours(12));
        try
        {
            do { await CheckAsync(manager.Settings, token).ConfigureAwait(false); }
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public Task CheckAsync(Preferences settings, CancellationToken token)
    {
        lock (gate)
        {
            active?.Cancel();
            if (ready != null && !ready.IsCurrent(settings))
            {
                Discard(cache, ready.Folder);
                ready = null;
            }
            if (!settings.AutoUpdate) { Status = "Automatic updates are off."; return Task.CompletedTask; }
            if (ready != null) return Task.CompletedTask;
            var check = active = CancellationTokenSource.CreateLinkedTokenSource(token);
            return Task.Run(() => CheckCoreAsync(settings, check));
        }
    }

    private async Task CheckCoreAsync(Preferences settings, CancellationTokenSource check)
    {
        bool entered = false;
        var token = check.Token;
        try
        {
            await busy.WaitAsync(token).ConfigureAwait(false);
            entered = true;
            token.ThrowIfCancellationRequested();
            if (!ReleaseTrust.SignedBuild) { Status = "Only signed releases can update."; return; }
            if (!ValidSource(settings.UpdateSource)) throw new InvalidDataException();
            Uri? remote = string.IsNullOrEmpty(settings.UpdateSource) ? null : new Uri(settings.UpdateSource);
            if (remote == null)
            {
                RequireDirectory(inbox);
                if (!File.Exists(Path.Combine(inbox, Manifest))) { Status = "Local updates enabled. Waiting for a signed release."; return; }
            }
            using var web = PublicNetwork.Create();
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
            timer.CancelAfter(TimeSpan.FromMinutes(30));
            using var descriptor = new MemoryStream();
            using var signature = new MemoryStream();
            await ReadAsync(web, remote, Manifest, descriptor, 16384, timer.Token).ConfigureAwait(false);
            await ReadAsync(web, remote, Signature, signature, 8192, timer.Token).ConfigureAwait(false);
            var info = Validate(descriptor.ToArray(), signature.ToArray(), ReleaseTrust.Current);
            if (info == null) { Status = "No newer signed release available."; return; }
            RequireDirectory(cache);
            var path = Path.Combine(cache, info.Digest + "-" + Guid.NewGuid().ToString("N"));
            RequireDirectory(path);
            var file = Path.Combine(path, Installer);
            var partial = Path.Combine(path, Guid.NewGuid().ToString("N") + ".part");
            var created = new List<string>();
            bool retained = false;
            Status = "Verifying the new release and bundled media tools…";
            try
            {
                await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created.Add(partial);
                    await ReadAsync(web, remote, Installer, output, info.Bytes, timer.Token).ConfigureAwait(false);
                }
                using (var input = File.OpenRead(partial)) CheckFile(input, info);
                File.Move(partial, file);
                created[0] = file;
                await Defender.ScanAsync(file, info.Digest, timer.Token).ConfigureAwait(false);
                using (var data = new FileStream(Path.Combine(path, Manifest), FileMode.CreateNew, FileAccess.Write))
                {
                    created.Add(data.Name);
                    data.Write(descriptor.ToArray());
                }
                using (var data = new FileStream(Path.Combine(path, Signature), FileMode.CreateNew, FileAccess.Write))
                {
                    created.Add(data.Name);
                    data.Write(signature.ToArray());
                }
                lock (gate)
                {
                    if (active != check || token.IsCancellationRequested) return;
                    var candidate = new Pending(path, settings.UpdateSource, info);
                    if (!candidate.IsCurrent(settings)) throw new InvalidDataException("Expired release.");
                    ready = candidate;
                    retained = true;
                    Status = $"Verified release {info.Version} will install when you exit Namao.";
                }
            }
            finally { if (!retained) Discard(cache, path, created); }
        }
        catch (Exception)
        {
            lock (gate)
                if (active == check && !token.IsCancellationRequested)
                    Status = "Update unavailable or verification failed. Current installation retained.";
        }
        finally
        {
            if (entered) busy.Release();
            lock (gate) { if (active == check) active = null; }
            check.Dispose();
        }
    }

    // Only remove files created for an unlaunched attempt in this process.
    // Never sweep older workspaces, other files or an installation backup.
    internal static void Discard(string cache, string folder, List<string>? created = null)
    {
        try
        {
            if (!string.Equals(Path.GetDirectoryName(folder), cache, StringComparison.OrdinalIgnoreCase) ||
                File.GetAttributes(cache).HasFlag(FileAttributes.ReparsePoint) ||
                File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint)) return;
            foreach (var item in created ?? [Path.Combine(folder, Manifest), Path.Combine(folder, Signature), Path.Combine(folder, Installer)])
            {
                if (!string.Equals(Path.GetDirectoryName(item), folder, StringComparison.OrdinalIgnoreCase)) continue;
                try { File.Delete(item); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            Directory.Delete(folder, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void RequireDirectory(string folder)
    {
        if (Directory.CreateDirectory(folder).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Update folders cannot be links.");
    }

    // Runs only after the queue and workers have shut down. Nothing from the feed becomes a command or a path.
    public bool InstallOnExit(Preferences settings)
    {
        Pending? pending;
        lock (gate) { active?.Cancel(); pending = ready; ready = null; }
        if (pending == null) return false;
        try
        {
            if (pending.IsCurrent(settings)) return StartVerifiedSetup(pending, settings);
        }
        catch
        {
            Discard(cache, pending.Folder);
            throw;
        }
        Discard(cache, pending.Folder);
        return false;
    }

    private bool StartVerifiedSetup(Pending pending, Preferences settings)
    {
        string path = pending.Folder;
        RequireDirectory(cache);
        RequireDirectory(path);
        string target = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (!Path.GetFileName(target).Equals("Namao", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(@"\\", StringComparison.Ordinal) || File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Unsupported installation folder.");
        var info = Validate(ReleaseTrust.ReadLimited(Path.Combine(path, Manifest), 16384),
            ReleaseTrust.ReadLimited(Path.Combine(path, Signature), 8192), ReleaseTrust.Current);
        if (info == null || !pending.Matches(settings, info)) throw new InvalidDataException("The verified update changed.");
        var file = Path.Combine(path, Installer);
        if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Unexpected installer link.");
        using var input = File.OpenRead(file);
        CheckFile(input, info);
        using var installer = Process.Start(new ProcessStartInfo(file)
        {
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = path, Arguments = "/S /NAMAOUPDATE /D=" + target
        }) ?? throw new IOException("Could not start setup.");
        return true;
    }
}
