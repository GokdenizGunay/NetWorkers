using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace NetWorkers.Core;

public enum AppThemeMode
{
    System,
    Light,
    Dark,
}

/// <summary>Bu cihazın ağdaki durumu: destek verebilir mi, destek alabilir mi.</summary>
public enum SupportRole
{
    /// <summary>Hem destek verir hem destek alır.</summary>
    Both,
    /// <summary>Yalnızca başkalarına destek verir; ekranı paylaşılamaz.</summary>
    SupporterOnly,
    /// <summary>Yalnızca destek alır; başkalarının ekranına bağlanamaz.</summary>
    ReceiverOnly,
}

public enum VideoQuality
{
    /// <summary>Düşük bant genişliği, büyük ekranlarda yarı çözünürlük.</summary>
    Smooth,
    Balanced,
    /// <summary>Yüksek bit hızı; hızlı ağlar için.</summary>
    High,
}

/// <summary>
/// Uygulama ayarları. Profil dosyası yoktur: ayarlar bu cihazda %AppData%\NetWorkers\settings.json içinde tutulur
/// ve değiştikçe yazılır.
/// </summary>
public partial class AppSettings : ObservableObject
{
    /// <summary>Kullanıcının adı; boşsa ilk giriş henüz yapılmamıştır.</summary>
    [ObservableProperty] private string _displayName = "";
    [ObservableProperty] private SupportRole _role = SupportRole.Both;
    [ObservableProperty] private AppThemeMode _theme = AppThemeMode.System;
    [ObservableProperty] private bool _animationsEnabled = true;
    [ObservableProperty] private bool _runInBackground = true;
    [ObservableProperty] private bool _backgroundHintShown;
    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private VideoQuality _quality = VideoQuality.Balanced;
    /// <summary>Cihaz sahibi bıraktıktan kaç saniye sonra kontrol destekçiye döner.</summary>
    [ObservableProperty] private int _handoverSeconds = 2;
    [ObservableProperty] private double _windowWidth = 980;
    [ObservableProperty] private double _windowHeight = 660;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public const int MaxHandoverSeconds = 30;

    private readonly object _saveGate = new();
    private string? _path;
    private Timer? _saveLater;
    private volatile bool _savePending;

    public static AppSettings Load(string path)
    {
        AppSettings? settings = null;
        try
        {
            if (File.Exists(path)) settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllBytes(path), Options);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error("Ayarlar okunamadı; varsayılanlar kullanılıyor", ex);
        }
        settings ??= new AppSettings();
        settings.HandoverSeconds = Math.Clamp(settings.HandoverSeconds, 0, MaxHandoverSeconds);
        settings._path = path;
        settings.PropertyChanged += (_, e) => settings.OnChanged(e.PropertyName);
        return settings;
    }

    private void OnChanged(string? name)
    {
        // Pencere boyutlandırılırken her adımda diske yazılmaz.
        if (name is nameof(WindowWidth) or nameof(WindowHeight))
        {
            _savePending = true;
            _saveLater ??= new Timer(_ => Flush());
            _saveLater.Change(500, Timeout.Infinite);
            return;
        }
        Save();
    }

    /// <summary>Bekleyen değişiklikleri hemen yazar (uygulama kapanırken).</summary>
    public void Flush()
    {
        if (_savePending) Save();
    }

    private void Save()
    {
        if (_path == null) return;
        lock (_saveGate)
        {
            _savePending = false;
            try
            {
                var temp = _path + ".tmp";
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(this, Options));
                File.Move(temp, _path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Error("Ayarlar kaydedilemedi", ex);
            }
        }
    }
}
