using System;
using System.Collections.Generic;
using System.Linq;
using NodeCanvasUsages.Core.Json;

namespace NodeCanvasUsages.Core.Model;

/// <summary>
/// One refactoring participant. All participants see original identities, so a type change cannot hide
/// a member change, and renaming A to B alongside B to C cannot turn both references into C.
/// </summary>
public abstract class GraphRename
{
    private GraphRename() { }

    private sealed class MemberChange(IEnumerable<GraphUsage> usages, string newName) : GraphRename
    {
        public readonly HashSet<MemberRef> Targets = new(usages.Select(u => u.Reference));
        public readonly string NewName = newName;
    }

    public sealed class TypeChange : GraphRename
    {
        private readonly string myNewName;
        private readonly string myPrefix;
        private readonly bool myIsNamespace;

        internal TypeChange(string oldName, string newName, bool isNamespace)
        {
            OldName = oldName;
            myNewName = newName;
            myIsNamespace = isNamespace;
            myPrefix = oldName + (isNamespace ? "." : "+");
        }

        internal string OldName { get; }

        /// <summary>The index and rewriter share the same namespace and nested-type boundaries.</summary>
        public bool Matches(string name) => !myIsNamespace && name == OldName ||
                                            name.StartsWith(myPrefix, StringComparison.Ordinal);

        internal string Apply(string name) => Matches(name) ? myNewName + name.Substring(OldName.Length) : name;
    }

    public static GraphRename Members(IEnumerable<GraphUsage> usages, string newName) => new MemberChange(usages, newName);

    public static TypeChange Type(string oldName, string newName, bool isNamespace = false) =>
        new(oldName, newName, isNamespace);

    public static Func<string, string?> Combine(IEnumerable<GraphRename> renames)
    {
        var plans = renames.ToArray();
        var members = plans.OfType<MemberChange>().ToArray();
        // Apply inner changes first, so an outer rename still recognizes the enclosing type.
        var types = plans.OfType<TypeChange>().OrderByDescending(p => p.OldName.Length).ToArray();

        string? Member(GraphTraversal _, MemberRef reference)
        {
            foreach (var plan in members)
                if (plan.Targets.Contains(reference))
                    return plan.NewName;
            return null;
        }

        string TypeName(string name)
        {
            var current = name;
            foreach (var plan in types)
                if (plan.Matches(name))
                    current = plan.Apply(current);
            return current;
        }

        return json => new GraphTraversal(members.Length == 0 ? null : Member, types.Length == 0 ? null : TypeName)
            .Visit(json, FsJson.Parse(json));
    }
}
