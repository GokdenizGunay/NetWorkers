using System.ComponentModel;
using System.Media;
using System.Windows;
using System.Windows.Threading;
using NetWorkers.Net;
using NetWorkers.Services;
using NetWorkers.Session;
using Wpf.Ui.Controls;

namespace NetWorkers.Views;

/// <summary>
/// Gelen istek penceresi. Her oturum burada açık onay gerektirir; süre dolarsa reddedilmiş sayılır. Enter/Boşluk ile yanlışlıkla
/// kabul edilmesin diye kabul düğmesine odaklanılmaz.
/// </summary>
public partial class IncomingRequestWindow : FluentWindow
{
    private readonly IncomingRequest _request;
    private readonly DispatcherTimer _timer;
    private readonly DateTime _deadline;
    private readonly CancellationTokenRegistration _withdrawn;
    private bool _answered;

    public IncomingRequestWindow(IncomingRequest request)
    {
        InitializeComponent();
        _request = request;
        _deadline = DateTime.UtcNow + request.Timeout;
        SourceInitialized += (_, _) => ThemeService.UpdateWindow(this);

        var peer = request.Peer;
        PeerAvatar.Key = peer.Id;
        PeerAvatar.Text = new PeerInfo { Id = peer.Id, Name = peer.Name }.Initials;
        if (request.WillShareMyScreen)
        {
            Headline.Text = $"{peer.Label} bu bilgisayarı kontrol etmek istiyor";
            Details.Text = "Kabul ederseniz ekranınızı görebilir, klavye ve farenizi kullanabilir. İzinleri oturum boyunca üst panelden değiştirebilir, " +
                           "Ctrl+Alt+K ile her an sonlandırabilirsiniz.";
        }
        else
        {
            Headline.Text = $"{peer.Label} sizden destek istiyor";
            Details.Text = "Kabul ederseniz bu kişinin ekranını görür ve izin verdiği ölçüde yardım edebilirsiniz.";
        }
        CodeText.Text = $"Cihaz: {peer.DeviceCode ?? "bilinmiyor"} · Bağlantı kodu: {peer.SessionCode}";

        _timer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += (_, _) =>
        {
            var left = (_deadline - DateTime.UtcNow).TotalSeconds;
            TimeBar.Value = Math.Max(0, left / request.Timeout.TotalSeconds * 100);
        };
        _timer.Start();

        _withdrawn = request.Withdrawn.Register(() => Dispatcher.BeginInvoke(() =>
        {
            _answered = true;
            Close();
        }));

        Loaded += (_, _) =>
        {
            SystemSounds.Asterisk.Play();
            Activate();
            DeclineButton.Focus();
        };
    }

    private void OnAcceptClicked(object sender, RoutedEventArgs e)
    {
        _answered = true;
        _request.Accept();
        Close();
    }

    private void OnDeclineClicked(object sender, RoutedEventArgs e)
    {
        _answered = true;
        _request.Decline();
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Kapatma düğmesi reddetmek demektir.
        if (!_answered) _request.Decline();
        _timer.Stop();
        _withdrawn.Dispose();
        base.OnClosing(e);
    }
}
