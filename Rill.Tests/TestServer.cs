using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

internal sealed class TestServer : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    public byte[] Data { get; } = new byte[3 * 1024 * 1024 + 3147];
    public ConcurrentQueue<(string Path, long Start, long End, string? IfRange)> Requests { get; } = new();
    public int Version = 1;
    public bool TargetChanged;
    private int dropped, busy, active, max;
    public int Max => max;
    public string Url(string path) => $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/{path}";

    public TestServer()
    {
        // Deterministic sample content for byte-for-byte resume checks.
#pragma warning disable CA5394
        new Random(2126).NextBytes(Data);
#pragma warning restore CA5394
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    var client = await listener.AcceptTcpClientAsync();
                    _ = Task.Run(() => Serve(client));
                }
                catch (Exception e) when (e is SocketException or ObjectDisposedException) { break; }
            }
        });
    }

    private async Task Serve(TcpClient client)
    {
        using var socket = client;
        try
        {
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var request = await reader.ReadLineAsync();
            if (request == null) return;
            var path = request.Split(' ')[1].TrimStart('/');
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (await reader.ReadLineAsync() is string line && line.Length > 0)
            {
                var pair = line.Split(':', 2);
                headers[pair[0]] = pair[1].Trim();
            }

            Task Send(string text) => stream.WriteAsync(Encoding.ASCII.GetBytes(text)).AsTask();
            int size = path == "empty" ? 0 : Data.Length;
            bool range = headers.TryGetValue("Range", out var value);
            int start = 0, end = size - 1;
            if (range)
            {
                var offsets = value![6..].Split('-');
                start = int.Parse(offsets[0]);
                end = int.Parse(offsets[1]);
            }
            Requests.Enqueue((path, range ? start : -1, end, headers.GetValueOrDefault("If-Range")));
            if (path == "changing")
            {
                var dest = TargetChanged ? "slowB" : "slowA";
                await Send($"HTTP/1.1 302 Found\r\nLocation: /{dest}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                return;
            }
            if (path == "partredirect" && headers.ContainsKey("If-Range"))
            {
                await Send("HTTP/1.1 307 Temporary Redirect\r\nLocation: /wrong-resource\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                return;
            }
            if (path.EndsWith(".m3u8") || path.EndsWith(".ts") || path is "init.mp4" or "stream.m4s" or "login" or "movie")
            {
                var mime = path switch
                {
                    "login" => "text/html",
                    "movie" or "init.mp4" or "stream.m4s" => "video/mp4",
                    _ when path.EndsWith(".ts") => "video/mp2t",
                    _ => "application/vnd.apple.mpegurl"
                };
                byte[] data;
                if (path.EndsWith(".ts"))
                {
                    data = Enumerable.Repeat((byte)(path == "one.ts" ? 1 : 2), 188).ToArray();
                    data[0] = 0x47;
                }
                else data = Encoding.UTF8.GetBytes(path switch
                {
                    "master.m3u8" => "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=10\nlow.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=60\nhigh.m3u8",
                    "high.m3u8" => "#EXTM3U\n#EXTINF:3,\none.ts\n#EXTINF:2,\ntwo.ts\n#EXT-X-ENDLIST",
                    "encrypted.m3u8" => "#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"key\"\n#EXTINF:3,\none.ts\n#EXT-X-ENDLIST",
                    "foreign.m3u8" => "#EXTM3U\n#EXTINF:4,\nhttps://example.org/foreign.ts\n#EXT-X-ENDLIST",
                    "live.m3u8" => "#EXTM3U\n#EXTINF:2,\ntwo.ts",
                    "audio.m3u8" => "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=100,AUDIO=\"external\"\nlow.m3u8",
                    "fragmented.m3u8" => "#EXTM3U\n#EXT-X-MAP:URI=\"init.mp4\"\n#EXTINF:1,\nstream.m4s\n#EXT-X-ENDLIST",
                    "init.mp4" => "0000ftyp-init",
                    "stream.m4s" => "0000moof-video",
                    "movie" => "0000ftyp-video",
                    _ => "<html>Please sign in</html>"
                });
                await Send($"HTTP/1.1 200 OK\r\nContent-Type: {mime}\r\nContent-Length: {data.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(data);
                return;
            }
            if (path == "redirect")
            {
                await Send("HTTP/1.1 302 Found\r\nLocation: /named\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                return;
            }
            if (path == "missing" || (range && path == "empty") ||
                (path == "busy" && Interlocked.Increment(ref busy) == 1))
            {
                var code = path == "missing" ? "404 Not Found" : path == "empty" ? "416 Range Not Satisfiable" : "503 Unavailable";
                await Send($"HTTP/1.1 {code}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                return;
            }
            if (path is "plain" or "unknown" || (path == "liar" && end != 0))
            {
                range = false;
                start = 0;
                end = size - 1;
            }
            var length = end - start + 1;
            var response = range
                ? $"HTTP/1.1 206 Partial Content\r\nContent-Range: bytes {start}-{end}/{size}\r\n"
                : "HTTP/1.1 200 OK\r\n";
            if (path != "unknown") response += $"Content-Length: {length}\r\n";
            if (path == "named") response += "Content-Disposition: attachment; filename*=UTF-8''sample%20data.zip\r\n";
            if (path == "misnamed") response += "Content-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=preview.lnk\r\n";
            if (path == "timeonly") response += "Last-Modified: Sun, 15 Mar 2026 12:00:00 GMT\r\n";
            else if (path != "unversioned") response += $"ETag: \"version-{Version}\"\r\n";
            response += "Connection: close\r\n\r\n";
            await Send(response);
            if (path == "drop" && length > 1 && Interlocked.Exchange(ref dropped, 1) == 0)
            {
                await stream.WriteAsync(Data.AsMemory(start, 32768));
                return;
            }
            int concurrent = Interlocked.Increment(ref active);
            Interlocked.Exchange(ref max, Math.Max(max, concurrent));
            try
            {
                while (start <= end)
                {
                    var n = Math.Min(32768, end - start + 1);
                    await stream.WriteAsync(Data.AsMemory(start, n));
                    start += n;
                    if (path is "slow" or "slowA" or "slowB" or "multi" or "version" or "unversioned") await Task.Delay(7);
                }
            }
            finally { Interlocked.Decrement(ref active); }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
    }

    public void Dispose() => listener.Stop();
}
