using System.Diagnostics;
using System.Security.Cryptography;
using Rill.Core;

string root = Path.Combine(Path.GetTempPath(), "RillTests-" + Guid.NewGuid().ToString("N"));
string dest = Path.Combine(root, "files");
Directory.CreateDirectory(dest);
using var server = new TestServer();
var hash = Convert.ToHexString(SHA256.HashData(server.Data));
int passed = 0;

void Check(bool condition, string scenario)
{
    if (!condition) throw new Exception("FAILED: " + scenario);
    Console.WriteLine($"PASS  {scenario}");
    passed++;
}

Manager Fixture(string folder, Func<string,string,CancellationToken,Task>? scan = null) =>
    new(folder, new HttpClient(new SocketsHttpHandler { UseCookies = false, UseProxy = false, AllowAutoRedirect = false }),
        scan ?? ((_,_,_) => Task.CompletedTask));

Request Link(string key, string? name = null) => new(server.Url(key), dest, name);
async Task<Download> Wait(Manager q, Guid id, Func<Download, bool> until, int seconds = 12)
{
    var watch = Stopwatch.StartNew();
    while (true)
    {
        var d = q.Snapshot().Single(j => j.Id == id);
        if (until(d)) return d;
        if (watch.Elapsed.TotalSeconds > seconds || d.State == Phase.Failed)
            throw new Exception($"Unexpected state for {d.Name}: {d.State} {d.Done}/{d.Size} {d.Message}");
        await Task.Delay(15);
    }
}
Task<Download> Finished(Manager q, Guid id) => Wait(q, id, d => d.State == Phase.Completed);

try
{
    if (args is ["--previous", var oldFolder])
    {
        Check(ReleaseTrust.VerifyFolder(oldFolder, null) < ReleaseTrust.Current, "prior installation is signed and older");
        return;
    }
    if (args is ["--release", var extracted, var releaseFolder])
    {
        Check(ReleaseTrust.SignedBuild, "test binary carries the publisher pin");
        Check(ReleaseTrust.VerifyFolder(extracted, ReleaseTrust.Current) == ReleaseTrust.Current, "release inventory verifies");
        var json = File.ReadAllBytes(Path.Combine(releaseFolder, "Namao-update.json"));
        var sig = File.ReadAllBytes(Path.Combine(releaseFolder, "Namao-update.sig"));
        var update = SecurityUpdates.Validate(json, sig, new Version(0, 6, 1, 0))!;
        using var installer = File.OpenRead(Path.Combine(releaseFolder, "Namao-Setup-x64.exe"));
        Check(update.Bytes == installer.Length && Convert.ToHexString(SHA256.HashData(installer)) == update.Digest,
            "signed feed and installer bytes agree");
        Check(SecurityUpdates.Validate(json, sig, ReleaseTrust.Current) == null &&
            SecurityUpdates.Validate(json, sig, new Version(99, 0)) == null, "same version and downgrade refused");
        Check(!SecurityUpdates.ValidSource("http://test.example/") &&
            !SecurityUpdates.ValidSource("https://host.local/") && !SecurityUpdates.ValidSource("https://x:y@host.example/") &&
            SecurityUpdates.ValidSource("https://updates.example.org/releases/"), "update origin policy");
        json[1] ^= 1;
        bool rejected = false;
        try { SecurityUpdates.Validate(json, sig, new Version(0, 6)); }
        catch (InvalidDataException) { rejected = true; }
        Check(rejected, "modified release announcement refused");
        string copy = Path.Combine(root, "check");
        Directory.CreateDirectory(copy);
        foreach (var file in new[] { "Namao.files", "Namao.sig" })
            File.Copy(Path.Combine(extracted, file), Path.Combine(copy, file));
        string first = File.ReadLines(Path.Combine(copy, "Namao.files")).Skip(1).First()[66..];
        string changed = Path.Combine(copy, first);
        Directory.CreateDirectory(Path.GetDirectoryName(changed)!);
        File.WriteAllText(changed, "synthetic modified test content");
        rejected = false;
        try { ReleaseTrust.VerifyFolder(copy, ReleaseTrust.Current); }
        catch (InvalidDataException) { rejected = true; }
        Check(rejected, "modified component refused");
        return;
    }
    if (args is ["--box", var tools])
    {
        using var box = new MediaBox(Path.GetFullPath(tools));
        foreach (var tool in new[] { "ffmpeg.exe", "ffprobe.exe", "deno.exe", "yt-dlp.exe" })
        {
            var output = new List<string>();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            string[] options = tool == "yt-dlp.exe" ? ["--ignore-config", "--no-plugin-dirs", "--version"] :
                [tool.StartsWith("ff") ? "-version" : "--version"];
            var result = await box.ExecuteAsync(tool, options, output.Add, deadline.Token);
            Console.WriteLine($"{tool}: {result.Code} {output.FirstOrDefault()} {result.Error[..Math.Min(400, result.Error.Length)]}");
            Check(result.Code == 0 && output.Count != 0, "AppContainer launches " + tool);
        }
        var video = new VideoQuality("18", "mp4", 360, 30, 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var generated = await box.ExecuteAsync("ffmpeg.exe",
            ["-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=s=32x32:d=0.2",
             "-c:v", "mpeg4", "-f", "mp4", "media.mp4.part"], _ => {}, timeout.Token);
        if (generated.Code != 0) throw new IOException(generated.Error);
        MediaBox.Exchange(box.Work, dest, video, importing: true);
        using var retry = new MediaBox(Path.GetFullPath(tools));
        MediaBox.Exchange(retry.Work, dest, video, importing: false);
        var probe = new List<string>();
        var read = await retry.ExecuteAsync("ffprobe.exe",
            ["-v", "error", "-show_entries", "stream=codec_name", "media.mp4.part"], probe.Add, timeout.Token);
        Check(read.Code == 0 && probe.Contains("codec_name=mpeg4"), "separate AppContainers exchange a local media continuation");
        return;
    }
    var announced = new SecurityUpdates.Release("1.0.0.0", 1234, new string('A', 64), DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds());
    var pending = new SecurityUpdates.Pending("test", "", announced);
    Check(pending.Matches(new Preferences(), announced) &&
          !pending.Matches(new Preferences { AutoUpdate = false }, announced) &&
          !pending.Matches(new Preferences { UpdateSource = "https://example.org/releases/" }, announced) &&
          !pending.Matches(new Preferences(), announced with { Digest = new string('B', 64) }),
          "pending update tied to the source, opt-in and scanned metadata");
    var expired = pending with { Scanned = announced with { Expires = 1 } };
    Check(!expired.IsCurrent(new Preferences()), "an expired pending update cannot suppress a fresh check");
    var cachePath = Directory.CreateDirectory(Path.Combine(root, "cache")).FullName;
    var stage = Directory.CreateDirectory(Path.Combine(cachePath, "staged")).FullName;
    var keep = Path.Combine(stage, "other");
    var setup = Path.Combine(stage, "Namao-Setup-x64.exe");
    File.WriteAllText(keep, "unrelated");
    File.WriteAllText(setup, "sample");
    SecurityUpdates.Discard(cachePath, stage);
    Check(!File.Exists(setup) && File.Exists(keep), "discarded update removes installer and preserves unrelated files");

    var work = Directory.CreateDirectory(Path.Combine(root, "worker")).FullName;
    var host = Directory.CreateDirectory(Path.Combine(root, "host")).FullName;
    var pick = new VideoQuality("137+140", "mp4", 1080, 30, 0);
    foreach (var name in new[] { "media.f140.m4a.part", "media.f999.mp4.part", "media.mp4", "media.url", "media.cmd" })
        File.WriteAllText(Path.Combine(work, name), "inert test bytes");
    MediaBox.Exchange(work, host, pick, importing: true, finished: false);
    Check(Directory.GetFiles(host).Select(Path.GetFileName).Single() == "media.f140.m4a.part.resume",
          "interrupted helper exports only continuation data for the requested track");
    File.WriteAllText(Path.Combine(work, "media.mp4:sample"), "fixture stream");
    MediaBox.Exchange(work, host, pick, importing: true, finished: true);
    Check(Directory.GetFiles(host).Length == 2 && File.ReadAllText(Path.Combine(host, "media.mp4.resume")) == "inert test bytes"
          && !File.Exists(Path.Combine(host, "media.mp4.resume:sample")), "helper result copies only the selected data stream");
    var restoredWork = Directory.CreateDirectory(Path.Combine(root, "restoredWorker")).FullName;
    MediaBox.Exchange(restoredWork, host, pick, importing: false);
    Check(Directory.GetFiles(restoredWork).Select(Path.GetFileName).Single() == "media.f140.m4a.part",
          "continuations restore under helper names without exporting old results");
    var inProgress = new Part { End = 1000, Done = 128 };
    inProgress.Commit();
    inProgress.Done = 768;
    var durable = System.Text.Json.JsonSerializer.Deserialize<Part>(System.Text.Json.JsonSerializer.Serialize(inProgress))!;
    Check(durable.Done == 128, "checkpoint cannot include unflushed range offsets");
    foreach (string address in new[] { "127.0.0.1", "10.1.1.1", "169.254.169.254", "100.64.0.1", "192.168.2.2",
        "172.31.255.255", "0.0.0.0", "::1", "fd00::1", "::ffff:10.0.0.2", "fe80::1", "2002::1", "64:ff9b::1" })
        Check(!PublicNetwork.IsPublic(System.Net.IPAddress.Parse(address)), "non-public destination blocked " + address);
    Check(PublicNetwork.IsPublic(System.Net.IPAddress.Parse("1.1.1.1")) &&
        PublicNetwork.IsPublic(System.Net.IPAddress.Parse("2606:4700:4700::1111")), "routable IP classes");
    Check(!PublicNetwork.PublicName("printer") && !PublicNetwork.PublicName("host.local."), "local names blocked");
    foreach (string to in new[] { "http://example.org", "file:///d:/temp", "https://u:a@example.org/" })
    {
        bool denied = false;
        try { PublicNetwork.Redirect(new Uri("https://example.org"), new Uri(to), 0); }
        catch (Exception e) when (e is ArgumentException or InvalidDataException) { denied = true; }
        Check(denied, "dangerous redirect blocked");
    }
    await using (var production = new Manager(Path.Combine(root, "boundary")))
    {
        var id = production.Add([Link("denied")])[0];
        await Wait(production, id, d => d.State == Phase.Failed);
        Check(server.Requests.IsEmpty, "real transport rejects local requests before connecting");
    }
    await using (var blocked = Fixture(Path.Combine(root, "scanner"), (_, _, _) => throw new IOException("Scan denied")))
    {
        var id = blocked.Add([Link("movie","denied.mp4")])[0];
        var item = await Wait(blocked, id, d => d.State == Phase.Failed);
        Check(item.Message == "Scan denied" && !File.Exists(item.Path), "scan failure blocks publication");
        await blocked.RemoveAsync([id]);
    }
    if (args.Contains("--defender"))
    {
        await using var liveScan = Fixture(Path.Combine(root, "defender"), Defender.ScanAsync);
        var id = liveScan.Add([Link("movie","scanned.mp4")])[0];
        Check(File.Exists((await Wait(liveScan, id, d => d.State == Phase.Completed, 90)).Path), "actual Defender pre-publication scan");
    }
    string protectedDir = Path.Combine(root, "protected");
    const string probeUrl = "https://example.org/movie.mp4?secret=private-check-9481";
    await using (var saved = Fixture(protectedDir))
    {
        saved.SetStopped(true);
        saved.Add([new Request(probeUrl + "#local-secret", dest)]);
        saved.Configure(saved.Settings with { Rain = false });
    }
    var checkpoints = new[] { "queue.dat", "queue.dat.bak" }.Select(name => Path.Combine(protectedDir, name)).ToArray();
    Check(checkpoints.All(p => File.Exists(p) && !System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(p)).Contains("private-check-9481")),
        "queue and backup contain no plaintext URL token");
    await using (var restored = Fixture(protectedDir))
        Check(restored.Snapshot().Single().Url == probeUrl && !restored.Settings.Rain, "protected queue preserves the query and motion preference, drops the URL fragment");
    File.WriteAllBytes(checkpoints[0], [1,2,3,4]);
    await using (var recovered = Fixture(protectedDir))
        Check(recovered.Snapshot().Single().Url == probeUrl, "damaged queue recovers from protected backup");

    string sessions = Path.Combine(root, "sessions");
    string partialPath, finalPath;
    await using (var session = Fixture(sessions))
    {
        var ids = session.Add([new Request(probeUrl, dest, Paused: true),
            Link("movie", "session-clip.mp4") with { Video = true, Private = true },
            Link("slow", "session-partial.bin") with { Private = true, Paused = true }]);
        var done = await Finished(session, ids[1]);
        finalPath = done.Path;
        Check(done.Private && File.Exists(finalPath), "private media publishes a file and retains its session flag");
        partialPath = Path.Combine(dest, $".rill-{ids[2]:N}.part");
        File.WriteAllText(partialPath, "test partial");
        session.ChangeUrl(ids[2], "https://example.org/session-only?token=never-save");
        session.Prioritize([ids[2]]);
        session.SetStopped(true);
        foreach (var suffix in new[] { "", ".bak" })
        {
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(Path.Combine(sessions, "queue.dat" + suffix)),
                null, DataProtectionScope.CurrentUser);
            var snapshot = System.Text.Json.JsonSerializer.Deserialize<Library>(bytes)!;
            Check(snapshot.Jobs.Count == 1 && snapshot.Jobs.Single().Url == probeUrl &&
                !System.Text.Encoding.UTF8.GetString(bytes).Contains("session-"),
                "only the regular download reached the decrypted queue" + suffix);
        }
    }
    Check(!File.Exists(partialPath) && File.Exists(finalPath), "exit clears unfinished private data and keeps the saved file");
    await using (var nextSession = Fixture(sessions))
        Check(nextSession.Snapshot().Single().Url == probeUrl, "restart restores only regular downloads");
    if (args is ["--youtube", var mediaFolder])
    {
        YouTube.Tools = Path.GetFullPath(mediaFolder);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var clip = await YouTube.InspectAsync("https://www.youtube.com/watch?v=aqz-KE-bpKQ", deadline.Token);
        Console.WriteLine(clip.Title);
        foreach (var option in clip.Choices) Console.WriteLine($"{option.Format}  {option.Label}");
        var quality = clip.Choices.Last(c => c.Format.Contains('+') && c.Extension == "mp4");
        await using var live = new Manager(root);
        live.Configure(live.Settings with { Retries = 1 });
        var id = live.Add([new Request(clip.Url, dest, "test.mp4", Video: true, Quality: quality)])[0];
        var downloaded = await Wait(live, id, d => d.State == Phase.Completed, 150);
        Check(downloaded.Hash?.Length == 64 && downloaded.Done == downloaded.Size && downloaded.Size > 10000,
            "downloaded and verified the chosen public video");
        using var probe = Process.Start(new ProcessStartInfo(Path.Combine(YouTube.Tools, "ffprobe.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            ArgumentList = { "-v", "error", "-show_entries", "stream=codec_type,height", "-of", "csv=p=0", downloaded.Path }
        })!;
        string streams = await probe.StandardOutput.ReadToEndAsync();
        Console.WriteLine(streams);
        Check(streams.Contains($"video,{quality.Resolution}") && streams.Contains("audio"), "audio and selected resolution in the same file");
        return;
    }
    Check(YouTube.Canonical("https://youtu.be/aqz-KE-bpKQ?t=2") == YouTube.Canonical("https://youtube.com/shorts/aqz-KE-bpKQ")
        && YouTube.Canonical("https://www.youtube-nocookie.com/embed/aqz-KE-bpKQ") == "https://www.youtube.com/watch?v=aqz-KE-bpKQ"
        && YouTube.Canonical("https://youtube.com.example.com/watch?v=aqz-KE-bpKQ") == null, "canonical YouTube links and exact host checks");
    var preview = YouTube.Parse("https://www.youtube.com/watch?v=aqz-KE-bpKQ", """
        {"title":"Example","formats":[
          {"format_id":"18","height":360,"fps":30,"protocol":"https","ext":"mp4","vcodec":"avc1","acodec":"aac"},
          {"format_id":"140","protocol":"https","ext":"m4a","vcodec":"none","acodec":"mp4a","filesize":7000},
          {"format_id":"137","height":1080,"fps":60,"protocol":"https","ext":"mp4","vcodec":"avc1","acodec":"none","filesize":80000},
          {"format_id":"401","height":2160,"protocol":"https","ext":"mp4","vcodec":"av01","acodec":"none","has_drm":true}
        ]}
        """);
    Check(preview.Choices is [{ Resolution: 1080, Format: "137+140", Bytes: 87000 }, { Resolution: 360, Format: "18" }],
        "quality chooser pairs audio, preserves combined formats and excludes protected video");
    if (args is ["--https"])
    {
        const string url = "https://www.rfc-editor.org/rfc/rfc9110.txt";
        await using var live = new Manager(root);
        live.Configure(live.Settings with { Retries = 1 });
        var download = await Wait(live, live.Add([new Request(url, dest)])[0],
            d => d.State == Phase.Completed, 70);
        using var client = new HttpClient();
        client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("identity");
        var reference = await client.GetByteArrayAsync(url);
        Check(reference.Length > 100000 && File.ReadAllBytes(download.Path).SequenceEqual(reference),
            $"public HTTPS file matches a separate GET ({reference.Length:N0} bytes, resumable = {download.Resumable})");
        return;
    }
    Check(Files.CleanName(@"..\..\CON.txt") == "_CON.txt" && Files.CleanName("../foo:bar") == "foo_bar",
        "unsafe server names cannot escape the destination");
    var night = new Preferences { Schedule = true, From = new(22, 0), Until = new(4, 0) };
    Check(night.Allows(new(22, 0)) && night.Allows(new(3, 0)) && !night.Allows(new(4, 0)) &&
        !night.Allows(new(12, 30)), "overnight schedule and exclusive stop");
    Guid paused;
    Guid interrupted;
    await using (var q = Fixture(root))
    {
        q.Configure(q.Settings with { Concurrent = 1, Connections = 4 });
        var multi = await Finished(q, q.Add([Link("multi") with { ExpectedHash = hash }])[0]);
        Check(server.Max >= 2 && multi.Hash == hash && File.ReadAllBytes(multi.Path).SequenceEqual(server.Data),
            "concurrent byte ranges produce the exact file");
        var movie = await Finished(q, q.Add([Link("movie") with { Video = true }])[0]);
        Check(movie.Name == "movie.mp4" && movie.Video, "extensionless direct video gets MIME-based extension");
        foreach (var item in new[] { Link("misnamed"), Link("movie", "custom.exe"), Link("master.m3u8", "custom.lnk") })
        {
            var rejected = await Wait(q, q.Add([item with { Video = true }])[0], d => d.State == Phase.Failed);
            Check(!File.Exists(rejected.Path), "unsafe video name blocked before publication");
        }
        Check(Files.VideoName("movie.cmd", "video/mp4") == "movie.mp4", "server names normalized to media extensions");
        var hls = await Finished(q, q.Add([Link("master.m3u8") with { Video = true, Categorize = true }])[0]);
        var ts = File.ReadAllBytes(hls.Path);
        Check(hls.Name == "master.ts" && hls.Category == "Video" && ts.Length == 376 &&
            ts[0] == 0x47 && ts[1] == 1 && ts[188] == 0x47 && ts[189] == 2, "HLS selects highest bandwidth and joins TS packets in order");
        var fmp4 = await Finished(q, q.Add([Link("fragmented.m3u8") with { Video = true }])[0]);
        Check(fmp4.Name == "fragmented.mp4" && File.ReadAllText(fmp4.Path) == "0000ftyp-init0000moof-video",
            "HLS fragmented MP4 includes the initialization segment");
        foreach (var key in new[] { "login", "encrypted.m3u8", "foreign.m3u8", "live.m3u8", "audio.m3u8" })
        {
            var rejected = await Wait(q, q.Add([Link(key) with { Video = true }])[0], d => d.State == Phase.Failed);
            Check(!File.Exists(rejected.Path) && rejected.Attempt == 0, $"reject unsupported video {key}");
        }
        foreach (var key in new[] { "plain", "unknown", "liar", "busy", "drop", "empty" })
        {
            var finished = await Finished(q, q.Add([Link(key)])[0]);
            Check(key == "empty" ? finished.Size == 0 : finished.Hash == hash, $"HTTP {key}");
        }
        Check(server.Requests.Any(r => r.Path == "drop" && r.Start % 524288 == 32768 && r.IfRange != null),
            "dropped connection retries only missing bytes");
        var named = await Finished(q, q.Add([Link("redirect") with { Categorize = true }])[0]);
        Check(!server.Requests.Any(r => r.Path == "redirect" && r.IfRange != null),
            "only the final resource receives If-Range");
        var timeOnly = await Finished(q, q.Add([Link("timeonly")])[0]);
        Check(!timeOnly.Resumable && !server.Requests.Any(r => r.Path == "timeonly" && r.IfRange != null),
            "Last-Modified alone cannot authorize a range transfer");
        var redirectedPart = await Finished(q, q.Add([Link("partredirect")])[0]);
        Check(redirectedPart.Hash == hash && !server.Requests.Any(r => r.Path == "wrong-resource"),
            "range redirect falls back to full GET without passing on the validator");
        Check(named.Path == Path.Combine(dest, "Archives", "sample data.zip"), "redirect, RFC 5987 name and category");
        var collision = await Finished(q, q.Add([Link("redirect") with { Categorize = true }])[0]);
        Check(collision.Name == "sample data (1).zip" && File.Exists(named.Path), "no overwrite on collision");
        var missing = await Wait(q, q.Add([Link("missing")])[0], d => d.State == Phase.Failed);
        Check(missing.Message.Contains("404") && missing.Attempt == 0, "permanent errors fail without retries");
        q.ChangeUrl(missing.Id, server.Url("fixed"));
        q.Resume([missing.Id]);
        Check((await Finished(q, missing.Id)).Hash == hash, "replace expired link and resume");
        var mismatch = await Wait(q, q.Add([Link("bad") with { ExpectedHash = new string('0', 64) }])[0],
            d => d.State == Phase.Failed);
        Check(!File.Exists(mismatch.Path) && mismatch.Message.Contains("mismatch"), "bad checksum blocks publication");
        await q.RemoveAsync([mismatch.Id, named.Id]);
        Check(File.Exists(named.Path) && Directory.GetFiles(dest, "*.part").Length == 0,
            "remove cleans partial files and keeps completed files");

        q.SetStopped(true);
        var ids = q.Add([Link("last"), Link("slow")]);
        q.Prioritize([ids[1]]);
        await Task.Delay(300);
        Check(q.Snapshot()[0].Id == ids[1] && q.Snapshot()[0].State == Phase.Queued, "queue stop and prioritization");
        q.Configure(q.Settings with { LimitKiB = 256 });
        q.SetStopped(false);
        paused = ids[1];
        await Wait(q, paused, d => d.Done > 50000);
        await Task.Delay(500);
        var snapshot = q.Snapshot();
        Check(snapshot[0].Done is > 80000 and < 350000 && snapshot.Single(d => d.Id == ids[0]).Done == 0,
            "global rate and concurrency limit");
        q.Pause(ids);
        await Wait(q, paused, d => d.State == Phase.Paused && d.Connections == 0);
    }
    await using (var q = Fixture(root))
    {
        var pausedJob = q.Snapshot().Single(d => d.Id == paused);
        Check(pausedJob.State == Phase.Paused && pausedJob.Done > 0 && q.Settings.LimitKiB == 256, "persist pause and preferences");
        q.Configure(q.Settings with { LimitKiB = 0 });
        q.Resume([paused]);
        var done = await Finished(q, paused);
        Check(done.Hash == hash && server.Requests.Any(r => r.Path == "slow" && r.Start % 524288 > 0 && r.IfRange != null),
            "resume across restart with If-Range");
        foreach (var key in new[] { "version", "unversioned", "changing" })
        {
            var id = q.Add([Link(key)])[0];
            await Wait(q, id, d => d.Done > 0);
            q.Pause([id]);
            await Wait(q, id, d => d.State == Phase.Paused && d.Connections == 0);
            server.Data[0] ^= 0xff;
            if (key == "changing") server.TargetChanged = true;
            else server.Version++;
            q.Resume([id]);
            var result = await Finished(q, id);
            Check(result.Hash == Convert.ToHexString(SHA256.HashData(server.Data)), $"restart for {key} resource");
        }
        var scheduled = q.Add([Link("later") with { StartAt = DateTimeOffset.Now.AddSeconds(1) }])[0];
        await Task.Delay(350);
        Check(q.Snapshot().Single(d => d.Id == scheduled).State == Phase.Queued, "scheduled item waits");
        await Finished(q, scheduled);
        Check(true, "scheduled item starts automatically");
        q.Configure(q.Settings with { LimitKiB = 512 });
        interrupted = q.Add([Link("slow", "interrupted.bin")])[0];
        await Wait(q, interrupted, d => d.Done > 60000);
    }
    await using (var q = Fixture(root))
    {
        var restored = q.Snapshot().Single(d => d.Id == interrupted);
        Check(restored.Done > 0 && restored.State == Phase.Queued, "close during transfer restores a queued job");
        q.Configure(q.Settings with { LimitKiB = 0 });
        Check((await Finished(q, interrupted)).Hash == Convert.ToHexString(SHA256.HashData(server.Data)),
            "automatic continuation on reopening");
    }
    Console.WriteLine($"All {passed} checks passed.");
}
finally
{
    if (Directory.Exists(root) && Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetTempPath())
        && Path.GetFileName(root).StartsWith("RillTests-")) Directory.Delete(root, recursive: true);
}
