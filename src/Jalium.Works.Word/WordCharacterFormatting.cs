using System.Collections.Immutable;
using System.Xml;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

/// <summary>Updates only the specified character properties. Null preserves the existing value.</summary>
public sealed record WordCharacterFormatChange(string? Font = null, double? PointSize = null, string? Color = null,
    bool? Bold = null, bool? Italic = null, bool? Underline = null, TextHighlightColor? Highlight = null,
    double? CharacterSpacing = null, TextBaseline? Baseline = null, bool? Hidden = null)
{
    /// <summary>Null keeps the current emphasis. None explicitly clears a style or direct mark.</summary>
    public TextEmphasisMark? Emphasis { get; init; }

    internal WordCharacterFormatChange Normalize()
    {
        if (Font is { } font && (string.IsNullOrWhiteSpace(font) || font.Length > 255 || font.Any(char.IsControl)))
            throw new ArgumentException("请输入有效的字体名称。", nameof(Font));
        if (Font is not null) XmlConvert.VerifyXmlChars(Font);
        if (Color is { } color && (color.Length != 7 || color[0] != '#' || !color.Skip(1).All(Uri.IsHexDigit)))
            throw new ArgumentException("请使用 #RRGGBB 格式的文字颜色。", nameof(Color));
        if (PointSize is { } size && (!double.IsFinite(size) || size is < 1 or > 400))
            throw new ArgumentOutOfRangeException(nameof(PointSize), "字号必须在 1 至 400 磅之间。");
        if (!TextCharacterEffects.Valid(Highlight, CharacterSpacing, Baseline, Emphasis))
            throw new ArgumentException("字距、高亮、上下标或着重号值无效。");
        return this with
        {
            Font = Font?.Trim(),
            PointSize = PointSize is { } points ? Math.Round(points * 2, MidpointRounding.AwayFromZero) / 2 : null,
            Color = Color?.ToUpperInvariant(),
            CharacterSpacing = CharacterSpacing is { } spacing ? Math.Round(spacing * 20, MidpointRounding.AwayFromZero) / 20 : null
        };
    }

    internal WordCharacterFormatChange Overlay(WordCharacterFormatChange change) =>
        new(change.Font ?? Font, change.PointSize ?? PointSize, change.Color ?? Color, change.Bold ?? Bold,
            change.Italic ?? Italic, change.Underline ?? Underline, change.Highlight ?? Highlight,
            change.CharacterSpacing ?? CharacterSpacing, change.Baseline ?? Baseline, change.Hidden ?? Hidden)
            { Emphasis = change.Emphasis ?? Emphasis };

    internal TextFormat Apply(TextFormat source)
    {
        var flags = source.ExplicitOverrides;
        Flag(Bold, TextFormatOverride.Bold);
        Flag(Italic, TextFormatOverride.Italic);
        Flag(Underline, TextFormatOverride.Underline);
        return source with
        {
            Font = Font ?? source.Font,
            Fonts = Font is null ? source.Fonts : null,
            PointSize = PointSize ?? source.PointSize,
            Color = Color ?? source.Color,
            ThemeColor = Color is null ? source.ThemeColor : null,
            Bold = Bold ?? source.Bold,
            Italic = Italic ?? source.Italic,
            Underline = Underline ?? source.Underline,
            ExplicitOverrides = flags,
            Highlight = Highlight ?? source.Highlight,
            CharacterSpacing = CharacterSpacing ?? source.CharacterSpacing,
            Baseline = Baseline ?? source.Baseline,
            Emphasis = Emphasis ?? source.Emphasis,
            Hidden = Hidden ?? source.Hidden
        };

        void Flag(bool? value, TextFormatOverride flag)
        {
            if (value.HasValue) flags = value.Value ? flags & ~flag : flags | flag;
        }
    }
}

public static partial class WordSdk
{
    /// <summary>Applies character formatting to a current Word page selection in one undoable edit.</summary>
    public static EditResult ApplyCharacterFormat(WorksSession session, WordPageTextSelection selection, WordCharacterFormatChange change,
        string author = "Jalium Works")
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot();
        var edit = WordCharacterFormatting.Prepare(snapshot, selection, change, author);
        return edit is null ? new EditResult(snapshot.Revision, false, []) : ApplyStyleEdit(session, edit, snapshot.Revision);
    }

    /// <summary>Returns the shared effective properties of selected text. Mixed properties are null.</summary>
    public static WordCharacterFormatChange? InspectCharacterFormat(WordPageTextSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        return WordCharacterFormatting.Inspect(selection.Snapshot, selection, null);
    }
}

internal static class WordCharacterFormatting
{
    internal static DocumentEdit? Prepare(DocumentSnapshot snapshot, WordPageTextSelection selection, WordCharacterFormatChange change,
        string author)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(change);
        selection.RequireSnapshot(snapshot);
        if (!TextRevisions.IsAuthor(author)) throw new ArgumentException("请输入有效的修订作者。", nameof(author));
        var normalized = change.Normalize();
        var document = (TextDocument)snapshot.Document;
        var selected = Selections(document, selection);
        var updated = new Dictionary<Guid, TextParagraph>();
        var protectedEdits = document.EditingProtection is { IsActive: true } ? ImmutableArray.CreateBuilder<DocumentEdit>() : null;
        var now = DateTimeOffset.UtcNow;

        foreach (var (paragraph, ranges) in selected)
        {
            var runs = ImmutableArray.CreateBuilder<TextRun>();
            bool changed = false;
            int at = 0;
            foreach (var run in paragraph.Runs)
            {
                int end = at + run.Text.Length;
                int start = at;
                at = end;
                var format = normalized.Apply(run.Format);
                if (start == end || format == run.Format || !IsText(run))
                {
                    runs.Add(run);
                    continue;
                }

                int tail = start;
                foreach (var range in ranges)
                {
                    if (range.End <= start) continue;
                    if (range.Start >= end) break;
                    int left = Math.Max(start, range.Start), right = Math.Min(end, range.End);
                    if (tail < left) runs.Add(run with { Text = run.Text[(tail - start)..(left - start)] });
                    var edited = run with { Text = run.Text[(left - start)..(right - start)], Format = format };
                    runs.Add(edited);
                    protectedEdits?.Add(new ReviseText(paragraph.Id, left, right - left, [edited], author, now, Guid.NewGuid())
                    { RespectTracking = true });
                    tail = right;
                    changed = true;
                }
                if (tail < end) runs.Add(tail == start ? run : run with { Text = run.Text[(tail - start)..] });
            }
            if (changed) updated.Add(paragraph.Id, paragraph with { Runs = TextNavigation.JoinPlainRuns(runs.ToImmutable()) });
        }

        if (updated.Count == 0) return null;
        if (protectedEdits is not null) return new EditBatch(protectedEdits.ToImmutable());
        var paragraphs = document.Paragraphs.Select(Rewrite).ToImmutableArray();
        var tables = document.Tables.Select(table =>
        {
            var rows = table.Rows.Select(row =>
            {
                var cells = row.Cells.Select(cell =>
                {
                    var content = cell.Paragraphs.Select(Rewrite).ToImmutableArray();
                    return content.SequenceEqual(cell.Paragraphs) ? cell : cell with { Paragraphs = content };
                }).ToImmutableArray();
                return cells.SequenceEqual(row.Cells) ? row : row with { Cells = cells };
            }).ToImmutableArray();
            return rows.SequenceEqual(table.Rows) ? table : table with { Rows = rows };
        }).ToImmutableArray();
        return new ReplaceParagraphs(paragraphs, tables, UseSuppliedPictures: true, UseSuppliedFields: true, UseSuppliedNavigation: true,
            RevisionAuthor: author, RevisionTime: now);

        TextParagraph Rewrite(TextParagraph paragraph) => updated.GetValueOrDefault(paragraph.Id, paragraph);
    }

    internal static WordCharacterFormatChange? Inspect(DocumentSnapshot snapshot, WordPageTextSelection? selection, TextRangePoint? caret)
    {
        selection?.RequireSnapshot(snapshot);
        if (snapshot.Document is not TextDocument document) return null;
        var styles = new TextStyleResolver(document.Styles ?? TextStyleResolver.BuiltIn);
        WordCharacterFormatChange? common = null;
        if (selection is { IsEmpty: false })
        {
            foreach (var (paragraph, ranges) in Selections(document, selection))
            {
                var inherited = WordSdk.ResolveParagraphStyle(document, paragraph, styles);
                foreach (var segment in TextNavigation.Segments(paragraph))
                {
                    int end = segment.Offset + segment.Run.Text.Length;
                    if (segment.Offset == end || !IsText(segment.Run)) continue;
                    int index = ranges.FindIndex(range => range.Start < end && segment.Offset < range.End);
                    if (index < 0) continue;
                    int offset = Math.Max(segment.Offset, ranges[index].Start);
                    Include(Effective(paragraph, segment.Run.Format, inherited, offset));
                }
            }
        }
        else if (caret is { } position)
        {
            var paragraph = TextProofing.Find(document, position.ParagraphId);
            var inherited = WordSdk.ResolveParagraphStyle(document, paragraph, styles);
            Include(Effective(paragraph, WordTextEditing.FormatAt(paragraph, position.Offset), inherited, position.Offset));
        }
        return common;

        TextFormat Effective(TextParagraph paragraph, TextFormat format, TextStyleProperties inherited, int offset) =>
            styles.EffectiveRun(format, inherited, paragraph.Links.Any(link => link.Start <= offset && offset < link.Start + link.Length));

        void Include(TextFormat format)
        {
            var next = new WordCharacterFormatChange(format.Font, format.PointSize ?? 11.5, format.Color ?? "#1B2823",
                format.Bold, format.Italic, format.Underline, format.Highlight ?? TextHighlightColor.None,
                format.CharacterSpacing ?? 0, format.Baseline ?? TextBaseline.Normal, format.Hidden ?? false)
                { Emphasis = format.Emphasis ?? TextEmphasisMark.None };
            common = common is not { } before ? next : new(
                before.Font == next.Font ? next.Font : null,
                before.PointSize == next.PointSize ? next.PointSize : null,
                before.Color == next.Color ? next.Color : null,
                before.Bold == next.Bold ? next.Bold : null,
                before.Italic == next.Italic ? next.Italic : null,
                before.Underline == next.Underline ? next.Underline : null,
                before.Highlight == next.Highlight ? next.Highlight : null,
                before.CharacterSpacing == next.CharacterSpacing ? next.CharacterSpacing : null,
                before.Baseline == next.Baseline ? next.Baseline : null,
                before.Hidden == next.Hidden ? next.Hidden : null)
                { Emphasis = before.Emphasis == next.Emphasis ? next.Emphasis : null };
        }
    }

    private static bool IsText(TextRun run) => run is { Picture: null, Equation: null, ContentControl: null };

    private static Dictionary<TextParagraph, List<(int Start, int End)>> Selections(TextDocument document, WordPageTextSelection selection)
    {
        var paragraphs = new TextTableHierarchy(document.Tables).BodyParagraphs(document.Paragraphs).ToArray();
        var indices = paragraphs.Select((paragraph, index) => (paragraph.Id, index)).ToDictionary(pair => pair.Id, pair => pair.index);
        var result = new Dictionary<TextParagraph, List<(int Start, int End)>>();
        foreach (var range in selection.Ranges)
        {
            int first = indices[range.Start.ParagraphId], last = indices[range.End.ParagraphId];
            for (int index = first; index <= last; index++)
            {
                var paragraph = paragraphs[index];
                int start = index == first ? range.Start.Offset : 0;
                int end = index == last ? range.End.Offset : paragraph.Text.Length;
                if (start == end) continue;
                if (!result.TryGetValue(paragraph, out var intervals)) result.Add(paragraph, intervals = []);
                intervals.Add((start, end));
            }
        }
        return result;
    }
}
