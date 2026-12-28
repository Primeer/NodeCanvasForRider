using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NodeCanvasUsages.Core.Json;
using NodeCanvasUsages.Core.Yaml;

namespace NodeCanvasUsages.Core.Model;

/// <summary>Replacement of <c>[Start, End)</c> in a file's text.</summary>
public readonly struct TextEdit
{
    public TextEdit(int start, int end, string newText)
    {
        Start = start;
        End = end;
        NewText = newText;
    }

    public int Start { get; }
    public int End { get; }
    public string NewText { get; }

    /// <summary>The same edit narrowed to the part that actually differs from <paramref name="text"/>.</summary>
    public TextEdit Trim(string text)
    {
        var oldLength = End - Start;
        var prefix = 0;
        while (prefix < oldLength && prefix < NewText.Length && text[Start + prefix] == NewText[prefix])
            prefix++;
        var suffix = 0;
        while (suffix < oldLength - prefix && suffix < NewText.Length - prefix &&
               text[End - 1 - suffix] == NewText[NewText.Length - 1 - suffix])
            suffix++;
        return new TextEdit(Start + prefix, End - suffix, NewText.Substring(prefix, NewText.Length - prefix - suffix));
    }

    public override string ToString() => $"[{Start}, {End}) -> \"{NewText}\"";
}

/// <summary>
/// Project-wide renames inside serialized graphs: member references (<see cref="RenameReferences"/>) and type names
/// (<see cref="RewriteTypeNames"/>), including JSON nested in <c>_recoveryState</c>; the YAML scalar is re-encoded with Unity's folding so the file matches what Unity
/// itself would write.
/// </summary>
public static class GraphRewriter
{
    private const string TypeNameChars = @"[\w.+`]";

    /// <summary>
    /// Rewrites <c>Type|Old|...</c>, <c>Type|get_Old|...</c>, <c>Type|set_Old|...</c> and field references
    /// <c>Type|Old</c> for every type in <paramref name="typeNames"/> (CLR full names, nested with <c>+</c>).
    /// </summary>
    public static Func<string, string> RenameMember(IEnumerable<string> typeNames, string oldName, string newName)
    {
        var names = typeNames.Distinct().OrderByDescending(t => t.Length).ToList();
        if (names.Count == 0 || oldName == newName)
            return s => s;

        var pattern = new Regex(
            $"(?<!{TypeNameChars})({string.Join("|", names.Select(Regex.Escape))})\\|(get_|set_)?{Regex.Escape(oldName)}(?=\\||\"|$)",
            RegexOptions.CultureInvariant);
        return s => s.IndexOf(oldName, StringComparison.Ordinal) < 0
            ? s
            : pattern.Replace(s, m => $"{m.Groups[1].Value}|{m.Groups[2].Value}{newName}");
    }

    /// <summary>
    /// Rewrites the full type name <paramref name="oldName"/> to <paramref name="newName"/> wherever it occurs as a
    /// whole name (also as the outer part of nested names and inside generic arguments). Meant for type names only
    /// (see <see cref="RewriteTypeNames"/>): in free text a namespace-less name matches any word.
    /// </summary>
    public static Func<string, string> RenameType(string oldName, string newName) =>
        RewriteSignature(GraphRename.Type(oldName, newName));

    public static Func<string, string> RenameNamespace(string oldNamespace, string newNamespace) =>
        RewriteSignature(GraphRename.Type(oldNamespace, newNamespace, isNamespace: true));

    private static Func<string, string> RewriteSignature(GraphRename.TypeChange change) =>
        text => GraphTraversal.VisitTypes("_paramsInfo", text, change.Apply) ?? text;

    /// <summary>
    /// JSON-level rename of exactly the references accepted by <paramref name="match"/> (it receives the parsed
    /// <c>_baseInfo</c> parts and <c>_paramsInfo</c>), so that renaming one overload leaves the others alone.
    /// References inside <c>_recoveryState</c> are handled too. Returns the new JSON or <c>null</c>.
    /// </summary>
    public static string? RenameReferences(string json, Func<MemberRef, bool> match, string newMemberName) =>
        new GraphTraversal((_, reference) => match(reference) ? newMemberName : null, null)
            .Visit(json, FsJson.Parse(json));

    /// <summary>
    /// Applies <paramref name="rewrite"/> to the type names of the graph JSON only (values of type keys, see
    /// <see cref="ClrTypeNames.Ranges"/>, including JSON nested in <c>_recoveryState</c>); member names,
    /// assembly names, node names, dialogue text and variable names stay as they are. Returns the new JSON or
    /// <c>null</c> when nothing changes.
    /// </summary>
    public static string? RewriteTypeNames(string json, Func<string, string> rewrite) =>
        new GraphTraversal(null, rewrite).Visit(json, FsJson.Parse(json));

    /// <summary>The file with <see cref="RewriteTypeNames"/> applied to every graph, or <c>null</c> when nothing changed.</summary>
    public static string? RewriteTypes(string text, Func<string, string> rewrite)
    {
        var edits = ComputeJsonEdits(text, json => RewriteTypeNames(json, rewrite));
        return edits.Count == 0 ? null : Apply(text, edits);
    }

    /// <summary>Edits for a JSON-level rewrite (<paramref name="rewriteJson"/> returns <c>null</c> when nothing changes).</summary>
    public static List<TextEdit> ComputeJsonEdits(string text, Func<string, string?> rewriteJson,
                                                  Func<GraphSlot, bool>? slotFilter = null, Action<FormatException>? onError = null)
    {
        var edits = new List<TextEdit>();
        var file = new UnityYamlFile(text);
        foreach (var slot in file.Slots)
        {
            if (slotFilter != null && !slotFilter(slot))
                continue;
            try
            {
                var span = file.ReadScalar(slot);
                if (string.IsNullOrWhiteSpace(span.Value))
                    continue;
                var json = rewriteJson(span.Value);
                if (json == null || json == span.Value)
                    continue;
                var (start, end) = file.Range(span);
                edits.Add(new TextEdit(start, end, file.EncodeScalar(span, json)));
            }
            catch (FormatException e) when (onError != null)
            {
                onError(new FormatException($"{slot.GraphKey} at line {slot.Line + 1}: {e.Message}", e));
            }
        }

        return edits;
    }

    /// <summary>
    /// Composes JSON-level rewrites (applied left to right; <c>null</c> means unchanged) into one, so that several
    /// renames touching the same graph scalar produce one edit of it instead of overlapping ones.
    /// </summary>
    public static Func<string, string?> ComposeJson(IEnumerable<Func<string, string?>> rewrites)
    {
        var list = rewrites.ToList();
        return json =>
        {
            var current = json;
            foreach (var rewrite in list)
                current = rewrite(current) ?? current;
            return current == json ? null : current;
        };
    }

    /// <summary>Composes several rewrites (applied left to right).</summary>
    public static Func<string, string> Chain(IEnumerable<Func<string, string>> rewrites)
    {
        var list = rewrites.ToList();
        return s => list.Aggregate(s, (acc, f) => f(acc));
    }

    /// <summary>
    /// Edits (one per changed graph scalar, covering the whole scalar) that apply <paramref name="rewrite"/> to
    /// <paramref name="text"/>. Empty when no graph changes; untouched graphs produce no edit.
    /// </summary>
    public static List<TextEdit> ComputeEdits(string text, Func<string, string> rewrite,
                                              Func<GraphSlot, bool>? slotFilter = null) =>
        ComputeJsonEdits(text, json => FsJson.RewriteStrings(json, rewrite), slotFilter);

    /// <summary>The rewritten file text, or <c>null</c> when nothing changed.</summary>
    public static string? Rewrite(string text, Func<string, string> rewrite, Func<GraphSlot, bool>? slotFilter = null)
    {
        var edits = ComputeEdits(text, rewrite, slotFilter);
        return edits.Count == 0 ? null : Apply(text, edits);
    }

    public static string Apply(string text, IEnumerable<TextEdit> edits)
    {
        var sb = new StringBuilder(text.Length + 256);
        var pos = 0;
        foreach (var edit in edits.OrderBy(e => e.Start))
        {
            sb.Append(text, pos, edit.Start - pos).Append(edit.NewText);
            pos = edit.End;
        }

        return sb.Append(text, pos, text.Length - pos).ToString();
    }
}
