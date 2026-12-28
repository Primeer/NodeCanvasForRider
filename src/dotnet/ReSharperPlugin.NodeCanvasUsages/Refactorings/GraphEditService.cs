using System.Collections.Generic;
using System.Linq;
using JetBrains.Application;
using JetBrains.Application.Changes;
using JetBrains.Application.Parts;
using JetBrains.DocumentModel;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Resources.Shell;
using JetBrains.Util;
using JetBrains.Util.Logging;
using NodeCanvasUsages.Core.Model;
using ReSharperPlugin.NodeCanvasUsages.Index;

namespace ReSharperPlugin.NodeCanvasUsages.Refactorings;

/// <summary>One path from indexed candidates to minimal document edits for both Rename and the move quick-fix.</summary>
[SolutionComponent(Instantiation.DemandAnyThreadSafe)]
public sealed class GraphEditService
{
    private static readonly ILogger ourLogger = Logger.GetLogger<GraphEditService>();
    private readonly NodeCanvasGraphCache myCache;

    public GraphEditService(NodeCanvasGraphCache cache) => myCache = cache;

    public IReadOnlyList<IPsiSourceFile> Candidates(GraphRename.TypeChange change) =>
        myCache.IsEnabled ? myCache.FilesForTypeChange(change) : System.Array.Empty<IPsiSourceFile>();

    public List<GraphTextOccurrence> Preview(IPsiSourceFile file, IEnumerable<GraphRename> renames)
    {
        var result = new List<GraphTextOccurrence>();
        if (!file.IsValid())
            return result;
        var document = file.Document;
        var text = document.GetText();
        foreach (var edit in Compute(file, text, renames))
        {
            result.Add(new GraphTextOccurrence(file.GetSolution(), file, document, new TextRange(edit.Start, edit.End),
                text.Substring(edit.Start, edit.End - edit.Start), edit.NewText));
        }
        return result;
    }

    /// <summary>Called inside the quick-fix document transaction. Plan all edits before changing any file.</summary>
    public int UpdateMovedType(string oldName, string newName)
    {
        var changes = new List<(IDocument Document, ModificationStamp Stamp, TextEdit[] Edits)>();
        var change = GraphRename.Type(oldName, newName);
        var renames = new[] { change };
        foreach (var file in Candidates(change))
        {
            Interruption.Current.CheckAndThrow();
            var document = file.Document;
            var stamp = document.LastModificationStamp;
            var edits = Compute(file, document.GetText(), renames);
            if (edits.Length > 0)
                changes.Add((document, stamp, edits));
        }
        if (changes.Count == 0)
            return 0;

        // The quick-fix already owns the document transaction, including source-control checkout.
        // Reject stale offsets or protected documents before the first write.
        using var writeLock = WriteLockCookie.Create();
        if (changes.Any(c => !c.Stamp.Equals(c.Document.LastModificationStamp) || c.Document.ContainsReadOnlyRegions()))
        {
            ourLogger.Warn("NodeCanvas: a graph changed or has read-only regions. No edits applied.");
            return 0;
        }

        foreach (var (document, _, edits) in changes)
        {
            // Apply from the end so earlier offsets remain valid.
            for (var i = edits.Length - 1; i >= 0; i--)
                document.ReplaceText(new TextRange(edits[i].Start, edits[i].End), edits[i].NewText);
        }
        return changes.Count;
    }

    private static TextEdit[] Compute(IPsiSourceFile file, string text, IEnumerable<GraphRename> renames) =>
        GraphRewriter.ComputeJsonEdits(text, GraphRename.Combine(renames),
                onError: e => ourLogger.Warn($"NodeCanvas: skipped graph in {file.GetLocation()}: {e.Message}"))
            .Select(edit => edit.Trim(text)).ToArray();
}
