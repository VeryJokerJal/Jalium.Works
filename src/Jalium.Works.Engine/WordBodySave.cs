using System.Collections.Immutable;
using System.Text;
using System.Xml;

namespace Jalium.Works.Engine;

internal sealed record WordPackageLayout(ImmutableDictionary<Guid, WordSourceParagraph> TextParagraphs,
    ImmutableArray<WordSourceBodyBlock> Body, ImmutableDictionary<Guid, int> ListIds, ImmutableHashSet<string> CharacterStyles,
    bool CanPatchFieldSpans = false, bool CanPatchEditingSettings = false, bool CanPatchPunctuationCompression = false)
{
    internal ImmutableDictionary<Guid, OfficeChartPackageSource> ChartSources { get; init; } =
        ImmutableDictionary<Guid, OfficeChartPackageSource>.Empty;
    internal bool CanAppendFigures { get; init; }
}

internal readonly record struct WordSourceParagraph(int Position, bool Literal, bool CanRewriteRuns,
    bool CanPatchDirectoryMarks, bool CanRewriteDirectoryCache, bool CanPatchCitations = false, bool CanPatchTypography = false)
{
    internal bool CanAnchorFigure { get; init; }
    internal bool CanPatchFigureText { get; init; }
}
internal readonly record struct WordSourceBodyBlock(int ParagraphCount, bool CanRemove, bool FinalSection, bool FieldContainer = false);
internal readonly record struct WordFigureAppend(TextFigure Figure, int Index);

internal sealed record WordBodySave(ImmutableArray<WordParagraphTextChange> Paragraphs,
    ImmutableArray<WordParagraphRunChange> RunChanges, ImmutableArray<WordDirectoryParagraphChange> DirectoryChanges,
    WordBodyStructureSave? Structure, WordFieldSpanSave? Spans, WordBibliographyStoreSave? Bibliography,
    ImmutableArray<WordCitationParagraphChange> Citations, WordEditingSettingsSave? Settings,
    ImmutableArray<WordParagraphTypographyChange> Typography, ImmutableDictionary<string, OfficeChartPackageEdit> ChartEdits,
    ImmutableArray<WordFigureAppend> FigureAppends)
{
    private static bool TryPlanChartEdits(ImmutableArray<TextFigure> before, ImmutableArray<TextFigure> after,
        ImmutableDictionary<Guid, OfficeChartPackageSource> sources, out ImmutableDictionary<string, OfficeChartPackageEdit> edits,
        out CompatibilityNotice? blocked)
    {
        blocked = null;
        edits = ImmutableDictionary<string, OfficeChartPackageEdit>.Empty;
        if (before == after) return true;
        if (before.Length > after.Length) return false;

        var changes = ImmutableDictionary.CreateBuilder<string, OfficeChartPackageEdit>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < before.Length; index++)
        {
            var previous = before[index];
            var next = after[index];
            if (previous == next) continue;
            if (previous.Root.Chart is not { } original || next.Root.Chart is not { } revised ||
                (next with { Root = next.Root with { Chart = original } }) != previous)
                return false;
            sources.TryGetValue(previous.Root.Id, out var source);
            if (source?.Plan(previous.Root.Id, original, revised) is not { } plan || !changes.TryAdd(plan.Source.Part, plan))
            {
                if (original.WorkbookLink is null && revised.WorkbookLink is null)
                    blocked = new CompatibilityNotice("DOC-PACKAGE-CHART", source?.Part ?? previous.Root.Name,
                        CompatibilityImpact.PotentialLoss, "图表的源样式、数据区域或关系超出可原位保存的范围。可将编辑后的图表另存为兼容副本。")
                        { Targets = [new(previous.AnchorParagraphId, previous.Root.Id)] };
                return false;
            }
        }
        edits = changes.ToImmutable();
        return true;
    }

    internal static WordBodySave? ForChanges(TextDocument before, TextDocument after, WordPackageLayout layout, out CompatibilityNotice? blocked)
    {
        blocked = null;
        if (!WordBibliographyStoreSave.TryChanges(before.CustomXmlItems, after.CustomXmlItems, out var bibliography) ||
            !TryPlanChartEdits(before.Figures, after.Figures, layout.ChartSources, out var chartEdits, out blocked)) return null;
        var settings = WordEditingSettingsSave.ForChanges(before, after);
        if (settings is not null && (!layout.CanPatchEditingSettings ||
            settings.CompressionChanged && !layout.CanPatchPunctuationCompression)) return null;
        // Body edits can rebuild collections while rebasing their anchors, even when the values stay the same.
        if (after with
            {
                Paragraphs = before.Paragraphs,
                CustomXmlItems = before.CustomXmlItems,
                FieldSpans = before.FieldSpans,
                Tables = before.Tables,
                Figures = before.Figures,
                SectionBreaks = ReuseUnchanged(before.SectionBreaks, after.SectionBreaks),
                Notes = ReuseUnchanged(before.Notes, after.Notes),
                Revisions = ReuseUnchanged(before.Revisions, after.Revisions),
                StructureRevisions = ReuseUnchanged(before.StructureRevisions, after.StructureRevisions),
                CommentThreads = ReuseUnchanged(before.CommentThreads, after.CommentThreads),
                EditableRanges = ReuseUnchanged(before.EditableRanges, after.EditableRanges),
                EditingProtection = before.EditingProtection,
                TrackTextRevisions = before.TrackTextRevisions,
                PunctuationCompression = before.PunctuationCompression
            } != before)
            return null;
        if (!WordFieldSpanSave.SameFields(before.FieldSpans, after.FieldSpans) ||
            !layout.CanPatchFieldSpans && !before.FieldSpans.SequenceEqual(after.FieldSpans))
            return null;
        var spans = WordFieldSpanSave.Create(before, after, layout.CanPatchFieldSpans);
        var changes = ImmutableArray.CreateBuilder<WordParagraphTextChange>();
        var runChanges = ImmutableArray.CreateBuilder<WordParagraphRunChange>();
        var directoryChanges = ImmutableArray.CreateBuilder<WordDirectoryParagraphChange>();
        var citations = ImmutableArray.CreateBuilder<WordCitationParagraphChange>();
        var typography = ImmutableArray.CreateBuilder<WordParagraphTypographyChange>();
        WordBodyStructureSave? structure = null;
        if (before.Paragraphs == after.Paragraphs || (layout.Body.Any(block => block.ParagraphCount != 0) &&
            before.Paragraphs.Select(paragraph => paragraph.Id).SequenceEqual(after.Paragraphs.Select(paragraph => paragraph.Id))))
        {
            if (!CollectParagraphs(before.Paragraphs, after.Paragraphs, body: true)) return null;
        }
        else
        {
            structure = WordBodyStructureSave.ForChanges(before, after, layout,
                (previous, current) => CollectParagraph(previous, current, structureChanged: true), spans);
            if (structure is null) return null;
        }
        if (!CollectTables(before.Tables, after.Tables))
            return null;
        var appends = ImmutableArray<WordFigureAppend>.Empty;
        if (after.Figures.Length > before.Figures.Length)
        {
            if (!layout.CanAppendFigures) return null;
            var anchors = (structure?.Insertions ?? []).Where(insertion => insertion.WrappedOffset is null)
                .Select(insertion => insertion.Paragraph.Id).ToHashSet();
            var indices = before.Figures.GroupBy(figure => figure.AnchorParagraphId).ToDictionary(group => group.Key, group => group.Count());
            var added = ImmutableArray.CreateBuilder<WordFigureAppend>(after.Figures.Length - before.Figures.Length);
            foreach (var figure in after.Figures.AsSpan()[before.Figures.Length..])
            {
                Guid id = figure.AnchorParagraphId;
                if (figure.Root.Chart is { WorkbookLink: not null } || figure.Root.ChartSourceUnavailable ||
                    spans?.Covers(id) == true || !anchors.Contains(id) && !layout.TextParagraphs.GetValueOrDefault(id).CanAnchorFigure)
                    return null;
                int index = indices.GetValueOrDefault(id);
                added.Add(new(figure, index));
                indices[id] = index + 1;
            }
            appends = added.MoveToImmutable();
        }
        return new(changes.ToImmutable(), runChanges.ToImmutable(), directoryChanges.ToImmutable(), structure, spans, bibliography,
            citations.ToImmutable(), settings, typography.ToImmutable(), chartEdits, appends);

        bool CollectParagraphs(ImmutableArray<TextParagraph> originals, ImmutableArray<TextParagraph> updates, bool body = false)
        {
            if (originals == updates) return true;
            if (originals.Length != updates.Length) return false;
            for (int index = 0; index < originals.Length; index++)
                if (!CollectParagraph(originals[index], updates[index], body: body)) return false;
            return true;
        }

        bool CollectParagraph(TextParagraph previous, TextParagraph current, bool structureChanged = false, bool body = false)
        {
            if (current == previous) return true;
            if (current.Typography != previous.Typography)
            {
                if (!body || current.Typography?.SnapToGrid != previous.Typography?.SnapToGrid ||
                    !layout.TextParagraphs.TryGetValue(previous.Id, out var sourceTypography) || !sourceTypography.CanPatchTypography)
                    return false;
                typography.Add(new(sourceTypography.Position, previous.Typography, current.Typography));
                current = current with { Typography = previous.Typography };
                if (current == previous) return true;
            }
            if (!previous.PhoneticGuides.IsEmpty || !current.PhoneticGuides.IsEmpty)
            {
                if (current with { Runs = previous.Runs, PhoneticGuides = previous.PhoneticGuides } != previous ||
                    !previous.Links.IsEmpty || !previous.Bookmarks.IsEmpty || !previous.Fields.IsEmpty ||
                    spans?.Covers(previous.Id) == true || !layout.TextParagraphs.TryGetValue(previous.Id, out var guideSource) ||
                    !guideSource.CanRewriteRuns || !CanWriteRuns(current.Runs)) return false;
                if (!previous.PhoneticGuides.SequenceEqual(current.PhoneticGuides) || !previous.Runs.SequenceEqual(current.Runs))
                    runChanges.Add(new(guideSource.Position, current));
                return true;
            }
            if (previous.Bookmarks.Any(mark => mark.TableColumns is not null) || current.Bookmarks.Any(mark => mark.TableColumns is not null))
            {
                // The column annotations are written on table rows and cells. Text-only patches can preserve them in place.
                if (!ColumnBookmarks(previous).SequenceEqual(ColumnBookmarks(current))) return false;
                previous = previous with { Bookmarks = [.. previous.Bookmarks.Where(mark => mark.TableColumns is null)] };
                current = current with { Bookmarks = [.. current.Bookmarks.Where(mark => mark.TableColumns is null)] };
            }
            if (spans?.Covers(previous.Id) == true)
                return layout.TextParagraphs.TryGetValue(previous.Id, out var spanningSource) && spans.Collect(previous, current, spanningSource);
            if (layout.TextParagraphs.TryGetValue(previous.Id, out var native))
            {
                if (CollectDirectory(previous, current, native)) return true;
                if ((native.CanPatchCitations || native.Literal && previous.Fields.IsEmpty) && WordCitationParagraphChange.CanPatch(previous, current))
                {
                    citations.Add(new(native.Position, previous, current));
                    return true;
                }
            }
            if (current with
                {
                    Runs = previous.Runs,
                    Links = ReuseUnchanged(previous.Links, current.Links),
                    Bookmarks = ReuseUnchanged(previous.Bookmarks, current.Bookmarks),
                    Fields = ReuseUnchanged(previous.Fields, current.Fields)
                } != previous)
                return false;
            if (current.Runs.AsSpan().SequenceEqual(previous.Runs.AsSpan())) return true;
            if (!layout.TextParagraphs.TryGetValue(previous.Id, out var source) ||
                structureChanged && !source.CanRewriteRuns && !source.CanPatchFigureText)
                return false;
            var baseline = GroupText(previous.Runs);
            var edited = GroupText(current.Runs);
            if ((source.Literal || source.CanPatchFigureText) && !baseline.IsDefault && !edited.IsDefault && (baseline.IsEmpty || edited.IsEmpty ||
                baseline.Select(group => group.Format).SequenceEqual(edited.Select(group => group.Format))))
            {
                if (!baseline.SequenceEqual(edited)) changes.Add(new(source.Position, baseline, edited));
                return true;
            }
            if (!source.CanRewriteRuns || !CanWriteRuns(current.Runs)) return false;
            runChanges.Add(new(source.Position, current));
            return true;
        }

        static IEnumerable<(Guid Id, string Name, TextBookmarkTableColumns? Scope)> ColumnBookmarks(TextParagraph paragraph) =>
            paragraph.Bookmarks.Where(mark => mark.TableColumns is not null).Select(mark => (mark.Id, mark.Name, mark.TableColumns));

        bool CollectDirectory(TextParagraph previous, TextParagraph current, WordSourceParagraph source)
        {
            if (current with { Runs = previous.Runs, Fields = previous.Fields, Bookmarks = previous.Bookmarks, Links = previous.Links } != previous)
                return false;
            if (source.CanRewriteDirectoryCache && OpenXmlFormat.CanWriteWordDirectory(previous) && OpenXmlFormat.CanWriteWordDirectory(current))
            {
                directoryChanges.Add(new(source.Position, previous, current, RebuildResult: true));
                return true;
            }
            if (!source.CanPatchDirectoryMarks || !previous.Runs.AsSpan().SequenceEqual(current.Runs.AsSpan()) ||
                !previous.Links.AsSpan().SequenceEqual(current.Links.AsSpan()) ||
                !(previous.Fields.All(OpenXmlFormat.IsWordDirectoryMark) && current.Fields.All(OpenXmlFormat.IsWordDirectoryMark)) ||
                previous.Bookmarks.Any(mark => !current.Bookmarks.Contains(mark)) ||
                current.Bookmarks.Where(mark => !previous.Bookmarks.Contains(mark)).Any(mark => mark.Length != 0 || mark.End is not null) ||
                previous.Fields.SequenceEqual(current.Fields) && previous.Bookmarks.SequenceEqual(current.Bookmarks))
                return false;
            directoryChanges.Add(new(source.Position, previous, current, RebuildResult: false));
            return true;
        }

        bool CollectTables(ImmutableArray<TextTable> originals, ImmutableArray<TextTable> updates)
        {
            if (originals == updates) return true;
            if (originals.Length != updates.Length) return false;
            for (int tableIndex = 0; tableIndex < originals.Length; tableIndex++)
            {
                var previous = originals[tableIndex];
                var current = updates[tableIndex];
                if (current == previous) continue;
                if (current.Rows.Length != previous.Rows.Length || current with
                    {
                        Rows = previous.Rows,
                        ColumnWidths = ReuseUnchanged(previous.ColumnWidths, current.ColumnWidths),
                        VerticalMerges = ReuseUnchanged(previous.VerticalMerges, current.VerticalMerges)
                    } != previous) return false;
                for (int rowIndex = 0; rowIndex < previous.Rows.Length; rowIndex++)
                {
                    var oldRow = previous.Rows[rowIndex];
                    var row = current.Rows[rowIndex];
                    if (row == oldRow) continue;
                    if (row.Cells.Length != oldRow.Cells.Length || row with { Cells = oldRow.Cells } != oldRow) return false;
                    for (int cellIndex = 0; cellIndex < oldRow.Cells.Length; cellIndex++)
                    {
                        var oldCell = oldRow.Cells[cellIndex];
                        var cell = row.Cells[cellIndex];
                        if (cell != oldCell && (cell with { Paragraphs = oldCell.Paragraphs } != oldCell ||
                            !CollectParagraphs(oldCell.Paragraphs, cell.Paragraphs))) return false;
                    }
                }
            }
            return true;
        }
    }

    private static ImmutableArray<T> ReuseUnchanged<T>(ImmutableArray<T> original, ImmutableArray<T> edited) where T : IEquatable<T> =>
        original == edited || original.AsSpan().SequenceEqual(edited.AsSpan()) ? original : edited;

    internal static bool CanWriteRuns(ImmutableArray<TextRun> runs)
    {
        foreach (var run in runs)
        {
            if (run.Picture is not null || run.Equation is not null || run.ContentControl is not null) return false;
            var text = run.Text.Replace(TextParagraphPagination.PageBreak.ToString(), "")
                .Replace(TextColumnLayout.Break.ToString(), "");
            try { XmlConvert.VerifyXmlChars(text); }
            catch (XmlException) { return false; }
        }
        return true;
    }

    private static ImmutableArray<WordTextGroup> GroupText(ImmutableArray<TextRun> runs)
    {
        var groups = ImmutableArray.CreateBuilder<WordTextGroup>();
        var text = new StringBuilder();
        TextFormat? format = null;
        foreach (var run in runs)
        {
            if (run.Picture is not null || run.Equation is not null || run.ContentControl is not null ||
                run.Text.IndexOfAny(['\t', '\r', '\n', TextParagraphPagination.PageBreak, TextColumnLayout.Break]) >= 0)
                return default;
            try { XmlConvert.VerifyXmlChars(run.Text); }
            catch (XmlException) { return default; }
            if (run.Text.Length == 0) continue;
            if (format != run.Format && format is not null)
            {
                groups.Add(new(format, text.ToString()));
                text.Clear();
            }
            format = run.Format;
            text.Append(run.Text);
        }
        if (format is not null) groups.Add(new(format, text.ToString()));
        return groups.ToImmutable();
    }
}

internal sealed record WordParagraphTextChange(int Position,
    ImmutableArray<WordTextGroup> Before, ImmutableArray<WordTextGroup> After);

internal sealed record WordParagraphRunChange(int Position, TextParagraph Paragraph);
internal sealed record WordParagraphTypographyChange(int Position, TextTypography? Before, TextTypography? After);
internal sealed record WordDirectoryParagraphChange(int Position, TextParagraph Before, TextParagraph After, bool RebuildResult);
internal sealed record WordTextGroup(TextFormat Format, string Text);
