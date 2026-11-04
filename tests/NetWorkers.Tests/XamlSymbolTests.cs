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

    [Fact]
    public void AllSymbolNames_Exist()
    {
        var pattern = new Regex(@"Symbol=""(\w+)""|\{ui:SymbolIcon (\w+)\}");
        var missing = new List<string>();
        foreach (var file in Directory.EnumerateFiles(SourceRoot(), "*.xaml", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")) continue;
            foreach (Match match in pattern.Matches(File.ReadAllText(file)))
            {
                var name = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
                if (!Enum.TryParse<SymbolRegular>(name, out _)) missing.Add($"{Path.GetFileName(file)}: {name}");
            }
        }
        Assert.True(missing.Count == 0, string.Join(Environment.NewLine, missing));
    }
}
