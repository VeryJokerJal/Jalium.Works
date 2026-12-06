using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

/// <summary>A logical Word text span measured in UTF-16 offsets within each source paragraph.</summary>
public sealed record WordTextRange(TextRangePoint Start, TextRangePoint End);

/// <summary>A page selection whose ordered source ranges belong to one immutable document revision.</summary>
public sealed class WordPageTextSelection
{
    internal WordPageTextSelection(DocumentSnapshot snapshot, ImmutableArray<WordTextRange> ranges)
    {
        Snapshot = snapshot;
        Ranges = ranges;
    }

    internal DocumentSnapshot Snapshot { get; }
    public Guid DocumentId => Snapshot.Document.Id;
    public long Revision => Snapshot.Revision;
    public ImmutableArray<WordTextRange> Ranges { get; }
    public bool IsEmpty => Ranges.IsEmpty;

    internal void RequireSnapshot(DocumentSnapshot snapshot)
    {
        if (snapshot.Revision != Revision || !ReferenceEquals(snapshot.Document, Snapshot.Document))
            throw new EditConflictException("选区所属的文档修订已变更。");
    }
}

public sealed partial class WordPageTextLayout
{
    /// <summary>Normalizes logical ranges in source order and removes overlapping text. Adjacent ranges retain their clipboard breaks.</summary>
    public WordPageTextSelection SelectText(IEnumerable<WordTextRange> ranges)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        return CreateSelection(ranges);
    }

    /// <summary>Selects the graphemes within a rectangle in physical page points. Each visual line contributes its own ranges.</summary>
    public WordPageTextSelection SelectRectangle(LayoutRect rectangle)
    {
        if (!rectangle.IsValid) throw new ArgumentOutOfRangeException(nameof(rectangle));
        if (rectangle.Width == 0 || rectangle.Height == 0) return new(_snapshot, []);

        var ranges = new List<WordTextRange>();
        foreach (var line in _lines)
        {
            if (line.Top >= rectangle.Bottom || line.Bottom <= rectangle.Y) continue;
            int start = -1, end = -1;
            foreach (var cluster in line.Clusters.Where(cluster =>
                     cluster.Start < cluster.End && cluster.Left < cluster.Right &&
                     (cluster.Left + cluster.Right) / 2 >= rectangle.X &&
                     (cluster.Left + cluster.Right) / 2 < rectangle.Right).OrderBy(cluster => cluster.Start))
            {
                if (start >= 0 && cluster.Start > end)
                {
                    ranges.Add(new(new(line.ParagraphId, start), new(line.ParagraphId, end)));
                    start = -1;
                }
                if (start < 0) start = cluster.Start;
                end = Math.Max(end, cluster.End);
            }
            if (start >= 0) ranges.Add(new(new(line.ParagraphId, start), new(line.ParagraphId, end)));
        }
        return CreateSelection(ranges);
    }

    /// <summary>Returns the on-page highlights for all ranges in the selection.</summary>
    public ImmutableArray<LayoutRect> GetSelectionBounds(WordPageTextSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        selection.RequireSnapshot(_snapshot);
        if (selection.IsEmpty) return [];
        var ranges = selection.Ranges.Select(range =>
            (_paragraphIndices[range.Start.ParagraphId], range.Start.Offset,
             _paragraphIndices[range.End.ParagraphId], range.End.Offset)).ToArray();
        return ProjectSelection(ranges);
    }

    /// <summary>Copies selected ranges in source order, with a line break between separate ranges.</summary>
    public string GetSelectionText(WordPageTextSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        selection.RequireSnapshot(_snapshot);
        return string.Join(Environment.NewLine, selection.Ranges.Select(range => GetSelectionText(range.Start, range.End)));
    }

    private WordPageTextSelection CreateSelection(IEnumerable<WordTextRange> ranges)
    {
        var ordered = new List<WordTextRange>();
        foreach (var range in ranges)
        {
            ArgumentNullException.ThrowIfNull(range);
            var (start, end) = InDocumentOrder(range.Start, range.End);
            if (start != end) ordered.Add(new(start, end));
        }

        ordered.Sort((left, right) => Compare(left.Start, right.Start));
        var merged = ImmutableArray.CreateBuilder<WordTextRange>();
        foreach (var range in ordered)
        {
            if (merged.Count == 0 || Compare(range.Start, merged[^1].End) >= 0)
                merged.Add(range);
            else if (Compare(range.End, merged[^1].End) > 0)
                merged[^1] = merged[^1] with { End = range.End };
        }
        return new(_snapshot, merged.ToImmutable());

        int Compare(TextRangePoint left, TextRangePoint right) =>
            (_paragraphIndices[left.ParagraphId], left.Offset).CompareTo((_paragraphIndices[right.ParagraphId], right.Offset));
    }
}
