using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using NodeCanvasUsages.Core.Model;

namespace NodeCanvasUsages.Core.Index;

/// <summary>
/// In-memory projection of the per-file cache. Updates replace a file atomically. Readers receive snapshots
/// so validity checks and symbol resolution never run while holding the index lock.
/// </summary>
public sealed class GraphIndex<TFile> where TFile : notnull
{
    private readonly object myLock = new();
    private readonly Dictionary<TFile, GraphFileData> myFiles = new();
    private readonly Dictionary<string, List<(TFile, GraphUsage)>> myByMember = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(TFile, GraphUsage)>> myByType = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, HashSet<TFile>>> myNames = new(StringComparer.Ordinal);
    private int myVersion;

    public int ModificationCount => Volatile.Read(ref myVersion);

    public bool HasTypes
    {
        get
        {
            lock (myLock)
                return myNames.Count > 0;
        }
    }

    public bool Replace(TFile file, GraphFileData data)
    {
        lock (myLock)
        {
            if (myFiles.TryGetValue(file, out var old))
                Remove(file, old);
            else if (!data.IsGraphFile)
                return false;

            if (data.IsGraphFile)
            {
                myFiles[file] = data;
                foreach (var usage in data.Usages)
                {
                    Add(myByMember, usage.PlainMemberName, file, usage);
                    Add(myByType, usage.DeclaringTypeName, file, usage);
                }

                foreach (var name in data.TypeNames)
                {
                    var shortName = GraphScanner.ClrShortName(name);
                    if (!myNames.TryGetValue(shortName, out var names))
                        myNames[shortName] = names = new Dictionary<string, HashSet<TFile>>(StringComparer.Ordinal);
                    if (!names.TryGetValue(name, out var files))
                        names[name] = files = new HashSet<TFile>();
                    files.Add(file);
                }
            }

            myVersion++;
            return true;
        }
    }

    public bool Drop(TFile file) => Replace(file, GraphFileData.Empty);

    public bool Clear()
    {
        lock (myLock)
        {
            if (myFiles.Count == 0)
                return false;
            myFiles.Clear();
            myByMember.Clear();
            myByType.Clear();
            myNames.Clear();
            myVersion++;
            return true;
        }
    }

    public bool HasMemberName(string name)
    {
        lock (myLock)
            return myByMember.ContainsKey(name);
    }

    public IReadOnlyList<(TFile SourceFile, GraphUsage Usage)> GetByMemberName(string name) => Snapshot(myByMember, name);
    public IReadOnlyList<(TFile SourceFile, GraphUsage Usage)> GetByTypeName(string name) => Snapshot(myByType, name);

    private IReadOnlyList<(TFile, GraphUsage)> Snapshot(Dictionary<string, List<(TFile, GraphUsage)>> index, string key)
    {
        lock (myLock)
            return index.TryGetValue(key, out var list) ? list.ToArray() : Array.Empty<(TFile, GraphUsage)>();
    }

    public IReadOnlyList<(string TypeName, TFile[] Files)> GetTypeNamesByShortName(string shortName)
    {
        lock (myLock)
        {
            if (!myNames.TryGetValue(shortName, out var names))
                return Array.Empty<(string, TFile[])>();
            return names.Select(n => (n.Key, n.Value.ToArray())).ToArray();
        }
    }

    /// <summary>A type rename also affects its nested types. A namespace rename affects all subnamespaces.</summary>
    public IReadOnlyList<TFile> FilesForTypeChange(GraphRename.TypeChange change)
    {
        var files = new HashSet<TFile>();
        lock (myLock)
        {
            foreach (var group in myNames.Values)
            foreach (var pair in group)
            {
                if (change.Matches(pair.Key))
                    files.UnionWith(pair.Value);
            }
        }

        return files.ToArray();
    }

    private static void Add(Dictionary<string, List<(TFile, GraphUsage)>> index, string key, TFile file, GraphUsage usage)
    {
        if (!index.TryGetValue(key, out var list))
            index[key] = list = new List<(TFile, GraphUsage)>();
        list.Add((file, usage));
    }

    private static void RemoveEntries(Dictionary<string, List<(TFile, GraphUsage)>> index, IEnumerable<string> keys,
                                      TFile file)
    {
        foreach (var key in keys.Distinct(StringComparer.Ordinal))
        {
            var entries = index[key];
            entries.RemoveAll(entry => EqualityComparer<TFile>.Default.Equals(entry.Item1, file));
            if (entries.Count == 0)
                index.Remove(key);
        }
    }

    private void Remove(TFile file, GraphFileData data)
    {
        myFiles.Remove(file);
        RemoveEntries(myByMember, data.Usages.Select(u => u.PlainMemberName), file);
        RemoveEntries(myByType, data.Usages.Select(u => u.DeclaringTypeName), file);
        foreach (var name in data.TypeNames)
        {
            var shortName = GraphScanner.ClrShortName(name);
            if (!myNames.TryGetValue(shortName, out var names) || !names.TryGetValue(name, out var files))
                continue;
            files.Remove(file);
            if (files.Count == 0)
                names.Remove(name);
            if (names.Count == 0)
                myNames.Remove(shortName);
        }
    }
}
