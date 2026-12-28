using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using JetBrains.Application.Parts;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.Caches;
using JetBrains.ReSharper.Psi.Resolve;
using NodeCanvasUsages.Core.Model;

namespace ReSharperPlugin.NodeCanvasUsages.Index;

/// <summary>
/// Maps graph references to C# members the way NodeCanvas' reflection does: the type is looked up by its CLR name
/// (the type the member was accessed on, so a base class member used through a derived type still resolves), the
/// member by name (<c>get_X</c>/<c>set_X</c> → property <c>X</c>), and overloads by <c>_paramsInfo</c>.
/// </summary>
[SolutionComponent(Instantiation.DemandAnyThreadSafe)]
public class NodeCanvasUsageResolver
{
    private readonly object myLock = new();
    private ResolutionSnapshot? mySnapshot;

    // Never hold the snapshot lock across PSI lookups. A late reader can only populate its own generation.
    private sealed class ResolutionSnapshot(int graphVersion, int psiVersion)
    {
        public readonly int GraphVersion = graphVersion;
        public readonly int PsiVersion = psiVersion;
        public readonly ConcurrentDictionary<string, Dictionary<ITypeMember, List<GraphUsageEntry>>> ByName =
            new(StringComparer.Ordinal);
    }

    private readonly ISolution mySolution;
    private readonly IGraphUsageIndex myCache;

    public NodeCanvasUsageResolver(ISolution solution, IGraphUsageIndex cache)
    {
        mySolution = solution;
        myCache = cache;
    }

    /// <summary>Property for accessors; method, property or field otherwise; <c>null</c> for anything else.</summary>
    public static ITypeMember? Normalize(IDeclaredElement? element) => element switch
    {
        IAccessor accessor => accessor.OwnerMember as IProperty,
        IMethod method => method,
        IProperty property => property,
        IField field => field,
        _ => null,
    };

    /// <summary>Graph references that resolve to <paramref name="element"/>. Requires a read lock.</summary>
    public IReadOnlyList<GraphUsageEntry> FindUsages(IDeclaredElement element, bool includeBound)
    {
        var member = Normalize(element);
        if (member?.GetContainingType() == null || !myCache.IsEnabled)
            return Array.Empty<GraphUsageEntry>();

        var psi = mySolution.GetPsiServices();
        var name = member.ShortName;
        var byMember = psi.CachesState.IsIdle.Value
            ? Snapshot(psi).ByName.GetOrAdd(name, ResolveName)
            : ResolveName(name);
        if (!byMember.TryGetValue(member, out var matches))
            return Array.Empty<GraphUsageEntry>();

        return matches.Where(e => (includeBound || !e.Usage.IsBound) && e.SourceFile.IsValid()).ToArray();
    }

    private ResolutionSnapshot Snapshot(IPsiServices psi)
    {
        lock (myLock)
        {
            var graphVersion = myCache.ModificationCount;
            var psiVersion = psi.Files.PsiCacheTimestamp;
            if (mySnapshot == null || mySnapshot.GraphVersion != graphVersion || mySnapshot.PsiVersion != psiVersion)
                mySnapshot = new ResolutionSnapshot(graphVersion, psiVersion);
            return mySnapshot;
        }
    }

    private Dictionary<ITypeMember, List<GraphUsageEntry>> ResolveName(string name)
    {
        var result = new Dictionary<ITypeMember, List<GraphUsageEntry>>();
        var candidates = myCache.GetByMemberName(name);
        if (candidates.Count == 0)
            return result;

        var scope = SymbolScope();
        var types = new Dictionary<string, ITypeElement?>(StringComparer.Ordinal);
        var members = new Dictionary<MemberRef, ITypeMember?>();
        foreach (var entry in candidates)
        {
            var usage = entry.Usage;
            if (!members.TryGetValue(usage.Reference, out var resolved))
            {
                if (!types.TryGetValue(usage.DeclaringTypeName, out var type))
                    types[usage.DeclaringTypeName] = type = scope.GetTypeElementByCLRName(usage.DeclaringTypeName);
                members[usage.Reference] = resolved = type == null ? null : ResolveMember(type, usage);
            }
            if (resolved == null)
                continue;
            if (!result.TryGetValue(resolved, out var entries))
                result[resolved] = entries = new List<GraphUsageEntry>();
            entries.Add(entry);
        }

        return result;
    }

    public int CountUsages(IDeclaredElement element, bool includeBound) => FindUsages(element, includeBound).Count;

    /// <summary>The member a reference points to, or <c>null</c> when it no longer resolves. Requires a read lock.</summary>
    public ITypeMember? Resolve(GraphUsage usage)
    {
        var type = SymbolScope().GetTypeElementByCLRName(usage.DeclaringTypeName);
        return type == null ? null : ResolveMember(type, usage);
    }

    public ITypeElement? ResolveType(GraphUsage usage) => SymbolScope().GetTypeElementByCLRName(usage.DeclaringTypeName);

    /// <summary>A type with this CLR name exists in the solution or its libraries. Requires a read lock.</summary>
    public bool TypeExists(string clrName) => SymbolScope().GetTypeElementByCLRName(clrName) != null;

    private ISymbolScope SymbolScope() =>
        mySolution.GetPsiServices().Symbols.GetSymbolScope(LibrarySymbolScope.FULL, caseSensitive: true);

    public static ITypeMember? ResolveMember(ITypeElement type, GraphUsage usage)
    {
        var name = usage.PlainMemberName;
        var typeArguments = ClrTypeNames.Arguments(usage.TypeName);
        Dictionary<ITypeParameter, string>? bindings = null;
        if (typeArguments.Count > 0)
        {
            var parameters = AllTypeParameters(type);
            if (parameters.Count != typeArguments.Count)
                return null;
            bindings = new Dictionary<ITypeParameter, string>();
            for (var i = 0; i < parameters.Count; i++)
                bindings.Add(parameters[i], typeArguments[i]);
        }

        var methodArguments = string.IsNullOrEmpty(usage.GenericArgumentsInfo)
            ? Array.Empty<string>() : usage.GenericArgumentsInfo!.Split('|');
        foreach (var (t, substitution) in SelfAndSuperTypes(type))
        {
            if (!t.HasMemberWithName(name, ignoreCase: false))
                continue;
            foreach (var m in t.GetMembers())
            {
                if (m.ShortName != name)
                    continue;
                switch (usage.Kind)
                {
                    case UsageKind.Binding when m is IField or IProperty { Parameters.Count: 0 }:
                        return m;
                    case UsageKind.Binding:
                        continue;
                    case UsageKind.Field when m is IField:
                        return m;
                    case UsageKind.Field:
                        continue;
                }

                if (usage.IsPropertyAccessor)
                {
                    if (m is not IProperty { Parameters.Count: 0 } property)
                        continue;
                    var accessor = usage.Kind == UsageKind.Set ? property.Setter : property.Getter;
                    if (accessor != null && ParametersMatch(accessor, usage.ParamsInfo, substitution, bindings, methodArguments))
                        return property;
                }
                else if (m is IMethod method && m is not IAccessor &&
                         ParametersMatch(method, usage.ParamsInfo, substitution, bindings, methodArguments))
                {
                    return m;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The type and its supertypes, each with the substitution of its type parameters as seen from
    /// <paramref name="type"/>: reflection on <c>Bot : Singleton&lt;Bot&gt;</c> writes <c>Demo.Bot</c>, not <c>T</c>.
    /// </summary>
    private static IEnumerable<(ITypeElement Type, ISubstitution Substitution)> SelfAndSuperTypes(ITypeElement type)
    {
        var visited = new HashSet<ITypeElement>();
        var queue = new Queue<(ITypeElement, ISubstitution)>();
        queue.Enqueue((type, EmptySubstitution.INSTANCE));
        while (queue.Count > 0)
        {
            var (t, substitution) = queue.Dequeue();
            if (!visited.Add(t))
                continue;
            yield return (t, substitution);
            // base class first, so the nearest declaration wins as in Type.GetMethod
            var supers = new List<(ITypeElement, ISubstitution)>();
            foreach (var super in t.GetSuperTypes())
            {
                var resolved = (substitution.Apply(super) as IDeclaredType ?? super).Resolve();
                if (resolved.DeclaredElement is ITypeElement element)
                    supers.Add((element, resolved.Substitution));
            }

            foreach (var super in supers.OrderBy(s => s.Item1 is IInterface ? 1 : 0))
                queue.Enqueue(super);
        }
    }

    /// <param name="substitution">Type arguments of the type the method is reached through (see <see cref="SelfAndSuperTypes"/>).</param>
    private static bool ParametersMatch(IMethod method, string? paramsInfo, ISubstitution substitution,
                                        Dictionary<ITypeParameter, string>? bindings, string[] methodArguments)
    {
        if (method.TypeParameters.Count != methodArguments.Length)
            return false;
        if (methodArguments.Length > 0)
        {
            bindings = bindings == null ? new Dictionary<ITypeParameter, string>() : new Dictionary<ITypeParameter, string>(bindings);
            for (var i = 0; i < methodArguments.Length; i++)
                bindings.Add(method.TypeParameters[i], ClrTypeNames.StripAssemblies(methodArguments[i]));
        }

        var expected = string.IsNullOrEmpty(paramsInfo) ? Array.Empty<string>() : paramsInfo!.Split('|');
        var parameters = method.Parameters;
        if (parameters.Count != expected.Length)
            return false;
        for (var i = 0; i < expected.Length; i++)
        {
            var parameterType = parameters[i].Type;
            var actual = ClrName(substitution.Apply(parameterType), bindings);
            if (parameters[i].Kind is ParameterKind.REFERENCE or ParameterKind.OUTPUT or ParameterKind.READONLY_REFERENCE)
                actual += "&";
            if (actual != ClrTypeNames.StripAssemblies(expected[i]))
                return false;
        }

        return true;
    }

    /// <summary>The CLR name of a type as <c>System.Type.FullName</c> spells it, without assembly qualifiers.</summary>
    private static string ClrName(IType type, IReadOnlyDictionary<ITypeParameter, string>? bindings)
    {
        switch (type)
        {
            case IArrayType array:
                return ClrName(array.ElementType, bindings) + "[" + new string(',', array.Rank - 1) + "]";
            case IPointerType pointer:
                return ClrName(pointer.ElementType, bindings) + "*";
            case IDeclaredType declared:
            {
                var resolve = declared.Resolve();
                if (resolve.DeclaredElement is ITypeParameter typeParameter)
                    return bindings != null && bindings.TryGetValue(typeParameter, out var bound)
                        ? bound : typeParameter.ShortName;
                var element = declared.GetTypeElement();
                if (element == null)
                    return declared.GetClrName().FullName;
                var sb = new StringBuilder(element.GetClrName().FullName);
                var typeParameters = AllTypeParameters(element);
                if (typeParameters.Count > 0)
                {
                    sb.Append('[');
                    for (var i = 0; i < typeParameters.Count; i++)
                    {
                        if (i > 0)
                            sb.Append(',');
                        sb.Append('[').Append(ClrName(resolve.Substitution[typeParameters[i]], bindings)).Append(']');
                    }

                    sb.Append(']');
                }

                return sb.ToString();
            }
            default:
                return type.GetPresentableName(JetBrains.ReSharper.Psi.CSharp.CSharpLanguage.Instance!);
        }
    }

    private static List<ITypeParameter> AllTypeParameters(ITypeElement element)
    {
        var chain = new List<ITypeElement>();
        for (var t = element; t != null; t = t.GetContainingType())
            chain.Insert(0, t);
        return chain.SelectMany(t => t.TypeParameters).ToList();
    }
}
