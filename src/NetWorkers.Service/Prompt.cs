using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using NetWorkers.Input;
using NetWorkers.Secure;

namespace NetWorkers.Service;

internal enum PromptKind : byte
{
    /// <summary>Karşı taraf bu bilgisayarı kontrol etmek istiyor.</summary>
    Incoming,
    /// <summary>Bu cihazdan "Destek iste" denildi.</summary>
    RequestSupport,
}

/// <summary>Onay penceresinde gösterilenler. Ad ve cihaz karşı taraftan gelir: güvenilmez metindir.</summary>
internal sealed record PromptData(string Name, string Device, string Code, bool Dark, PromptKind Kind)
{
    public byte[] Encode() => PipeWire.Pack(w =>
    {
        w.Write(Name);
        w.Write(Device);
        w.Write(Code);
        w.Write(Dark);
        w.Write((byte)Kind);
    });

    public static PromptData Decode(byte[] data)
    {
        using var reader = PipeWire.Unpack(data);
        return new PromptData(reader.ReadString(), reader.ReadString(), reader.ReadString(), reader.ReadBoolean(), (PromptKind)reader.ReadByte());
    }

    /// <summary>Satır sonu, denetim ve yön değiştirme karakterlerini atar: ad, pencerenin kendi metni gibi görünemez.</summary>
    public static string Clean(string? text, int max, string fallback)
    {
        var result = new StringBuilder();
        foreach (var rune in (text ?? "").EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned) continue;
            if (Rune.IsWhiteSpace(rune) && (result.Length == 0 || result[^1] == ' ')) continue;
            if (result.Length + rune.Utf16SequenceLength > max)
            {
                result.Append('…');
                break;
            }
            result.Append(Rune.IsWhiteSpace(rune) ? " " : rune.ToString());
        }
        var clean = result.ToString().Trim();
        return clean.Length == 0 ? fallback : clean;
    }
}

/// <summary>
/// Hizmetin onay penceresi. SYSTEM yetkisiyle çalışır: aynı kullanıcının programları ona tıklama ya da mesaj gönderemez, UIAccess
/// sayesinde üzerini de örtemez. Ayrıca yalnızca fiziksel fare ve klavye kabul edilir (<see cref="HostInputGuard"/>).
/// </summary>
internal sealed class Prompt : Form
{
    public const int TimeoutMs = 30_000;
    public const int Approved = 42;
    private const int Declined = 0;
    /// <summary>Pencere tam o sırada yapılan bir tıklamanın ya da basılan tuşun altında açılırsa onay sayılmasın.</summary>
    private const int ArmDelayMs = 700;

    private readonly PromptData _data;
    private readonly long _start = Environment.TickCount64;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 50 };
    private readonly PromptButton _decline;
    private readonly PromptButton _accept;
    private readonly Font _title, _headline, _body, _small;
    private readonly Bitmap _logo;
    private readonly string _headlineText, _bodyText, _codeText;
    private readonly float _scale;
    private readonly Color _back, _foot, _primary, _secondary, _tertiary;
    private Rectangle _headlineBox, _bodyBox, _codeBox;
    private int _footTop;
    private int _result = Declined;

    private int S(float value) => (int)Math.Round(value * _scale);

    public static int Run()
    {
        var input = Console.OpenStandardInput();
        if (PipeWire.Read(input) is not { Type: 1 } message) return Declined;
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        using var guard = new HostInputGuard();
        guard.Start();
        using var prompt = new Prompt(PromptData.Decode(message.Payload));
        _ = prompt.Handle;
        // İstek geri çekilirse ya da hizmet durursa stdin kapanır.
        new Thread(() =>
        {
            input.ReadByte();
            try
            {
                prompt.BeginInvoke(() => prompt.Finish(Declined));
            }
            catch (InvalidOperationException)
            {
            }
        }) { IsBackground = true }.Start();
        Application.Run(prompt);
        return prompt._result;
    }

    internal Prompt(PromptData data)
    {
        _data = data;
        var screen = Screen.PrimaryScreen ?? Screen.AllScreens[0];
        _scale = DpiOf(screen) / 96f;
        (_back, _foot, _primary, _secondary, _tertiary) = data.Dark
            ? (Color.FromArgb(0x20, 0x22, 0x26), Color.FromArgb(0x19, 0x1B, 0x1E), Color.White, Color.FromArgb(0xC8, 0xCB, 0xD0), Color.FromArgb(0x92, 0x97, 0x9F))
            : (Color.FromArgb(0xEC, 0xEE, 0xF2), Color.FromArgb(0xE0, 0xE3, 0xE9), Color.FromArgb(0x1B, 0x1D, 0x21), Color.FromArgb(0x50, 0x55, 0x5D), Color.FromArgb(0x74, 0x7A, 0x84));

        // UAC ve kilit ekranı onayın parçası olduğu için burada kısaca da olsa yazılı kalmalı.
        const string scope = "Ekranınızı görür, klavye ve farenizi kullanır. Yönetici onayı ve kilit ekranı da dahil. Bitirmek için Ctrl+Alt+K.";
        (_headlineText, _bodyText) = data.Kind switch
        {
            PromptKind.RequestSupport => ($"{data.Name} bağlansın mı?", scope),
            _ => ($"{data.Name} bağlanmak istiyor", scope),
        };
        _codeText = string.Join(" · ", new[] { NetWorkers.Core.DeviceCode.Label(data.Device), data.Code.Length > 0 ? "Kod: " + data.Code : "" }.Where(t => t.Length > 0));

        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = true;
        TopMost = true;
        KeyPreview = true;
        DoubleBuffered = true;
        Text = "NetWorkers isteği";
        AccessibleDescription = _headlineText + ". " + _bodyText + " " + _codeText;
        BackColor = _back;
        using (var stream = typeof(Prompt).Assembly.GetManifestResourceStream("networkers.png")!) _logo = new Bitmap(stream);

        Font Make(float px, FontStyle style = FontStyle.Regular) =>
            new(style == FontStyle.Bold ? "Segoe UI Semibold" : "Segoe UI", px * _scale, FontStyle.Regular, GraphicsUnit.Pixel);
        _title = Make(12);
        _headline = Make(18, FontStyle.Bold);
        _body = Make(13.5f);
        _small = Make(12);

        var width = S(480);
        var left = S(90);
        var textWidth = width - left - S(24);
        var y = S(50);
        _headlineBox = Measure(_headlineText, _headline, ref y, S(8));
        _bodyBox = Measure(_bodyText, _body, ref y, S(10));
        _codeBox = Measure(_codeText, _small, ref y, S(18));
        _footTop = y + S(3);
        ClientSize = new Size(width, _footTop + S(66));
        var area = screen.WorkingArea;
        Location = new Point(area.X + (area.Width - Width) / 2, area.Y + (area.Height - Height) / 2);

        Rectangle Measure(string text, Font font, ref int top, int gap)
        {
            var size = TextRenderer.MeasureText(text, font, new Size(textWidth, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            var box = new Rectangle(left, top, textWidth, size.Height);
            top += size.Height + gap;
            return box;
        }

        var half = (width - S(48) - S(10)) / 2;
        _decline = new PromptButton("Reddet", false, data.Dark, _body) { Bounds = new Rectangle(S(24), _footTop + S(16), half, S(34)), BackColor = _foot };
        _accept = new PromptButton(data.Kind == PromptKind.RequestSupport ? "İzin ver" : "Kabul et", true, data.Dark, _body)
        {
            Bounds = new Rectangle(S(34) + half, _footTop + S(16), half, S(34)),
            BackColor = _foot,
        };
        if (data.Kind == PromptKind.RequestSupport) _decline.Text = "Vazgeç";
        _decline.Click += (_, _) => Finish(Declined);
        _accept.Click += (_, _) => Finish(Approved);
        Controls.Add(_decline);
        Controls.Add(_accept);
        ActiveControl = _decline;

        _timer.Tick += (_, _) =>
        {
            if (Environment.TickCount64 - _start >= TimeoutMs) Finish(Declined);
            else Invalidate(new Rectangle(0, _footTop - S(3), Width, S(3)));
        };
        _timer.Start();
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape) Finish(Declined);
        };
    }

    private void Finish(int result)
    {
        if (result == Approved && Environment.TickCount64 - _start < ArmDelayMs) return;
        _result = result;
        _timer.Stop();
        Close();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Activate();
        _decline.Focus();
        System.Media.SystemSounds.Asterisk.Play();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= 0x20000; // CS_DROPSHADOW
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        var round = 2;
        DwmSetWindowAttribute(Handle, 33 /* WINDOW_CORNER_PREFERENCE */, ref round, 4);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.DrawImage(_logo, new Rectangle(S(14), S(11), S(16), S(16)));
        TextRenderer.DrawText(g, "NetWorkers", _title, new Point(S(36), S(10)), _secondary);
        g.DrawImage(_logo, new Rectangle(S(24), S(52), S(50), S(50)));
        const TextFormatFlags flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;
        TextRenderer.DrawText(g, _headlineText, _headline, _headlineBox, _primary, flags);
        TextRenderer.DrawText(g, _bodyText, _body, _bodyBox, _secondary, flags);
        TextRenderer.DrawText(g, _codeText, _small, _codeBox, _tertiary, flags);
        using var foot = new SolidBrush(_foot);
        g.FillRectangle(foot, 0, _footTop, Width, Height - _footTop);
        var left = 1 - Math.Clamp((Environment.TickCount64 - _start) / (float)TimeoutMs, 0, 1);
        using var bar = new SolidBrush(Color.FromArgb(0x0F, 0x6C, 0xBD));
        g.FillRectangle(bar, 0, _footTop - S(3), Width * left, S(3));
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        // Başlık bölgesinden taşınabilir.
        if (m.Msg != 0x0084 /* WM_NCHITTEST */) return;
        var point = PointToClient(new Point((short)(m.LParam.ToInt64() & 0xFFFF), (short)((m.LParam.ToInt64() >> 16) & 0xFFFF)));
        if (point.Y < S(40)) m.Result = 2; // HTCAPTION
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _logo.Dispose();
            foreach (var font in new[] { _title, _headline, _body, _small }) font.Dispose();
        }
        base.Dispose(disposing);
    }

    internal static float DpiOf(Screen screen)
    {
        var center = new Point(screen.Bounds.X + screen.Bounds.Width / 2, screen.Bounds.Y + screen.Bounds.Height / 2);
        return GetDpiForMonitor(MonitorFromPoint(center, 2), 0, out var dpi, out _) == 0 ? dpi : 96;
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Point point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
}

/// <summary>Uygulamanın düğme görünümü.</summary>
internal sealed class PromptButton : Button
{
    private readonly bool _primary;
    private readonly bool _dark;
    private bool _hover;

    public PromptButton(string text, bool primary, bool dark, Font font)
    {
        Text = text;
        Font = font;
        _primary = primary;
        _dark = dark;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        MouseEnter += (_, _) => Hover(true);
        MouseLeave += (_, _) => Hover(false);
    }

    private void Hover(bool on)
    {
        _hover = on;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var fill = _primary
            ? _hover ? Color.FromArgb(0x1A, 0x7A, 0xCF) : Color.FromArgb(0x0F, 0x6C, 0xBD)
            : _dark ? _hover ? Color.FromArgb(0x3A, 0x3D, 0x43) : Color.FromArgb(0x30, 0x33, 0x38)
                    : _hover ? Color.White : Color.FromArgb(0xF4, 0xF5, 0xF7);
        var box = new RectangleF(1, 1, Width - 3, Height - 3);
        using var path = Rounded(box, Height / 7f);
        using var brush = new SolidBrush(fill);
        g.FillPath(brush, path);
        using var border = Focused
            ? new Pen(_dark ? Color.White : Color.FromArgb(0x1B, 0x1D, 0x21), Math.Max(1.5f, Height / 22f))
            : new Pen(Color.FromArgb(_primary ? 0 : 40, _dark ? Color.White : Color.Black));
        g.DrawPath(border, path);
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, _primary || _dark ? Color.White : Color.FromArgb(0x1B, 0x1D, 0x21),
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }

    internal static System.Drawing.Drawing2D.GraphicsPath Rounded(RectangleF box, float radius)
    {
        var path = new System.Drawing.Drawing2D.GraphicsPath();
        var d = radius * 2;
        path.AddArc(box.X, box.Y, d, d, 180, 90);
        path.AddArc(box.Right - d, box.Y, d, d, 270, 90);
        path.AddArc(box.Right - d, box.Bottom - d, d, d, 0, 90);
        path.AddArc(box.X, box.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
