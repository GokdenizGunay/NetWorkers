using NetWorkers.Core;

namespace NetWorkers.Session;

/// <summary>Bir verinin hangi yönde akabileceği. "Benden" ifadesi destek alanın bakışındadır.</summary>
public enum ShareDirection
{
    /// <summary>Benden destekçiye.</summary>
    HostToSupporter,
    /// <summary>Destekçiden bana.</summary>
    SupporterToHost,
    /// <summary>Çift yönlü.</summary>
    Both,
}

/// <summary>
/// Destek alanın oturum sırasında canlı olarak değiştirdiği izinler. Karar her zaman destek alan tarafta
/// uygulanır: destekçi tarafının arayüzü yalnızca yansıtır; değiştirilmiş bir istemci izni aşamaz.
/// </summary>
public sealed record SessionPermissions
{
    public bool Screen { get; init; } = true;
    public bool Keyboard { get; init; } = true;
    public bool Mouse { get; init; } = true;
    public bool Files { get; init; } = true;
    public ShareDirection FilesDirection { get; init; } = ShareDirection.Both;
    public bool Clipboard { get; init; } = true;
    public ShareDirection ClipboardDirection { get; init; } = ShareDirection.Both;
    public bool Audio { get; init; } = true;
    public ShareDirection AudioDirection { get; init; } = ShareDirection.HostToSupporter;

    /// <summary>
    /// Destekçi UAC, kilit ve Ctrl+Alt+Del ekranlarını görüp kullanabilir. Yalnızca NetWorkers hizmeti çalışırken doğru olur ve kararı
    /// yardımcı uygular; burada destekçiye bildirmek için bulunur. Bu alanı göndermeyen eski sürümlerde ve Pardus'ta kapalı sayılır.
    /// </summary>
    public bool SecureDesktop { get; init; }

    private static bool FromHost(bool enabled, ShareDirection d) => enabled && d != ShareDirection.SupporterToHost;
    private static bool FromSupporter(bool enabled, ShareDirection d) => enabled && d != ShareDirection.HostToSupporter;

    public bool FilesFromHost => FromHost(Files, FilesDirection);
    public bool FilesFromSupporter => FromSupporter(Files, FilesDirection);
    public bool ClipboardFromHost => FromHost(Clipboard, ClipboardDirection);
    public bool ClipboardFromSupporter => FromSupporter(Clipboard, ClipboardDirection);
    public bool AudioFromHost => FromHost(Audio, AudioDirection);
    public bool AudioFromSupporter => FromSupporter(Audio, AudioDirection);
}

/// <summary>Cihaz durumuna ("Sadece destekçi", "Sadece destek alıcı") göre hangi isteğin yapılabileceği.</summary>
public static class RoleRules
{
    /// <summary><paramref name="requester"/>, <paramref name="target"/> cihazına <paramref name="kind"/> isteği gönderebilir mi; değilse neden.</summary>
    public static string? WhyNot(SessionKind kind, SupportRole requester, SupportRole target) => kind switch
    {
        SessionKind.RequestSupport when requester == SupportRole.SupporterOnly => "Durumunuz \"Sadece destekçi\" olduğu için destek isteyemezsiniz.",
        SessionKind.RequestSupport when target == SupportRole.ReceiverOnly => "Bu cihaz \"Sadece destek alıcı\" durumunda; destek veremez.",
        SessionKind.RequestControl when requester == SupportRole.ReceiverOnly => "Durumunuz \"Sadece destek alıcı\" olduğu için başka bir cihazı kontrol edemezsiniz.",
        SessionKind.RequestControl when target == SupportRole.SupporterOnly => "Bu cihaz \"Sadece destekçi\" durumunda; kontrol edilemez.",
        _ => null,
    };
}
