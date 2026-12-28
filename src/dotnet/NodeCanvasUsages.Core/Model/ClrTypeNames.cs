using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace NodeCanvasUsages.Core.Model;

/// <summary>Shared spelling rules for reflection names in graph values, the index and PSI signatures.</summary>
public static class ClrTypeNames
{
    private static readonly Regex ourAssemblyQualifier = new(@"\G,\s*[^\s\[\],|][^\[\]|]*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ourName = new(
        @"\A[\p{L}\p{Nl}_][\w\p{Mc}\p{Cf}]*(?:`[0-9]+)?(?:[.+][\p{L}\p{Nl}_][\w\p{Mc}\p{Cf}]*(?:`[0-9]+)?)*\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly char[] ourSeparators = { '[', ']', ',', '|', '&', '*', ' ', '\t', '\n', '\r' };

    // A comma may also separate array dimensions or unqualified generic arguments. Only the outer type and
    // an individually bracketed generic argument can carry an assembly name (including Version, Culture, ...).
    private static IEnumerable<(int Start, int Length)> Qualifiers(string value, int start, int length)
    {
        var end = start + length;
        if (value.IndexOf(',', start, length) < 0)
            yield break;

        var brackets = new Stack<bool>();
        for (var i = start; i < end; i++)
        {
            switch (value[i])
            {
                case '[':
                    var previous = i - 1;
                    while (previous >= start && char.IsWhiteSpace(value[previous]))
                        previous--;
                    brackets.Push(previous >= start && value[previous] is '[' or ',');
                    break;
                case ']' when brackets.Count > 0:
                    brackets.Pop();
                    break;
                case ',' when brackets.Count == 0 || brackets.Peek():
                    var match = ourAssemblyQualifier.Match(value, i, end - i);
                    if (match.Success && match.Index == i)
                    {
                        yield return (i, match.Length);
                        i += match.Length - 1;
                    }
                    break;
            }
        }
    }

    /// <summary><c>Ns.Outer+Old`1</c> renamed to <c>New</c> → <c>Ns.Outer+New`1</c>.</summary>
    public static string RenameShortName(string clrName, string newShortName)
    {
        var start = clrName.LastIndexOfAny(new[] { '.', '+' }) + 1;
        var tick = clrName.IndexOf('`', start);
        var suffix = tick < 0 ? "" : clrName.Substring(tick);
        return clrName.Substring(0, start) + newShortName + suffix;
    }

    public static string Definition(string name)
    {
        var end = name.IndexOfAny(new[] { '[', ',' });
        return (end < 0 ? name : name.Substring(0, end)).Trim();
    }

    public static string StripAssemblies(string name)
    {
        var pos = 0;
        StringBuilder? result = null;
        foreach (var (start, length) in Qualifiers(name, 0, name.Length))
        {
            result ??= new StringBuilder(name.Length);
            result.Append(name, pos, start - pos);
            pos = start + length;
        }

        return (result?.Append(name, pos, name.Length - pos).ToString() ?? name).Trim();
    }

    /// <summary>Arguments of a constructed declaring type. Commas in nested arguments and arrays are not separators.</summary>
    public static IReadOnlyList<string> Arguments(string name)
    {
        var start = name.IndexOf('[');
        if (start < 0)
            return Array.Empty<string>();

        var text = StripAssemblies(name);
        start = text.IndexOf('[') + 1;
        var result = new List<string>();
        var depth = 0;
        for (var i = start; i < text.Length; i++)
        {
            if (text[i] == '[')
                depth++;
            else if (text[i] == ']' && depth > 0)
                depth--;
            else if (depth == 0 && text[i] is ',' or ']')
            {
                var argument = text.Substring(start, i - start).Trim();
                if (argument.Length >= 2 && argument[0] == '[' && argument[argument.Length - 1] == ']')
                    argument = argument.Substring(1, argument.Length - 2);
                if (argument.Length == 0)
                    return Array.Empty<string>();
                result.Add(argument);
                if (text[i] == ']')
                    return result;
                start = i + 1;
            }
        }

        return Array.Empty<string>();
    }

    /// <summary>Exact type tokens, excluding member names, punctuation and assembly identities.</summary>
    public static IEnumerable<(int Start, int Length)> Ranges(string key, string value)
    {
        if (key == GraphScanner.Marker)
        {
            var bar = value.IndexOf('|');
            if (bar < 0)
                yield break;
            foreach (var range in Tokens(value, 0, bar))
                yield return range;
            var second = value.IndexOf('|', bar + 1);
            if (second >= 0)
                foreach (var range in Tokens(value, second + 1, value.Length - second - 1))
                    yield return range;
            yield break;
        }

        var end = key == GraphScanner.PropertyPathKey ? value.LastIndexOf('.') : value.Length;
        if (end <= 0)
            yield break;
        foreach (var range in Tokens(value, 0, end))
            yield return range;
    }

    private static IEnumerable<(int Start, int Length)> Tokens(string value, int start, int length)
    {
        var pos = start;
        foreach (var qualifier in Qualifiers(value, start, length))
        {
            foreach (var range in Names(value, pos, qualifier.Start))
                yield return range;
            pos = qualifier.Start + qualifier.Length;
        }

        foreach (var range in Names(value, pos, start + length))
            yield return range;
    }

    private static IEnumerable<(int Start, int Length)> Names(string value, int pos, int end)
    {
        while (pos < end)
        {
            var next = value.IndexOfAny(ourSeparators, pos, end - pos);
            if (next < 0)
                next = end;
            if (next > pos && ourName.IsMatch(value.Substring(pos, next - pos)))
                yield return (pos, next - pos);
            pos = next + 1;
        }
    }
}
