using System;
using System.Collections.Generic;
using System.IO;
using NodeCanvasUsages.Core.Json;
using NodeCanvasUsages.Core.Yaml;

namespace NodeCanvasUsages.Core.Model;

/// <summary>Finds reflection tasks and blackboard bindings in the NodeCanvas graphs of one Unity YAML file.</summary>
public static class GraphScanner
{
    public const string Marker = "_baseInfo";
    public const string PropertyPathKey = "_propertyPath";

    private static readonly HashSet<string> ourTypeKeys = new(StringComparer.Ordinal)
        { "$type", "_type", "_missingType", Marker, "_paramsInfo", "_genericArgumentsInfo", PropertyPathKey };

    public static bool IsTypeKey(string key) => ourTypeKeys.Contains(key);

    public static List<GraphUsage> Scan(string text, string path, Action<Exception>? onError = null) =>
        new(ScanFile(text, path, onError).Usages);

    public static List<string> ScanTypeNames(string text, string path, Action<Exception>? onError = null) =>
        new(ScanFile(text, path, onError).TypeNames);

    /// <summary>One scalar decode and one FullSerializer traversal per graph, including nested recovery states.</summary>
    public static GraphFileData ScanFile(string text, string path, Action<Exception>? onError = null)
    {
        if (!MarkerScanner.ContainsGraph(text))
            return GraphFileData.Empty;

        var file = new UnityYamlFile(text);
        if (file.Slots.Count == 0)
            return GraphFileData.Empty;

        var usages = new List<GraphUsage>();
        var names = new SortedSet<string>(StringComparer.Ordinal);
        var stem = Path.GetFileNameWithoutExtension(path);
        foreach (var slot in file.Slots)
        {
            try
            {
                var span = file.ReadScalar(slot);
                if (string.IsNullOrWhiteSpace(span.Value))
                    continue;
                var root = FsJson.Parse(span.Value);
                var graph = root as JsonObject;
                var graphName = slot.IsBound ? $"{stem}:{slot.OwnerLabel}" : stem;
                var scanner = new UsageCollector(usages, graphName, slot.OwnerLabel, graph);
                new GraphTraversal(scanner.Add, name =>
                {
                    names.Add(name);
                    return null;
                }).Visit(span.Value, root, span.Map);
            }
            catch (FormatException e)
            {
                onError?.Invoke(new FormatException($"{path}: {slot.GraphKey} at line {slot.Line + 1}: {e.Message}", e));
            }
        }

        return new GraphFileData(usages, new List<string>(names));
    }

    /// <summary><c>Ns.Outer+Inner`1</c> → <c>Inner`1</c>: the part a move to another namespace or scope keeps.</summary>
    public static string ClrShortName(string clrName) => clrName.Substring(clrName.LastIndexOfAny(new[] { '.', '+' }) + 1);

    public static GraphKind GraphKindOf(string? type)
    {
        if (type == null)
            return GraphKind.Unknown;
        if (type.EndsWith("BehaviourTree", StringComparison.Ordinal))
            return GraphKind.BehaviourTree;
        if (type.EndsWith("FSM", StringComparison.Ordinal))
            return GraphKind.StateMachine;
        if (type.EndsWith("DialogueTree", StringComparison.Ordinal))
            return GraphKind.DialogueTree;
        return GraphKind.Unknown;
    }

    /// <summary><c>NodeCanvas.Tasks.Actions.SetVariable`1[[...]]</c> → <c>SetVariable</c>.</summary>
    public static string ShortTypeName(string? type)
    {
        if (string.IsNullOrEmpty(type))
            return "?";
        var t = type!;
        var cut = t.IndexOfAny(new[] { '`', '[', ',' });
        if (cut >= 0)
            t = t.Substring(0, cut);
        var dot = t.LastIndexOfAny(new[] { '.', '+' });
        return dot >= 0 ? t.Substring(dot + 1) : t;
    }

    private sealed class UsageCollector
    {
        private readonly List<GraphUsage> myResult;
        private readonly string myGraphName;
        private readonly GraphKind myGraphKind;
        private readonly string? myBoundOwner;
        private readonly JsonObject? myRoot;
        private Dictionary<JsonObject, Owner>? myOwners;

        public UsageCollector(List<GraphUsage> result, string graphName, string? boundOwner, JsonObject? root)
        {
            myResult = result;
            myGraphName = graphName;
            myGraphKind = GraphKindOf(root?.GetString("type"));
            myBoundOwner = boundOwner;
            myRoot = root;
        }

        private Dictionary<JsonObject, Owner> Owners()
        {
            var owners = new Dictionary<JsonObject, Owner>();
            var ids = new Dictionary<string, Owner>(StringComparer.Ordinal);
            if (myRoot?["nodes"] is JsonArray nodes)
            {
                for (var i = 0; i < nodes.Items.Count; i++)
                {
                    if (nodes.Items[i] is not JsonObject node)
                        continue;
                    owners[node] = new Owner(i, $"#{i}", NodeTitle(node));
                    ids[node.GetString("$id") ?? i.ToString()] = owners[node];
                }
            }

            if (myRoot?["connections"] is JsonArray connections)
            {
                foreach (var item in connections.Items)
                {
                    if (item is not JsonObject connection)
                        continue;
                    var source = RefIndex(connection, "_sourceNode") ?? "?";
                    var target = RefIndex(connection, "_targetNode") ?? "?";
                    var title = ShortTypeName(connection.GetString("$type"));
                    var index = -1;
                    if (ids.TryGetValue(source, out var from))
                    {
                        index = from.NodeIndex;
                        source = index.ToString();
                        title += $" from {from.Title}";
                    }
                    if (ids.TryGetValue(target, out var to))
                        target = to.NodeIndex.ToString();
                    owners[connection] = new Owner(index, $"#{source}->#{target}", title);
                }
            }

            return owners;
        }

        private static string NodeTitle(JsonObject node)
        {
            var type = ShortTypeName(node.GetString("$type"));
            var name = node.GetString("_name");
            return string.IsNullOrEmpty(name) ? type : $"{type} \"{name}\"";
        }

        private static string? RefIndex(JsonObject connection, string key) =>
            (connection[key] as JsonObject)?.GetString("$ref");

        public string? Add(GraphTraversal context, MemberRef reference)
        {
            myOwners ??= Owners();
            var ancestors = context.Ancestors;
            var owner = new Owner(-1, "graph", ShortTypeName(myRoot?.GetString("type")));
            JsonObject? task = null;
            for (var k = ancestors.Count - 1; k >= 0; k--)
            {
                var candidate = ancestors[k];
                if (task == null && k < ancestors.Count - 1 && candidate.GetString("$type") != null)
                    task = candidate;
                if (myOwners.TryGetValue(candidate, out var found))
                {
                    owner = found;
                    break;
                }
            }

            var taskType = task?.GetString("$type") ?? "";
            var shortTask = ShortTypeName(taskType);
            var member = reference.MemberName;
            UsageKind kind;
            bool isWrite;
            if (reference.IsBinding)
            {
                kind = UsageKind.Binding;
                isWrite = false;
            }
            else if (reference.IsField)
            {
                kind = UsageKind.Field;
                isWrite = shortTask.StartsWith("Set", StringComparison.Ordinal);
            }
            else if (member.StartsWith("set_", StringComparison.Ordinal))
            {
                kind = UsageKind.Set;
                isWrite = true;
            }
            else
            {
                kind = shortTask.IndexOf("Check", StringComparison.Ordinal) >= 0 ? UsageKind.Check
                    : member.StartsWith("get_", StringComparison.Ordinal) ? UsageKind.Get
                    : UsageKind.Call;
                isWrite = false;
            }

            var agent = (task?["overrideAgent"] as JsonObject)?.GetString("_name");
            myResult.Add(new GraphUsage(
                myGraphName, myGraphKind, myBoundOwner, owner.NodeIndex, owner.Label, owner.Title, kind,
                reference.TypeName, member, reference.ReturnType, reference.ParamsInfo,
                string.IsNullOrEmpty(agent) ? null : agent, taskType, isWrite, context.MissingType,
                context.Offset, reference.GenericArgumentsInfo));
            return null;
        }

        private readonly struct Owner
        {
            public Owner(int nodeIndex, string label, string title)
            {
                NodeIndex = nodeIndex;
                Label = label;
                Title = title;
            }

            public int NodeIndex { get; }
            public string Label { get; }
            public string Title { get; }
        }
    }
}
