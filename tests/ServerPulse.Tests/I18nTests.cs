using System.Text.RegularExpressions;
using ServerPulse.Hub;

namespace ServerPulse.Tests;

public sealed partial class I18nTests
{
    [Fact]
    public void EnglishAndJapaneseDictionariesHaveMatchingKeysAndPlaceholders()
    {
        using var stream = typeof(Dashboard).Assembly.GetManifestResourceStream("ServerPulse.Web.i18n.js");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        var source = reader.ReadToEnd();

        var en = ParseDictionary(source, "en");
        var ja = ParseDictionary(source, "ja");

        Assert.NotEmpty(en);
        Assert.Equal(en.Keys.OrderBy(k => k), ja.Keys.OrderBy(k => k));

        foreach (var key in en.Keys)
        {
            var enPlaceholders = ExtractPlaceholders(en[key]);
            var jaPlaceholders = ExtractPlaceholders(ja[key]);
            Assert.True(enPlaceholders.SequenceEqual(jaPlaceholders),
                $"Placeholder mismatch for '{key}': en=[{string.Join(", ", enPlaceholders)}], ja=[{string.Join(", ", jaPlaceholders)}]");
        }
    }

    private static Dictionary<string, string> ParseDictionary(string source, string name)
    {
        var match = Regex.Match(source, $@"const {name}\s*=\s*\{{(.*?)\n\}};", RegexOptions.Singleline);
        Assert.True(match.Success, $"Dictionary '{name}' not found in i18n.js.");
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match entry in EntryPattern().Matches(match.Groups[1].Value))
            result[entry.Groups[1].Value] = entry.Groups[2].Value;
        return result;
    }

    private static string[] ExtractPlaceholders(string value) =>
        PlaceholderPattern().Matches(value).Select(m => m.Groups[1].Value).Distinct().OrderBy(p => p).ToArray();

    [GeneratedRegex(@"^\s*""([^""]+)""\s*:\s*""((?:\\.|[^""\\])*)""", RegexOptions.Multiline)]
    private static partial Regex EntryPattern();

    [GeneratedRegex(@"\{([a-zA-Z0-9_]+)\}")]
    private static partial Regex PlaceholderPattern();
}
