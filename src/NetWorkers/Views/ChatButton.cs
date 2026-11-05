using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace NetWorkers.Views;

/// <summary>Sohbeti gösterip gizleyen düğme. Okunmamış mesaj varken sayı rozeti görünür ve düğme nabız gibi yanıp söner.</summary>
public sealed class ChatButton : Grid
{
    private readonly Border _halo;
    private readonly Border _badge;
    private readonly TextBlock _count;
    private bool _pulsing;

    public event RoutedEventHandler? Click;

    public ChatButton()
    {
        VerticalAlignment = VerticalAlignment.Center;
        Margin = new Thickness(2, 0, 2, 0);

        _halo = new Border { CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(Color.FromRgb(0xF2, 0xA1, 0x00)), Opacity = 0, IsHitTestVisible = false };
        Children.Add(_halo);

        // Kodda oluşturulan SymbolIcon düğmenin rengini ilk çizimde almıyor, siyah başlıyordu. Simge doğrudan aynı yazı tipiyle çizilir.
        var icon = new TextBlock { Text = ((char)SymbolRegular.Chat24).ToString(), FontSize = 18, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "FluentSystemIcons");
        icon.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");

        var button = new Wpf.Ui.Controls.Button
        {
            Appearance = ControlAppearance.Transparent,
            Padding = new Thickness(8, 5, 8, 5),
            Cursor = System.Windows.Input.Cursors.Arrow,
            Content = icon,
            ToolTip = "Sohbet",
        };
        System.Windows.Automation.AutomationProperties.SetName(button, "Sohbet");
        button.Click += (s, e) => Click?.Invoke(s, e);
        Children.Add(button);

        _count = new TextBlock { FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _badge = new Border
        {
            MinWidth = 16,
            Height = 16,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(4, 0, 4, 0),
            Background = new SolidColorBrush(Color.FromRgb(0xC4, 0x2B, 0x1C)),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -5, -5, 0),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = _count,
        };
        Children.Add(_badge);
    }

    public void SetUnread(int count)
    {
        _count.Text = count > 99 ? "99+" : count.ToString();
        _badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var pulse = count > 0;
        if (pulse == _pulsing) return;
        _pulsing = pulse;
        if (pulse)
        {
            _halo.BeginAnimation(OpacityProperty, new DoubleAnimation(0.15, 0.9, TimeSpan.FromMilliseconds(650))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            });
        }
        else
        {
            _halo.BeginAnimation(OpacityProperty, null);
            _halo.Opacity = 0;
        }
    }
}
