using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using NetWorkers.Session;

namespace NetWorkers.Views;

/// <summary>
/// Gelen destek/kontrol isteği. Hiçbir istek kendiliğinden kabul edilmez; süre dolarsa ya da isteyen vazgeçerse pencere kapanır.
/// </summary>
public sealed class IncomingRequestWindow : Window
{
    private readonly IncomingRequest _request;
    private readonly DispatcherTimer _timer;
    private readonly DateTime _deadline;
    private bool _answered;

    public IncomingRequestWindow(IncomingRequest request)
    {
        _request = request;
        _deadline = DateTime.UtcNow + request.Timeout;
        Title = "NetWorkers · Gelen istek";
        Icon = Ui.WindowIcon;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        this.Bind(BackgroundProperty, this.GetResourceObservable("NwCard"));

        var peer = request.Peer;
        var title = request.WillShareMyScreen
            ? $"{peer.Label} ekranınıza bağlanmak istiyor"
            : $"{peer.Label} sizden destek istiyor";
        var detail = request.WillShareMyScreen
            ? "Kabul ederseniz ekranınızı görebilir ve izin verdiğiniz ölçüde klavye ve farenizi kullanabilir. İzinleri oturum sırasında üst panelden değiştirebilir, Ctrl+Alt+K ile oturumu anında bitirebilirsiniz."
            : "Kabul ederseniz karşı tarafın ekranını görecek ve ona destek vereceksiniz.";
        var countdown = Ui.Text("", 12, brush: Ui.Muted);
        var progress = new ProgressBar { Minimum = 0, Maximum = request.Timeout.TotalSeconds, Value = request.Timeout.TotalSeconds, Height = 4 };

        var accept = Ui.Button("Kabul et", Accept, Ui.Success, minWidth: 120);
        var decline = Ui.Button("Reddet", Decline, Ui.Danger, minWidth: 120);
        var buttons = Ui.H(10, decline, accept);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;

        var head = Ui.H(14, Ui.Avatar(Ui.Initials(peer.Name), peer.Id, 48), Ui.V(4,
            Ui.Text(title, 16, FontWeight.SemiBold, wrap: true),
            Ui.Text("Bağlantı kodu: " + peer.SessionCode, 13, brush: Ui.Muted)));
        ((StackPanel)head.Children[1]).MaxWidth = 340;

        Content = new Border
        {
            Padding = new Thickness(22),
            Child = Ui.V(14, head, Ui.Text(detail, 13, wrap: true), progress, countdown, buttons),
        };

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal, (_, _) =>
        {
            var left = Math.Max(0, (_deadline - DateTime.UtcNow).TotalSeconds);
            progress.Value = left;
            countdown.Text = $"Yanıt vermezseniz istek {Math.Ceiling(left):0} saniye sonra reddedilir.";
            if (left <= 0) Close();
        });
        _timer.Start();
        request.Withdrawn.Register(() => Dispatcher.UIThread.Post(() =>
        {
            _answered = true;
            Close();
        }));
        Opened += (_, _) => Notifications.Show("NetWorkers · Gelen istek", title);
    }

    private void Accept()
    {
        _answered = true;
        _request.Accept();
        Close();
    }

    private void Decline()
    {
        _answered = true;
        _request.Decline();
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        if (!_answered) _request.Decline();
        base.OnClosed(e);
    }
}
