using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NetWorkers.Services;
using NetWorkers.Session;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace NetWorkers.Views;

/// <summary>
/// Destekçinin uzak cihazdaki dosyalara göz attığı liste. Klasöre çift tıklayarak girilir; birden çok öğe seçilebilir. Hedef seçerken
/// yalnızca klasörler görünür: seçili klasör, seçim yoksa açık olan klasör hedeftir.
/// </summary>
public sealed class RemoteFilesView : Grid
{
    private readonly FileTransferService _files;
    private readonly ListBox _list;
    private readonly TextBlock _path;
    private readonly TextBlock _message;
    private readonly Wpf.Ui.Controls.Button _up;
    private readonly bool _pickFolder;
    private string? _parent;
    private string _current = "";

    /// <summary>Seçim değişti (indir düğmesi için).</summary>
    public event Action? SelectionChanged;

    public IEnumerable<string> SelectedPaths => _list.SelectedItems.Cast<Row>().Select(r => r.Entry.FullPath);
    public bool HasSelection => _list.SelectedItems.Count > 0;

    /// <summary>Hedef seçiminde gönderilecek klasör; "Bu bilgisayar" açıkken ve seçim yokken boş.</summary>
    public string TargetFolder => _list.SelectedItem is Row row ? row.Entry.FullPath : _current;

    public RemoteFilesView(FileTransferService files, bool pickFolder = false)
    {
        _files = files;
        _pickFolder = pickFolder;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(340) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        _up = new Wpf.Ui.Controls.Button
        {
            Content = new SymbolIcon(SymbolRegular.ArrowUp20) { FontSize = 15 },
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 0, 8, 0),
            ToolTip = "Üst klasör",
        };
        _up.Click += async (_, _) => await LoadAsync(_parent ?? "");
        DockPanel.SetDock(_up, Dock.Left);
        header.Children.Add(_up);
        _path = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
        _path.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        header.Children.Add(_path);
        Children.Add(header);

        _list = new ListBox { SelectionMode = pickFolder ? SelectionMode.Single : SelectionMode.Extended, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        _list.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        _list.MouseDoubleClick += OnDoubleClick;
        _list.SelectionChanged += (_, _) => SelectionChanged?.Invoke();
        _list.ItemTemplate = BuildTemplate();
        SetRow(_list, 1);
        Children.Add(_list);

        _message = new TextBlock { FontSize = 12.5, Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        _message.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCautionBrush");
        SetRow(_message, 2);
        Children.Add(_message);

        Loaded += async (_, _) => await LoadAsync("");
    }

    private static DataTemplate BuildTemplate()
    {
        var row = new FrameworkElementFactory(typeof(DockPanel));
        var icon = new FrameworkElementFactory(typeof(SymbolIcon));
        icon.SetBinding(SymbolIcon.SymbolProperty, new System.Windows.Data.Binding(nameof(Row.Icon)));
        icon.SetValue(Control.FontSizeProperty, 16.0);
        icon.SetValue(MarginProperty, new Thickness(0, 0, 8, 0));
        row.AppendChild(icon);
        var size = new FrameworkElementFactory(typeof(TextBlock));
        size.SetValue(DockPanel.DockProperty, Dock.Right);
        size.SetValue(TextBlock.FontSizeProperty, 12.0);
        size.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        size.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        size.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(Row.SizeText)));
        row.AppendChild(size);
        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        name.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        name.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(Row.Name)));
        row.AppendChild(name);
        return new DataTemplate(typeof(Row)) { VisualTree = row };
    }

    private async void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_list.SelectedItem is Row { Entry.IsDirectory: true } row) await LoadAsync(row.Entry.FullPath);
    }

    private async Task LoadAsync(string path)
    {
        _message.Visibility = Visibility.Collapsed;
        var response = await _files.ListRemoteAsync(path, _pickFolder);
        if (response.Error != null)
        {
            _message.Text = response.Error;
            _message.Visibility = Visibility.Visible;
            return;
        }
        _parent = response.Parent;
        _current = response.Path;
        _up.IsEnabled = response.Path.Length > 0;
        _path.Text = response.Path.Length == 0 ? "Bu bilgisayar" : response.Path;
        _list.ItemsSource = response.Entries.Select(e => new Row(e)).ToList();
        // İlk sıradaki Masaüstü hazır seçili gelir.
        if (_pickFolder && path.Length == 0 && _list.Items.Count > 0) _list.SelectedIndex = 0;
        SelectionChanged?.Invoke();
    }

    private sealed class Row(RemoteEntry entry)
    {
        public RemoteEntry Entry { get; } = entry;
        public string Name => Entry.Name;
        public SymbolRegular Icon => Entry.IsDirectory ? SymbolRegular.Folder20 : SymbolRegular.Document20;
        public string SizeText => Entry.IsDirectory ? "" : TransferInfo.FormatSize(Entry.Size);
    }
}
