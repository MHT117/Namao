using System;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Text.RegularExpressions;

namespace Rill;

// Older bridges and desktop builds reject a missing/null Urls field. Keep private
// links in their own field so a mixed-version install cannot silently save them.
internal record Handoff(string[]? Urls, bool Capture = false, bool Video = false, bool ListQualities = false,
    string? Format = null, string[]? PrivateUrls = null)
{
    public string[] Validate(bool allowReveal = false)
    {
        if ((PrivateUrls == null) == (Urls == null) || (PrivateUrls != null && Capture))
            throw new ArgumentException("Invalid download mode.");
        var links = PrivateUrls ?? Urls!;
        if ((Capture && (Video || ListQualities || Format != null)) ||
            ((ListQualities || Format != null) && !Video) || (ListQualities && Format != null) ||
            (Format != null && !Regex.IsMatch(Format, @"\A[0-9][A-Za-z0-9_-]{0,48}(\+[0-9][A-Za-z0-9_-]{0,48})?\z")))
            throw new ArgumentException("Incompatible download options.");
        if (links.Length > 1000 || (links.Length == 0 && (!allowReveal || PrivateUrls != null)) ||
            ((Capture || Video || ListQualities || Format != null) && links.Length != 1))
            throw new ArgumentException("Invalid number of links.");
        foreach (var link in links)
        {
            if (string.IsNullOrWhiteSpace(link) || link.Length > 32768 || link.AsSpan().ContainsAnyInRange('\0', '\u001f') ||
                link.Contains('\u007f') || !Uri.TryCreate(link, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 || uri.UserInfo.Length != 0)
                throw new ArgumentException("Invalid download link.");
        }
        if ((ListQualities || Format != null) &&
            !Regex.IsMatch(links[0], @"\Ahttps://www\.youtube\.com/watch\?v=[A-Za-z0-9_-]{11}\z"))
            throw new ArgumentException("Invalid quality request.");
        return links;
    }
}
internal record QualityItem(string Format, string Label);
internal record Reply(bool Accepted, string? Error = null, QualityItem[]? Choices = null, string? Title = null);

internal static class Protocol
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static string Pipe => "Namao.Downloads." + (OperatingSystem.IsWindows() ?
        WindowsIdentity.GetCurrent().User!.Value : Environment.UserName);
    public const int Max = 1024 * 1024;

    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken token = default)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, token);
        int length = BitConverter.ToInt32(header);
        if (length is <= 0 or > Max) throw new IOException("Invalid message length.");
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, token);
        return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new IOException("Empty request.");
    }

    public static async Task WriteAsync<T>(Stream stream, T message, CancellationToken token = default)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        if (bytes.Length > Max) throw new IOException("Too many links. Select fewer items.");
        await stream.WriteAsync(BitConverter.GetBytes(bytes.Length), token);
        await stream.WriteAsync(bytes, token);
        await stream.FlushAsync(token);
    }

    public static async Task<Reply> SendOrLaunchAsync(Handoff message)
    {
        try { return await SendAsync(message, 450); }
        catch (TimeoutException)
        {
            var app = Path.Combine(AppContext.BaseDirectory, "Namao.exe");
            if (!File.Exists(app)) throw new IOException("Namao.exe was not found next to the browser host.");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(app, "--tray") { UseShellExecute = false });
            return await SendAsync(message, 12000);
        }
    }

    public static async Task<Reply> SendAsync(Handoff message, int timeout)
    {
        using var client = new NamedPipeClientStream(".", Pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(timeout);
        await WriteAsync(client, message);
        return await ReadAsync<Reply>(client);
    }
}
