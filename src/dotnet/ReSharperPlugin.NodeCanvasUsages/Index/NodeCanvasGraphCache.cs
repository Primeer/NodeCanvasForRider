using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using JetBrains.Application.Parts;
using JetBrains.Application.Settings;
using JetBrains.DataFlow;
using JetBrains.DocumentManagers;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ProjectModel.DataContext;
using JetBrains.ReSharper.Feature.Services.DeferredCaches;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.Caches;
using JetBrains.Util;
using NodeCanvasUsages.Core.Index;
using NodeCanvasUsages.Core.Model;
using ReSharperPlugin.NodeCanvasUsages.Settings;

namespace ReSharperPlugin.NodeCanvasUsages.Index;

/// <summary>A graph reference together with the asset that contains it.</summary>
public readonly struct GraphUsageEntry
{
    public GraphUsageEntry(IPsiSourceFile sourceFile, GraphUsage usage)
    {
        SourceFile = sourceFile;
        Usage = usage;
    }

    public IPsiSourceFile SourceFile { get; }
    public GraphUsage Usage { get; }
}

/// <summary>Read side of the graph usage index.</summary>
public interface IGraphUsageIndex
{
    bool IsEnabled { get; }
    int ModificationCount { get; }

    /// <summary>References whose member name (without <c>get_</c>/<c>set_</c>) is <paramref name="plainMemberName"/>.</summary>
    IReadOnlyList<GraphUsageEntry> GetByMemberName(string plainMemberName);
}

/// <summary>
/// Background index of C# member references in NodeCanvas graphs, built per asset file by the platform's deferred
/// cache machinery (the same one resharper-unity uses for its YAML index). Data is persisted between sessions and
/// rebuilt only for files whose timestamp changed; edits in open documents are picked up as well.
/// Asset files come from the Unity plugin's external files module; this cache is separate from its YAML index.
/// </summary>
[SolutionComponent(Instantiation.DemandAnyThreadSafe)]
public class NodeCanvasGraphCache : DeferredCacheBase<GraphFileData>, IGraphUsageIndex
{
    private static readonly HashSet<string> ourExtensions = new(StringComparer.OrdinalIgnoreCase) { "asset", "prefab", "unity" };

    private readonly NodeCanvasDetector myDetector;
    private readonly DocumentToProjectFileMappingStorage myDocuments;
    private readonly IProperty<bool> myEnabled;
    private readonly IProperty<bool> myIncludeBound;

    private readonly GraphIndex<IPsiSourceFile> myIndex = new();

    public NodeCanvasGraphCache(Lifetime lifetime, IPersistentIndexManager persistentIndexManager,
                                NodeCanvasDetector detector, DocumentToProjectFileMappingStorage documents,
                                ISettingsStore settingsStore, ISolution solution, ILogger logger)
        : base(lifetime, persistentIndexManager, GraphDataMarshaller.Instance, logger)
    {
        myDetector = detector;
        myDocuments = documents;
        var settings = settingsStore.BindToContextLive(lifetime, ContextRange.Smart(solution.ToDataContext2()));
        myEnabled = settings.GetValueProperty(lifetime, (NodeCanvasSettings s) => s.Enabled);
        myIncludeBound = settings.GetValueProperty(lifetime, (NodeCanvasSettings s) => s.IncludeBoundGraphs);
        myIncludeBound.Change.Advise_NoAcknowledgement(lifetime, args =>
        {
            if (args.HasNew && args.HasOld && args.New != args.Old)
                Changed?.Invoke();
        });
    }

    /// <summary>Persisted data from an older plugin build is discarded when this changes.</summary>
    protected override string Version => GraphDataCodec.FormatVersion.ToString();

    /// <summary>Raised when the index content or the display filter changes.</summary>
    public event Action? Changed;

    /// <summary>Increments on every change; lets consumers cache derived data.</summary>
    public int ModificationCount => myIndex.ModificationCount;

    public bool IsEnabled => myEnabled.Value && myDetector.IsNodeCanvasProject;

    /// <summary>Solution-level value of <see cref="NodeCanvasSettings.IncludeBoundGraphs"/>.</summary>
    public bool IncludeBoundGraphs => myIncludeBound.Value;

    /// <summary>Name of the PSI language the Unity plugin assigns to asset files (<c>UnityYamlLanguage.Name</c>).</summary>
    public const string UnityYamlLanguageName = "UnityYaml";

    /// <summary>
    /// A Unity YAML asset as the Unity plugin exposes it (its external files module, like its own asset index uses).
    /// The same file can also be an item of a C# project; that copy is ignored so references are not counted twice.
    /// </summary>
    public static bool IsAssetFile(IPsiSourceFile sourceFile) =>
        sourceFile is not IPsiProjectFile &&
        ourExtensions.Contains(sourceFile.GetLocation().ExtensionNoDot) &&
        sourceFile.PrimaryPsiLanguage.Name == UnityYamlLanguageName;

    public override bool IsApplicable(IPsiSourceFile sourceFile) =>
        myEnabled.Value && IsAssetFile(sourceFile) && myDetector.IsNodeCanvasProject;

    public override object Build(IPsiSourceFile sourceFile)
    {
        var location = sourceFile.GetLocation();
        var document = myDocuments.TryGetDocumentByPath(location);
        string text;
        if (document != null)
        {
            text = document.GetText();
        }
        else
        {
            try
            {
                var contents = MarkerScanner.ReadGraphFile(location.FullPath);
                if (contents == null)
                    return GraphFileData.Empty;
                text = contents;
            }
            catch (IOException e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                // Unity can remove an asset while the deferred queue still contains its old path.
                return GraphFileData.Empty;
            }
        }

        var data = GraphScanner.ScanFile(text, location.Name, e => Logger.Warn(e.Message));
        if (data.IsGraphFile)
            Logger.Verbose("NodeCanvas: scanned {0}: {1} reference(s), {2} type(s)", location.Name, data.Usages.Count,
                data.TypeNames.Count);
        return data;
    }

    protected override void MergeData(IPsiSourceFile sourceFile, GraphFileData data)
    {
        if (myIndex.Replace(sourceFile, data))
            Changed?.Invoke();
    }

    protected override void DropData(IPsiSourceFile sourceFile, GraphFileData data)
    {
        if (myIndex.Drop(sourceFile))
            Changed?.Invoke();
    }

    protected override void InvalidateData()
    {
        if (myIndex.Clear())
            Changed?.Invoke();
    }

    public bool HasTypes => myIndex.HasTypes;
    public bool HasMemberName(string name) => myIndex.HasMemberName(name);

    public IReadOnlyList<GraphUsageEntry> GetByTypeName(string name) => ValidEntries(myIndex.GetByTypeName(name));

    public IReadOnlyList<GraphUsageEntry> GetByMemberName(string name) => ValidEntries(myIndex.GetByMemberName(name));

    private static IReadOnlyList<GraphUsageEntry> ValidEntries(
        IReadOnlyList<(IPsiSourceFile SourceFile, GraphUsage Usage)> entries)
    {
        if (entries.Count == 0)
            return Array.Empty<GraphUsageEntry>();
        return entries.Where(e => e.SourceFile.IsValid()).Select(e => new GraphUsageEntry(e.SourceFile, e.Usage)).ToArray();
    }

    public IReadOnlyList<(string TypeName, IReadOnlyList<IPsiSourceFile> Files)> GetTypeNamesByShortName(string shortName)
    {
        var names = myIndex.GetTypeNamesByShortName(shortName);
        if (names.Count == 0)
            return Array.Empty<(string, IReadOnlyList<IPsiSourceFile>)>();
        return names.Select(n => (n.TypeName, (IReadOnlyList<IPsiSourceFile>)n.Files.Where(f => f.IsValid()).ToArray()))
            .Where(n => n.Item2.Count > 0).ToArray();
    }

    public IReadOnlyList<IPsiSourceFile> FilesForTypeChange(GraphRename.TypeChange change) =>
        myIndex.FilesForTypeChange(change).Where(f => f.IsValid()).ToArray();
}
