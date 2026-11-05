using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Wpf.Ui.Controls;
using Xunit;

namespace NetWorkers.Tests;

/// <summary>XAML'daki simge adları derlemede denetlenmez; yanlış bir ad pencereyi çalışma anında açtırmaz.</summary>
public class XamlSymbolTests
{
    private static string SourceRoot([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "NetWorkers"));

    /// <summary>Kaynak koddaki bütün simgeler: XAML'daki adlar ve koddaki SymbolRegular.X kullanımları.</summary>
    private static IEnumerable<(string File, string Name)> UsedSymbols()
    {
        var xaml = new Regex(@"Symbol=""(\w+)""|\{ui:SymbolIcon (\w+)\}");
        var code = new Regex(@"SymbolRegular\.(\w+)");
        foreach (var file in Directory.EnumerateFiles(SourceRoot(), "*.*", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")) continue;
            var pattern = file.EndsWith(".xaml", StringComparison.Ordinal) ? xaml : file.EndsWith(".cs", StringComparison.Ordinal) ? code : null;
            if (pattern == null) continue;
            foreach (Match match in pattern.Matches(File.ReadAllText(file)))
                yield return (Path.GetFileName(file), match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value);
        }
    }

    [Fact]
    public void AllSymbolNames_Exist()
    {
        var missing = UsedSymbols().Where(s => !Enum.TryParse<SymbolRegular>(s.Name, out _)).Select(s => $"{s.File}: {s.Name}").ToList();
        Assert.True(missing.Count == 0, string.Join(Environment.NewLine, missing));
    }

    /// <summary>
    /// WPF-UI simge kodunu 16 bite kırpar: U+FFFF üstündeki bir simge başka bir karakter olarak çizilir (GlobeProhibited24 "н" görünüyordu).
    /// Derleme ve çalışma hatası vermediği için burada yakalanır.
    /// </summary>
    [Fact]
    public void AllSymbols_DrawableByWpfUi()
    {
        var bad = UsedSymbols().Where(s => Enum.TryParse<SymbolRegular>(s.Name, out var value) && Convert.ToInt32(value) > 0xFFFF)
            .Select(s => $"{s.File}: {s.Name}").Distinct().ToList();
        Assert.True(bad.Count == 0, string.Join(Environment.NewLine, bad));
    }
}
