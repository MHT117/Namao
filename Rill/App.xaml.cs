using System.IO.Pipes;

namespace Rill;

public partial class App : Application
{
    internal static string DataFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Namao");
    private Mutex? instance;
    private Manager? manager;
    internal static SecurityUpdates Updates { get; } = new(DataFolder);
    private readonly CancellationTokenSource shutdown = new();

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            ReleaseTrust.VerifyLaunch();
            if (e.Args is ["--disconnect-browser"])
            {
                BrowserHost.SetEnabled(false);
                Shutdown();
                return;
            }
            bool tray = e.Args.Contains("--tray");
            var links = e.Args.Where(a => a is not ("--tray" or "--connect-browser" or "--keep-in-tray")).ToArray();
            instance = new Mutex(true, @"Local\" + Protocol.Pipe, out bool first);
            if (!first)
            {
                instance.Dispose();
                instance = null;
                if (!tray || links.Length != 0) await Protocol.SendAsync(new Handoff(links), 5000);
                Shutdown();
                return;
            }
            manager = new Manager(DataFolder);
            if (e.Args.Contains("--keep-in-tray") && !manager.Settings.Tray)
                manager.Configure(manager.Settings with { Tray = true });
            if (e.Args.Contains("--connect-browser")) BrowserHost.SetEnabled(true);
            var window = new MainWindow(manager);
            MainWindow = window;
            if (!tray) window.Show();
            _ = ListenAsync(window, shutdown.Token);
            _ = Task.Run(() => Updates.MonitorAsync(manager, shutdown.Token));
            if (links.Length > 0) window.ShowAdd(links);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Namao could not start", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private async Task ListenAsync(MainWindow window, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var pipe = new NamedPipeServerStream(Protocol.Pipe, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try { await pipe.WaitForConnectionAsync(token).ConfigureAwait(false); }
                catch { pipe.Dispose(); throw; }
                _ = HandleAsync(pipe, window, token);
            }
            catch (OperationCanceledException) { return; }
            catch (IOException) { await Task.Delay(500); }
        }
    }

    private async Task HandleAsync(NamedPipeServerStream pipe, MainWindow window, CancellationToken token)
    {
        using (pipe)
        {
            try
            {
                Reply reply;
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(8));
                    var handoff = await Protocol.ReadAsync<Handoff>(pipe, deadline.Token);
                    var links = handoff.Validate(allowReveal: true);
                    bool isPrivate = handoff.PrivateUrls != null;
                    foreach (var url in links) Files.ParseUrl(url);
                    if (handoff.ListQualities)
                    {
                        var video = await YouTube.InspectAsync(links[0], token, isPrivate);
                        reply = new Reply(true, Choices: video.Choices.Select(q => new QualityItem(q.Format, q.Label)).ToArray(),
                            Title: video.Title);
                    }
                    else reply = await Dispatcher.InvokeAsync(() =>
                    {
                        if (links.Length == 0) { window.Reveal(); return new Reply(true); }
                        return new Reply(window.ShowAdd(links, handoff.Capture, handoff.Video, handoff.Format, isPrivate));
                    });
                }
                catch (Exception ex) { reply = new Reply(false, ex.Message); }
                await Protocol.WriteAsync(pipe, reply, token);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        shutdown.Cancel();
        if (manager != null)
        {
            manager.DisposeAsync().AsTask().GetAwaiter().GetResult();
            try { Updates.InstallOnExit(manager.Settings); }
            catch (Exception) { MessageBox.Show("Update verification failed. The existing version was kept.", "Namao"); }
        }
        instance?.ReleaseMutex();
        instance?.Dispose();
        base.OnExit(e);
    }
}
