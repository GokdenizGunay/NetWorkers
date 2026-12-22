using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace NetWorkers.Views;

/// <summary>Arayüzün ortak renkleri ve küçük yapı taşları (kod ile kurulan Avalonia görünümleri için).</summary>
public static class Ui
{
    public static readonly Color AccentColor = Color.Parse("#2563EB");
    public static readonly IBrush Accent = new SolidColorBrush(AccentColor);
    public static readonly IBrush AccentSoft = new SolidColorBrush(Color.Parse("#332563EB"));
    public static readonly IBrush Danger = new SolidColorBrush(Color.Parse("#DC2626"));
    public static readonly IBrush Success = new SolidColorBrush(Color.Parse("#16A34A"));
    public static readonly IBrush Warning = new SolidColorBrush(Color.Parse("#D97706"));
    public static readonly IBrush Muted = new SolidColorBrush(Color.Parse("#8A8F98"));
    public static readonly IBrush White = Brushes.White;
    public static readonly IBrush FrameBlue = new SolidColorBrush(Color.Parse("#3B82F6"));

    private static Bitmap? _icon;

    public static Bitmap Icon => _icon ??= new Bitmap(AssetLoader.Open(new Uri("avares://NetWorkers.Pardus/Assets/networkers.png")));

    public static WindowIcon WindowIcon => new(Icon);

    public static TextBlock Text(string text, double size = 14, FontWeight weight = FontWeight.Normal, IBrush? brush = null, bool wrap = false)
    {
        var t = new TextBlock { Text = text, FontSize = size, FontWeight = weight, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap };
        if (brush != null) t.Foreground = brush;
        if (!wrap) t.TextTrimming = TextTrimming.CharacterEllipsis;
        return t;
    }

    public static Button Button(string text, Action onClick, IBrush? background = null, bool primary = false, double minWidth = 0)
    {
        var b = new Button
        {
            Content = text,
            MinWidth = minWidth,
            Padding = new Thickness(14, 7),
            CornerRadius = new CornerRadius(8),
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        if (background != null || primary)
        {
            b.Background = background ?? Accent;
            b.Foreground = White;
            b.Classes.Add("filled");
        }
        b.Click += (_, _) => onClick();
        return b;
    }

    public static Border Card(Control child, double padding = 16)
    {
        var card = new Border
        {
            Child = child,
            Padding = new Thickness(padding),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
        };
        card.Bind(Border.BackgroundProperty, card.GetResourceObservable("NwCard"));
        card.Bind(Border.BorderBrushProperty, card.GetResourceObservable("NwCardBorder"));
        return card;
    }

    public static StackPanel Stack(Orientation orientation, double spacing, params Control[] children)
    {
        var s = new StackPanel { Orientation = orientation, Spacing = spacing };
        foreach (var c in children) s.Children.Add(c);
        return s;
    }

    public static StackPanel V(double spacing, params Control[] children) => Stack(Orientation.Vertical, spacing, children);
    public static StackPanel H(double spacing, params Control[] children) => Stack(Orientation.Horizontal, spacing, children);

    /// <summary>Baş harflerden yuvarlak simge; renk kimlikten türetilir (her cihaz hep aynı renkte).</summary>
    // Windows sürümündeki AvatarPalette ile aynı renkler ve aynı (FNV-1a) karma: bir cihaz iki platformda da aynı renkte görünür.
    // string.GetHashCode her açılışta değiştiği için kullanılmaz.
    private static readonly Color[] AvatarColors =
    [
        Color.FromRgb(0xE1, 0x4D, 0x5A), Color.FromRgb(0xF2, 0x8C, 0x28), Color.FromRgb(0xC9, 0x9A, 0x06),
        Color.FromRgb(0x2E, 0xA0, 0x4F), Color.FromRgb(0x0E, 0x9F, 0x9A), Color.FromRgb(0x1F, 0x88, 0xE5),
        Color.FromRgb(0x5B, 0x5F, 0xE0), Color.FromRgb(0x8E, 0x4D, 0xD8), Color.FromRgb(0xD1, 0x4B, 0xA6),
        Color.FromRgb(0x6D, 0x83, 0x99),
    ];

    public static Color AvatarColor(string? key)
    {
        if (string.IsNullOrEmpty(key)) return AvatarColors[^1];
        uint hash = 2166136261;
        foreach (var c in key) hash = (hash ^ c) * 16777619;
        return AvatarColors[hash % (uint)AvatarColors.Length];
    }

    public static Border Avatar(string initials, string seed, double size = 40)
    {
        var color = AvatarColor(seed);
        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2),
            Background = new SolidColorBrush(color),
            Child = new TextBlock
            {
                Text = initials,
                Foreground = White,
                FontWeight = FontWeight.SemiBold,
                FontSize = size * 0.38,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    public static string Initials(string name)
    {
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "?";
        return parts.Length == 1
            ? parts[0][..Math.Min(2, parts[0].Length)].ToUpperInvariant()
            : $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[^1][0])}";
    }

    public static ToggleSwitch Toggle(string label, bool value, Action<bool> changed)
    {
        var t = new ToggleSwitch { Content = label, IsChecked = value, OnContent = "", OffContent = "" };
        t.IsCheckedChanged += (_, _) => changed(t.IsChecked == true);
        return t;
    }

    public static ComboBox Combo<T>(IReadOnlyList<(T Value, string Label)> items, T selected, Action<T> changed)
    {
        var combo = new ComboBox { MinWidth = 180 };
        foreach (var (_, label) in items) combo.Items.Add(label);
        var index = 0;
        for (var i = 0; i < items.Count; i++)
            if (EqualityComparer<T>.Default.Equals(items[i].Value, selected)) index = i;
        combo.SelectedIndex = index;
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedIndex >= 0) changed(items[combo.SelectedIndex].Value);
        };
        return combo;
    }

    public static Control Labeled(string label, Control control, string? hint = null)
    {
        var left = V(2, Text(label, 14, FontWeight.Medium));
        if (hint != null) left.Children.Add(Text(hint, 12, brush: Muted, wrap: true));
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        grid.Children.Add(left);
        Grid.SetColumn(control, 1);
        control.VerticalAlignment = VerticalAlignment.Center;
        control.Margin = new Thickness(16, 0, 0, 0);
        grid.Children.Add(control);
        return grid;
    }

    /// <summary>Pencereyi ekranın ortasına (ya da verilen ekrana) taşır.</summary>
    public static void CenterOn(Window window, PixelRect area)
    {
        var scaling = window.DesktopScaling;
        var w = (int)(window.Width * scaling);
        var h = (int)(window.Height * scaling);
        window.Position = new PixelPoint(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2);
    }

    /// <summary>Pencere destekçinin görüntüsünde görünmez (X11'de altındaki içerikle yeniden çizilir).</summary>
    public static void ExcludeFromCapture(Window window)
    {
        IntPtr handle = IntPtr.Zero;
        window.Opened += (_, _) =>
        {
            handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            NetWorkers.Platform.CaptureExclusion.Add(handle);
        };
        window.Closed += (_, _) => NetWorkers.Platform.CaptureExclusion.Remove(handle);
    }
}
