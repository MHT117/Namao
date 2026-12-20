using Microsoft.Win32;

namespace Rill;

// Run only for this account. The Windows Startup Apps switch always takes precedence.
internal static class SignIn
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "Namao";
    internal static string CommandFor(string folder) => "\"" + Path.Combine(folder, "Namao.exe") + "\" --tray";
    private static string Command => CommandFor(AppContext.BaseDirectory);

    public static bool Enabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(Key);
            return string.Equals(key?.GetValue(Name) as string, Command, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static void Set(bool enable)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Key);
        var current = key.GetValue(Name);
        var command = Command;
        if (current != null && !string.Equals(current as string, command, StringComparison.OrdinalIgnoreCase))
        {
            if (enable) throw new InvalidOperationException("Another copy of Namao owns the startup entry. Disable startup there first.");
            return;
        }
        if (!enable) key.DeleteValue(Name, false);
        else
        {
            if (command.Length > 260) throw new IOException("The startup path is too long. Install Namao in a shorter path.");
            if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "Namao.exe")))
                throw new FileNotFoundException("Install the complete Namao app before enabling startup.");
            key.SetValue(Name, command, RegistryValueKind.String);
        }
    }
}
