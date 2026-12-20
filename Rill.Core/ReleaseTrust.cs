using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;

namespace Rill.Core;

public static class ReleaseTrust
{
    private static readonly Assembly Assembly = typeof(ReleaseTrust).Assembly;
    private static readonly string? Pin = Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .SingleOrDefault(x => x.Key == "NamaoSigner")?.Value;
    public static bool SignedBuild => !string.IsNullOrEmpty(Pin);
    public static Version Current => Assembly.GetName().Version!;
    private static InvalidDataException Invalid() => new("Namao integrity check failed. Reinstall a verified copy.");
    public static void VerifySignature(byte[] payload, byte[] signature)
    {
        if (!SignedBuild) throw Invalid();
        using var cert = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(Pin!));
        using var key = cert.GetRSAPublicKey();
        if (key == null || !key.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw Invalid();
    }

    public static byte[] ReadLimited(string file, int limit)
    {
        if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) throw Invalid();
        using var input = File.OpenRead(file);
        if (input.Length <= 0 || input.Length > limit) throw Invalid();
        var data = new byte[input.Length];
        input.ReadExactly(data);
        return data;
    }

    public static void VerifyLaunch()
    {
        if (SignedBuild) VerifyFolder(AppContext.BaseDirectory, Current);
    }

    public static Version VerifyFolder(string directory, Version? expected, bool mediaOnly = false)
    {
        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) throw Invalid();
        var bytes = ReadLimited(Path.Combine(directory, "Namao.files"), 1024 * 1024);
        VerifySignature(bytes, ReadLimited(Path.Combine(directory, "Namao.sig"), 8192));
        var lines = Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 8 || !Version.TryParse(lines[0], out var version) ||
            (expected != null && version != expected)) throw Invalid();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!mediaOnly) folders.Add("");
        foreach (var line in lines.Skip(1))
        {
            if (line.Length < 67 || line[64..66] != "  ") throw Invalid();
            string name = line[66..];
            if (name.Split('\\').Any(p => p is "." or ".." || !Regex.IsMatch(p, @"\A[a-zA-Z0-9_.-]+\z")) ||
                !names.Add(name)) throw Invalid();
            if (mediaOnly && !name.StartsWith("media\\", StringComparison.OrdinalIgnoreCase)) continue;
            string subfolder = "";
            foreach (string part in name.Split('\\').SkipLast(1))
            {
                subfolder = Path.Combine(subfolder, part);
                if (folders.Add(subfolder) &&
                    File.GetAttributes(Path.Combine(directory, subfolder)).HasFlag(FileAttributes.ReparsePoint))
                    throw Invalid();
            }
            var file = Path.Combine(directory, name);
            if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) throw Invalid();
            using var stream = File.OpenRead(file);
            if (Convert.ToHexString(SHA256.HashData(stream)) != line[..64]) throw Invalid();
        }
        foreach (string name in new[] { "Namao.exe", "Namao.dll", "Namao.Bridge.exe", "Namao.Bridge.dll",
            "Rill.Core.dll", @"media\yt-dlp_win.zip", @"media\ffmpeg.exe", @"media\ffprobe.exe", @"media\deno.exe" })
            if (!names.Contains(name)) throw Invalid();
        foreach (string sub in folders)
        {
            string folder = Path.Combine(directory, sub);
            if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint)) throw Invalid();
            foreach (string path in Directory.EnumerateFiles(folder))
            {
                var rel = Path.GetRelativePath(directory, path);
                if (rel is "Namao.sig" or "Namao.files" or "Uninstall.exe") continue;
                if (!names.Contains(rel) && (sub != "" || Regex.IsMatch(rel, @"\.(exe|dll|json|config|js|cmd|bat|ps1)$", RegexOptions.IgnoreCase)))
                    throw Invalid();
            }
        }
        return version;
    }

    public static void VerifyUpdateWindow()
    {
        if (!SignedBuild) throw Invalid();
        using var cert = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(Pin!));
        if (DateTime.Now < cert.NotBefore || DateTime.Now > cert.NotAfter) throw Invalid();
    }
}
