using System.Diagnostics;
using System.Security.Cryptography;

namespace Rill.Core;

internal static class Defender
{
    private static readonly SemaphoreSlim Slots = new(2);
    internal static async Task ScanAsync(string file, string digest, CancellationToken token)
    {
        string scanner = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Windows Defender", "MpCmdRun.exe");
        if (!File.Exists(scanner)) throw new IOException("Microsoft Defender is unavailable. The file was not published.");
        await Slots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Unexpected file link.");
            var start = new ProcessStartInfo(scanner)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(scanner)!,
                ArgumentList = { "-Scan", "-ScanType", "3", "-File", Path.GetFullPath(file) }
            };
            using var process = Process.Start(start) ?? throw new IOException("Could not start Defender.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(15));
            try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                // A scan can continue under Defender's own control. Never publish a cancelled download.
                token.ThrowIfCancellationRequested();
                throw new IOException("Defender scan timed out. Publication blocked.");
            }
            if (process.ExitCode != 0 || !File.Exists(file))
                throw new IOException("Defender removed the file or could not clear it. Check Windows Security.");
            // Defender also returns zero on successful remediation. Only publish the original bytes.
            await using var check = File.OpenRead(file);
            if (!Convert.ToHexString(await SHA256.HashDataAsync(check, token).ConfigureAwait(false)).Equals(digest, StringComparison.OrdinalIgnoreCase))
                throw new IOException("File changed during scanning. Publication blocked.");
        }
        finally { Slots.Release(); }
    }
}
