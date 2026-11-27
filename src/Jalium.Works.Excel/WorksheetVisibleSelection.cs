using System.Collections.Immutable;

namespace Jalium.Works.Excel;

public sealed record WorksheetVisibleSelection(ImmutableArray<int> Rows, ImmutableArray<int> Columns)
{
    public long CellCount => (long)Rows.Length * Columns.Length;
}
