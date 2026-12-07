using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

internal sealed record WorkbookWorksheetTabsEdit(WorkbookDocument Baseline, WorkbookPackageLayout Layout,
    ImmutableArray<int> DestinationIndices, ImmutableHashSet<Guid> VisibilityChanges, ImmutableHashSet<Guid> ColorChanges,
    ImmutableDictionary<string, Guid> SourceIdentities, bool OrderChanged)
{
    internal bool UpdatesViews => OrderChanged || !VisibilityChanges.IsEmpty;

    internal static CompatibilityNotice Notice { get; } = new("XLS-PACKAGE-WORKSHEET-TABS", "工作表标签",
        CompatibilityImpact.Information, "保存将在原包更新工作表顺序、可见性或标签颜色，并保留关联的工作表部件。");

    internal static WorkbookWorksheetTabsEdit? Create(WorkbookDocument before, WorkbookDocument after,
        WorkbookPackageLayout native, out CompatibilityNotice? blocked)
    {
        blocked = null;
        var oldById = before.Sheets.ToDictionary(sheet => sheet.Id);
        var visibility = ImmutableHashSet.CreateBuilder<Guid>();
        var colors = ImmutableHashSet.CreateBuilder<Guid>();
        var projected = ImmutableArray.CreateBuilder<Worksheet>(after.Sheets.Length);
        bool reordered = false;
        for (int index = 0; index < after.Sheets.Length; index++)
        {
            var current = after.Sheets[index];
            var old = oldById[current.Id];
            reordered |= current.Id != before.Sheets[index].Id;
            bool stateChanged = old.Visibility != current.Visibility;
            bool colorChanged = old.TabColor != current.TabColor;
            if (stateChanged) visibility.Add(current.Id);
            if (colorChanged) colors.Add(current.Id);
            projected.Add(stateChanged || colorChanged ? old with { Visibility = current.Visibility, TabColor = current.TabColor } : old);
        }
        if (!reordered && visibility.Count == 0 && colors.Count == 0) return null;
        if (!native.CanPreserveIdentity || reordered && !native.CanReorderWorksheets)
        {
            blocked = new("XLS-PACKAGE-WORKSHEET-TAB-DEPENDENCY", "工作表标签", CompatibilityImpact.PotentialLoss,
                "源文件含有无法原位更新的工作表标识或局部名称作用域。可将变更另存为兼容副本。");
            return null;
        }

        var byId = after.Sheets.Select((sheet, index) => (sheet.Id, index)).ToDictionary(item => item.Id, item => item.index);
        var destinations = before.Sheets.Select(sheet => byId[sheet.Id]).ToImmutableArray();
        var layout = reordered ? native with
        {
            WorksheetIdentities = native.WorksheetIdentities.ToImmutableDictionary(item => ReindexKey(item.Key, destinations),
                item => item.Value, StringComparer.Ordinal)
        } : native;
        return new(before with { Sheets = projected.MoveToImmutable() }, layout, destinations, visibility.ToImmutable(), colors.ToImmutable(),
            native.WorksheetIdentities, reordered);
    }

    internal static bool IsWorksheetIdentity(string key) => TryOrdinal(key, out _, out _, out _);

    internal static string ReindexKey(string key, ImmutableArray<int> destinations)
    {
        if (!TryOrdinal(key, out int start, out int end, out int index) ||
            index >= destinations.Length || destinations[index] == index) return key;
        return ReplaceOrdinal(key, start, end, destinations[index]);
    }

    internal static string ReindexKey(string key, int from, int to) =>
        TryOrdinal(key, out int start, out int end, out int index) && index == from ? ReplaceOrdinal(key, start, end, to) : key;

    private static string ReplaceOrdinal(string key, int start, int end, int index) =>
        string.Concat(key.AsSpan(0, start), index.ToString(CultureInfo.InvariantCulture), key.AsSpan(end));

    internal static bool TryOrdinal(string key, out int start, out int end, out int index)
    {
        index = -1;
        start = key.IndexOf(':') + 1;
        end = key.IndexOf(':', start);
        if (end < 0) end = key.Length;
        if (start == 0 || key.AsSpan(0, start - 1) is not ("sheet" or "scenario" or "cse" or "dataTable" or "pivot" or "sparkline"))
            return false;
        return (end - start <= 1 || key[start] != '0') &&
            int.TryParse(key.AsSpan(start, end - start), NumberStyles.None, CultureInfo.InvariantCulture, out index) && index >= 0;
    }
}
