using Rill.Core;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Rill.DesktopTests;

internal static class Program
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
        Console.WriteLine("PASS  " + message);
    }

    [STAThread]
    public static void Main(string[] args)
    {
        string folder = Path.Combine(Path.GetTempPath(), $"RillUI-{Guid.NewGuid():N}");
        string? screenshots = args.FirstOrDefault();
        if (args.Length >= 2) TestBridge(Path.GetFullPath(args[1])).GetAwaiter().GetResult();
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        application.Resources = new ResourceDictionary { Source = new Uri("/Namao;component/Theme.xaml", UriKind.Relative) };
        var q = new Manager(folder);
        try
        {
            using (var wire = new MemoryStream())
            {
                Protocol.WriteAsync(wire, new { privateUrls = new[] { "https://example.org/session" }, video = true })
                    .GetAwaiter().GetResult();
                wire.Position = 0;
                var handoff = Protocol.ReadAsync<Handoff>(wire).GetAwaiter().GetResult();
                Check(handoff.Urls == null && handoff.Validate().Single() == "https://example.org/session",
                    "private handoff omits the legacy URL field");
                bool rejected = false;
                try { (handoff with { Urls = ["https://example.org/ordinary"] }).Validate(); }
                catch (ArgumentException) { rejected = true; }
                Check(rejected, "mixed public and private messages rejected");
                string[] link = ["https://www.youtube.com/watch?v=aqz-KE-bpKQ"];
                foreach (var invalid in new Handoff[] {
                    new([null!]), new(link, Capture: true, Video: true), new(link, ListQualities: true),
                    new(link, Video: true, ListQualities: true, Format: "137+140"),
                    new(link, Video: true, Format: "invalid"), new(["https://example.org/"], Video: true, Format: "137")
                })
                {
                    rejected = false;
                    try { invalid.Validate(); } catch (ArgumentException) { rejected = true; }
                    Check(rejected, "invalid native message refused");
                }
                Check(new Handoff(link, Capture: true).Validate().Length == 1 &&
                    new Handoff(null, Video: true, PrivateUrls: link, Format: "137+140").Validate().Length == 1,
                    "legacy capture and private format request remain valid");
            }
            var states = new[] { BrowserHost.Identify("A", "A", "local", "local"),
                BrowserHost.Identify("B", "A", "local", "local"), BrowserHost.Identify("A", "A", "other", "local"),
                BrowserHost.Identify(null, "A", "local", "local") };
            Check(states is [BrowserHost.Registration.Owned, BrowserHost.Registration.Conflict,
                BrowserHost.Registration.Conflict, BrowserHost.Registration.Empty],
                "browser host ownership separates partial, foreign and unregistered entries");
            string manifests = Directory.CreateDirectory(Path.Combine(folder, "manifests")).FullName;
            var keys = new Dictionary<string, string>();
            void Register(string key, string? path)
            {
                if (path == null) keys.Remove(key);
                else keys.Add(key, path);
            }
            bool failedEnable = false;
            try
            {
                BrowserHost.Apply(true, manifests, "local", k => keys.GetValueOrDefault(k), (k, f) =>
                {
                    if (f != null && keys.Count == 2) throw new IOException("Fixture registration failure");
                    Register(k, f);
                });
            }
            catch (IOException) { failedEnable = true; }
            Check(failedEnable && keys.Count == 0 && !Directory.EnumerateFiles(manifests).Any(),
                "failed browser registration rolls back values and both newly created manifests");
            BrowserHost.Apply(true, manifests, "other", k => keys.GetValueOrDefault(k), Register);
            keys.Remove(keys.Keys.First());
            BrowserHost.Apply(false, manifests, "local", k => keys.GetValueOrDefault(k), Register);
            Check(keys.Count == 2 && Directory.GetFiles(manifests).Length == 2, "foreign connections preserved");
            BrowserHost.Apply(false, manifests, "other", k => keys.GetValueOrDefault(k), Register);
            Check(keys.Count == 0 && !Directory.EnumerateFiles(manifests).Any(), "partial connection can be removed");
            Check(SignIn.CommandFor(@"C:\Apps With Spaces\Namao") == "\"C:\\Apps With Spaces\\Namao\\Namao.exe\" --tray",
                "sign-in launches a quoted executable silently in the tray");
            q.SetStopped(true);
            q.Configure(q.Settings with { Directory = folder, Notify = false, Schedule = true,
                From = new TimeOnly(0, 0), Until = new TimeOnly(1, 0) });
            var window = new MainWindow(q);
            Prepare(window);
            window.Show();
            window.UpdateLayout();
            Check(window.Empty.IsVisible && window.Queue.Content.ToString() == "Start queue", "empty window and queue control");
            Capture(window, "empty");
            var dialog = new AddDialog(q, ["https://example.org/sample.iso", "https://example.org/archive.zip"], false);
            Prepare(dialog);
            dialog.Loaded += (_, _) =>
            {
                dialog.UpdateLayout();
                Capture(dialog, "add");
                var button = Children<Button>(dialog).Single(b => b.Content?.ToString() == "Add to queue");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            };
            Check(dialog.ShowDialog() == true && q.Snapshot().Length == 2, "submit two links through the add dialog");
            window.Search.Text = "archive";
            Check(window.Table.Items.Count == 1, "live search");
            window.Search.Clear();
            window.Table.SelectedIndex = 0;
            window.Pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(q.Snapshot()[0].State == Phase.Paused && window.Resume.IsEnabled, "pause selection");
            window.States.SelectedIndex = 3;
            Check(window.Table.Items.Count == 1, "paused filter");
            window.States.SelectedIndex = 0;
            window.UpdateLayout();
            Capture(window, "queue");
            Show(new SettingsDialog(q), "settings");
            Show(new ZenSetupDialog(), "zen-setup");
            Show(new DetailsDialog(q, q.Snapshot()[0]), "details");
            Show(new AddDialog(q, ["https://example.org/direct.zip"], true), "capture");
            var movie = new AddDialog(q, ["https://example.org/movie.m3u8"], false, true);
            Prepare(movie);
            movie.Loaded += (_, _) =>
            {
                movie.UpdateLayout();
                Capture(movie, "video");
                Children<Button>(movie).Single(b => b.Content?.ToString() == "Add paused")
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            };
            Check(movie.ShowDialog() == true && q.Snapshot().Last() is { Video: true, State: Phase.Paused },
                "video dialog preserves media mode in the queue");
            var session = new AddDialog(q, ["https://example.org/session.mp4"], false, true, isPrivate: true);
            Prepare(session);
            session.Loaded += (_, _) =>
            {
                session.UpdateLayout();
                Capture(session, "private");
                Children<Button>(session).Single(b => b.Content?.ToString() == "Add paused")
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            };
            Check(session.ShowDialog() == true && q.Snapshot().Last() is { Private: true, Video: true } &&
                new Row(q.Snapshot().Last()).Host == "Private session", "private dialog retains privacy and masks the host");
            if (args.Contains("--youtube"))
            {
                var youtube = new AddDialog(q, ["https://youtu.be/aqz-KE-bpKQ"], false, true, "160+140");
                Prepare(youtube);
                var deadline = DateTime.UtcNow.AddSeconds(70);
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
                timer.Tick += (_, _) =>
                {
                    var combo = Children<ComboBox>(youtube).SingleOrDefault();
                    if (combo?.SelectedItem is VideoQuality selected)
                    {
                        timer.Stop();
                        Capture(youtube, "youtube");
                        Check(selected.Format == "160+140" && combo.Items.Count > 1, "dialog selects requested YouTube quality");
                        Children<Button>(youtube).Single(b => b.Content?.ToString() == "Add paused")
                            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    else if (DateTime.UtcNow > deadline)
                    {
                        timer.Stop();
                        Capture(youtube, "youtube-error");
                        youtube.Close();
                    }
                };
                timer.Start();
                Check(youtube.ShowDialog() == true && q.Snapshot().Last().Quality?.Format == "160+140",
                    "YouTube quality survives submission");
            }
            window.Queue.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(!q.Stopped, "queue starts");
            window.Close();
            Console.WriteLine("Desktop smoke test passed.");
        }
        finally
        {
            q.DisposeAsync().AsTask().GetAwaiter().GetResult();
            application.Shutdown();
            if (Path.GetDirectoryName(folder) == Path.TrimEndingDirectorySeparator(Path.GetTempPath())
                && Path.GetFileName(folder).StartsWith("RillUI-")) Directory.Delete(folder, true);
        }

        void Prepare(Window w)
        {
            w.WindowStartupLocation = WindowStartupLocation.Manual;
            w.ShowInTaskbar = false;
            w.ShowActivated = false;
            w.Left = -16000;
            w.Top = -16000;
        }

        void Show(Window w, string name)
        {
            Prepare(w);
            w.Show();
            w.UpdateLayout();
            Capture(w, name);
            Check(w.ActualWidth > 200 && w.ActualHeight > 140, name + " dialog renders");
            w.Close();
        }

        void Capture(Window w, string name)
        {
            if (screenshots == null) return;
            Directory.CreateDirectory(screenshots);
            var content = (FrameworkElement)w.Content;
            var bmp = new RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(content);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bmp));
            using var file = File.Create(Path.Combine(screenshots, name + ".png"));
            png.Save(file);
        }
    }

    private static IEnumerable<T> Children<T>(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var item in Children<T>(child)) yield return item;
        }
    }

    private static async Task TestBridge(string path)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var pipe = new NamedPipeServerStream(Protocol.Pipe, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        using var proc = Process.Start(new ProcessStartInfo(path)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true
        })!;
        var message = new Handoff(["https://example.org/test.mp4"], Video: true);
        await Protocol.WriteAsync(proc.StandardInput.BaseStream, message);
        await pipe.WaitForConnectionAsync(deadline.Token);
        var incoming = await Protocol.ReadAsync<Handoff>(pipe, deadline.Token);
        Check(incoming.Video && !incoming.Capture && incoming.Validate().SequenceEqual(message.Validate()), "native bridge delivers video request");
        await Protocol.WriteAsync(pipe, new Reply(true), deadline.Token);
        Check((await Protocol.ReadAsync<Reply>(proc.StandardOutput.BaseStream, deadline.Token)).Accepted, "native bridge response");
        await proc.WaitForExitAsync(deadline.Token);
    }
}
