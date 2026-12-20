using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace Rill.Core;

// One Windows AppContainer per invocation. The host copies media across the boundary.
// No configuration, token, browser profile or inherited environment is passed through.
internal sealed class MediaBox : IDisposable
{
    private readonly string name = "Namao.Media." + Guid.NewGuid().ToString("N");
    private readonly string root;
    private IntPtr sid, job;
    private readonly List<FileStream> locks = [];
    public string Tools => Path.Combine(root, "tools");
    public string Work => Path.Combine(root, "work");
    public string Temp => Path.Combine(root, "scratch");
    public MediaBox(string source)
    {
        root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Namao", name);
        try
        {
            Marshal.ThrowExceptionForHR(CreateAppContainerProfile(name, "Namao media", "Temporary media worker", 0, 0, out sid));
            var identity = new SecurityIdentifier(sid);
            void Grant(string path, FileSystemRights rights)
            {
                var dir = Directory.CreateDirectory(path);
                var acl = dir.GetAccessControl();
                acl.AddAccessRule(new FileSystemAccessRule(identity, rights,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                dir.SetAccessControl(acl);
            }
            Grant(root, FileSystemRights.ReadAndExecute);
            Grant(Tools, FileSystemRights.ReadAndExecute);
            Grant(Work, FileSystemRights.Modify);
            Grant(Temp, FileSystemRights.Modify);
            foreach (string file in new[] { "yt-dlp_win.zip", "deno.exe", "ffprobe.exe", "ffmpeg.exe" })
            {
                var input = File.OpenRead(Path.Combine(source, file));
                locks.Add(input);
            }
            if (ReleaseTrust.SignedBuild) ReleaseTrust.VerifyFolder(AppContext.BaseDirectory, ReleaseTrust.Current, mediaOnly: true);
            foreach (var input in locks.ToArray())
            {
                if (input.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    System.IO.Compression.ZipFile.ExtractToDirectory(input, Tools);
                    continue;
                }
                string copy = Path.Combine(Tools, Path.GetFileName(input.Name));
                File.Copy(input.Name, copy);
                locks.Add(File.OpenRead(copy));
            }
        }
        catch { Dispose(); throw; }
    }

    internal static HashSet<string> Continuations(VideoQuality quality)
    {
        if (!quality.Valid) throw new InvalidDataException("Invalid media quality.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Add(string file, bool track)
        {
            if (track) names.Add(file);
            names.Add(file + ".part");
            names.Add(file + ".ytdl");
        }
        var ids = quality.Format.Split('+');
        if (ids.Length == 1) Add("media." + quality.Extension, false);
        else
        {
            Add($"media.f{ids[0]}.{quality.Extension}", true);
            Add($"media.f{ids[1]}.{quality.Extension}", true);
            if (quality.Extension == "mp4") Add($"media.f{ids[1]}.m4a", true);
        }
        return names;
    }

    // The helper never chooses a host path. Copy just the unnamed data stream
    // into a fresh file created with the destination's access controls.
    internal static void Exchange(string work, string folder, VideoQuality quality, bool importing, bool finished = false)
    {
        if (File.GetAttributes(work).HasFlag(FileAttributes.ReparsePoint) ||
            File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Unsafe media folder.");
        var names = Continuations(quality);
        if (finished) names = ["media." + quality.Extension];
        foreach (var name in names)
        {
            var inside = Path.Combine(work, name);
            var outside = Path.Combine(folder, name + ".resume");
            var source = importing ? inside : outside;
            var target = importing ? outside : inside;
            if (!File.Exists(source))
            {
                if (finished) throw new IOException("The selected media output is missing.");
                continue;
            }
            if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint) ||
                (File.Exists(target) && File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint)))
                throw new IOException("Unexpected media link.");
            using var input = File.OpenRead(source);
            var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    input.CopyTo(output);
                    output.Flush(true);
                }
                File.Move(temp, target, importing);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    private static string Quote(string s)
    {
        var result = new StringBuilder("\"");
        int slash = 0;
        foreach (char c in s)
        {
            if (c == '\\') { slash++; continue; }
            result.Append('\\', c == '"' ? slash * 2 + 1 : slash).Append(c);
            slash = 0;
        }
        return result.Append('\\', slash * 2).Append('"').ToString();
    }

    public async Task<(int Code, string Error)> ExecuteAsync(string program, IEnumerable<string> arguments,
        Action<string> output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        using var stdout = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        using var stderr = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var start = new Startup();
        start.size = Marshal.SizeOf<Startup>();
        start.flags = 0x100;
        start.input = input.ClientSafePipeHandle.DangerousGetHandle();
        start.output = stdout.ClientSafePipeHandle.DangerousGetHandle();
        start.error = stderr.ClientSafePipeHandle.DangerousGetHandle();
        string exe = Path.Combine(Tools, program);
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = win, ["WINDIR"] = win, ["PATH"] = Tools + ";" + Path.Combine(win, "System32"),
            ["TEMP"] = Temp, ["TMP"] = Temp, ["USERPROFILE"] = Temp, ["APPDATA"] = Temp,
            ["LOCALAPPDATA"] = Temp, ["HOME"] = Temp, ["DENO_DIR"] = Path.Combine(Temp, "deno"),
            ["DENO_NO_UPDATE_CHECK"] = "1", ["DO_NOT_TRACK"] = "1", ["PYTHONUTF8"] = "1"
        };
        var command = new StringBuilder(string.Join(' ', arguments.Prepend(exe).Select(Quote)));
        string environment = string.Join('\0', env.Select(x => x.Key + "=" + x.Value)) + "\0\0";
        using var process = Launch(start, exe, command, environment);
        input.DisposeLocalCopyOfClientHandle();
        stdout.DisposeLocalCopyOfClientHandle();
        stderr.DisposeLocalCopyOfClientHandle();
        input.Dispose();
        using var cancel = token.Register(() => TerminateJobObject(job, 1));
        var normal = Task.Run(() => ReadLines(stdout, output, 32 * 1024 * 1024));
        var errors = Task.Run(() => ReadLines(stderr, null, 65536));
        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            TerminateJobObject(job, 1);
            await Task.WhenAll(normal, errors).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return (process.ExitCode, errors.Result);
        }
        finally { TerminateJobObject(job, 1); }
    }

    private string ReadLines(Stream stream, Action<string>? output, int maximum)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var data = new StringBuilder();
        try
        {
            var chars = new char[4096];
            int n;
            while ((n = reader.Read(chars)) > 0)
            {
                for (int i = 0; i < n; i++)
                {
                    if (output != null && chars[i] is '\n' or '\r')
                    {
                        if (data.Length > 0) output(data.ToString());
                        data.Clear();
                    }
                    else if (data.Length < maximum) data.Append(chars[i]);
                    else if (output != null) throw new InvalidDataException("Media helper output exceeded its limit.");
                }
            }
            if (data.Length > 0) output?.Invoke(data.ToString());
            return data.ToString();
        }
        catch { TerminateJobObject(job, 1); throw; }
    }

    private static void Require(bool ok)
    {
        if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private Process Launch(Startup start, string exe, StringBuilder command, string environment)
    {
        // S-1-15-3-1 is internetClient. No private network or personal library capabilities.
        var internet = new SecurityIdentifier("S-1-15-3-1");
        byte[] raw = new byte[internet.BinaryLength];
        internet.GetBinaryForm(raw, 0);
        var allocated = new Stack<IntPtr>();
        IntPtr Space(int size) { var p = Marshal.AllocHGlobal(size); allocated.Push(p); return p; }
        IntPtr Struct<T>(T value) where T : struct
        {
            var p = Space(Marshal.SizeOf<T>());
            Marshal.StructureToPtr(value, p, false);
            return p;
        }
        bool initialized = false;
        try
        {
            var cap = Space(raw.Length);
            Marshal.Copy(raw, 0, cap, raw.Length);
            var caps = new SecurityCapabilities { sid = sid, items = Struct(new SidAttributes { sid = cap, flags = 4 }), count = 1 };
            IntPtr size = 0;
            InitializeProcThreadAttributeList(0, 2, 0, ref size);
            start.attributes = Space(size.ToInt32());
            Require(InitializeProcThreadAttributeList(start.attributes, 2, 0, ref size));
            initialized = true;
            Require(UpdateProcThreadAttribute(start.attributes, 0, 0x20009, Struct(caps), Marshal.SizeOf<SecurityCapabilities>(), 0, 0));
            var handles = Space(3 * IntPtr.Size);
            Marshal.Copy(new[] { start.input, start.output, start.error }, 0, handles, 3);
            Require(UpdateProcThreadAttribute(start.attributes, 0, 0x20002, handles, 3 * IntPtr.Size, 0, 0));
            job = CreateJobObjectW(0, null);
            Require(job != 0);
            var limits = new Limits { flags = 0x2000 | 8 | 0x200, processes = 12, memory = 2147483648 };
            Require(SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<Limits>()));
            Require(CreateProcessW(exe, command, 0, 0, true, 0x08080404, environment, Work, ref start, out var info));
            try
            {
                Require(AssignProcessToJobObject(job, info.process));
                var child = Process.GetProcessById(info.id);
                _ = child.Handle;
                Require(ResumeThread(info.thread) != uint.MaxValue);
                return child;
            }
            catch { TerminateProcess(info.process, 1); throw; }
            finally { CloseHandle(info.process); CloseHandle(info.thread); }
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(start.attributes);
            foreach (var p in allocated) Marshal.FreeHGlobal(p);
        }
    }

    public void Dispose()
    {
        if (job != 0) { CloseHandle(job); job = 0; }
        foreach (var file in locks) file.Dispose();
        if (sid != 0)
        {
            FreeSid(sid);
            sid = 0;
            DeleteAppContainerProfile(name);
        }
        try { if (Directory.Exists(root)) Directory.Delete(root, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [StructLayout(LayoutKind.Sequential)] private struct SecurityCapabilities { public nint sid, items; public int count, reserved; }
    [StructLayout(LayoutKind.Sequential)] private struct SidAttributes { public nint sid; public int flags; }
    [StructLayout(LayoutKind.Sequential)] private struct Info { public nint process, thread; public int id, tid; }
    [StructLayout(LayoutKind.Sequential)] private struct Startup
    {
        public int size;
        public nint reserved, desktop, title;
        public int x, y, width, height, columns, rows, fill, flags;
        public short show, count;
        public nint data, input, output, error, attributes;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Limits
    {
        public long processTime, jobTime;
        public uint flags;
        public nuint minimum, maximum;
        public uint processes;
        public nuint affinity;
        public uint priority, scheduling;
        public ulong reads, writes, others, readBytes, writeBytes, otherBytes;
        public nuint processMemory, memory, peak, jobPeak;
    }
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int CreateAppContainerProfile(string name, string display, string description, nint cap, int count, out nint sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int DeleteAppContainerProfile(string name);
    [DllImport("advapi32.dll")] private static extern nint FreeSid(nint sid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(nint list, int flags, nint type, nint value, nint size, nint prev, nint count);
    [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool CreateProcessW(string path, StringBuilder command, nint pa, nint ta, bool inherit, int flags, string env, string cwd, ref Startup startup, out Info result);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint CreateJobObjectW(nint attr, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(nint job, int type, ref Limits limits, int size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AssignProcessToJobObject(nint job, nint process);
    [DllImport("kernel32.dll")] private static extern bool TerminateJobObject(nint job, uint exitCode);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(nint process, uint code);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(nint thread);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
}
