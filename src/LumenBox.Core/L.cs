using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LumenBox.Core;

/// <summary>
/// Translations. The source text is English and is also the key: <c>L.T("Start")</c>.
/// Each language is a JSON file in i18n\ (embedded): { "English text": "translation" }. Missing entries fall back to English.
/// Messages that come from the service or the module (always English) go through <see cref="Translate"/>, which also
/// matches keys with placeholders ({0}, {1}...) and fills them with the values found in the message.
/// </summary>
public static class L
{
    /// <summary>Languages offered, in the order shown. English is the default.</summary>
    public static readonly IReadOnlyList<(string Code, string Name)> Languages =
    [
        ("en", "English"), ("es", "Español"), ("pt", "Português"), ("fr", "Français"),
        ("de", "Deutsch"), ("ru", "Русский"), ("zh", "简体中文"),
    ];

    private sealed record State(string Code, CultureInfo Culture, Dictionary<string, string> Map, List<(Regex Re, string Value)> Patterns);

    private static volatile State _state = new("en", CultureInfo.GetCultureInfo("en-US"), new(StringComparer.Ordinal), []);

    public static string Current => _state.Code;
    public static CultureInfo Culture => _state.Culture;

    /// <summary>Normalizes a code ("es-ES" → "es"); unknown → "en".</summary>
    public static string Normalize(string? code)
    {
        var c = (code ?? "").Trim().ToLowerInvariant();
        if (c.Length > 2) c = c[..2];
        return Languages.Any(l => l.Code == c) ? c : "en";
    }

    public static void Set(string? code)
    {
        var current = Normalize(code);
        var culture = CultureOf(current);
        var map = current == "en" ? new Dictionary<string, string>(StringComparer.Ordinal) : Load(current);
        _state = new State(current, culture, map, Patterns(map));
    }

    public static CultureInfo CultureOf(string code) => code switch
    {
        "es" => CultureInfo.GetCultureInfo("es-ES"),
        "pt" => CultureInfo.GetCultureInfo("pt-BR"),
        "fr" => CultureInfo.GetCultureInfo("fr-FR"),
        "de" => CultureInfo.GetCultureInfo("de-DE"),
        "ru" => CultureInfo.GetCultureInfo("ru-RU"),
        "zh" => CultureInfo.GetCultureInfo("zh-CN"),
        _ => CultureInfo.GetCultureInfo("en-US"),
    };

    /// <summary>The keys with placeholders as regular expressions, longer first (the most specific pattern wins).</summary>
    internal static List<(Regex Re, string Value)> Patterns(Dictionary<string, string> map)
    {
        var patterns = new List<(Regex, string)>();
        foreach (var (k, v) in map)
        {
            if (!k.Contains('{')) continue;
            var rx = "^" + Regex.Replace(Regex.Escape(k), @"\\{(\d+)(?::[^}]*)?}", m => $"(?<p{m.Groups[1].Value}>.+?)") + "$";
            try { patterns.Add((new Regex(rx, RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)), v)); } catch (ArgumentException) { }
        }
        return patterns.OrderByDescending(p => p.Item1.ToString().Length).ToList();
    }

    /// <summary>The JSON catalog of a language (embedded resource LumenBox.Core.i18n.&lt;code&gt;.json).</summary>
    public static Dictionary<string, string> Load(string code)
    {
        try
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream($"LumenBox.Core.i18n.{code}.json");
            if (s is null) return new(StringComparer.Ordinal);
            var d = JsonSerializer.Deserialize<Dictionary<string, string>>(s) ?? [];
            return new Dictionary<string, string>(d.Where(kv => !string.IsNullOrEmpty(kv.Value)), StringComparer.Ordinal);
        }
        catch { return new(StringComparer.Ordinal); }
    }

    /// <summary>Translates a fixed text.</summary>
    public static string T(string en) => _state.Map.TryGetValue(en, out var t) ? t : en;

    /// <summary>Translates a text with placeholders and fills them in.</summary>
    public static string T(string en, params object?[] args)
    {
        var s = _state;
        var f = s.Map.TryGetValue(en, out var t) ? t : en;
        try { return string.Format(s.Culture, f, args); }
        catch (FormatException) { return string.Format(s.Culture, en, args); }
    }

    /// <summary>
    /// Translates a message that arrived already written (from the service or the module): exact match, then keys with
    /// placeholders, then line by line. Whatever has no translation stays as it is (English).
    /// </summary>
    public static string Translate(string? message)
    {
        var s = _state;
        return Translate(message, s.Code, s.Map, s.Patterns);
    }

    internal static string Translate(string? message, string code, Dictionary<string, string> map, List<(Regex Re, string Value)> patterns, int depth = 0)
    {
        if (string.IsNullOrEmpty(message) || code == "en" || depth > 8) return message ?? "";
        if (map.TryGetValue(message, out var t)) return t;
        var trimmed = message.Trim();
        if (trimmed != message && map.TryGetValue(trimmed, out t)) return t;
        foreach (var (re, v) in patterns)
        {
            Match m;
            try { m = re.Match(message); }
            catch (RegexMatchTimeoutException) { continue; }
            if (!m.Success) continue;
            return Regex.Replace(v, @"\{(\d+)(?::[^}]*)?}", p =>
            {
                var g = m.Groups["p" + p.Groups[1].Value];
                if (!g.Success) return p.Value;
                return g.Value == message ? g.Value : Translate(g.Value, code, map, patterns, depth + 1);
            });
        }
        if (message.Contains('\n'))
            return string.Join('\n', message.Split('\n').Select(line => line.Length == 0 ? line : Translate(line, code, map, patterns, depth + 1)));
        return message;
    }
}

/// <summary>
/// One language's catalog, independent of the app's language: the service uses it to answer the web panel in the
/// language of each browser.
/// </summary>
public sealed class Catalog
{
    private readonly Dictionary<string, string> _map;
    private readonly List<(Regex Re, string Value)> _patterns = [];
    public string Code { get; }
    public CultureInfo Culture { get; }

    public Catalog(string? code)
    {
        Code = L.Normalize(code);
        Culture = L.CultureOf(Code);
        _map = Code == "en" ? new(StringComparer.Ordinal) : L.Load(Code);
        _patterns = L.Patterns(_map);
    }

    public string T(string en) => _map.TryGetValue(en, out var t) ? t : en;

    public string T(string en, params object?[] args)
    {
        try { return string.Format(Culture, T(en), args); }
        catch (FormatException) { return string.Format(Culture, en, args); }
    }

    public string Translate(string? message) => L.Translate(message, Code, _map, _patterns);
}
