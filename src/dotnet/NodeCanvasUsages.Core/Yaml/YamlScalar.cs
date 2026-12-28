using System;
using System.Collections.Generic;
using System.Text;

namespace NodeCanvasUsages.Core.Yaml;

public enum ScalarStyle
{
    Empty,
    Plain,
    SingleQuoted,
    DoubleQuoted,
}

/// <summary>
/// A <c>key: value</c> scalar located in a list of lines. <see cref="Map"/> maps every character of the decoded
/// <see cref="Value"/> to its offset in the original text (for navigation).
/// </summary>
public sealed class ScalarSpan
{
    public ScalarSpan(string key, int keyIndent, int startLine, int endLine, string value, ScalarStyle style, int[] map,
                      int? endColumn = null)
    {
        Key = key;
        KeyIndent = keyIndent;
        StartLine = startLine;
        EndLine = endLine;
        Value = value;
        Style = style;
        Map = map;
        EndColumn = endColumn;
    }

    public string Key { get; }
    public int KeyIndent { get; }
    public int StartLine { get; }

    /// <summary>Exclusive.</summary>
    public int EndLine { get; }

    public string Value { get; }
    public ScalarStyle Style { get; }
    public int[] Map { get; }
    internal int? EndColumn { get; }
}

/// <summary>
/// Codec for the single YAML scalar Unity writes for a serialized graph. Unity emits long strings as single-quoted
/// flow scalars folded the way libyaml does (<c>yaml_emitter_write_single_quoted</c>): when the column reaches
/// <see cref="BestWidth"/> a single space is replaced by a line break plus indentation.
/// </summary>
public static class YamlScalar
{
    public const int BestWidth = 80;

    /// <param name="lineOffsets">Offset of every line in the original text (may be null; then offsets are line-relative).</param>
    public static ScalarSpan? Find(IReadOnlyList<string> lines, string key, int start = 0, int? stop = null,
                                   IReadOnlyList<int>? lineOffsets = null)
    {
        var end = stop ?? lines.Count;
        for (var i = start; i < end; i++)
        {
            if (!TryLocate(lines[i], key, out var indent, out var valueStart))
                continue;
            if (valueStart == lines[i].Length || lines[i][valueStart] == '#')
                return new ScalarSpan(key, indent, i, i + 1, "", ScalarStyle.Empty, Array.Empty<int>());
            if (lines[i][valueStart] == '\'')
                return ReadSingle(lines, key, indent, i, valueStart + 1, end, lineOffsets);

            return ReadFlow(lines, key, indent, i, valueStart, end, lineOffsets);
        }

        return null;
    }

    // Slot discovery must not decode the value. A bad scalar is reported by its reader, independently of other slots.
    internal static bool TryLocate(string line, string key, out int indent, out int valueStart)
    {
        indent = CountLeadingSpaces(line);
        valueStart = indent + key.Length + 1;
        if (line.Length < valueStart || line[valueStart - 1] != ':' ||
            string.CompareOrdinal(line, indent, key, 0, key.Length) != 0 ||
            valueStart < line.Length && line[valueStart] is not (' ' or '\t'))
            return false;
        while (valueStart < line.Length && line[valueStart] is ' ' or '\t')
            valueStart++;
        return true;
    }

    private static int CountLeadingSpaces(string s)
    {
        var n = 0;
        while (n < s.Length && s[n] == ' ')
            n++;
        return n;
    }

    private static ScalarSpan ReadSingle(IReadOnlyList<string> lines, string key, int indent, int i, int bodyStart, int end,
                                         IReadOnlyList<int>? lineOffsets)
    {
        var sb = new StringBuilder();
        var map = new List<int>();
        var pendingBreaks = 0;
        var first = true;
        var j = i;
        while (true)
        {
            var line = lines[j];
            var from = j == i ? bodyStart : CountLeadingSpaces(line);
            var lineOffset = lineOffsets?[j] ?? 0;
            var close = ClosingQuote(line, from);
            var to = close ?? TrimEndSpaces(line, from);

            if (first)
            {
                first = false;
            }
            else if (to == from && close == null)
            {
                // an empty continuation line is a line break; flushed before the next text (or the closing quote)
                pendingBreaks++;
                j = NextLine(lines, key, j, end, indent);
                continue;
            }
            else if (pendingBreaks > 0)
            {
                for (var b = 0; b < pendingBreaks; b++)
                {
                    sb.Append('\n');
                    map.Add(lineOffset - 1);
                }

                pendingBreaks = 0;
            }
            else
            {
                sb.Append(' ');
                map.Add(lineOffset - 1);
            }

            for (var k = from; k < to; k++)
            {
                sb.Append(line[k]);
                map.Add(lineOffset + k);
                if (line[k] == '\'')
                    k++; // '' -> '
            }

            if (close != null)
            {
                CheckSuffix(line, close.Value + 1);
                return new ScalarSpan(key, indent, i, j + 1, sb.ToString(), ScalarStyle.SingleQuoted,
                    map.ToArray(), close.Value + 1);
            }
            j = NextLine(lines, key, j, end, indent);
        }
    }

    /// <summary>End of <paramref name="line"/> without trailing blanks, which YAML drops before a line fold.</summary>
    private static int TrimEndSpaces(string line, int from)
    {
        var to = line.Length;
        while (to > from && (line[to - 1] == ' ' || line[to - 1] == '\t'))
            to--;
        return to;
    }

    private static int NextLine(IReadOnlyList<string> lines, string key, int j, int end, int indent)
    {
        if (++j >= end || lines[j].Length > 0 && CountLeadingSpaces(lines[j]) <= indent &&
            !string.IsNullOrWhiteSpace(lines[j]))
            throw new FormatException($"unterminated quoted scalar for '{key}'");
        return j;
    }

    private static void CheckSuffix(string line, int start)
    {
        for (var i = start; i < line.Length; i++)
        {
            if (line[i] is ' ' or '\t')
                continue;
            if (i > start && line[i] == '#')
                return;
            throw new FormatException("unexpected data after quoted scalar");
        }
    }

    private static int? ClosingQuote(string text, int from)
    {
        for (var k = from; k < text.Length; k++)
        {
            if (text[k] != '\'')
                continue;
            if (k + 1 < text.Length && text[k + 1] == '\'')
            {
                k++;
                continue;
            }

            return k;
        }

        return null;
    }

    private static ScalarSpan ReadFlow(IReadOnlyList<string> lines, string key, int indent, int i, int valueStart,
                                       int end, IReadOnlyList<int>? lineOffsets)
    {
        var quoted = lines[i][valueStart] == '"';
        var value = new StringBuilder();
        var map = new List<int>();
        var pendingBreaks = 0;
        var escapedBreak = false;
        var j = i;
        while (true)
        {
            var line = lines[j];
            var from = j == i ? valueStart + (quoted ? 1 : 0) : CountLeadingSpaces(line);
            var offset = (lineOffsets?[j] ?? 0) + from;
            var part = line.Substring(from);
            var close = quoted ? ClosingDouble(part) : null;
            var last = quoted ? close != null : j + 1 >= end || CountLeadingSpaces(lines[j + 1]) <= indent ||
                lines[j + 1].TrimStart(' ').StartsWith("- ", StringComparison.Ordinal);
            if (close != null)
            {
                CheckSuffix(line, from + close.Value + 1);
                part = part.Substring(0, close.Value);
            }
            else if (!last)
                part = quoted ? TrimEndUnescaped(part) : part.TrimEnd(' ', '\t');

            if (j > i && part.Length == 0 && !last)
            {
                pendingBreaks++;
                j = NextLine(lines, key, j, end, indent);
                continue;
            }

            if (j > i && (pendingBreaks > 0 || !escapedBreak))
            {
                var count = Math.Max(1, pendingBreaks);
                value.Append(pendingBreaks == 0 ? ' ' : '\n', count);
                for (var k = 0; k < count; k++)
                    map.Add(offset - 1);
            }

            pendingBreaks = 0;
            escapedBreak = quoted && !last && EndsWithEscape(part);
            if (escapedBreak)
                part = part.Substring(0, part.Length - 1);
            if (quoted)
                Unescape(part, value, map, offset);
            else
            {
                value.Append(part);
                for (var k = 0; k < part.Length; k++)
                    map.Add(offset + k);
            }

            if (last)
                return new ScalarSpan(key, indent, i, j + 1, value.ToString(),
                    quoted ? ScalarStyle.DoubleQuoted : ScalarStyle.Plain, map.ToArray(), from + close + 1);
            j = NextLine(lines, key, j, end, indent);
        }
    }

    /// <summary>An odd number of trailing backslashes: the last one escapes the line break.</summary>
    private static bool EndsWithEscape(string sb)
    {
        var n = 0;
        while (n < sb.Length && sb[sb.Length - 1 - n] == '\\')
            n++;
        return n % 2 == 1;
    }

    /// <summary>Drops trailing blanks unless the last one is escaped (<c>\ </c>, <c>\t</c> as a raw tab).</summary>
    private static string TrimEndUnescaped(string s)
    {
        var to = s.Length;
        while (to > 0 && (s[to - 1] == ' ' || s[to - 1] == '\t'))
        {
            var backslashes = 0;
            while (to - 2 - backslashes >= 0 && s[to - 2 - backslashes] == '\\')
                backslashes++;
            if (backslashes % 2 == 1)
                break;
            to--;
        }

        return s.Substring(0, to);
    }

    private static int? ClosingDouble(string text)
    {
        for (var k = 0; k < text.Length; k++)
        {
            if (text[k] == '\\')
            {
                k++;
                continue;
            }

            if (text[k] == '"')
                return k;
        }

        return null;
    }

    /// <summary>YAML 1.1 double-quoted escapes; a malformed escape is a <see cref="FormatException"/>.</summary>
    private static void Unescape(string s, StringBuilder sb, List<int> map, int offset)
    {
        for (var k = 0; k < s.Length; k++)
        {
            map.Add(offset + k);
            var ch = s[k];
            if (ch != '\\')
            {
                sb.Append(ch);
                continue;
            }

            if (k + 1 >= s.Length)
                throw new FormatException("dangling escape in double-quoted scalar");
            var next = s[k + 1];
            switch (next)
            {
                case 'x':
                    sb.Append((char)Hex(s, k + 2, 2));
                    k += 3;
                    continue;
                case 'u':
                    sb.Append((char)Hex(s, k + 2, 4));
                    k += 5;
                    continue;
                case 'U':
                    var code = Hex(s, k + 2, 8);
                    if (code < 0 || code > 0x10FFFF || code is >= 0xD800 and <= 0xDFFF)
                        throw new FormatException($"bad escape \\U{s.Substring(k + 2, 8)}");
                    if (code > 0xFFFF)
                        map.Add(offset + k);
                    sb.Append(char.ConvertFromUtf32(code));
                    k += 9;
                    continue;
                case '0': sb.Append('\0'); break;
                case 'a': sb.Append('\a'); break;
                case 'b': sb.Append('\b'); break;
                case 't':
                case '\t': sb.Append('\t'); break;
                case 'n': sb.Append('\n'); break;
                case 'v': sb.Append('\v'); break;
                case 'f': sb.Append('\f'); break;
                case 'r': sb.Append('\r'); break;
                case 'e': sb.Append('\u001b'); break;
                case ' ': sb.Append(' '); break;
                case '"': sb.Append('"'); break;
                case '/': sb.Append('/'); break;
                case '\\': sb.Append('\\'); break;
                case 'N': sb.Append('\u0085'); break;
                case '_': sb.Append('\u00a0'); break;
                case 'L': sb.Append('\u2028'); break;
                case 'P': sb.Append('\u2029'); break;
                default: throw new FormatException($"bad escape \\{next} in double-quoted scalar");
            }

            k++;
        }
    }

    private static int Hex(string s, int start, int length)
    {
        if (start + length > s.Length)
            throw new FormatException("truncated escape in double-quoted scalar");
        var value = 0;
        for (var k = start; k < start + length; k++)
        {
            var digit = s[k] switch
            {
                >= '0' and <= '9' => s[k] - '0',
                >= 'a' and <= 'f' => s[k] - 'a' + 10,
                >= 'A' and <= 'F' => s[k] - 'A' + 10,
                _ => throw new FormatException($"bad hex digit '{s[k]}' in double-quoted scalar"),
            };
            value = value * 16 + digit;
        }

        return value;
    }

    private static string KeyPrefix(int indent, string key) => new string(' ', indent) + key + ":";

    /// <summary>Unity-style single-quoted folding when it decodes back exactly, else a double-quoted line.</summary>
    public static List<string> Encode(string key, int keyIndent, string value)
    {
        foreach (var ch in value)
        {
            if (RequiresEscape(ch))
                return EncodeDouble(key, keyIndent, value);
        }
        var lines = EncodeSingle(key, keyIndent, value);
        var span = Find(lines, key);
        if (span != null && span.Value == value && span.EndLine == lines.Count)
            return lines;
        return EncodeDouble(key, keyIndent, value);
    }

    private static bool RequiresEscape(char ch) =>
        ch != '\n' && (char.IsControl(ch) || ch is '\u2028' or '\u2029' or '\uFFFE' or '\uFFFF');

    /// <summary>Single-line double-quoted scalar; exact for any string.</summary>
    public static List<string> EncodeDouble(string key, int keyIndent, string value)
    {
        var sb = new StringBuilder(KeyPrefix(keyIndent, key)).Append(" \"");
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < 0x20)
                        sb.Append("\\x").Append(((int)ch).ToString("x2"));
                    else if (RequiresEscape(ch))
                        sb.Append("\\u").Append(((int)ch).ToString("x4"));
                    else
                        sb.Append(ch);
                    break;
            }
        }

        sb.Append('"');
        return new List<string> { sb.ToString() };
    }

    /// <summary>Emit <c>key: 'value'</c> folded like Unity/libyaml (<c>yaml_emitter_write_single_quoted</c>).</summary>
    public static List<string> EncodeSingle(string key, int keyIndent, string value)
    {
        var indent = keyIndent + 2;
        var lines = new List<string>();
        var cur = new StringBuilder(KeyPrefix(keyIndent, key)).Append(" '");
        var column = cur.Length;
        var breaks = false;
        var n = value.Length;
        for (var k = 0; k < n; k++)
        {
            var ch = value[k];
            if (ch == ' ')
            {
                if (column >= BestWidth && k != 0 && k != n - 1 && value[k + 1] != ' ' && value[k - 1] != ' ')
                {
                    lines.Add(cur.ToString());
                    cur.Clear().Append(' ', indent);
                    column = indent;
                }
                else
                {
                    cur.Append(ch);
                    column++;
                }
            }
            else if (ch == '\n')
            {
                if (!breaks)
                {
                    lines.Add(cur.ToString());
                    cur.Clear();
                }

                lines.Add(cur.ToString());
                cur.Clear();
                column = 0;
                breaks = true;
            }
            else
            {
                if (breaks)
                {
                    cur.Clear().Append(' ', indent);
                    column = indent;
                }

                if (ch == '\'')
                {
                    cur.Append("''");
                    column += 2;
                }
                else
                {
                    cur.Append(ch);
                    if (!char.IsLowSurrogate(ch))
                        column++;
                }

                breaks = false;
            }
        }

        if (breaks)
            cur.Clear().Append(' ', indent);
        cur.Append('\'');
        lines.Add(cur.ToString());
        return lines;
    }
}
