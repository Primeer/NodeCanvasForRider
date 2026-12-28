using System;
using System.Collections.Generic;
using System.Text;
using NodeCanvasUsages.Core.Json;

namespace NodeCanvasUsages.Core.Model;

/// <summary>
/// Traverses the serialized object tree once. A visitor can observe a reference or return a replacement. Each
/// recovery string owns a separate edit list in its decoded coordinates and contributes at most one outer edit.
/// </summary>
internal sealed class GraphTraversal
{
    private readonly Func<GraphTraversal, MemberRef, string?>? myMember;
    private readonly Func<string, string?>? myType;
    private readonly List<JsonObject> myAncestors = new();

    public GraphTraversal(Func<GraphTraversal, MemberRef, string?>? member, Func<string, string?>? type)
    {
        myMember = member;
        myType = type;
    }

    public IReadOnlyList<JsonObject> Ancestors => myAncestors;
    public string? MissingType { get; private set; }
    public int Offset { get; private set; }

    public string? Visit(string json, JsonNode root, int[]? offsets = null, int depth = 0)
    {
        List<TextEdit>? edits = null;
        Walk(root, null, depth);
        return edits == null ? null : GraphRewriter.Apply(json, edits);

        void Walk(JsonNode node, string? holderKey, int level)
        {
            if (node is JsonArray array)
            {
                foreach (var item in array.Items)
                    Walk(item, holderKey, level + 1);
                return;
            }
            if (node is not JsonObject obj)
                return;

            myAncestors.Add(obj);
            foreach (var pair in obj.Members)
            {
                if (pair.Value is not JsonString value)
                {
                    Walk(pair.Value, pair.Key, level + 1);
                    continue;
                }

                string? changed = null;
                if (pair.Key == "_recoveryState")
                {
                    changed = VisitRecovery(obj, value, json, offsets, level + 1);
                }
                else
                {
                    if (myMember != null && MemberRef.TryRead(obj, holderKey, pair.Key, value.Value, out var reference))
                    {
                        Offset = offsets?[value.Start] ?? value.Start;
                        var name = myMember(this, reference);
                        if (name != null && name != reference.PlainMemberName)
                            changed = reference.Rename(value.Value, name);
                    }

                    if (myType != null && (GraphScanner.IsTypeKey(pair.Key) ||
                        pair.Key == "type" && myAncestors.Count == 1 && obj == root))
                        changed = VisitTypes(pair.Key, changed ?? value.Value, myType) ?? changed;
                }

                if (changed != null && changed != value.Value)
                    (edits ??= new List<TextEdit>()).Add(new TextEdit(value.Start, value.End, FsJson.Quote(changed)));
            }
            myAncestors.RemoveAt(myAncestors.Count - 1);
        }
    }

    private string? VisitRecovery(JsonObject wrapper, JsonString recovery, string json, int[]? offsets, int level)
    {
        if (recovery.Value.IndexOf('{') < 0)
            return null;
        JsonNode inner;
        try
        {
            inner = FsJson.Parse(recovery.Value, level);
        }
        catch (FormatException)
        {
            return null; // A damaged recovery string is opaque. Keep scanning its siblings.
        }

        var previous = MissingType;
        MissingType = wrapper.GetString("_missingType") ?? previous;
        var changed = Visit(recovery.Value, inner, offsets == null ? null : recovery.MapOffsets(json, offsets), level);
        MissingType = previous;
        return changed;
    }

    internal static string? VisitTypes(string key, string text, Func<string, string?> visit)
    {
        StringBuilder? changed = null;
        var pos = 0;
        foreach (var (start, length) in ClrTypeNames.Ranges(key, text))
        {
            var name = text.Substring(start, length);
            var replacement = visit(name);
            if (replacement == null || replacement == name)
                continue;
            changed ??= new StringBuilder(text.Length);
            changed.Append(text, pos, start - pos).Append(replacement);
            pos = start + length;
        }
        return changed?.Append(text, pos, text.Length - pos).ToString();
    }
}
