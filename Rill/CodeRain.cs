using System.Globalization;
using System.Windows.Media;
using System.Windows.Threading;

namespace Rill;

// One passive drawing surface. No elements or repeating animations per character.
public sealed class CodeRain : FrameworkElement
{
    private const string Symbols = "10101010123456789ABCDEF<>[]{}#%+*=↓↘◇×⊕";
    private readonly FormattedText[,] glyphs = new FormattedText[Symbols.Length, 14];
    private readonly DispatcherTimer clock = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(66) };
    private readonly System.Diagnostics.Stopwatch elapsed = new();
    private readonly List<(double X, double Y, double Speed, int Length, int Seed)> streaks = [];
    private Window? owner;
    private bool enabled = true;

    public bool Animate
    {
        get => enabled;
        set { if (enabled != value) { enabled = value; UpdateClock(); } }
    }

    public CodeRain()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        var type = new Typeface("Consolas");
        for (int c = 0; c < glyphs.GetLength(0); c++)
        for (int i = 0; i < glyphs.GetLength(1); i++)
        {
            var paint = new SolidColorBrush(i == 13 ? Color.FromArgb(233, 148, 255, 205)
                : Color.FromArgb((byte)(12 + i * 11), 48, 242, 154));
            paint.Freeze();
            glyphs[c,i] = new FormattedText(Symbols[c].ToString(), CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, type, 13, paint, 1);
        }
        // Purely visual. These values never affect session IDs, links or credentials.
#pragma warning disable CA5394
        var random = new Random();
        for (int i = 0; i < 225; i++)
            streaks.Add((i * 19 + random.Next(3, 9), random.NextDouble(), random.Next(34, 116),
                random.Next(6, 25), random.Next(65535)));
#pragma warning restore CA5394
        clock.Tick += (_, _) => InvalidateVisual();
        IsVisibleChanged += (_, _) => UpdateClock();
        Loaded += (_, _) => {
            owner = Window.GetWindow(this);
            if (owner != null) owner.StateChanged += OnWindowState;
            UpdateClock();
        };
        Unloaded += (_, _) => {
            if (owner != null) owner.StateChanged -= OnWindowState;
            owner = null;
            UpdateClock();
        };
    }

    private void OnWindowState(object? sender, EventArgs e) => UpdateClock();

    private void UpdateClock()
    {
        if (enabled && IsVisible && owner != null && owner.WindowState != WindowState.Minimized &&
            SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast)
        {
            elapsed.Start();
            clock.Start();
        }
        else { clock.Stop(); elapsed.Stop(); }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!enabled || SystemParameters.HighContrast) return;
        double seconds = elapsed.Elapsed.TotalSeconds;
        foreach (var (x,y,speed,length,seed) in streaks)
        {
            if (x >= ActualWidth) break;
            double range = ActualHeight + 17 * length;
            double head = (y * range + speed * seconds) % range;
            for (int j = 0; j < length; j++)
            {
                double top = Math.Floor(head - 17 * j);
                if (top < -17) break;
                if (top > ActualHeight) continue;
                int tick = (int)(seconds * (1 + seed % 3) + j * 0.27);
                int id = (seed + j * 29 + tick * 13) % Symbols.Length;
                int fade = j == 0 ? 13 : 12 - j * 12 / length;
                dc.DrawText(glyphs[id, fade], new Point(x, top));
            }
        }
    }
}
