using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rill.Core;

public sealed class Manager : IAsyncDisposable
{
    private sealed class Run
    {
        public CancellationTokenSource Stop { get; } = new();
        public Task Task { get; set; } = Task.CompletedTask;
        public Phase? Next { get; set; }
    }

    private readonly object gate = new();
    private readonly string path;
    private readonly Library library;
    private readonly Dictionary<Job, Run> active = [];
    private readonly HashSet<Job> removing = [];
    private readonly Bandwidth bandwidth = new();
    private readonly HttpClient http;
    private readonly Func<string, string, CancellationToken, Task> scan;
    private readonly CancellationTokenSource shutdown = new();
    private readonly Task pump;
    private bool closing;
    private string? error;

    public Preferences Settings { get { lock (gate) return library.Settings; } }
    public bool Stopped { get { lock (gate) return library.Stopped; } }
    public string? Error { get { lock (gate) return error; } }
    public Download[] Snapshot() { lock (gate) return library.Jobs.Select(j => j.Snapshot()).ToArray(); }

    public Manager(string dataFolder) : this(dataFolder, PublicNetwork.Create(), Defender.ScanAsync) { }

    internal Manager(string dataFolder, HttpClient client, Func<string, string, CancellationToken, Task> scanner)
    {
        http = client;
        scan = scanner;
        Directory.CreateDirectory(dataFolder);
        path = Path.Combine(dataFolder, "queue.dat");
        try { library = Load(path); }
        catch (Exception ex) when (ex is JsonException or CryptographicException)
        {
            if (!File.Exists(path + ".bak")) throw;
            library = Load(path + ".bak");
            File.Move(path, path + $".corrupt-{DateTime.UtcNow.Ticks}");
        }
        library.Settings.Validate();
        foreach (var job in library.Jobs)
        {
            if (job.Id == Guid.Empty || Files.CleanName(job.Name) != job.Name || !Path.IsPathFullyQualified(job.Root))
                throw new InvalidDataException("Invalid file path in the saved queue.");
            Files.ParseUrl(job.Url);
            if (job.Publishing && !File.Exists(job.Temp) && File.Exists(job.Output))
            {
                // A crash between rename and checkpoint must not silently mark an unrelated file as ours.
                using var stream = File.OpenRead(job.Output);
                if (job.Hash == Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)))
                {
                    job.State = Phase.Completed;
                    job.Finished = DateTimeOffset.Now;
                }
            }
            job.Publishing = false;
            if (job.State is not (Phase.Completed or Phase.Failed or Phase.Paused))
                job.State = Phase.Queued;
        }
        bandwidth.SetLimit(library.Settings.LimitKiB);
        pump = Task.Run(PumpAsync);
    }

    private static Library Load(string file)
    {
        if (!File.Exists(file)) return new Library();
        byte[] data = ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<Library>(data) ?? throw new JsonException(); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    // Called under gate. A torn write never replaces the last complete checkpoint.
    private void Save()
    {
        var tmp = path + ".new";
        using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            // Filter before serialization, including autosaves and the pre-rename checkpoint.
            var data = JsonSerializer.SerializeToUtf8Bytes(new Library
            {
                Settings = library.Settings, Stopped = library.Stopped,
                Jobs = library.Jobs.Where(job => !job.Private).ToList()
            });
            try { stream.Write(ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser)); }
            finally { CryptographicOperations.ZeroMemory(data); }
            stream.Flush(true);
        }
        if (File.Exists(path)) File.Replace(tmp, path, path + ".bak");
        else File.Move(tmp, path);
        error = null;
    }

    private void Checkpoint()
    {
        try { Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            error = "Could not save queue. " + ex.Message;
        }
    }

    public Guid[] Add(IEnumerable<Request> requests)
    {
        var batch = requests.Select(request =>
        {
            var uri = Files.ParseUrl(request.Url);
            if (YouTube.IsSite(uri) || request.Quality != null)
            {
                var url = YouTube.Canonical(request.Url);
                if (url == null || request.Quality?.Valid != true)
                    throw new ArgumentException("Choose a quality for one YouTube video before adding it.");
                uri = new Uri(url);
            }
            var custom = !string.IsNullOrWhiteSpace(request.Name);
            var name = custom ? Files.CleanName(request.Name!) : Files.NameFrom(uri);
            if (custom && name != request.Name) throw new ArgumentException("Choose a valid file name without a folder path.");
            if (!Path.IsPathFullyQualified(request.Directory)) throw new ArgumentException("Choose an absolute destination folder.");
            var hash = string.IsNullOrWhiteSpace(request.ExpectedHash) ? null : request.ExpectedHash.Trim();
            if (hash != null && !Regex.IsMatch(hash, "^[0-9a-fA-F]{64}$"))
                throw new ArgumentException("SHA-256 must be 64 hexadecimal characters.");
            return new Job
            {
                Url = uri.AbsoluteUri, Name = name, Root = Path.GetFullPath(request.Directory), Private = request.Private,
                NameFixed = custom, Categorize = request.Categorize, ExpectedHash = hash, Video = request.Video || request.Quality != null,
                Quality = request.Quality, Size = request.Quality is { Bytes: > 0 } quality ? quality.Bytes : -1,
                State = request.Paused ? Phase.Paused : Phase.Queued, StartAt = request.StartAt
            };
        }).ToList();
        if (batch.Count == 0) throw new ArgumentException("Add at least one link.");
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closing, this);
            library.Jobs.AddRange(batch);
            try { Save(); }
            catch { library.Jobs.RemoveRange(library.Jobs.Count - batch.Count, batch.Count); throw; }
            return batch.Select(j => j.Id).ToArray();
        }
    }

    public void Configure(Preferences settings)
    {
        settings.Validate();
        lock (gate)
        {
            var previous = library.Settings;
            library.Settings = settings;
            try { Save(); }
            catch { library.Settings = previous; throw; }
            bandwidth.SetLimit(settings.LimitKiB);
        }
    }

    public void SetStopped(bool value)
    {
        lock (gate)
        {
            library.Stopped = value;
            if (value) StopRunning();
            Checkpoint();
        }
    }

    private void StopRunning()
    {
        foreach (var run in active.Values)
        {
            run.Next ??= Phase.Queued;
            run.Stop.Cancel();
        }
    }

    private IEnumerable<Job> Selected(IEnumerable<Guid> ids)
    {
        var set = ids.ToHashSet();
        return library.Jobs.Where(j => set.Contains(j.Id) && !removing.Contains(j));
    }

    public void Pause(IEnumerable<Guid> ids)
    {
        lock (gate)
        {
            foreach (var job in Selected(ids))
            {
                if (job.State is Phase.Completed or Phase.Failed) continue;
                if (active.TryGetValue(job, out var run))
                {
                    run.Next = Phase.Paused;
                    run.Stop.Cancel();
                }
                job.State = Phase.Paused;
            }
            Checkpoint();
        }
    }

    public void Resume(IEnumerable<Guid> ids)
    {
        lock (gate)
        {
            foreach (var job in Selected(ids))
            {
                if (job.State == Phase.Completed) continue;
                if (active.TryGetValue(job, out var run))
                {
                    if (!run.Next.HasValue) continue;
                    run.Next = Phase.Queued;
                }
                job.StartAt = null;
                job.State = Phase.Queued;
                job.Message = "";
            }
            Checkpoint();
        }
    }

    public void Prioritize(IEnumerable<Guid> ids)
    {
        lock (gate)
        {
            var jobs = Selected(ids).ToList();
            library.Jobs.RemoveAll(jobs.Contains);
            library.Jobs.InsertRange(0, jobs);
            Checkpoint();
        }
    }

    public void ChangeUrl(Guid id, string url)
    {
        var uri = Files.ParseUrl(url);
        lock (gate)
        {
            var job = Selected([id]).Single();
            if (active.ContainsKey(job) || job.State == Phase.Completed)
                throw new InvalidOperationException("Pause this download before replacing its link.");
            if (job.Quality != null || YouTube.IsSite(uri))
                throw new InvalidOperationException("Add a new YouTube link to choose its quality.");
            // A replacement link may refer to an entirely different file.
            if (job.Url != uri.AbsoluteUri) job.Validator = null;
            job.Url = uri.AbsoluteUri;
            job.Message = "Link updated. Resume to start again.";
            job.State = Phase.Paused;
            Checkpoint();
        }
    }

    private static void DeletePartial(Job job)
    {
        if (job.State != Phase.Completed && File.Exists(job.Temp)) File.Delete(job.Temp);
        if (job.Quality != null) Transfer.ClearMediaFiles(job);
    }

    public async Task RemoveAsync(IEnumerable<Guid> ids)
    {
        List<Job> jobs;
        List<Task> tasks = [];
        lock (gate)
        {
            jobs = Selected(ids).ToList();
            foreach (var job in jobs)
            {
                removing.Add(job);
                if (!active.TryGetValue(job, out var run)) continue;
                run.Next = Phase.Paused;
                run.Stop.Cancel();
                tasks.Add(run.Task);
            }
        }
        try
        {
            await Task.WhenAll(tasks);
            lock (gate)
            {
                foreach (var job in jobs)
                {
                    DeletePartial(job);
                    library.Jobs.Remove(job);
                }
            }
        }
        finally
        {
            lock (gate)
            {
                removing.ExceptWith(jobs);
                Checkpoint();
            }
        }
    }

    private async Task PumpAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        long last = Stopwatch.GetTimestamp(), checkpoint = last;
        try
        {
            while (await timer.WaitForNextTickAsync(shutdown.Token))
            {
                lock (gate)
                {
                    if (closing) return;
                    var prefs = library.Settings;
                    var now = DateTimeOffset.Now;
                    if (library.Stopped || !prefs.Allows(TimeOnly.FromDateTime(now.LocalDateTime))) StopRunning();
                    else
                    {
                        foreach (var job in library.Jobs)
                        {
                            if (active.Count >= prefs.Concurrent) break;
                            if (job.State != Phase.Queued || job.StartAt > now || removing.Contains(job) || active.ContainsKey(job)) continue;
                            job.State = Phase.Connecting;
                            var run = active[job] = new Run();
                            run.Task = Task.Run(() => ExecuteAsync(job, prefs, run));
                        }
                    }
                    var elapsed = Stopwatch.GetElapsedTime(last).TotalSeconds;
                    if (elapsed >= 0.5)
                    {
                        foreach (var j in active.Keys)
                        {
                            var rate = (j.Received - j.Previous) / elapsed;
                            j.Speed = j.State != Phase.Downloading ? 0 : j.Speed == 0 ? rate : 0.5 * (j.Speed + rate);
                            j.Previous = j.Received;
                        }
                        last = Stopwatch.GetTimestamp();
                    }
                    if ((active.Count != 0 || error != null) && Stopwatch.GetElapsedTime(checkpoint).TotalSeconds >= 2)
                    {
                        Checkpoint();
                        checkpoint = Stopwatch.GetTimestamp();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
    }

    private async Task ExecuteAsync(Job job, Preferences settings, Run run)
    {
        try
        {
            var transfer = new Transfer(http, gate, bandwidth, Save, Publish, scan);
            await transfer.RunAsync(job, settings, run.Stop.Token);
        }
        catch (OperationCanceledException) when (run.Stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (gate)
            {
                job.State = Phase.Failed;
                job.Message = ex.Message;
            }
        }
        finally
        {
            lock (gate)
            {
                if (run.Next.HasValue && job.State != Phase.Completed)
                {
                    job.State = run.Next.Value;
                    job.Message = job.Quality != null || job.Ranges && job.Validator != null ? "" : "Resume starts from the beginning.";
                }
                job.Speed = 0;
                job.Previous = job.Received;
                active.Remove(job);
                run.Stop.Dispose();
                Checkpoint();
            }
        }
    }

    private void Publish(Job job)
    {
        if (OperatingSystem.IsWindows())
        {
            // Preserve Windows' internet zone warning on volumes that support alternate data streams.
            try { File.WriteAllText(job.Temp + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
            catch (IOException) { }
            catch (NotSupportedException) { }
        }
        string original = job.Name;
        for (int index = 0; ; index++)
        {
            job.Name = Files.Numbered(original, index);
            if (File.Exists(job.Output) || Directory.Exists(job.Output)) continue;
            job.Publishing = true;
            Save();
            try { File.Move(job.Temp, job.Output); break; }
            catch (IOException) when (File.Exists(job.Output)) { }
        }
        job.Publishing = false;
        job.State = Phase.Completed;
        job.Message = "";
        job.Finished = DateTimeOffset.Now;
    }

    public async ValueTask DisposeAsync()
    {
        Task[] tasks;
        lock (gate)
        {
            closing = true;
            shutdown.Cancel();
            StopRunning();
            tasks = active.Values.Select(r => r.Task).Append(pump).ToArray();
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);
        lock (gate)
        {
            foreach (var job in library.Jobs.Where(job => job.Private))
            {
                // A crash or locked file can leave data on disk. Never touch a published file.
                try { DeletePartial(job); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            library.Jobs.RemoveAll(job => job.Private);
            Checkpoint();
        }
        http.Dispose();
        shutdown.Dispose();
    }
}
