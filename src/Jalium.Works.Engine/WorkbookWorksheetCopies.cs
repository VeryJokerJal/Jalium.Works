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
    internal string Rewrite(string formula) => WorkbookReferences.RemapCopiedTables(
        WorkbookReferences.Rename(formula, Source, Destination), Tables, LocalNames);
}

internal static class WorkbookWorksheetCopies
{
    private static readonly ConditionalWeakTable<WorkbookDocument, Trail> History = new();

    internal static ImmutableArray<WorkbookWorksheetCopy> For(WorkbookDocument document) =>
        History.TryGetValue(document, out var history) ? history.Copies : [];

    internal static void Record(WorkbookDocument before, WorkbookDocument after, WorkbookWorksheetCopy copy) =>
        History.Add(after, new(For(before).Add(copy)));

    internal static void CarryForward(WorkbookDocument before, WorkbookDocument after)
    {
        if (!ReferenceEquals(before, after) && History.TryGetValue(before, out var history))
            History.TryAdd(after, history);
    }

    private sealed record Trail(ImmutableArray<WorkbookWorksheetCopy> Copies);
}
