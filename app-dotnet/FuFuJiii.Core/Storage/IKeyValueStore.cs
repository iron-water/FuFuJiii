using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FuFuJiii.Core.Storage;

public interface IKeyValueStore
{
    bool ContainsKey(string key);
    string? GetString(string key, string? defaultValue = null);
    bool GetBool(string key, bool defaultValue = false);
    bool Commit(IReadOnlyDictionary<string, object?> updates, IReadOnlyCollection<string>? removals = null);
}

public sealed class InMemoryKeyValueStore : IKeyValueStore
{
    private readonly Dictionary<string, object?> _data = new(StringComparer.Ordinal);
    public bool FailNextCommit { get; set; }

    public bool ContainsKey(string key) => _data.ContainsKey(key);

    public string? GetString(string key, string? defaultValue = null) =>
        _data.TryGetValue(key, out var value) && value is string text ? text : defaultValue;

    public bool GetBool(string key, bool defaultValue = false) =>
        _data.TryGetValue(key, out var value) && value is bool flag ? flag : defaultValue;

    public bool Commit(IReadOnlyDictionary<string, object?> updates, IReadOnlyCollection<string>? removals = null)
    {
        if (FailNextCommit)
        {
            FailNextCommit = false;
            return false;
        }
        if (removals is not null)
        {
            foreach (var key in removals)
                _data.Remove(key);
        }
        foreach (var (key, value) in updates)
            _data[key] = value;
        return true;
    }
}

public static class FuFuJiiiJson
{
    public static readonly JsonSerializerOptions Compact = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    public static string Canonical(object? value)
    {
        var sb = new StringBuilder();
        WriteCanonical(sb, value);
        return sb.ToString();
    }

    private static void WriteCanonical(StringBuilder sb, object? value)
    {
        switch (value)
        {
            case null:
                sb.Append("null");
                return;
            case bool b:
                sb.Append(b ? "true" : "false");
                return;
            case int or long or short or byte or sbyte or uint or ulong:
                sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
            case double d:
                sb.Append(double.IsFinite(d) ? d.ToString("R", CultureInfo.InvariantCulture) : "null");
                return;
            case float f:
                sb.Append(float.IsFinite(f) ? f.ToString("R", CultureInfo.InvariantCulture) : "null");
                return;
            case decimal m:
                sb.Append(m.ToString(CultureInfo.InvariantCulture));
                return;
            case string s:
                sb.Append(JsonSerializer.Serialize(s, Compact));
                return;
            case JsonElement el:
                WriteCanonicalElement(sb, el);
                return;
            case JsonNode node:
                WriteCanonical(sb, JsonDocument.Parse(node.ToJsonString(Compact)).RootElement);
                return;
            case IDictionary<string, object?> dict:
                sb.Append('{');
                var first = true;
                foreach (var key in dict.Keys.OrderBy(static k => k, StringComparer.Ordinal))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(JsonSerializer.Serialize(key, Compact));
                    sb.Append(':');
                    WriteCanonical(sb, dict[key]);
                }
                sb.Append('}');
                return;
            case IReadOnlyDictionary<string, object?> roDict:
                sb.Append('{');
                var firstRo = true;
                foreach (var key in roDict.Keys.OrderBy(static k => k, StringComparer.Ordinal))
                {
                    if (!firstRo) sb.Append(',');
                    firstRo = false;
                    sb.Append(JsonSerializer.Serialize(key, Compact));
                    sb.Append(':');
                    WriteCanonical(sb, roDict[key]);
                }
                sb.Append('}');
                return;
            case System.Collections.IEnumerable seq:
                sb.Append('[');
                var firstItem = true;
                foreach (var item in seq)
                {
                    if (!firstItem) sb.Append(',');
                    firstItem = false;
                    WriteCanonical(sb, item);
                }
                sb.Append(']');
                return;
            default:
                var serialized = JsonSerializer.SerializeToElement(value, Compact);
                WriteCanonicalElement(sb, serialized);
                return;
        }
    }

    private static void WriteCanonicalElement(StringBuilder sb, JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Null or JsonValueKind.Undefined:
                sb.Append("null");
                return;
            case JsonValueKind.True:
                sb.Append("true");
                return;
            case JsonValueKind.False:
                sb.Append("false");
                return;
            case JsonValueKind.Number:
                sb.Append(el.GetRawText());
                return;
            case JsonValueKind.String:
                sb.Append(JsonSerializer.Serialize(el.GetString(), Compact));
                return;
            case JsonValueKind.Array:
                sb.Append('[');
                var firstItem = true;
                foreach (var item in el.EnumerateArray())
                {
                    if (!firstItem) sb.Append(',');
                    firstItem = false;
                    WriteCanonicalElement(sb, item);
                }
                sb.Append(']');
                return;
            case JsonValueKind.Object:
                sb.Append('{');
                var firstProp = true;
                foreach (var prop in el.EnumerateObject().OrderBy(static p => p.Name, StringComparer.Ordinal))
                {
                    if (!firstProp) sb.Append(',');
                    firstProp = false;
                    sb.Append(JsonSerializer.Serialize(prop.Name, Compact));
                    sb.Append(':');
                    WriteCanonicalElement(sb, prop.Value);
                }
                sb.Append('}');
                return;
        }
    }
}

public static class FuFuJiiiText
{
    private static readonly Regex UuidPattern = new(
        "^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PackagePattern = new(
        "^[A-Za-z_][A-Za-z0-9_]*(\\.[A-Za-z_][A-Za-z0-9_]*)+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static bool IsCanonicalUuid(string? value) =>
        value is { Length: 36 } && UuidPattern.IsMatch(value);

    public static bool IsPackageName(string? value) =>
        value is not null && PackagePattern.IsMatch(value);

    public static bool IsValidUnicode(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                    return false;
                i++;
            }
            else if (char.IsLowSurrogate(ch))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Code-point safe UTF-8 prefix truncation that never splits multi-byte characters or surrogates.</summary>
    public static string Utf8Prefix(string text, int maxBytes)
    {
        if (maxBytes <= 0 || text.Length == 0)
            return string.Empty;
        var used = 0;
        var index = 0;
        while (index < text.Length)
        {
            var rune = Rune.GetRuneAt(text, index);
            var bytes = rune.Utf8SequenceLength;
            if (used + bytes > maxBytes)
                break;
            used += bytes;
            index += rune.Utf16SequenceLength;
        }
        return index == text.Length ? text : text[..index];
    }
}
