using Microsoft.Win32;
using System.Globalization;

namespace Rill;

internal abstract class FormWindow : Window
{
    protected readonly StackPanel Body = new() { Margin = new Thickness(22, 14, 22, 20) };
    private readonly StackPanel actions = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
    protected FormWindow(string title, double width)
    {
        Title = title;
        Width = width;
        Style = (Style)Application.Current.FindResource("BaseWindow");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SizeToContent = SizeToContent.Height;
        MaxHeight = SystemParameters.WorkArea.Height * 0.93;
        ResizeMode = ResizeMode.CanResize;
        MinWidth = 475;
        var content = new DockPanel { Background = (System.Windows.Media.Brush)FindResource("Surface") };
        var footer = new Border { Child = actions, Padding = new Thickness(15, 12, 15, 12),
            BorderThickness = new Thickness(0, 1, 0, 0), BorderBrush = (System.Windows.Media.Brush)FindResource("Line") };
        DockPanel.SetDock(footer, Dock.Bottom);
        content.Children.Add(footer);
        content.Children.Add(new ScrollViewer { Content = Body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = content;
    }
    protected void Label(string title) => Body.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("Field") });
    protected void Hint(string text) => Body.Children.Add(new TextBlock { Text = text, Style = (Style)FindResource("Hint"),
        Margin = new Thickness(0, 5, 0, 5) });
    protected Button ButtonFor(string text, Action action, bool primary = false)
    {
        var button = new Button { Content = text };
        if (primary) button.Style = (Style)FindResource("Primary");
        button.Click += (_, _) =>
        {
            try { action(); }
            catch (Exception e) { MessageBox.Show(this, e.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        return button;
    }
    protected Button ActionButton(string text, Action action, bool primary = false)
    {
        var button = ButtonFor(text, action, primary);
        actions.Children.Add(button);
        return button;
    }
    protected void Cancel(string title = "Cancel") => actions.Children.Add(new Button { Content = title, IsCancel = true });
    protected TextBox Field(string label, string value, bool readOnly = false)
    {
        Label(label);
        var box = new TextBox { Text = value, IsReadOnly = readOnly };
        Body.Children.Add(box);
        return box;
    }
    protected CheckBox Option(string label, bool value)
    {
        var box = new CheckBox { Content = label, IsChecked = value };
        Body.Children.Add(box);
        return box;
    }
    protected TextBox Folder(string value)
    {
        Label("Save to");
        var row = new DockPanel();
        var path = new TextBox { Text = value };
        var browse = ButtonFor("Browse…", () =>
        {
            var dialog = new OpenFolderDialog { Title = "Choose download folder" };
            if (Directory.Exists(path.Text)) dialog.InitialDirectory = path.Text;
            if (dialog.ShowDialog(this) == true) path.Text = dialog.FolderName;
        });
        browse.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        row.Children.Add(path);
        Body.Children.Add(row);
        return path;
    }
}

internal sealed class AddDialog : FormWindow
{
    public static string[] FromFile(string path)
    {
        if (!Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase) || new FileInfo(path).Length > 1048576)
            throw new ArgumentException("Choose a .txt file up to 1 MiB with one link per line.");
        return File.ReadAllLines(path);
    }

    public AddDialog(Manager manager, IEnumerable<string> links, bool capture, bool video = false, string? format = null,
        bool isPrivate = false)
        : base(isPrivate ? "Private downloads" : video ? "Download video" : capture ? "Download with Namao?" : "Add downloads", 605)
    {
        var prefs = manager.Settings;
        if (isPrivate) Hint("Private session · Entries stay visible until you remove them or exit Namao. No saved history or restart recovery. Files stay on disk. YouTube lookups contact YouTube.");
        if (video && format == null) Hint("Namao supports public YouTube videos, direct video files and unencrypted HLS recordings.");
        if (capture) Hint("Your browser download is paused. Add the file here to take over or cancel to keep downloading in the browser. Namao uses the direct link without browser cookies.");
        Label(video ? "Video source" : "HTTP or HTTPS links  ·  one per line");
        var urls = new TextBox { Text = string.Join(Environment.NewLine, links), AcceptsReturn = true, Height = capture || video ? 68 : 116,
            VerticalContentAlignment = VerticalAlignment.Top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            TextWrapping = TextWrapping.Wrap, IsReadOnly = capture };
        Body.Children.Add(urls);
        if (!capture && !video)
        {
            var import = ButtonFor("Import .txt…", () =>
            {
                var file = new OpenFileDialog { Filter = "Link list (*.txt)|*.txt" };
                if (file.ShowDialog(this) == true)
                    urls.Text = string.Join(Environment.NewLine, new[] { urls.Text.Trim() }.Concat(FromFile(file.FileName))).Trim();
            });
            import.HorizontalAlignment = HorizontalAlignment.Left;
            import.Margin = new Thickness(0, 7, 0, 0);
            Body.Children.Add(import);
        }
        var media = new StackPanel { Visibility = Visibility.Collapsed };
        Body.Children.Add(media);
        var summary = new TextBlock { Style = (Style)FindResource("Field"), TextWrapping = TextWrapping.Wrap };
        var quality = new ComboBox { MinHeight = 34, Padding = new Thickness(8, 6, 8, 6), ToolTip = "Video quality with audio" };
        var retry = new Button { Content = "Retry lookup" };
        retry.HorizontalAlignment = HorizontalAlignment.Left;
        media.Children.Add(summary);
        media.Children.Add(quality);
        media.Children.Add(retry);
        var destination = Folder(prefs.Directory);
        var categorize = Option("Create subfolders by file type", prefs.Categorize);
        var name = Field("File name  ·  optional for a single link", "");
        var sha = Field("Expected SHA-256  ·  optional for a single link", "");
        var when = isPrivate ? null : Field("Start at local time  ·  optional, use yyyy-MM-dd HH:mm", "");
        if (manager.Stopped) Hint("The queue is stopped. Use Start queue when ready.");
        else if (prefs.Schedule) Hint($"The daily download window is {prefs.From:HH\\:mm} to {prefs.Until:HH\\:mm}.");
        string[] Lines() => urls.Text.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal).ToArray();
        VideoInfo? info = null;
        CancellationTokenSource? lookup = null;
        void Submit(bool pause)
        {
            var lines = Lines();
            if (lines.Length is 0 or > 1000) throw new ArgumentException("Enter between 1 and 1,000 unique links.");
            DateTimeOffset? start = null;
            if (when != null && when.Text.Trim().Length > 0)
            {
                if (!DateTime.TryParseExact(when.Text.Trim(), "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal, out var value) || value <= DateTime.Now || TimeZoneInfo.Local.IsInvalidTime(value))
                    throw new ArgumentException("Choose a future local date and time in the format yyyy-MM-dd HH:mm.");
                start = value;
            }
            var selected = quality.SelectedItem as VideoQuality;
            string? chosenName = name.IsEnabled ? name.Text.Trim() : null;
            if (media.IsVisible)
            {
                if (info == null || selected == null || lines.Length != 1 || info.Url != YouTube.Canonical(lines[0]))
                    throw new ArgumentException("Choose an available YouTube quality first.");
                lines[0] = info.Url;
                if (string.IsNullOrWhiteSpace(chosenName))
                    chosenName = Files.CleanName(info.Title.Replace('/', '-').Replace('\\', '-') + $" [{selected.Resolution}p].{selected.Extension}");
                else if (!chosenName.EndsWith("." + selected.Extension, StringComparison.OrdinalIgnoreCase))
                    chosenName += "." + selected.Extension;
            }
            var known = manager.Snapshot().Where(d => d.Private == isPrivate).Select(d => d.Url).ToHashSet();
            if (lines.Any(line => known.Contains(Files.ParseUrl(line).AbsoluteUri)) &&
                MessageBox.Show(this, "One or more links are already in the list. Add another copy?", Title,
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            manager.Add(lines.Select(url => new Request(url, destination.Text.Trim(),
                chosenName, sha.IsEnabled ? sha.Text.Trim() : null,
                start, pause, categorize.IsChecked == true, video || selected != null, selected, isPrivate)));
            DialogResult = true;
        }
        Cancel(capture ? "Keep in browser" : "Cancel");
        var paused = ActionButton("Add paused", () => Submit(true));
        var add = ActionButton("Add to queue", () => Submit(false), true);
        async void Update()
        {
            lookup?.Cancel();
            var lines = Lines();
            info = null;
            quality.ItemsSource = null;
            name.IsEnabled = sha.IsEnabled = lines.Length <= 1;
            bool youtube = lines.Any(l => Uri.TryCreate(l, UriKind.Absolute, out var u) && YouTube.IsSite(u));
            media.Visibility = youtube ? Visibility.Visible : Visibility.Collapsed;
            paused.IsEnabled = add.IsEnabled = !youtube;
            if (!youtube) return;
            retry.Visibility = quality.Visibility = Visibility.Collapsed;
            if (lines.Length != 1) { summary.Text = "Add YouTube videos individually to choose their quality."; return; }
            if (YouTube.Canonical(lines[0]) == null) { summary.Text = "Paste the complete link to a YouTube video or Short."; return; }
            summary.Text = "Looking up available YouTube qualities…";
            var current = lookup = new CancellationTokenSource();
            try
            {
                await Task.Delay(350, current.Token);
                var result = await YouTube.InspectAsync(lines[0], current.Token, isPrivate);
                if (current.IsCancellationRequested) return;
                info = result;
                summary.Text = result.Title + "\nVideo quality with audio";
                quality.ItemsSource = result.Choices;
                quality.Visibility = Visibility.Visible;
                quality.SelectedItem = format == null ? result.Choices.FirstOrDefault(q => q.Resolution <= 1080) ?? result.Choices[0]
                    : result.Choices.FirstOrDefault(q => q.Format == format);
                if (quality.SelectedItem == null) summary.Text = "That quality is no longer available. Choose another one.";
                paused.IsEnabled = add.IsEnabled = quality.SelectedItem != null;
            }
            catch (OperationCanceledException) when (current.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (current.IsCancellationRequested) return;
                summary.Text = ex.Message;
                retry.Visibility = Visibility.Visible;
            }
            finally
            {
                if (lookup == current) lookup = null;
                current.Dispose();
            }
        }
        quality.SelectionChanged += (_, _) => paused.IsEnabled = add.IsEnabled = quality.SelectedItem != null;
        retry.Click += (_, _) => Update();
        urls.TextChanged += (_, _) => { format = null; Update(); };
        Closed += (_, _) => lookup?.Cancel();
        Loaded += (_, _) => { urls.Focus(); urls.SelectAll(); Update(); };
    }
}

internal sealed class ZenSetupDialog : FormWindow
{
    public ZenSetupDialog() : base("Set up Zen", 565)
    {
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Hint("Zen removes unsigned temporary add-ons when it exits. Repeat these steps after a restart. Keep signature checks enabled.");
        const string address = "about:debugging#/runtime/this-firefox";
        string manifest = Path.Combine(AppContext.BaseDirectory, "zen", "manifest.json");
        Field("1   Open this address in Zen", address, true);
        Field("2   Choose Load Temporary Add-on and open this file", manifest, true).TextWrapping = TextWrapping.Wrap;
        Label("3   Optional private windows");
        Hint("Open about:addons → Extensions → Namao Download Manager. Under Run in Private Windows, choose Allow. Keep all-websites access off.");
        Hint("You can also use Add private links from the tray without loading any extension.");
        var status = new TextBlock { Style = (Style)FindResource("Hint") };
        Body.Children.Add(status);
        void Copy(string text, string message)
        {
            Clipboard.SetText(text);
            status.Text = message;
        }
        ActionButton("Copy address", () => Copy(address, "Address copied. Paste it into the Zen address bar."));
        ActionButton("Copy file path", () => Copy(manifest, "Path copied. Paste it into the file picker."));
        Cancel("Close");
    }
}

internal sealed class SettingsDialog : FormWindow
{
    public SettingsDialog(Manager manager) : base("Settings", 584)
    {
        var p = manager.Settings;
        var path = Folder(p.Directory);
        var categorize = Option("Sort new downloads into file-type folders", p.Categorize);
        Label("Transfers");
        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
        Body.Children.Add(grid);
        TextBox AddSetting(string title, object value)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 5, 12, 4) };
            panel.Children.Add(new TextBlock { Text = title, Margin = new Thickness(0, 0, 0, 4) });
            var box = new TextBox { Text = value.ToString() };
            panel.Children.Add(box);
            grid.Children.Add(panel);
            return box;
        }
        var slots = AddSetting("Simultaneous files  (1–20)", p.Concurrent);
        var connections = AddSetting("Connections per file  (1–32)", p.Connections);
        var retries = AddSetting("Automatic retries  (0–20)", p.Retries);
        var limit = AddSetting("Limit in KiB/s  (0 = unlimited)", p.LimitKiB);
        Hint("Direct downloads share the speed limit. YouTube applies it per video at startup. New retry and connection settings apply on the next start.");
        var schedule = Option("Only download during a daily window, in local time", p.Schedule);
        var times = new StackPanel { Orientation = Orientation.Horizontal };
        var from = new TextBox { Width = 96, Text = p.From.ToString("HH:mm", CultureInfo.InvariantCulture) };
        var until = new TextBox { Width = 96, Text = p.Until.ToString("HH:mm", CultureInfo.InvariantCulture) };
        times.Children.Add(from);
        times.Children.Add(new TextBlock { Text = "  to  ", VerticalAlignment = VerticalAlignment.Center });
        times.Children.Add(until);
        Body.Children.Add(times);
        Hint("Use 24-hour time. Overnight windows work too. Keep Namao running for scheduled downloads.");
        bool originalStartup = SignIn.Enabled;
        var startup = Option("Start Namao in the tray when I sign in to Windows", originalStartup);
        var tray = Option("Keep downloading in the system tray when I close the window", p.Tray);
        var notify = Option("Notify me when a download finishes in the background", p.Notify);
        Label("Security");
        Hint("Microsoft Defender must clear each desktop download before it can be saved. Media helpers run in Windows AppContainer.");
        var updates = Option("Check for signed updates every 12 hours and install on exit", p.AutoUpdate);
        var feed = Field("HTTPS release folder  ·  leave blank for local updates", p.UpdateSource);
        Hint("Local releases go in %LOCALAPPDATA%\\Namao\\Updates. Saving checks the source. " + SecurityUpdates.Status);
        Label("Browser connection");
        Hint("Connect the local app, then load the extension in Chrome or Zen. YouTube is automatic. On another HTTPS site, click Namao and choose Always show here.");
        var browser = new StackPanel { Orientation = Orientation.Horizontal };
        var toggle = ButtonFor(BrowserHost.ButtonText, () => { });
        toggle.Click += (_, _) =>
        {
            try
            {
                BrowserHost.SetEnabled(BrowserHost.OwnedCount == 0);
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Title); }
            finally { toggle.Content = BrowserHost.ButtonText; }
        };
        browser.Children.Add(toggle);
        browser.Children.Add(ButtonFor("Chrome folder", () => BrowserHost.OpenFolder("browser")));
        browser.Children.Add(ButtonFor("Zen folder", () => BrowserHost.OpenFolder("zen")));
        Body.Children.Add(browser);
        Hint("After a Zen restart, load zen\\manifest.json again at about:debugging#/runtime/this-firefox. For private links without an extension, press Ctrl+Shift+N in Namao.");
        Cancel();
        ActionButton("Save settings", () =>
        {
            if (!TimeOnly.TryParseExact(from.Text.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t1) ||
                !TimeOnly.TryParseExact(until.Text.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t2))
                throw new ArgumentException("Use HH:mm for both times.");
            var next = p with
            {
                Directory = path.Text.Trim(), Concurrent = int.Parse(slots.Text), Connections = int.Parse(connections.Text),
                Retries = int.Parse(retries.Text), LimitKiB = int.Parse(limit.Text), Categorize = categorize.IsChecked == true,
                Tray = tray.IsChecked == true, Notify = notify.IsChecked == true,
                AutoUpdate = updates.IsChecked == true, UpdateSource = feed.Text.Trim(),
                Schedule = schedule.IsChecked == true, From = t1, Until = t2
            };
            next.Validate();
            bool start = startup.IsChecked == true;
            if (start != originalStartup) SignIn.Set(start);
            try
            {
                manager.Configure(next);
                _ = App.Updates.CheckAsync(next, CancellationToken.None);
            }
            catch
            {
                if (start != originalStartup) SignIn.Set(originalStartup);
                throw;
            }
            DialogResult = true;
        }, true);
    }
}

internal sealed class DetailsDialog : FormWindow
{
    public DetailsDialog(Manager manager, Download d) : base("Download details", 607)
    {
        Label(d.Name);
        Hint($"{d.State}    ·    {Row.Bytes(d.Done)} of {Row.Bytes(d.Size)}    ·    Added {d.Added:g}");
        if (d.Finished.HasValue) Hint($"Finished {d.Finished:g}");
        if (d.Private) Hint("Private session · This entry disappears when you exit Namao. Saved files remain.");
        if (d.State != Phase.Completed) Hint(Row.Info(d));
        Field("Destination", d.Path, true);
        if (d.Quality != null) Hint($"YouTube · {d.Quality.Label} · Includes audio");
        var canEdit = d.Quality == null && d.State is Phase.Failed or Phase.Paused;
        var url = Field("Source link", d.Url, !canEdit);
        url.TextWrapping = TextWrapping.Wrap;
        url.MaxHeight = 110;
        url.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        if (canEdit) Hint("Replacing the link starts this file over when you resume.");
        if (d.Active && d.Quality == null) Hint("Pause to replace an expired link. " + (d.Resumable ? "The server supports resume." : ""));
        if (d.ExpectedHash != null) Field("Expected SHA-256", d.ExpectedHash, true);
        if (d.Hash != null) Field("Calculated SHA-256", d.Hash, true);
        Cancel("Close");
        if (canEdit) ActionButton("Save link", () => { manager.ChangeUrl(d.Id, url.Text); DialogResult = true; }, true);
    }
}
