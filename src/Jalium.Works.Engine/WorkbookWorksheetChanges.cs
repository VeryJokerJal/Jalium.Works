using System.Collections.Immutable;
using System.Runtime.CompilerServices;

namespace Jalium.Works.Engine;

internal sealed record WorkbookWorksheetCopy(Worksheet Source, Worksheet Copy,
    ImmutableDictionary<Guid, string> SheetNames, ImmutableArray<WorkbookDefinedName> Definitions,
    ImmutableArray<WorksheetCopyNameChange> Names, WorksheetCopyReferences References)
{
    internal Dictionary<string, string> NamesOf(WorksheetCopyNameKind kind) =>
        Names.Where(change => change.Kind == kind).ToDictionary(change => change.Original, change => change.Copy,
            StringComparer.OrdinalIgnoreCase);

    internal Guid CopyIdentity(string kind, Guid source) =>
        CopyWorksheet.CopyIdentity(Copy.Id, kind, source);
}

internal sealed record WorksheetCopyReferences(string Source, string Destination, IReadOnlyDictionary<string, string> Tables,
    IReadOnlySet<string> LocalNames)
{
    internal string Rewrite(string formula) => WorkbookReferences.RemapTableTokens(
        WorkbookReferences.Rename(formula, Source, Destination), Tables, LocalNames);
}

internal sealed record WorkbookSheetRemoval(Guid SheetId, ImmutableArray<Guid> SheetOrder);

internal static class WorkbookWorksheetChanges
{
    private static readonly ConditionalWeakTable<WorkbookDocument, Trail> History = new();
    private static readonly Trail Empty = new([], []);

    internal static ImmutableArray<WorkbookWorksheetCopy> Copies(WorkbookDocument document) => Get(document).Copies;

    internal static ImmutableArray<WorkbookSheetRemoval> Deletions(WorkbookDocument document) => Get(document).Deletions;

    internal static void RecordCopy(WorkbookDocument before, WorkbookDocument after, WorkbookWorksheetCopy copy)
    {
        var history = Get(before);
        History.Add(after, history with { Copies = history.Copies.Add(copy) });
    }

    internal static void RecordDeletion(WorkbookDocument before, WorkbookDocument after, WorkbookSheetRemoval deletion)
    {
        var history = Get(before);
        History.Add(after, history with { Deletions = history.Deletions.Add(deletion) });
    }

    private static Trail Get(WorkbookDocument document) => History.TryGetValue(document, out var trail) ? trail : Empty;

    internal static void CarryForward(WorkbookDocument before, WorkbookDocument after)
    {
        if (!ReferenceEquals(before, after) && History.TryGetValue(before, out var history))
            History.TryAdd(after, history);
    }

    private sealed record Trail(ImmutableArray<WorkbookWorksheetCopy> Copies, ImmutableArray<WorkbookSheetRemoval> Deletions);
}
