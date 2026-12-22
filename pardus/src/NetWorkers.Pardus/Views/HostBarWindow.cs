using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using NetWorkers.Media;
using NetWorkers.Platform.X11;
using NetWorkers.Session;

namespace NetWorkers.Views;

/// <summary>
/// Destek alanın üst paneli: kim bağlı, bağlantı kodu, kırmızı "Sonlandır", mavi "Kontrolleri göster" ve canlı izinler.
/// Kontrol destekçideyken panel gizlenir, ekran tamamen destekçinindir; cihaz sahibi klavyesine ya da faresine dokununca
/// (sahip önceliği) görünür ve destekçinin görüntüsünde de görünür. Destekçinin fare/klavye izni yoksa panel hep açıktır.
/// Destekçinin panelin ve sohbetin üstüne yaptığı tıklamalar işlenmez (karar <see cref="HostSession"/>'da verilir).
/// </summary>
public sealed class HostBarWindow : Window
{
    private readonly HostSession _session;
    private readonly StackPanel _controls;
    private readonly TextBlock _activity = Ui.Text("", 12, brush: Ui.Muted, wrap: true);
    private readonly TextBlock _owner = Ui.Text("", 12, FontWeight.Medium, Ui.FrameBlue, wrap: true);
    private readonly ChatWindow _chat;
    private readonly Button _toggle;
    private PixelRect _barRect;
    private PixelRect _chatRect;
    private bool _closing;
    private bool _systemAudio = true;
    private bool _microphone;
    private bool _ownerActive;

    public HostBarWindow(HostSession session)
    {
        _session = session;
        Title = "NetWorkers · Oturum";
        Icon = Ui.WindowIcon;
        SystemDecorations = SystemDecorations.None;
        Topmost = true;
        ShowInTaskbar = false;
        CanResize = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        this.Bind(BackgroundProperty, this.GetResourceObservable("NwPanel"));

        _chat = new ChatWindow(session);
        Ui.ExcludeFromCapture(_chat);
        var peer = session.Peer;
        var dot = new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), Background = Ui.Danger, VerticalAlignment = VerticalAlignment.Center };
        var title = Ui.V(0,
            Ui.Text($"{peer.Label} ekranınızı görüyor", 13, FontWeight.SemiBold),
            Ui.Text($"Bağlantı kodu {peer.SessionCode} · Bitirmek için Ctrl+Alt+K", 11, brush: Ui.Muted));
        title.VerticalAlignment = VerticalAlignment.Center;
        _toggle = Ui.Button("Kontrolleri göster", ToggleControls, Ui.Accent);
        var end = Ui.Button("Sonlandır", () => _session.End(), Ui.Danger);
        var top = Ui.H(10, dot, title, new ChatButton(_chat), _toggle, end);

        _controls = BuildControls();
        _controls.IsVisible = false;

        var root = Ui.V(8, top, _owner, _activity, _controls);
        _owner.IsVisible = false;
        _activity.IsVisible = false;
        Content = new Border
        {
            Padding = new Thickness(14, 10),
            CornerRadius = new CornerRadius(0, 0, 12, 12),
            BorderThickness = new Thickness(1, 0, 1, 1),
            BorderBrush = Ui.FrameBlue,
            Child = root,
            MaxWidth = 720,
        };

        WireSession();
        Opened += (_, _) =>
        {
            PlaceOnMonitor(_session.CurrentMonitor);
            _session.IsProtectedPoint = IsProtected;
            ApplyAudio();
            UpdateVisibility();
        };
        PositionChanged += (_, _) => UpdateRects();
        SizeChanged += (_, _) =>
        {
            PlaceOnMonitor(_session.CurrentMonitor);
            UpdateRects();
        };
        _chat.PositionChanged += (_, _) => UpdateRects();
        _chat.SizeChanged += (_, _) => UpdateRects();
        _chat.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) UpdateRects();
        };
        Closing += (_, e) =>
        {
            // Panel yalnızca oturumla birlikte kapanır.
            if (!_closing) e.Cancel = true;
        };
    }

    private StackPanel BuildControls()
    {
        var p = _session.CurrentPermissions;
        var directions = new (ShareDirection, string)[]
        {
            (ShareDirection.Both, "İki yönde"),
            (ShareDirection.HostToSupporter, "Benden destekçiye"),
            (ShareDirection.SupporterToHost, "Destekçiden bana"),
        };

        void Update(Func<SessionPermissions, SessionPermissions> change)
        {
            _session.UpdatePermissions(change(_session.CurrentPermissions));
            ApplyAudio();
            UpdateVisibility();
        }

        Control Row(string label, bool value, Action<bool> set, ComboBox? direction = null)
        {
            var toggle = Ui.Toggle("", value, set);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("160,Auto,*") };
            var text = Ui.Text(label, 13, FontWeight.Medium);
            text.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(text);
            Grid.SetColumn(toggle, 1);
            row.Children.Add(toggle);
            if (direction != null)
            {
                Grid.SetColumn(direction, 2);
                direction.Margin = new Thickness(8, 0, 0, 0);
                row.Children.Add(direction);
            }
            return row;
        }

        var filesDir = Ui.Combo(directions, p.FilesDirection, d => Update(x => x with { FilesDirection = d }));
        var clipDir = Ui.Combo(directions, p.ClipboardDirection, d => Update(x => x with { ClipboardDirection = d }));
        var audioDir = Ui.Combo(directions, p.AudioDirection, d => Update(x => x with { AudioDirection = d }));

        return Ui.V(6,
            Ui.Text("İzinler anında uygulanır. Kendi klavye ve fareniz her zaman çalışır; kullandığınızda destekçinin kontrolü duraklar.", 12, brush: Ui.Muted, wrap: true),
            Row("Ekran", p.Screen, v => Update(x => x with { Screen = v })),
            Row("Klavye", p.Keyboard, v => Update(x => x with { Keyboard = v })),
            Row("Fare", p.Mouse, v => Update(x => x with { Mouse = v })),
            Row("Dosyalar", p.Files, v => Update(x => x with { Files = v }), filesDir),
            Row("Pano", p.Clipboard, v => Update(x => x with { Clipboard = v }), clipDir),
            Row("Ses", p.Audio, v => Update(x => x with { Audio = v }), audioDir),
            Row("Bilgisayar sesini gönder", _systemAudio, v =>
            {
                _systemAudio = v;
                ApplyAudio();
            }),
            Row("Mikrofonumu gönder", _microphone, v =>
            {
                _microphone = v;
                ApplyAudio();
            }));
    }

    private void ApplyAudio()
    {
        var p = _session.CurrentPermissions;
        _session.ApplyAudioSources(_systemAudio && p.AudioFromHost, _microphone && p.AudioFromHost);
    }

    private void ToggleControls()
    {
        _controls.IsVisible = !_controls.IsVisible;
        _toggle.Content = _controls.IsVisible ? "Kontrolleri gizle" : "Kontrolleri göster";
    }

    private void WireSession()
    {
        _session.MonitorChanged += monitor => Dispatcher.UIThread.Post(() => PlaceOnMonitor(monitor));
        _session.OwnerActiveChanged += active => Dispatcher.UIThread.Post(() =>
        {
            _owner.Text = active ? "Klavye ve farenizi kullanıyorsunuz: destekçi şu anda yalnızca izliyor." : "";
            _owner.IsVisible = active;
            _ownerActive = active;
            UpdateVisibility();
        });
        _session.Files.BrowseChanged += text => Dispatcher.UIThread.Post(() =>
        {
            _activity.Text = text ?? "";
            _activity.IsVisible = text != null;
        });
        _session.Files.Activity += text => Dispatcher.UIThread.Post(() =>
        {
            _activity.Text = text;
            _activity.IsVisible = true;
        });
        _session.Files.TransferAdded += info => Dispatcher.UIThread.Post(() =>
        {
            _activity.Text = info.IsOutgoing ? $"Gönderiliyor: {info.Name}" : $"Alınıyor: {info.Name} → İndirilenler/NetWorkers";
            _activity.IsVisible = true;
        });
        _session.Audio.Problem += text => Dispatcher.UIThread.Post(() =>
        {
            _activity.Text = text;
            _activity.IsVisible = true;
        });
    }

    private void PlaceOnMonitor(MonitorInfo? monitor)
    {
        if (monitor == null) return;
        var scaling = DesktopScaling;
        var width = (int)(Bounds.Width * scaling);
        Position = new PixelPoint(monitor.X + Math.Max(0, (monitor.Width - width) / 2), monitor.Y);
    }

    /// <summary>Panel yalnızca cihaz sahibi kullanırken ya da destekçinin kontrol izni yokken görünür.</summary>
    private void UpdateVisibility()
    {
        if (_closing) return;
        var p = _session.CurrentPermissions;
        var show = _ownerActive || !(p.Mouse || p.Keyboard);
        if (show == IsVisible) return;
        if (show)
        {
            Show();
            PlaceOnMonitor(_session.CurrentMonitor);
        }
        else
        {
            if (_controls.IsVisible) ToggleControls();
            Hide();
        }
        UpdateRects();
    }

    private void UpdateRects()
    {
        var s = DesktopScaling;
        _barRect = !IsVisible ? default : new PixelRect(Position, new PixelSize((int)(Bounds.Width * s), (int)(Bounds.Height * s)));
        _chatRect = _chat.IsVisible
            ? new PixelRect(_chat.Position, new PixelSize((int)(_chat.Bounds.Width * s), (int)((_chat.Bounds.Height + 32) * s)))
            : default;
    }

    /// <summary>Ağ iş parçacığından çağrılır: masaüstü koordinatı panelin ya da sohbetin üstünde mi.</summary>
    private bool IsProtected(int x, int y)
    {
        var p = new PixelPoint(x, y);
        return _barRect.Contains(p) || _chatRect.Contains(p);
    }

    public void CloseAll()
    {
        _closing = true;
        _session.IsProtectedPoint = null;
        _chat.CloseForReal();
        Close();
    }
}
