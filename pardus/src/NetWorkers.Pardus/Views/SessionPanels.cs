using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using NetWorkers.Services;
using NetWorkers.Session;

namespace NetWorkers.Views;

/// <summary>
/// Yüzer sohbet penceresi: yarı saydam, hep önde. Mesajlar şifreli kontrol akışından gider, diske yazılmaz.
/// </summary>
public sealed class ChatWindow : Window
{
    private readonly RemoteSession _session;
    private readonly StackPanel _messages = new() { Spacing = 6 };
    private readonly ScrollViewer _scroll;
    private readonly TextBox _input;

    /// <summary>Pencere gizliyken gelen mesaj sayısı (düğmedeki rozet için).</summary>
    public event Action<int>? UnreadChanged;

    private int _unread;

    public ChatWindow(RemoteSession session)
    {
        _session = session;
        Title = $"Sohbet · {session.Peer.Label}";
        Icon = Ui.WindowIcon;
        Width = 340;
        Height = 420;
        Topmost = true;
        ShowInTaskbar = false;
        this.Bind(BackgroundProperty, this.GetResourceObservable("NwCard"));

        _scroll = new ScrollViewer { Content = _messages, Padding = new Thickness(10) };
        _input = new TextBox { Watermark = "Mesaj yazın…", AcceptsReturn = false, MaxLength = RemoteSession.MaxChatLength };
        _input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Send();
        };
        var send = Ui.Button("Gönder", Send, primary: true);
        var bottom = new DockPanel { Margin = new Thickness(10) };
        DockPanel.SetDock(send, Dock.Right);
        send.Margin = new Thickness(8, 0, 0, 0);
        bottom.Children.Add(send);
        bottom.Children.Add(_input);
        var root = new DockPanel();
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(bottom);
        root.Children.Add(_scroll);
        Content = root;

        session.ChatReceived += text => Dispatcher.UIThread.Post(() => Add(text, mine: false));
        Activated += (_, _) =>
        {
            _unread = 0;
            UnreadChanged?.Invoke(0);
        };
        Closing += (_, e) =>
        {
            // Kapatma düğmesi pencereyi yalnızca gizler; oturum bitince gerçekten kapanır.
            if (_closingForReal) return;
            e.Cancel = true;
            Hide();
        };
    }

    private bool _closingForReal;

    public void CloseForReal()
    {
        _closingForReal = true;
        Close();
    }

    public void Toggle()
    {
        if (IsVisible)
        {
            Hide();
            return;
        }
        Show();
        Activate();
        _input.Focus();
        _unread = 0;
        UnreadChanged?.Invoke(0);
    }

    private void Send()
    {
        var text = (_input.Text ?? "").Trim();
        if (text.Length == 0) return;
        _session.SendChat(text);
        Add(text, mine: true);
        _input.Text = "";
    }

    private void Add(string text, bool mine)
    {
        var bubble = new Border
        {
            Background = mine ? Ui.Accent : new SolidColorBrush(Color.Parse("#808A8F98")),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 6),
            MaxWidth = 260,
            HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Child = new SelectableTextBlock { Text = text, Foreground = Ui.White, TextWrapping = TextWrapping.Wrap },
        };
        var time = Ui.Text($"{(mine ? "Siz" : _session.Peer.Name)} · {DateTime.Now:HH:mm}", 10, brush: Ui.Muted);
        time.HorizontalAlignment = bubble.HorizontalAlignment;
        _messages.Children.Add(Ui.V(2, time, bubble));
        Dispatcher.UIThread.Post(() => _scroll.ScrollToEnd(), DispatcherPriority.Background);
        if (!mine && !IsActive)
        {
            _unread++;
            UnreadChanged?.Invoke(_unread);
            if (!IsVisible) Notifications.Show($"{_session.Peer.Name}: yeni mesaj", text.Length > 120 ? text[..120] + "…" : text);
        }
    }
}

/// <summary>Dosya aktarımları listesi (ilerleme ve iptal).</summary>
public sealed class TransfersPanel : Border
{
    private readonly ObservableCollection<TransferInfo> _items = [];

    public TransfersPanel(FileTransferService files)
    {
        var list = new ItemsControl
        {
            ItemsSource = _items,
            ItemTemplate = new FuncDataTemplate<TransferInfo>((_, _) => Row(files), supportsRecycling: false),
        };
        var empty = Ui.Text("Henüz dosya aktarımı yok. Dosyaları pencereye sürükleyip bırakabilirsiniz.", 12, brush: Ui.Muted, wrap: true);
        _items.CollectionChanged += (_, _) => empty.IsVisible = _items.Count == 0;
        var openFolder = Ui.Button("Alınan dosyalar klasörünü aç", () => MainWindow.OpenFolder(Core.AppPaths.ReceivedFilesDir));
        Child = new ScrollViewer { Content = Ui.V(8, Ui.Text("Dosya aktarımları", 14, FontWeight.SemiBold), empty, list, openFolder) };
        Padding = new Thickness(12);
        files.TransferAdded += info => Dispatcher.UIThread.Post(() => _items.Insert(0, info));
    }

    private static Control Row(FileTransferService files)
    {
        var name = Ui.Text("", 13, FontWeight.Medium);
        name.Bind(TextBlock.TextProperty, new Binding(nameof(TransferInfo.Name)));
        var status = Ui.Text("", 11, brush: Ui.Muted);
        status.Bind(TextBlock.TextProperty, new Binding(nameof(TransferInfo.StatusText)));
        var bar = new ProgressBar { Minimum = 0, Maximum = 100, Height = 4 };
        bar.Bind(RangeBase.ValueProperty, new Binding(nameof(TransferInfo.Progress)));
        var cancel = new Button { Content = "✕", Padding = new Thickness(6, 2), Background = Brushes.Transparent };
        cancel.Bind(IsVisibleProperty, new Binding(nameof(TransferInfo.IsActive)));
        var grid = new DockPanel();
        DockPanel.SetDock(cancel, Dock.Right);
        grid.Children.Add(cancel);
        grid.Children.Add(Ui.V(3, name, bar, status));
        grid.DataContextChanged += (_, _) =>
        {
            if (grid.DataContext is TransferInfo info) cancel.Click += (_, _) => files.Cancel(info);
        };
        return grid;
    }
}

/// <summary>Destekçinin, destek alanın klasörlerine göz atıp dosya alması.</summary>
public sealed class RemoteFilesWindow : Window
{
    private readonly FileTransferService _files;
    private readonly ListBox _list = new() { SelectionMode = SelectionMode.Multiple };
    private readonly TextBlock _path = Ui.Text("", 13, FontWeight.Medium);
    private readonly TextBlock _error = Ui.Text("", 12, brush: Ui.Danger, wrap: true);
    private string? _parent;
    private List<RemoteEntry> _entries = [];

    public RemoteFilesWindow(FileTransferService files, string peer)
    {
        _files = files;
        Title = $"{peer} · Uzak dosyalar";
        Icon = Ui.WindowIcon;
        Width = 560;
        Height = 520;
        this.Bind(BackgroundProperty, this.GetResourceObservable("NwCard"));

        var up = Ui.Button("↑ Üst klasör", () =>
        {
            if (_parent != null) _ = LoadAsync(_parent);
        });
        var home = Ui.Button("Bu bilgisayar", () => _ = LoadAsync(""));
        var take = Ui.Button("Seçilenleri bu cihaza al", Take, primary: true);
        var top = Ui.V(8, Ui.H(8, up, home), _path, _error);
        top.Margin = new Thickness(12);
        var bottom = Ui.H(8, take, Ui.Text("Alınan dosyalar İndirilenler/NetWorkers klasörüne kaydedilir.", 12, brush: Ui.Muted));
        bottom.Margin = new Thickness(12);
        var root = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(top);
        root.Children.Add(bottom);
        _list.Margin = new Thickness(12, 0);
        root.Children.Add(_list);
        Content = root;
        _list.DoubleTapped += (_, _) =>
        {
            if (_list.SelectedIndex >= 0 && _list.SelectedIndex < _entries.Count && _entries[_list.SelectedIndex].IsDirectory)
                _ = LoadAsync(_entries[_list.SelectedIndex].FullPath);
        };
        Opened += (_, _) => _ = LoadAsync("");
        Closed += (_, _) => _files.EndBrowse();
    }

    private async Task LoadAsync(string path)
    {
        _error.Text = "";
        _path.Text = path.Length == 0 ? "Bu bilgisayar" : path;
        var response = await _files.ListRemoteAsync(path);
        if (response.Error != null)
        {
            _error.Text = response.Error;
            return;
        }
        _parent = path.Length == 0 ? null : response.Parent ?? "";
        _entries = response.Entries;
        _list.Items.Clear();
        foreach (var e in _entries)
            _list.Items.Add(e.IsDirectory ? "📁  " + e.Name : $"📄  {e.Name}   ({TransferInfo.FormatSize(e.Size)})");
    }

    private void Take()
    {
        var paths = _list.Selection.SelectedIndexes.Where(i => i < _entries.Count).Select(i => _entries[i].FullPath).ToList();
        if (paths.Count == 0) return;
        _files.RequestPull(paths);
        _error.Foreground = Ui.Success;
        _error.Text = $"{paths.Count} öğe isteniyor; aktarım listesinde görünecek.";
    }
}

/// <summary>Sohbet düğmesi: okunmamış mesaj varsa sayı rozeti (yanıp sönmez).</summary>
public sealed class ChatButton : Button
{
    private readonly TextBlock _label = new() { Text = "Sohbet" };
    private readonly Border _badge;
    private readonly TextBlock _count = new() { Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeight.Bold };

    protected override Type StyleKeyOverride => typeof(Button);

    public ChatButton(ChatWindow chat)
    {
        _badge = new Border { Background = Ui.Danger, CornerRadius = new CornerRadius(8), Padding = new Thickness(5, 0), Child = _count, IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
        Content = Ui.H(6, _label, _badge);
        Padding = new Thickness(12, 7);
        CornerRadius = new CornerRadius(8);
        Click += (_, _) => chat.Toggle();
        chat.UnreadChanged += count =>
        {
            _badge.IsVisible = count > 0;
            _count.Text = count > 99 ? "99+" : count.ToString();
        };
    }
}
