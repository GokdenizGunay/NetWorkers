using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using NetWorkers.Core;
using NetWorkers.Services;
using NetWorkers.Session;
using Xunit;
using Xunit.Abstractions;

namespace NetWorkers.Tests;

/// <summary>
/// Gerçek masaüstünde çalışan sınamalar. Yalnızca NW_DESKTOP_TESTS=1 iken çalışır: kendi penceresini öne alır, imleci oynatır
/// ve panoya yazar (eski pano metni geri konur).
/// </summary>
public sealed class DesktopTests(ITestOutputHelper output)
{
    private static bool Enabled => Environment.GetEnvironmentVariable("NW_DESKTOP_TESTS") == "1";

    private static void RunSta(Action<Dispatcher> body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                body(Dispatcher.CurrentDispatcher);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private static void Pump(Dispatcher dispatcher, int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(ms), DispatcherPriority.Background, (_, _) => frame.Continue = false, dispatcher);
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
    }

    [Fact]
    public void Clipboard_Sends_Applies_AndDoesNotEcho()
    {
        if (!Enabled) return;
        RunSta(dispatcher =>
        {
            string? saved = System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : null;
            var sent = new List<byte[]>();
            var link = new ClipboardLink(dispatcher, () => true, () => true, sent.Add);
            Pump(dispatcher, 100);

            System.Windows.Clipboard.SetDataObject("NetWorkers pano sınaması ğüşıöç", true);
            Pump(dispatcher, 500);
            Assert.Single(sent);
            Assert.Equal(NetWorkers.Session.Frame.Clipboard, sent[0][0]);

            // Karşıdan gelen içerik panoya yazılır ve geri gönderilmez.
            var incoming = System.Text.Encoding.UTF8.GetBytes("karşıdan gelen");
            var frame = new byte[2 + incoming.Length];
            frame[0] = NetWorkers.Session.Frame.Clipboard;
            frame[1] = 1;
            incoming.CopyTo(frame, 2);
            link.OnFrame(frame);
            Pump(dispatcher, 500);
            Assert.Equal("karşıdan gelen", System.Windows.Clipboard.GetText());
            Assert.Single(sent);

            link.Dispose();
            Pump(dispatcher, 50);
            if (saved != null) System.Windows.Clipboard.SetDataObject(saved, true);
        });
    }

    [Fact]
    public async Task Injection_TypesAndClicks_InARealWindow_AndRespectsPermissions()
    {
        if (!Enabled) return;
        var root = Path.Combine(Path.GetTempPath(), "nw-desk-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(root);
        var a = new SessionManager(Identity.CreateNew(), () => "a", () => SupportRole.Both, () => VideoQuality.Smooth, null, root, installGuard: false);
        var bIdentity = Identity.CreateNew();
        var b = new SessionManager(bIdentity, () => "b", () => SupportRole.Both, () => VideoQuality.Smooth, null, root, installGuard: false);
        a.Start();
        b.Start();
        b.IncomingRequested += r => r.Accept();
        var outcome = await a.RequestAsync(bIdentity.Id, IPAddress.Loopback, b.Port, SessionKind.RequestControl, CancellationToken.None);
        Assert.Equal(RequestStatus.Accepted, outcome.Status);
        while (a.Active == null || b.Active == null) await Task.Delay(10);
        var viewer = (ViewerSession)a.Active;
        var host = (HostSession)b.Active;
        var monitor = host.CurrentMonitor!;

        RunSta(dispatcher =>
        {
            var clicks = 0;
            var box = new TextBox { FontSize = 30 };
            var button = new Button { Content = "tıkla", Height = 200 };
            button.Click += (_, _) => clicks++;
            var panel = new DockPanel();
            DockPanel.SetDock(button, Dock.Bottom);
            panel.Children.Add(button);
            panel.Children.Add(box);
            var window = new Window { Width = 500, Height = 400, Topmost = true, Content = panel, WindowStartupLocation = WindowStartupLocation.CenterScreen };
            window.Show();
            var handle = new WindowInteropHelper(window).Handle;
            Pump(dispatcher, 200);
            SetForegroundWindow(handle);
            window.Activate();

            // Metin kutusuna destekçi gibi tıkla.
            GetWindowRect(handle, out var rect);
            int cx = (rect.Left + rect.Right) / 2 - monitor.X;
            viewer.SendMouseMove(cx, rect.Top + 90 - monitor.Y);
            Pump(dispatcher, 150);
            viewer.SendMouseButton(0, true, cx, rect.Top + 90 - monitor.Y);
            viewer.SendMouseButton(0, false, cx, rect.Top + 90 - monitor.Y);
            Pump(dispatcher, 300);
            if (GetForegroundWindow() != handle)
            {
                output.WriteLine("Pencere öne alınamadı; sınama atlandı.");
                window.Close();
                return;
            }

            // A (0x1E) ve B (0x30) tuşları: tarama kodu ile.
            foreach (var scan in new[] { 0x1E, 0x30 })
            {
                viewer.SendKey(scan, false, 0, false);
                viewer.SendKey(scan, false, 0, true);
            }
            Pump(dispatcher, 400);
            output.WriteLine("Yazılan: " + box.Text);
            Assert.Equal(2, box.Text.Length);

            // Cihaz sahibi araya girerse destekçinin tuşu işlemez; 2 sn sonra yeniden işler.
            host.SimulateLocalInput();
            viewer.SendKey(0x1E, false, 0, false);
            viewer.SendKey(0x1E, false, 0, true);
            Pump(dispatcher, 300);
            Assert.Equal(2, box.Text.Length);
            Pump(dispatcher, 2000);
            viewer.SendKey(0x1E, false, 0, false);
            viewer.SendKey(0x1E, false, 0, true);
            Pump(dispatcher, 300);
            Assert.Equal(3, box.Text.Length);
            box.Text = "ab";

            // Klavye izni kapanınca destek alan uygulamaz. Değiştirilmiş istemciyi taklit etmek için izin destekçiye ulaşmadan gönderilir.
            host.UpdatePermissions(host.CurrentPermissions with { Keyboard = false });
            viewer.SendKey(0x1E, false, 0, false);
            viewer.SendKey(0x1E, false, 0, true);
            Pump(dispatcher, 400);
            Assert.Equal(2, box.Text.Length);

            // Fare ile düğmeye tıkla.
            var by = rect.Bottom - 100 - monitor.Y;
            viewer.SendMouseMove(cx, by);
            Pump(dispatcher, 150);
            viewer.SendMouseButton(0, true, cx, by);
            viewer.SendMouseButton(0, false, cx, by);
            Pump(dispatcher, 300);
            Assert.Equal(1, clicks);

            // Fare izni kapalıyken tıklama geçmez.
            host.UpdatePermissions(host.CurrentPermissions with { Mouse = false });
            Pump(dispatcher, 150);
            viewer.SendMouseButton(0, true, cx, by);
            viewer.SendMouseButton(0, false, cx, by);
            Pump(dispatcher, 300);
            Assert.Equal(1, clicks);
            window.Close();
        });
        a.Dispose();
        b.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
}
