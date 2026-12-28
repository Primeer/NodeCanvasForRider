using System;
using JetBrains.Application.Parts;
using JetBrains.Application.Threading;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Psi;
using JetBrains.ReSharper.Psi.Caches;
using JetBrains.ReSharper.Resources.Shell;
using JetBrains.Util;

namespace ReSharperPlugin.NodeCanvasUsages.Index;

/// <summary>
/// Tells whether the solution uses NodeCanvas (its <c>NodeCanvas.Framework.Graph</c> type is visible either as
/// source or as a referenced assembly). Without it the plugin does no work at all.
/// Re-check both answers when PSI becomes idle: the package may be installed or removed in an open solution.
/// </summary>
[SolutionComponent(Instantiation.DemandAnyThreadSafe)]
public class NodeCanvasDetector
{
    public const string GraphTypeName = "NodeCanvas.Framework.Graph";

    private enum State { Unknown, Absent, Present }

    private readonly ISolution mySolution;
    private readonly IShellLocks myLocks;
    private readonly IPsiCachesState myCachesState;
    private readonly ILogger myLogger;
    private readonly object myLock = new();
    private volatile State myState;

    public NodeCanvasDetector(Lifetime lifetime, ISolution solution, IShellLocks locks, IPsiCachesState cachesState,
                              ILogger logger)
    {
        mySolution = solution;
        myLocks = locks;
        myCachesState = cachesState;
        myLogger = logger;

        cachesState.IsIdle.Change.Advise(lifetime, args =>
        {
            if (args.HasNew && args.New)
                locks.ExecuteOrQueueReadLockEx(lifetime, "NodeCanvas detection", () => CheckUnderLock(refresh: true));
        });
    }

    public event Action? AvailabilityChanged;

    public bool IsNodeCanvasProject
    {
        get
        {
            var state = myState;
            if (state != State.Unknown)
                return state == State.Present;
            if (myLocks.IsReadAccessAllowed())
                return CheckUnderLock(refresh: false);
            using (ReadLockCookie.Create())
                return CheckUnderLock(refresh: false);
        }
    }

    private bool CheckUnderLock(bool refresh)
    {
        State previous;
        State current;
        lock (myLock)
        {
            previous = myState;
            if (!refresh && previous != State.Unknown)
                return previous == State.Present;

            current = LookupUnderLock() ? State.Present : State.Absent;
            // An incomplete PSI update must never evict a known good index.
            if (current == State.Absent && previous == State.Present && !myCachesState.IsIdle.Value)
                return true;
            myState = current;
        }

        if (previous != current)
        {
            myLogger.Verbose("NodeCanvas detection: {0} -> {1}", previous, current);
            if (previous != State.Unknown)
                AvailabilityChanged?.Invoke();
        }
        return current == State.Present;
    }

    private bool LookupUnderLock()
    {
        var scope = mySolution.GetPsiServices().Symbols.GetSymbolScope(LibrarySymbolScope.FULL, caseSensitive: true);
        return scope.GetTypeElementByCLRName(GraphTypeName) != null;
    }
}
