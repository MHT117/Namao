using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;

namespace Rill;

internal static class BrowserHost
{
    // Stable internal identifiers keep the bridge compatible with existing profiles.
    private const string Host = "app.rill.downloads";
    private const string ChromiumId = "ijobmipabfegglemafpcecemfefkeehn";
    private const string GeckoId = "rill-downloads@rill.local";
    private static string Bridge => Path.Combine(AppContext.BaseDirectory, "Namao.Bridge.exe");
    private static readonly (string RegistryPath, string FileName, bool Gecko)[] Hosts =
    [
        (@"SOFTWARE\Google\Chrome\NativeMessagingHosts\" + Host, Host + ".json", false),
        (@"SOFTWARE\Microsoft\Edge\NativeMessagingHosts\" + Host, Host + ".json", false),
        (@"SOFTWARE\Mozilla\NativeMessagingHosts\" + Host, Host + ".gecko.json", true)
    ];

    internal enum Registration { Empty, Owned, Conflict }

    internal static Registration Identify(string? registered, string expected, string? manifestBridge, string thisBridge)
    {
        if (registered == null && manifestBridge == null) return Registration.Empty;
        if ((registered != null && !string.Equals(registered, expected, StringComparison.OrdinalIgnoreCase)) ||
            (manifestBridge != null && !string.Equals(manifestBridge, thisBridge, StringComparison.OrdinalIgnoreCase)))
            return Registration.Conflict;
        return registered != null && manifestBridge != null ? Registration.Owned : Registration.Empty;
    }

    private static object? ReadRegistration(string registryPath)
    {
        using var key = Registry.CurrentUser.OpenSubKey(registryPath);
        return key?.GetValue("");
    }

    private static Registration State(object? registration, string file, string bridge)
    {
        if (registration != null && registration is not string) return Registration.Conflict;
        string? owner = null;
        if (File.Exists(file))
        {
            try
            {
                if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) return Registration.Conflict;
                using var doc = JsonDocument.Parse(ReleaseTrust.ReadLimited(file, 32768));
                if (!doc.RootElement.TryGetProperty("path", out var path) || string.IsNullOrEmpty(owner = path.GetString()))
                    return Registration.Conflict;
            }
            catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException or InvalidDataException)
            { return Registration.Conflict; }
        }
        return Identify(registration as string, file, owner, bridge);
    }

    public static int OwnedCount => Hosts.Count(item =>
        State(ReadRegistration(item.RegistryPath), Path.Combine(App.DataFolder, item.FileName), Bridge) == Registration.Owned);

    public static string ButtonText => OwnedCount switch
    {
        0 => "Enable connection",
        var n when n == Hosts.Length => "Disconnect",
        _ => "Disconnect partial"
    };

    public static void SetEnabled(bool value)
    {
        if (value && !File.Exists(Bridge)) throw new FileNotFoundException("Install the complete Namao package to connect.");
        Apply(value, App.DataFolder, Bridge, ReadRegistration, (registryPath, file) =>
        {
            if (file == null)
            {
                using var current = Registry.CurrentUser.OpenSubKey(registryPath, writable: true);
                var entry = Hosts.Single(h => h.RegistryPath == registryPath);
                var path = Path.Combine(App.DataFolder, entry.FileName);
                if (current != null && State(current.GetValue(""), path, Bridge) == Registration.Owned)
                    current.DeleteValue("", throwOnMissingValue: false);
                return;
            }
            using var key = Registry.CurrentUser.CreateSubKey(registryPath);
            if (key.GetValue("") != null) throw new IOException("Browser registration changed.");
            key.SetValue("", file);
        });
    }

    internal static void Apply(bool value, string folder, string bridge,
        Func<string, object?> read, Action<string, string?> write)
    {
        var entries = Hosts.Select(h => (h.RegistryPath, File: Path.Combine(folder, h.FileName), h.Gecko)).ToArray();
        Registration Current(string key, string file) => State(read(key), file, bridge);
        void RemoveIfUnused(string file)
        {
            if (entries.Where(h => h.File == file).All(h => Current(h.RegistryPath, file) == Registration.Empty)
                && State(file, file, bridge) == Registration.Owned)
                File.Delete(file);
        }
        if (!value)
        {
            // Chrome and Edge share a manifest. Release registrations first.
            foreach (var item in entries)
                if (Current(item.RegistryPath, item.File) == Registration.Owned)
                    write(item.RegistryPath, null);
            foreach (var file in entries.Select(h => h.File).Distinct()) RemoveIfUnused(file);
            return;
        }
        if (entries.Any(item => Current(item.RegistryPath, item.File) == Registration.Conflict))
            throw new IOException("Another copy owns a browser connection. Disconnect that copy before switching.");

        var created = new List<(string Key, string File)>();
        var manifests = new List<string>();
        try
        {
            foreach (var (registryPath, file, gecko) in entries)
            {
                var state = Current(registryPath, file);
                if (state == Registration.Conflict) throw new IOException("Browser registration changed.");
                if (state == Registration.Owned) continue;
                if (!File.Exists(file))
                {
                    var manifest = new Dictionary<string, object>
                    {
                        ["name"] = Host, ["description"] = "Namao Download Manager", ["path"] = bridge, ["type"] = "stdio",
                        [gecko ? "allowed_extensions" : "allowed_origins"] =
                            new[] { gecko ? GeckoId : $"chrome-extension://{ChromiumId}/" }
                    };
                    var tmp = file + "." + Guid.NewGuid().ToString("N");
                    try
                    {
                        using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            JsonSerializer.Serialize(output, manifest);
                        File.Move(tmp, file);
                        manifests.Add(file);
                    }
                    finally { if (File.Exists(tmp)) File.Delete(tmp); }
                }
                var current = Current(registryPath, file);
                if (current == Registration.Conflict || State(file, file, bridge) != Registration.Owned)
                    throw new IOException("Browser registration changed.");
                if (current == Registration.Owned) continue;
                write(registryPath, file);
                created.Add((registryPath, file));
            }
        }
        catch
        {
            foreach (var item in created)
            {
                try { if (Current(item.Key, item.File) == Registration.Owned) write(item.Key, null); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            foreach (var file in manifests)
            {
                try { RemoveIfUnused(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    public static void OpenFolder(string name)
    {
        string folder = Path.Combine(AppContext.BaseDirectory, name);
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("The browser folder is missing. Reinstall Namao.");
        Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { folder } });
    }
}
