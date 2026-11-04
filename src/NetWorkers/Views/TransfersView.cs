using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using NetWorkers.Services;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace NetWorkers.Views;

/// <summary>Dosya aktarımlarının listesi: ilerleme, durum, iptal ve kaydedilen dosyayı gösterme. İki tarafta da kullanılır.</summary>
public sealed class TransfersView : ItemsControl
{
    public ObservableCollection<TransferInfo> Items2 { get; } = [];

    /// <summary>Aktarım iptal isteği.</summary>
    public event Action<TransferInfo>? CancelRequested;

    public TransfersView()
    {
        ItemsSource = Items2;
        Focusable = false;
        ItemTemplate = BuildTemplate();
        AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler(OnButtonClick));
    }

    private void OnButtonClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not FrameworkElement { DataContext: TransferInfo info, Tag: string action }) return;
        switch (action)
        {
            case "cancel":
                CancelRequested?.Invoke(info);
                break;
            case "show" when info.SavedPath != null:
                ShowInExplorer(info.SavedPath);
                break;
        }
    }

    private static void ShowInExplorer(string path)
    {
        try
        {
            if (File.Exists(path)) System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Core.Log.Error("Dosya gösterilemedi", ex);
        }
    }

    private static DataTemplate BuildTemplate()
    {
        var root = new FrameworkElementFactory(typeof(Grid));
        root.SetValue(MarginProperty, new Thickness(0, 0, 0, 8));

        var col0 = new FrameworkElementFactory(typeof(ColumnDefinition));
        var col1 = new FrameworkElementFactory(typeof(ColumnDefinition));
        col1.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        root.AppendChild(col0);
        root.AppendChild(col1);

        var text = new FrameworkElementFactory(typeof(StackPanel));
        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetBinding(TextBlock.TextProperty, new Binding(nameof(TransferInfo.Name)));
        name.SetValue(TextBlock.FontSizeProperty, 13.0);
        name.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        text.AppendChild(name);

        var bar = new FrameworkElementFactory(typeof(ProgressBar));
        bar.SetValue(HeightProperty, 3.0);
        bar.SetValue(MarginProperty, new Thickness(0, 4, 0, 3));
        bar.SetValue(System.Windows.Controls.Primitives.RangeBase.MaximumProperty, 100.0);
        bar.SetBinding(System.Windows.Controls.Primitives.RangeBase.ValueProperty, new Binding(nameof(TransferInfo.Progress)) { Mode = BindingMode.OneWay });
        bar.SetBinding(VisibilityProperty, new Binding(nameof(TransferInfo.IsActive)) { Converter = new BooleanToVisibilityConverter() });
        text.AppendChild(bar);

        var status = new FrameworkElementFactory(typeof(TextBlock));
        status.SetBinding(TextBlock.TextProperty, new Binding(nameof(TransferInfo.StatusText)));
        status.SetValue(TextBlock.FontSizeProperty, 11.5);
        status.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        status.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        text.AppendChild(status);
        root.AppendChild(text);

        var actions = new FrameworkElementFactory(typeof(StackPanel));
        actions.SetValue(Grid.ColumnProperty, 1);
        actions.SetValue(StackPanel.OrientationProperty, System.Windows.Controls.Orientation.Horizontal);
        actions.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        actions.AppendChild(MakeAction("cancel", "İptal", SymbolRegular.Dismiss16,
            new Binding(nameof(TransferInfo.IsActive)) { Converter = new BooleanToVisibilityConverter() }));
        actions.AppendChild(MakeAction("show", "Klasörde göster", SymbolRegular.FolderOpen16,
            new Binding(nameof(TransferInfo.SavedPath)) { Converter = new NullToCollapsed() }));
        root.AppendChild(actions);

        return new DataTemplate(typeof(TransferInfo)) { VisualTree = root };
    }

    private static FrameworkElementFactory MakeAction(string tag, string tip, SymbolRegular symbol, Binding visibility)
    {
        var button = new FrameworkElementFactory(typeof(Wpf.Ui.Controls.Button));
        button.SetValue(TagProperty, tag);
        button.SetValue(ToolTipProperty, tip);
        button.SetValue(Wpf.Ui.Controls.Button.AppearanceProperty, ControlAppearance.Transparent);
        button.SetValue(PaddingProperty, new Thickness(6));
        button.SetValue(MarginProperty, new Thickness(6, 0, 0, 0));
        button.SetBinding(VisibilityProperty, visibility);
        var icon = new FrameworkElementFactory(typeof(SymbolIcon));
        icon.SetValue(SymbolIcon.SymbolProperty, symbol);
        icon.SetValue(FontSizeProperty, 14.0);
        icon.SetValue(IsHitTestVisibleProperty, false);
        button.AppendChild(icon);
        return button;
    }

    private sealed class NullToCollapsed : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value == null ? Visibility.Collapsed : Visibility.Visible;
        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
