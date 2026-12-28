using System;
using System.Collections.Generic;

namespace NodeCanvasUsages.Core.Model;

/// <summary>All indexed references of one Unity file. Lists are complete when published to the index.</summary>
public sealed class GraphFileData
{
    public static readonly GraphFileData Empty = new(Array.Empty<GraphUsage>(), Array.Empty<string>(), false);

    public GraphFileData(IReadOnlyList<GraphUsage> usages, IReadOnlyList<string> typeNames, bool isGraphFile = true)
    {
        Usages = usages;
        TypeNames = typeNames;
        IsGraphFile = isGraphFile;
    }

    public IReadOnlyList<GraphUsage> Usages { get; }
    public IReadOnlyList<string> TypeNames { get; }
    public bool IsGraphFile { get; }
}
