using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Threading;

namespace Rill;

internal sealed class Row(Download download) : INotifyPropertyChanged
{
    public Download Data { get; private set; } = download;
    public Guid Id => Data.Id;
    public string Name => Data.Name;
    public string Host => Data.Private ? "Private session" : new Uri(Data.Url).Host;
    public string Size => Bytes(Data.Size);
    public string Speed => Data.Speed > 0 ? Bytes(Data.Speed) + "/s" : "—";
    public string Remaining
    {
        get
        {
            if (Data.Size <= 0 || Data.Speed < 1) return "—";
            double seconds = Math.Max(0, (Data.Size - Data.Done) / Data.Speed);
            return seconds switch
            {
                >= 86400 => $"{seconds / 86400:F1} d",
                >= 3600 => $"{(int)seconds / 3600}h {(int)seconds / 60 % 60}m",
                >= 60 => $"{(int)seconds / 60}m {(int)seconds % 60}s",
                _ => $"{Math.Ceiling(seconds)}s"
            };
        }
    }
    public string Status => Data.State == Phase.Queued && Data.StartAt > DateTimeOffset.Now ? "Scheduled" : Data.State.ToString();
    public string Color => Data.State switch
    {
        Phase.Completed => "#65F3B3",
        Phase.Failed => "#FF8B91",
        Phase.Paused or Phase.Retrying => "#FFC67F",
        Phase.Queued => "#99B3AC",
        _ => "#5BDBFB"
    };
    public double Percent => Data.Percent;
    public string Amount => Data.Size <= 0 && Data.State != Phase.Completed ? Bytes(Data.Done) : $"{Percent:0.#}%";
    public bool Indeterminate => Data.Active && Data.Size < 0;
    public string Hint => $"{Name}\n{Info(Data)}";
    public static string Info(Download d) => d.StartAt > DateTimeOffset.Now && d.State == Phase.Queued
        ? $"Scheduled for {d.StartAt:g}" : d.Message.Length > 0 ? d.Message :
        d.State == Phase.Completed ? d.Path : $"{Bytes(d.Done)} of {Bytes(d.Size)}   ·   {d.Connections} active connections";
    public static string Bytes(double n)
    {
        if (n < 0) return "—";
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];
        int i = 0;
        while (n >= 1024 && i < units.Length - 1) { n /= 1024; i++; }
        return $"{n:0.#} {units[i]}";
    }

    public void Update(Download d)
    {
        if (Data == d) return;
        Data = d;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class MainWindow : Window
{
    private readonly Manager manager;
    private readonly ObservableCollection<Row> rows = [];
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly Forms.NotifyIcon tray;
    private readonly System.Collections.Generic.Queue<double> samples = new(Enumerable.Repeat(0d, 32));
    private HashSet<Guid> completed = [];
    private bool filtering, exiting, modal;
    private Download[] Selected => Table.SelectedItems.Cast<Row>().Select(r => r.Data).ToArray();
    private Guid[] Ids => Selected.Select(d => d.Id).ToArray();

    public MainWindow(Manager manager)
    {
        this.manager = manager;
        InitializeComponent();
        Table.ItemsSource = rows;
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Show Namao", null, (_, _) => Reveal());
        menu.Items.Add("Add links", null, (_, _) => { Reveal(); if (!modal) ShowAdd([]); });
        menu.Items.Add("Add private links…", null, (_, _) => ShowAdd([], isPrivate: true));
        menu.Items.Add("Set up Zen…", null, (_, _) =>
        {
            if (modal || exiting) return;
            modal = true;
            try { new ZenSetupDialog().ShowDialog(); }
            finally { modal = false; }
        });
        menu.Items.Add("Exit", null, (_, _) => { if (!modal) { exiting = true; Close(); } });
        tray = new Forms.NotifyIcon
        {
            Text = "Namao Download Manager", ContextMenuStrip = menu,
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? System.Drawing.SystemIcons.Application
        };
        tray.Visible = true;
        tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) Reveal(); };
        tray.BalloonTipClicked += (_, _) => Reveal();
        completed = manager.Snapshot().Where(d => d.State == Phase.Completed).Select(d => d.Id).ToHashSet();
        States.SelectedIndex = 0;
        timer.Tick += (_, _) => Refresh();
        timer.Start();
        Refresh();
    }

    private void Refresh()
    {
        if (States.SelectedItem == null && Types.SelectedItem == null) return;
        var jobs = manager.Snapshot();
        var prefs = manager.Settings;
        var type = (Types.SelectedItem as ListBoxItem)?.Content as string;
        var filter = (States.SelectedItem as ListBoxItem)?.Content as string;
        string query = Search.Text.Trim();
        bool Matches(Download d) =>
            (query == "" || d.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                d.Url.Contains(query, StringComparison.OrdinalIgnoreCase)) &&
            (type != null ? d.Category == type : States.SelectedIndex switch
            {
                0 => true, 1 => d.Active, 2 => d.State == Phase.Queued,
                3 => d.State == Phase.Paused, 4 => d.State == Phase.Completed, 5 => d.State == Phase.Failed, _ => false
            });
        var matches = jobs.Where(Matches).ToArray();
        var keep = matches.Select(d => d.Id).ToHashSet();
        for (var i = rows.Count - 1; i >= 0; i--) if (!keep.Contains(rows[i].Id)) rows.RemoveAt(i);
        for (int i = 0; i < matches.Length; i++)
        {
            var d = matches[i];
            if (i >= rows.Count || rows[i].Id != d.Id)
            {
                var found = rows.FirstOrDefault(r => r.Id == d.Id);
                if (found == null) rows.Insert(i, new Row(d));
                else rows.Move(rows.IndexOf(found), i);
            }
            rows[i].Update(d);
        }
        Heading.Text = type ?? filter;
        Count.Text = rows.Count.ToString();
        Rain.Animate = prefs.Rain;
        Motion.Text = prefs.Rain ? "ON" : "OFF";
        Table.Visibility = rows.Count == 0 ? Visibility.Hidden : Visibility.Visible;
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = jobs.Length == 0 ? "No downloads yet" : "No matching downloads";
        EmptyHint.Text = jobs.Length == 0 ? "Add links, paste with Ctrl+V, or drop a link or text file here." : "Try another filter or search.";
        Queue.Content = manager.Stopped ? "Start queue" : "Stop queue";
        var nowComplete = jobs.Where(d => d.State == Phase.Completed).ToArray();
        var fresh = nowComplete.Where(d => !d.Private && !completed.Contains(d.Id)).ToArray();
        completed = nowComplete.Select(d => d.Id).ToHashSet();
        if (prefs.Notify && fresh.Length > 0 && !IsActive)
        {
            tray.Visible = true;
            tray.ShowBalloonTip(4000, "Download complete", fresh.Length == 1 ? "One file saved" : $"{fresh.Length} files saved", Forms.ToolTipIcon.Info);
        }
        Clear.IsEnabled = completed.Count > 0;
        var queue = manager.Stopped ? "Queue stopped" :
            !prefs.Allows(TimeOnly.FromDateTime(DateTime.Now)) ? $"Waiting until {prefs.From:HH\\:mm}" :
            $"{jobs.Count(d => d.Active)} active";
        Status.Text = manager.Error ?? $"{queue}     ·     {jobs.Count(d => d.State == Phase.Queued)} queued     ·     {completed.Count} completed" +
            (jobs.Any(d => d.State == Phase.Failed) ? $"     ·     {jobs.Count(d => d.State == Phase.Failed)} failed" : "");
        Clear.Visibility = completed.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        double rate = jobs.Sum(d => d.Speed);
        Rate.Text = Row.Bytes(rate) + "/s";
        Rate.ToolTip = prefs.LimitKiB > 0 ? $"Limit {Row.Bytes(prefs.LimitKiB * 1024d)}/s" : null;
        samples.Dequeue();
        samples.Enqueue(rate);
        double peak = Math.Max(1, samples.Max());
        Trace.Points = new System.Windows.Media.PointCollection(samples.Select((s,i) => new System.Windows.Point(i * 4, 30 - 28 * s / peak)));
        Buttons();
    }

    private void Buttons()
    {
        var items = Selected;
        SelectionTools.Visibility = items.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Resume.IsEnabled = items.Any(d => d.State is Phase.Paused or Phase.Failed || d.StartAt > DateTimeOffset.Now);
        Pause.IsEnabled = items.Any(d => d.Active || d.State == Phase.Queued);
        First.IsEnabled = items.Any(d => d.State != Phase.Completed);
        Remove.IsEnabled = items.Length > 0;
        Details.IsEnabled = Folder.IsEnabled = items.Length == 1;
        SelectedInfo.Text = items.Length switch { 0 => "", 1 => Row.Info(items[0]), _ => $"{items.Length} selected" };
        SelectedInfo.ToolTip = SelectedInfo.Text;
    }

    private void FilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (filtering || !IsInitialized) return;
        filtering = true;
        (sender == States ? Types : States).SelectedIndex = -1;
        filtering = false;
        Refresh();
    }

    private void SearchChanged(object sender, TextChangedEventArgs e) { if (IsInitialized) Refresh(); }
    private void SelectionChanged(object sender, SelectionChangedEventArgs e) { if (IsInitialized) Buttons(); }
    private void PauseClick(object sender, RoutedEventArgs e) { manager.Pause(Ids); Refresh(); }
    private void ResumeClick(object sender, RoutedEventArgs e) { manager.Resume(Ids); Refresh(); }
    private void FirstClick(object sender, RoutedEventArgs e) { manager.Prioritize(Ids); Refresh(); }
    private void QueueClick(object sender, RoutedEventArgs e) { manager.SetStopped(!manager.Stopped); Refresh(); }
    private void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseClick(object sender, RoutedEventArgs e) => Close();
    private void RainClick(object sender, RoutedEventArgs e)
    {
        try { manager.Configure(manager.Settings with { Rain = !manager.Settings.Rain }); }
        catch (Exception ex) { Warn(ex.Message); }
        Refresh();
    }
    private void AddClick(object sender, RoutedEventArgs e) => ShowAdd([]);
    private void AgainClick(object sender, RoutedEventArgs e)
    {
        var selected = Selected;
        if (selected.Length > 0) ShowAdd(selected.Select(d => d.Url), video: selected.All(d => d.Video),
            isPrivate: selected.Any(d => d.Private));
    }
    private void RowDoubleClick(object sender, MouseButtonEventArgs e) => DetailsClick(sender, e);
    private void DetailsClick(object sender, RoutedEventArgs e)
    {
        if (Selected is [var d]) Dialog(new DetailsDialog(manager, d));
    }
    private void SettingsClick(object sender, RoutedEventArgs e) => Dialog(new SettingsDialog(manager));
    private void CopyClick(object sender, RoutedEventArgs e)
    {
        try { if (Selected.Length > 0) Clipboard.SetText(string.Join(Environment.NewLine, Selected.Select(d => d.Url))); }
        catch (Exception ex) { Warn(ex.Message); }
    }
    private void FolderClick(object sender, RoutedEventArgs e)
    {
        if (Selected is not [var d]) return;
        try
        {
            if (!Directory.Exists(d.Folder)) { Warn("This download folder does not exist yet."); return; }
            var arg = d.State == Phase.Completed && File.Exists(d.Path) ? $"/select,\"{d.Path}\"" : $"\"{d.Folder}\"";
            Process.Start("explorer.exe", arg);
        }
        catch (Exception ex) { Warn(ex.Message); }
    }
    private async void RemoveClick(object sender, RoutedEventArgs e) => await RemoveItems(Selected);
    private async void ClearClick(object sender, RoutedEventArgs e) =>
        await RemoveItems(manager.Snapshot().Where(d => d.State == Phase.Completed).ToArray());
    private async Task RemoveItems(Download[] items)
    {
        if (items.Length == 0) return;
        var msg = $"Remove {items.Length} item(s) from the list? Completed files will be kept.";
        if (items.Any(d => d.State != Phase.Completed)) msg += "\nIncomplete file data will be deleted.";
        if (MessageBox.Show(this, msg, "Remove downloads", MessageBoxButton.OKCancel, MessageBoxImage.Question)
            != MessageBoxResult.OK) return;
        try { await manager.RemoveAsync(items.Select(d => d.Id)); Refresh(); }
        catch (Exception ex) { Warn(ex.Message); }
    }
    private void Warn(string text) => MessageBox.Show(this, text, "Namao", MessageBoxButton.OK, MessageBoxImage.Warning);

    private bool Dialog(Window dialog)
    {
        if (modal) return false;
        modal = true;
        try { dialog.Owner = this; return dialog.ShowDialog() == true; }
        finally { modal = false; Refresh(); }
    }

    public bool ShowAdd(IEnumerable<string> links, bool capture = false, bool video = false, string? format = null,
        bool isPrivate = false)
    {
        if (modal || exiting) return false;
        Reveal();
        if (!Dialog(new AddDialog(manager, links, capture, video, format, isPrivate))) return false;
        States.SelectedIndex = 0;
        Search.Clear();
        Refresh();
        if (rows.Count > 0) Table.ScrollIntoView(rows[^1]);
        return true;
    }

    private static string[] ClipboardLinks()
    {
        try
        {
            var text = Clipboard.GetText().Trim();
            if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return [text];
        }
        catch (System.Runtime.InteropServices.ExternalException) { }
        return [];
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        try
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
                ShowAdd(paths.SelectMany(AddDialog.FromFile).ToList());
            else if (e.Data.GetData(DataFormats.UnicodeText) is string text) ShowAdd([text]);
        }
        catch (Exception ex) { Warn(ex.Message); }
    }

    private void Shortcut(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F) { Search.Focus(); Search.SelectAll(); }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.N) AddClick(sender, e);
        else if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.N)
            ShowAdd([], isPrivate: true);
        else if (Search.IsKeyboardFocusWithin) return;
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.V) ShowAdd(ClipboardLinks());
        else if (e.Key == Key.Delete) RemoveClick(sender, e);
        else if (e.Key == Key.Enter && Table.IsKeyboardFocusWithin) DetailsClick(sender, e);
        else return;
        e.Handled = true;
    }

    public void Reveal()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!exiting && manager.Settings.Tray)
        {
            e.Cancel = true;
            tray.Visible = true;
            Hide();
            return;
        }
        exiting = true;
        timer.Stop();
        tray.Dispose();
        base.OnClosing(e);
    }
}
