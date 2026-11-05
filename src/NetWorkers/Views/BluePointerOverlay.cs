using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace NetWorkers.Views;

/// <summary>
/// Destek alanın ekranında destekçinin mavi oku. Yalnızca gösterir: tıklamaları ve imleci altına geçirir, odak almaz. Ekran yakalamaya girmez;
/// destekçi kendi ekranında aynı imleci gecikmesiz çizer, görüntüde ikinci kez görmez. Taşımak yerleşim hesabı gerektirmez, yalnızca pencere yerini değiştirir.
/// </summary>
public sealed class BluePointerOverlay : IDisposable
{
    private readonly Image _image = new() { Source = BlueCursors.Arrow, Stretch = Stretch.Fill, Opacity = BlueCursors.Opacity, IsHitTestVisible = false };
    private HwndSource? _source;
    private bool _visible;
    private int _size;

    /// <summary>Verilen fiziksel ekran konumunda gösterir.</summary>
    public void MoveTo(int x, int y)
    {
        var handle = EnsureSource();
        var dpi = GetDpiForWindow(handle);
        _size = (int)Math.Round(BlueCursors.Size * (dpi == 0 ? 96 : dpi) / 96.0);
        var hot = BlueCursors.HotspotFor(_size);
        SetWindowPos(handle, HwndTopmost, x - (int)hot.X, y - (int)hot.Y, _size, _size, SwpNoActivate | SwpShowWindow);
        _visible = true;
    }

    public void Hide()
    {
        if (!_visible || _source == null) return;
        _visible = false;
        SetWindowPos(_source.Handle, IntPtr.Zero, 0, 0, 0, 0, SwpNoActivate | SwpNoMove | SwpNoSize | SwpNoZOrder | SwpHideWindow);
    }

    /// <summary>Tam ekran uygulamalar öne geçerse yeniden en üste alır.</summary>
    public void KeepOnTop()
    {
        if (_visible && _source != null) SetWindowPos(_source.Handle, HwndTopmost, 0, 0, 0, 0, SwpNoActivate | SwpNoMove | SwpNoSize);
    }

    private IntPtr EnsureSource()
    {
        if (_source != null) return _source.Handle;
        _source = new HwndSource(new HwndSourceParameters("NetWorkersBluePointer")
        {
            Width = (int)BlueCursors.Size,
            Height = (int)BlueCursors.Size,
            WindowStyle = unchecked((int)WsPopup),
            ExtendedWindowStyle = (int)(WsExTransparent | WsExToolWindow | WsExNoActivate | WsExTopmost),
            UsesPerPixelOpacity = true,
        })
        {
            RootVisual = _image,
        };
#if DEBUG
        if (Environment.GetEnvironmentVariable("NW_FRAME_CAPTURABLE") != "1")
#endif
        if (Environment.OSVersion.Version.Build >= 19041) SetWindowDisplayAffinity(_source.Handle, WdaExcludeFromCapture);
        return _source.Handle;
    }

    public void Dispose()
    {
        _source?.Dispose();
        _source = null;
    }

    private const uint WsPopup = 0x80000000;
    private const long WsExTopmost = 0x08;
    private const long WsExTransparent = 0x20;
    private const long WsExToolWindow = 0x80;
    private const long WsExNoActivate = 0x08000000;
    private const uint WdaExcludeFromCapture = 0x11;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpHideWindow = 0x0080;
    private static readonly IntPtr HwndTopmost = new(-1);

    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
}
