namespace NetWorkers.Platform;

/// <summary>
/// Windows tarama kodları (PC/AT set 1, E0 önekli olanlar "genişletilmiş") ile Linux evdev tuş kodları arasında eşleme.
/// X sunucusunda (evdev/libinput sürücüsü) X tuş kodu = evdev kodu + 8'dir. Tuşlar fiziksel konumuyla taşınır; harf
/// karşılığını her zaman destek alanın klavye düzeni belirler (Windows sürümündeki gibi).
/// </summary>
public static class KeyMap
{
    // Genişletilmiş (E0) tarama kodu → evdev
    private static readonly Dictionary<int, int> Extended = new()
    {
        [0x1C] = 96,  // Keypad Enter
        [0x1D] = 97,  // Sağ Ctrl
        [0x35] = 98,  // Keypad /
        [0x37] = 99,  // Print Screen
        [0x38] = 100, // Sağ Alt (AltGr)
        [0x45] = 69,  // Num Lock (Windows kancası E0 bayrağıyla bildirir)
        [0x46] = 119, // Ctrl+Break
        [0x47] = 102, // Home
        [0x48] = 103, // Yukarı
        [0x49] = 104, // Page Up
        [0x4B] = 105, // Sol
        [0x4D] = 106, // Sağ
        [0x4F] = 107, // End
        [0x50] = 108, // Aşağı
        [0x51] = 109, // Page Down
        [0x52] = 110, // Insert
        [0x53] = 111, // Delete
        [0x5B] = 125, // Sol Windows
        [0x5C] = 126, // Sağ Windows
        [0x5D] = 127, // Menü
        [0x5E] = 116, // Güç
        [0x5F] = 142, // Uyku
        [0x63] = 143, // Uyan
        [0x10] = 165, // Önceki parça
        [0x19] = 163, // Sonraki parça
        [0x20] = 113, // Sessiz
        [0x21] = 140, // Hesap makinesi
        [0x22] = 164, // Oynat/Duraklat
        [0x24] = 166, // Durdur
        [0x2E] = 114, // Ses -
        [0x30] = 115, // Ses +
        [0x32] = 172, // Tarayıcı ana sayfa
        [0x65] = 217, // Ara
        [0x66] = 156, // Yer imleri
        [0x67] = 173, // Yenile
        [0x68] = 128, // Durdur (tarayıcı)
        [0x69] = 159, // İleri
        [0x6A] = 158, // Geri
        [0x6B] = 157, // Bilgisayarım
        [0x6C] = 155, // E-posta
        [0x6D] = 226, // Medya
    };

    // Genişletilmemiş, evdev koduyla aynı olmayan tarama kodları
    private static readonly Dictionary<int, int> Plain = new()
    {
        [0x54] = 99,  // Alt+SysRq
        [0x56] = 86,  // < > | (102. tuş; Türkçe Q klavyede de vardır)
        [0x57] = 87,  // F11
        [0x58] = 88,  // F12
        [0x59] = 117, // Keypad =
        [0x64] = 183, [0x65] = 184, [0x66] = 185, [0x67] = 186, [0x68] = 187, [0x69] = 188, // F13-F18
        [0x6A] = 189, [0x6B] = 190, [0x6C] = 191, [0x6D] = 192, [0x6E] = 193, [0x76] = 194, // F19-F24
        [0x70] = 93,  // Katakana/Hiragana
        [0x73] = 89,  // Ro
        [0x79] = 92,  // Henkan
        [0x7B] = 94,  // Muhenkan
        [0x7D] = 124, // Yen
        [0x7E] = 121, // Keypad ,
        [0xF1] = 122, // Hangul/Hanja
        [0xF2] = 123,
    };

    private static readonly Dictionary<int, (int Scan, bool Extended)> Reverse = BuildReverse();

    private static Dictionary<int, (int, bool)> BuildReverse()
    {
        var map = new Dictionary<int, (int, bool)>();
        for (var code = 1; code <= 0x53; code++) map[code] = (code, false);
        foreach (var (scan, evdev) in Plain) map.TryAdd(evdev, (scan, false));
        foreach (var (scan, evdev) in Extended)
        {
            if (scan == 0x45 || scan == 0x46) continue; // Num Lock ve Pause aşağıda
            map.TryAdd(evdev, (scan, true));
        }
        map[69] = (0x45, true);   // Num Lock: Windows kancası 0x45'i genişletilmiş bildirir
        map[119] = (0x45, false); // Pause: genişletilmemiş 0x45 ve VK_PAUSE
        map[99] = (0x37, true);   // Print Screen
        return map;
    }

    private const int VkPause = 0x13;
    private const int VkNumLock = 0x90;

    /// <summary>Windows'tan gelen tuşun evdev kodu; bilinmiyorsa 0.</summary>
    public static int ToEvdev(int scan, bool extended, int vk)
    {
        if (scan == 0x45) return vk == VkPause ? 119 : 69;
        if (scan == 0x1D && vk == VkPause) return 119; // Pause bazen Ctrl tarama koduyla gelir
        if (extended) return Extended.GetValueOrDefault(scan);
        if (scan is >= 1 and <= 0x53) return scan;
        return Plain.GetValueOrDefault(scan);
    }

    /// <summary>Bu cihazdaki evdev tuşunun Windows karşılığı (tarama kodu, genişletilmiş, sanal tuş).</summary>
    public static (int Scan, bool Extended, int Vk) FromEvdev(int evdev)
    {
        if (!Reverse.TryGetValue(evdev, out var sc)) return (0, false, 0);
        var vk = evdev switch
        {
            119 => VkPause,
            69 => VkNumLock,
            _ => VirtualKey(evdev),
        };
        return (sc.Scan, sc.Extended, vk);
    }

    /// <summary>
    /// Sanal tuş kodu (yalnızca tarama kodu boşsa ya da Pause/Num Lock ayrımında kullanılır). Harf tuşlarında ABD düzeni
    /// varsayılır; Windows tarafı tuşu tarama koduyla uyguladığı için doğru harfi kendi düzeni belirler.
    /// </summary>
    private static int VirtualKey(int evdev) => evdev switch
    {
        1 => 0x1B, 14 => 0x08, 15 => 0x09, 28 => 0x0D, 57 => 0x20,
        >= 2 and <= 10 => 0x31 + (evdev - 2), 11 => 0x30,
        >= 59 and <= 68 => 0x70 + (evdev - 59), 87 => 0x7A, 88 => 0x7B,
        29 => 0xA2, 97 => 0xA3, 42 => 0xA0, 54 => 0xA1, 56 => 0xA4, 100 => 0xA5, 125 => 0x5B, 126 => 0x5C, 127 => 0x5D,
        102 => 0x24, 103 => 0x26, 104 => 0x21, 105 => 0x25, 106 => 0x27, 107 => 0x23, 108 => 0x28, 109 => 0x22,
        110 => 0x2D, 111 => 0x2E, 58 => 0x14, 70 => 0x91, 99 => 0x2C,
        16 => 'Q', 17 => 'W', 18 => 'E', 19 => 'R', 20 => 'T', 21 => 'Y', 22 => 'U', 23 => 'I', 24 => 'O', 25 => 'P',
        30 => 'A', 31 => 'S', 32 => 'D', 33 => 'F', 34 => 'G', 35 => 'H', 36 => 'J', 37 => 'K', 38 => 'L',
        44 => 'Z', 45 => 'X', 46 => 'C', 47 => 'V', 48 => 'B', 49 => 'N', 50 => 'M',
        >= 71 and <= 73 => 0x67 + (evdev - 71), >= 75 and <= 77 => 0x64 + (evdev - 75), >= 79 and <= 81 => 0x61 + (evdev - 79),
        82 => 0x60, 83 => 0x6E, 55 => 0x6A, 74 => 0x6D, 78 => 0x6B, 98 => 0x6F, 96 => 0x0D,
        113 => 0xAD, 114 => 0xAE, 115 => 0xAF, 163 => 0xB0, 165 => 0xB1, 164 => 0xB3, 166 => 0xB2,
        _ => 0,
    };
}
