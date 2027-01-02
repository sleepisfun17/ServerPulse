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

    [Fact]
    public void EveryPageTextAndLabelHasATranslationKey()
    {
        var page = Asset("index.html");
        var open = new Stack<(string Name, bool Translated)>();
        var missing = new List<string>();
        foreach (Match token in HtmlToken().Matches(CommentPattern().Replace(page, "")))
        {
            if (token.Groups["text"] is { Success: true } text)
            {
                var value = EntityPattern().Replace(text.Value, "").Trim();
                if (WordPattern().IsMatch(value) && value is not ("ServerPulse" or "GB") && !(open.TryPeek(out var parent) && parent.Translated))
                    missing.Add(value);
                continue;
            }
            var name = token.Groups["name"].Value.ToLowerInvariant();
            var attributes = token.Groups["attributes"].Value;
            if (token.Groups["close"].Value.Length > 0)
            {
                while (open.TryPop(out var closed) && closed.Name != name) { }
                continue;
            }
            foreach (var attribute in new[] { "aria-label", "placeholder" })
            {
                // Format examples such as XXXX-XXXX-XXXX are not words.
                if (Regex.Match(attributes, $@"\s{attribute}=""([^""]*)""") is { Success: true } found && !found.Groups[1].Value.StartsWith("XXXX", StringComparison.Ordinal)
                    && !attributes.Contains($"data-i18n-{attribute}=", StringComparison.Ordinal))
                    missing.Add($"{attribute}: {found.Groups[1].Value}");
            }
            if (name is not ("meta" or "link" or "input" or "br" or "img" or "!doctype" or "path"))
                open.Push((name, Regex.IsMatch(attributes, @"\sdata-i18n=")));
        }
        Assert.Empty(missing);
    }

    [Fact]
    public void EveryKeyTheScriptsAskForExists()
    {
        var english = ParseDictionary(Asset("i18n.js"), "en");
        var used = Scripts.SelectMany(file => KeyPattern().Matches(Asset(file)).Select(match => match.Groups[1].Value))
            .Concat(Regex.Matches(Asset("index.html"), @"data-i18n(?:-[a-z-]+)?=""([^""]+)""").Select(match => match.Groups[1].Value));
        Assert.Empty(used.Distinct().Where(key => !english.ContainsKey(key)).ToArray());
    }

    // A rough guard: a quoted string that starts like a sentence is almost always text someone will read.
    [Fact]
    public void ScriptsHaveNoHardCodedSentences()
    {
        string[] notText = ["Content-Type", "AbortError", "Escape", "Enter", "Tab", "Home", "End", "ArrowUp", "ArrowDown", "ArrowLeft", "ArrowRight",
            "Running", "Stopped", "Paused", "Healthy", "Warning", "Unhealthy", "Off", "Pending", "Thermal zone", "Drive", "Servers", "Main PC", "Work PC", "Cloudflare"];
        var found = Scripts.SelectMany(file => Asset(file).Split('\n')
                .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal) && !line.TrimStart().StartsWith("import ", StringComparison.Ordinal))
                .SelectMany(line => SentencePattern().Matches(Regex.Replace(line, @"\s//\s.*$", "")).Select(match => match.Groups["value"].Value))
                .Where(value => !notText.Contains(value))
                .Select(value => $"{file}: {value}"))
            .ToArray();
        Assert.Empty(found);
    }

    [Fact]
    public void EveryMessageTheHubSendsTheDashboardHasAnEnglishEntry()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ServerPulse.slnx")))
            root = root.Parent;
        Assert.NotNull(root);
        var templates = ParseDictionary(Asset("i18n.js"), "en").Where(entry => entry.Key.StartsWith("error.", StringComparison.Ordinal))
            .Select(entry => "^" + Regex.Replace(Regex.Escape(entry.Value.Replace("\\\\", "\\")), @"\\\{\w+}", @"(\d+|\{\w+[^}]*\})") + "$")
            .ToArray();
        // Ingest and Agent check answers go to Agents, not to the dashboard.
        string[] agentOnly = ["Expected a ", "A metrics payload", "A valid Windows hostname"];
        var missing = new[] { "AdminApi.cs", "UserStore.cs", "PingMonitor.cs", "ConnectMonitor.cs", "UpdateService.cs", "Program.cs" }
            .SelectMany(file => MessagePattern().Matches(File.ReadAllText(Path.Combine(root.FullName, "src", "ServerPulse.Hub", file))))
            .Select(match => Regex.Unescape(match.Groups[1].Value))
            .Where(message => !agentOnly.Any(start => message.StartsWith(start, StringComparison.Ordinal)))
            .Where(message => !templates.Any(template => Regex.IsMatch(message, template)))
            .ToArray();
        Assert.Empty(missing);
    }

    private static readonly string[] Scripts = ["access.js", "dashboard.js", "operations.js", "alerts.js", "power.js", "ping.js", "connect.js", "wol.js", "ui.js"];

    private static string Asset(string name)
    {
        using var stream = typeof(Dashboard).Assembly.GetManifestResourceStream($"ServerPulse.Web.{name}");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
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

    [GeneratedRegex(@"<(?<close>/?)(?<name>[!a-zA-Z][a-zA-Z0-9]*)(?<attributes>(?:[^<>""]|""[^""]*"")*)>|(?<text>[^<]+)")]
    private static partial Regex HtmlToken();

    [GeneratedRegex("<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex CommentPattern();

    [GeneratedRegex("&[a-z]+;")]
    private static partial Regex EntityPattern();

    [GeneratedRegex("[A-Za-z]{2,}")]
    private static partial Regex WordPattern();

    [GeneratedRegex(@"\bt\(""([a-zA-Z0-9_.-]+)""")]
    private static partial Regex KeyPattern();

    [GeneratedRegex(@"(?<quote>[""`])(?<value>[A-Z][a-z]+(?:[ ’'][^""`]*)?)\k<quote>")]
    private static partial Regex SentencePattern();

    [GeneratedRegex(@"(?:return|Error\(|_error =|new ErrorMessage\()\s*\$?""([A-Z](?:\\.|[^""\\])*[ .](?:\\.|[^""\\])*\.)""")]
    private static partial Regex MessagePattern();

    [GeneratedRegex(@"\{([a-zA-Z0-9_]+)\}")]
    private static partial Regex PlaceholderPattern();
}
