using Avalonia.Input;

namespace NetWorkers.Views;

/// <summary>
/// Avalonia'nın fiziksel tuş adlarından evdev koduna eşleme. Yalnızca X klavye yakalaması kullanılamadığında (ör. Wayland ya da
/// geliştirme sırasında Windows) devreye girer; o durumda pencere yöneticisinin kısayolları (Alt+Tab) karşıya gitmez.
/// </summary>
public static class PhysicalKeys
{
    private static readonly Dictionary<string, int> Map = Build();

    private static Dictionary<string, int> Build()
    {
        var m = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["Escape"] = 1, ["Minus"] = 12, ["Equal"] = 13, ["Backspace"] = 14, ["Tab"] = 15,
            ["BracketLeft"] = 26, ["BracketRight"] = 27, ["Enter"] = 28, ["ControlLeft"] = 29,
            ["Semicolon"] = 39, ["Quote"] = 40, ["Backquote"] = 41, ["ShiftLeft"] = 42, ["Backslash"] = 43,
            ["Comma"] = 51, ["Period"] = 52, ["Slash"] = 53, ["ShiftRight"] = 54, ["NumPadMultiply"] = 55,
            ["AltLeft"] = 56, ["Space"] = 57, ["CapsLock"] = 58, ["NumLock"] = 69, ["ScrollLock"] = 70,
            ["NumPad7"] = 71, ["NumPad8"] = 72, ["NumPad9"] = 73, ["NumPadSubtract"] = 74,
            ["NumPad4"] = 75, ["NumPad5"] = 76, ["NumPad6"] = 77, ["NumPadAdd"] = 78,
            ["NumPad1"] = 79, ["NumPad2"] = 80, ["NumPad3"] = 81, ["NumPad0"] = 82, ["NumPadDecimal"] = 83,
            ["IntlBackslash"] = 86, ["F11"] = 87, ["F12"] = 88, ["IntlRo"] = 89,
            ["NumPadEnter"] = 96, ["ControlRight"] = 97, ["NumPadDivide"] = 98, ["PrintScreen"] = 99, ["AltRight"] = 100,
            ["Home"] = 102, ["ArrowUp"] = 103, ["PageUp"] = 104, ["ArrowLeft"] = 105, ["ArrowRight"] = 106,
            ["End"] = 107, ["ArrowDown"] = 108, ["PageDown"] = 109, ["Insert"] = 110, ["Delete"] = 111,
            ["AudioVolumeMute"] = 113, ["AudioVolumeDown"] = 114, ["AudioVolumeUp"] = 115, ["NumPadEqual"] = 117,
            ["Pause"] = 119, ["NumPadComma"] = 121, ["IntlYen"] = 124, ["MetaLeft"] = 125, ["MetaRight"] = 126,
            ["ContextMenu"] = 127,
        };
        for (var i = 1; i <= 9; i++) m[$"Digit{i}"] = 1 + i;
        m["Digit0"] = 11;
        var rows = new[] { ("QWERTYUIOP", 16), ("ASDFGHJKL", 30), ("ZXCVBNM", 44) };
        foreach (var (letters, start) in rows)
            for (var i = 0; i < letters.Length; i++) m[$"Key{letters[i]}"] = start + i;
        for (var i = 1; i <= 10; i++) m[$"F{i}"] = 58 + i;
        return m;
    }

    public static int ToEvdev(PhysicalKey key) => Map.GetValueOrDefault(key.ToString());
}
