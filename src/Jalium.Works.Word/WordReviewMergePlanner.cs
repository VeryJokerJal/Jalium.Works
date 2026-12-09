using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

internal sealed partial class WordReviewMergePlanner
{
    private readonly TextDocument _baseline, _current, _incoming;
    private readonly WordReviewContent _baseContent, _currentContent, _incomingContent;
    private readonly WordReviewOptions _options;
    private readonly ImmutableArray<WordReviewConflict>.Builder _conflicts = ImmutableArray.CreateBuilder<WordReviewConflict>();
    private readonly CancellationToken _token;
    private readonly DateTimeOffset _at;
    private readonly Branch _left, _right;
    private readonly Dictionary<Guid, PhysicalParagraphMark> _baselineMarks;
    private readonly Dictionary<Guid, PhysicalParagraphMark> _originalSectionMarks;

    private WordReviewMergePlanner(TextDocument baseline, TextDocument current, TextDocument incoming, WordReviewOptions options, CancellationToken token)
    {
        _baseline = TextParagraphBoundaryProjection.Expand(baseline, out var baselineMarks);
        _current = TextParagraphBoundaryProjection.Expand(current, out var currentMarks);
        _incoming = TextParagraphBoundaryProjection.Expand(incoming, out var incomingMarks);
        _baselineMarks = baselineMarks.Where(item => !item.HasSection).ToDictionary(item => item.ParagraphId);
        _originalSectionMarks = baselineMarks.Where(item => item.HasSection).ToDictionary(item => item.ParagraphId);
        _options = options;
        _token = token;
        _at = options.At ?? DateTimeOffset.UtcNow;
        _baseContent = new(_baseline, baseline);
        _currentContent = new(_current, current);
        _incomingContent = new(_incoming, incoming);
        _left = new(_baseline, _current, currentMarks, token);
        _right = new(_baseline, _incoming, incomingMarks, token);
    }

    internal static WordVersionMerge Build(WordReviewVersion baseline, WordReviewVersion current, WordReviewVersion incoming,
        WordReviewOptions options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var planner = new WordReviewMergePlanner(baseline.Document, current.Document, incoming.Document, options, token);
        var build = planner.Prepare();
        return new(baseline, current, incoming, planner._conflicts.ToImmutable(), build);
    }

    private Func<IReadOnlyDictionary<Guid, WordReviewDecision>, CancellationToken, TextDocument> Prepare()
    {
        var sectionPlans = PlanSectionFormats();
        var sectionMarks = PlanSectionMarks();
        var skeleton = ChooseDocument(omitSectionFormats: sectionPlans is not null);
        var comments = WordReviewCommentMerge.Prepare(_baseContent, _currentContent, _incomingContent, Conflict);
        var body = new List<BodyParagraph>();
        foreach (var origin in _baseline.Paragraphs)
        {
            _token.ThrowIfCancellationRequested();
            if (_left.BeforeToAfter.TryGetValue(origin.Id, out var current) && _right.BeforeToAfter.TryGetValue(origin.Id, out var incoming))
                body.Add(new(current.Id, incoming.Id, PlanParagraph(origin, current, incoming)));
        }

        var tables = new List<TablePlan>();
        foreach (var original in _baseline.Tables.Where(table => table.ParentCellId is null))
        {
            _token.ThrowIfCancellationRequested();
            tables.Add(PlanTable(original, _left.Tables.GetValueOrDefault(original.Id), _right.Tables.GetValueOrDefault(original.Id)));
        }

        var leftAdditions = NewTables(_left);
        var rightAdditions = NewTables(_right);
        var sharedAdditions = leftAdditions.Join(rightAdditions, table => table.Id, table => table.Id, (left, right) =>
        {
            var a = Bundle(_current, left);
            var b = Bundle(_incoming, right);
            Guid? decision = EqualBundle(a, b) && PlacementKey(_left, left) == PlacementKey(_right, right) ? null :
                Conflict(WordReviewPart.TableStructure, _currentContent.Table(left).Location, null,
                    _currentContent.Table(left), _incomingContent.Table(right));
            return (left.Id, Current: a, Incoming: b, Decision: decision);
        }).ToArray();
        var sharedIds = sharedAdditions.Select(item => item.Id).ToHashSet();

        return (choices, token) =>
        {
            var materialization = new Resolution(choices, token);
            var selected = skeleton(materialization);
            var alternate = selected == _left ? _right : _left;
            var document = selected.Document;
            var paragraphs = document.Paragraphs;
            var indices = paragraphs.Select((paragraph, index) => (paragraph.Id, index))
                .ToDictionary(item => item.Id, item => item.index);
            var revisions = new Dictionary<Guid, ImmutableArray<TextRevision>>();
            var formats = new Dictionary<Guid, TextParagraphFormatRevision?>();
            var boundaries = new Dictionary<Guid, PhysicalParagraphMark?>();
            var source = paragraphs.ToBuilder();
            foreach (var item in body)
            {
                token.ThrowIfCancellationRequested();
                Guid id = selected == _left ? item.Current : item.Incoming;
                int index = indices[id];
                var resolved = item.Build(source[index], selected, materialization);
                source[index] = resolved.Paragraph;
                revisions[id] = resolved.Revisions;
                formats[id] = resolved.Format;
                boundaries[id] = resolved.Boundary;
            }

            var resolvedTables = new Dictionary<Guid, ImmutableArray<TextTable>>();
            var addedTables = new List<TextTable>();
            var tableAnnotations = new List<(TextDocument Document, HashSet<Guid> Paragraphs)>();
            var rowOwners = new Dictionary<Guid, TextDocument>();
            foreach (var item in tables)
            {
                token.ThrowIfCancellationRequested();
                var existing = selected.Tables.GetValueOrDefault(item.Baseline);
                var resolution = item.Build(existing, selected, materialization);
                if (existing is not null)
                    resolvedTables.Add(existing.Id, resolution.Tables);
                else
                    addedTables.AddRange(resolution.Tables);
                foreach (var paragraph in resolution.Paragraphs)
                {
                    revisions[paragraph.Paragraph.Id] = paragraph.Revisions;
                    formats[paragraph.Paragraph.Id] = paragraph.Format;
                    boundaries[paragraph.Paragraph.Id] = paragraph.Boundary;
                }
                if (resolution.Owner is { } owner) KeepAnnotations(owner, resolution.Tables);
            }

            foreach (var addition in sharedAdditions)
            {
                token.ThrowIfCancellationRequested();
                var owner = addition.Decision is { } id && materialization.Incoming(id) ? _right : _left;
                var bundle = owner == _right ? addition.Incoming : addition.Current;
                resolvedTables.Add(addition.Id, bundle.SetItem(0, Anchor(bundle[0], owner, selected)));
                KeepAnnotations(owner.Document, bundle);
            }
            foreach (var addition in alternate == _left ? leftAdditions : rightAdditions)
            {
                token.ThrowIfCancellationRequested();
                if (sharedIds.Contains(addition.Id)) continue;
                var bundle = Bundle(alternate.Document, addition);
                addedTables.AddRange(bundle.SetItem(0, Anchor(addition, alternate, selected)));
                KeepAnnotations(alternate.Document, bundle);
            }

            var nextTables = document.Tables.Where(table => table.ParentCellId is null)
                .SelectMany(table => resolvedTables.TryGetValue(table.Id, out var replacement) ? replacement : Bundle(document, table))
                .Concat(addedTables).ToImmutableArray();
            var bodyIds = source.Select(item => item.Id).ToHashSet();
            var tableIds = nextTables.SelectMany(table => table.Rows).SelectMany(row => row.Cells).SelectMany(cell => cell.Paragraphs)
                .Select(paragraph => paragraph.Id).ToHashSet();
            var allIds = bodyIds.Concat(tableIds).ToHashSet();
            var introduced = tableAnnotations.SelectMany(entry => entry.Paragraphs).ToHashSet();
            var mergedRevisions = document.Revisions.Where(item => allIds.Contains(item.ParagraphId) &&
                    !revisions.ContainsKey(item.ParagraphId) && !introduced.Contains(item.ParagraphId))
                .Concat(tableAnnotations.SelectMany(entry => entry.Document.Revisions.Where(item => entry.Paragraphs.Contains(item.ParagraphId))))
                .Concat(revisions.Values.SelectMany(items => items)).DistinctBy(item => item.Id).ToArray();

            // A move is native only when both halves survive the chosen source ranges.
            var moves = mergedRevisions.Where(item => item.MoveId.HasValue).GroupBy(item => item.MoveId)
                .Where(group => group.Count() == 2 && group.Select(item => item.Kind).Distinct().Count() == 2).Select(group => group.Key).ToHashSet();
            var rows = nextTables.GroupBy(table => rowOwners.GetValueOrDefault(table.Id, document)).SelectMany(group =>
            {
                var tableIds = group.Select(table => table.Id).ToHashSet();
                return group.Key.StructureRevisions.OfType<TextTableRowRevision>().Where(item => tableIds.Contains(item.TableId));
            });
            var paragraphFormats = document.StructureRevisions.OfType<TextParagraphFormatRevision>()
                .Where(item => allIds.Contains(item.ParagraphId) && !formats.ContainsKey(item.ParagraphId) && !introduced.Contains(item.ParagraphId))
                .Concat(tableAnnotations.SelectMany(entry => entry.Document.StructureRevisions.OfType<TextParagraphFormatRevision>()
                    .Where(item => entry.Paragraphs.Contains(item.ParagraphId))))
                .Concat(formats.Values.OfType<TextParagraphFormatRevision>());
            var selectedSectionMarks = sectionMarks(selected, materialization);
            var compounds = selectedSectionMarks.Where(item => item.HasParagraph).Select(item => item.ParagraphId).ToHashSet();
            var paragraphMarks = selected.Marks.Where(item => allIds.Contains(item.ParagraphId) &&
                    !boundaries.ContainsKey(item.ParagraphId) && !introduced.Contains(item.ParagraphId))
                .Concat(tableAnnotations.SelectMany(entry => (ReferenceEquals(entry.Document, _incoming) ? _right : _left)
                    .Marks.Where(item => entry.Paragraphs.Contains(item.ParagraphId))))
                .Concat(boundaries.Values.OfType<PhysicalParagraphMark>()).DistinctBy(item => item.ParagraphId)
                .Where(mark => !compounds.Contains(mark.ParagraphId)).Concat(selectedSectionMarks).ToArray();
            var result = document with
            {
                Paragraphs = source.ToImmutable(),
                Tables = nextTables,
                Assets = document.Assets.AddRange(alternate.Document.Assets.Where(item => !document.Assets.ContainsKey(item.Key))),
                Revisions = [.. mergedRevisions.Select(item => item.MoveId is not null && !moves.Contains(item.MoveId) ?
                    item with { MoveId = null, Kind = item.Kind == TextRevisionKind.MoveFrom ? TextRevisionKind.Deletion : TextRevisionKind.Insertion } : item)],
                StructureRevisions = [.. paragraphFormats.Cast<TextStructureRevision>().Concat(rows).DistinctBy(item => item.Id)],
                TrackTextRevisions = false,
                Notes = [.. document.Notes.Where(note => allIds.Contains(note.ParagraphId) && !introduced.Contains(note.ParagraphId))
                    .Concat(tableAnnotations.SelectMany(entry => entry.Document.Notes.Where(note => entry.Paragraphs.Contains(note.ParagraphId))))
                    .DistinctBy(note => note.Id)],
                CommentThreads = []
            };
            result = sectionPlans is null
                ? result with { StructureRevisions = result.StructureRevisions.AddRange(document.StructureRevisions.OfType<TextSectionFormatRevision>()) }
                : ApplySectionPlans(result, sectionPlans, materialization);
            if (paragraphMarks.Length == 0)
            {
                result = TextTableFormulaCalculation.Refresh(TextPictures.Prune(result), token);
                result = result with { CommentThreads = comments(result, materialization.Incoming, token) };
            }
            else
            {
                result = result with { CommentThreads = comments(result, materialization.Incoming, token) };
                result = TextParagraphBoundaryProjection.Collapse(result, paragraphMarks);
                result = TextTableFormulaCalculation.Refresh(TextPictures.Prune(result), token);
            }
            DocumentValidation.Validate(result);
            return result;

            void KeepAnnotations(TextDocument owner, ImmutableArray<TextTable> bundle)
            {
                foreach (var table in bundle) rowOwners[table.Id] = owner;
                if (ReferenceEquals(owner, document)) return;
                var ids = bundle.SelectMany(table => table.Rows).SelectMany(row => row.Cells).SelectMany(cell => cell.Paragraphs)
                    .Select(paragraph => paragraph.Id).ToHashSet();
                tableAnnotations.Add((owner, ids));
            }
        };
    }

    private Func<Resolution, Branch> ChooseDocument(bool omitSectionFormats)
    {
        var baseLayout = _baseline.Paragraphs.Select(item => item.Id.ToString("N")).ToArray();
        var leftLayout = _left.BodySequence();
        var rightLayout = _right.BodySequence();
        var originalSettings = _baseContent.Settings(omitSectionFormats: omitSectionFormats);
        var leftSettings = _currentContent.Settings(id => _left.AfterToBefore.GetValueOrDefault(id, id), omitSectionFormats);
        var rightSettings = _incomingContent.Settings(id => _right.AfterToBefore.GetValueOrDefault(id, id), omitSectionFormats);
        bool leftChanged = !baseLayout.SequenceEqual(leftLayout) || !WordReviewContent.Same(originalSettings, leftSettings);
        bool rightChanged = !baseLayout.SequenceEqual(rightLayout) || !WordReviewContent.Same(originalSettings, rightSettings);

        bool RemovedWhileEdited(Branch removed, Branch edited) => _baseline.Paragraphs.Any(paragraph =>
            !removed.BeforeToAfter.ContainsKey(paragraph.Id) && edited.BeforeToAfter.TryGetValue(paragraph.Id, out var other) &&
            !WordReviewContent.Same(WordReviewContent.ParagraphValue(paragraph), WordReviewContent.ParagraphValue(other)));

        bool conflict = leftChanged && rightChanged && (!leftLayout.SequenceEqual(rightLayout) ||
            !WordReviewContent.Same(leftSettings, rightSettings)) || RemovedWhileEdited(_left, _right) || RemovedWhileEdited(_right, _left);
        if (conflict)
        {
            var id = Conflict(WordReviewPart.DocumentLayout, "正文结构与文档版式", _baseContent.DocumentLayout(),
                _currentContent.DocumentLayout(), _incomingContent.DocumentLayout());
            return resolution => resolution.Incoming(id) ? _right : _left;
        }
        return _ => rightChanged && !leftChanged ? _right : _left;
    }

    private ParagraphProjection PlanParagraph(TextParagraph original, TextParagraph current, TextParagraph incoming)
    {
        var baseline = _baselineMarks.TryGetValue(original.Id, out var priorMark) ? priorMark : (PhysicalParagraphMark?)null;
        var leftMark = _left.Mark(current.Id);
        var rightMark = _right.Mark(incoming.Id);
        var markSide = Pick(baseline, leftMark, rightMark, (left, right) => left?.Removed == right?.Removed,
            WordReviewPart.ParagraphStructure, () => _baseContent.Paragraph(original, summary: "段落边界"),
            () => _currentContent.Paragraph(current, summary: "段落边界"),
            () => _incomingContent.Paragraph(incoming, summary: "段落边界"));
        bool compatible = Local(_baseContent, original) && Local(_currentContent, current) && Local(_incomingContent, incoming);
        if (!compatible)
        {
            var side = Pick(original, current, incoming,
                (a, b) => WordReviewContent.Same(WordReviewContent.ParagraphValue(a), WordReviewContent.ParagraphValue(b)),
                WordReviewPart.Text, () => _baseContent.Paragraph(original), () => _currentContent.Paragraph(current),
                () => _incomingContent.Paragraph(incoming));
            return (destination, skeleton, choices) =>
            {
                bool useIncoming = side(choices);
                var branch = useIncoming ? _right : _left;
                var chosen = useIncoming ? incoming : current;
                // Referenced paragraph and section ranges belong to their original layout.
                if (branch != skeleton && !CanTransplant(chosen))
                {
                    if (WordReviewContent.Same(WordReviewContent.ParagraphValue(chosen), WordReviewContent.ParagraphValue(destination)))
                        return new(destination, skeleton.Revisions(destination.Id), skeleton.Format(destination.Id), Mark(choices, destination.Id));
                    throw new InvalidOperationException("这段文字依赖原稿中的跨段书签、域或批注。请打开保留的版本核对。");
                }
                var owner = useIncoming ? _incomingContent : _currentContent;
                return new(chosen with { Id = destination.Id, NativeParagraphId = destination.NativeParagraphId,
                    Numbering = owner.PlaceNumbering(chosen.Numbering, LayoutContent(skeleton)) },
                    [.. branch.Revisions(chosen.Id).Select(item => item with { ParagraphId = destination.Id })],
                    TransferFormat(branch, chosen.Id, skeleton, destination.Id), Mark(choices, destination.Id));
            };
        }

        var settings = Pick(_baseContent.ParagraphProperties(original), _currentContent.ParagraphProperties(current),
            _incomingContent.ParagraphProperties(incoming), WordReviewContent.Same, WordReviewPart.ParagraphFormat,
            () => _baseContent.Paragraph(original), () => _currentContent.Paragraph(current), () => _incomingContent.Paragraph(incoming));
        var edits = MergeChanges(original, current, incoming);
        return (destination, skeleton, choices) =>
        {
            bool useIncoming = settings(choices);
            var selected = useIncoming ? incoming : current;
            var owner = useIncoming ? _incomingContent : _currentContent;
            var numbering = owner.PlaceNumbering(selected.Numbering, LayoutContent(skeleton));
            var format = TransferFormat(useIncoming ? _right : _left, selected.Id, skeleton, destination.Id);
            var parts = edits.SelectMany(group => group.Select(choices)).OrderBy(item => item.Hunk.Start)
                .ThenBy(item => item.Hunk.Length).ToArray();
            if (parts.Length == 0)
            {
                // Pending marks can remain on versions with identical final text.
                var prior = skeleton.Revisions(destination.Id);
                return new(selected with { Id = destination.Id, NativeParagraphId = destination.NativeParagraphId, Numbering = numbering },
                    prior, format, Mark(choices, destination.Id));
            }
            var runs = ImmutableArray.CreateBuilder<TextRun>();
            var revisions = ImmutableArray.CreateBuilder<TextRevision>();
            var leftRevisions = _left.Revisions(current.Id);
            var rightRevisions = _right.Revisions(incoming.Id);
            int old = 0, next = 0;
            foreach (var (hunk, fromIncoming, _, _) in parts)
            {
                choices.Token.ThrowIfCancellationRequested();
                int length = hunk.Start - old;
                runs.AddRange(TextRevisions.Slice(original.Runs, old, length));
                next += length;
                runs.AddRange(hunk.Runs);
                revisions.AddRange(WordReviewInline.Create(original, destination.Id, hunk, next,
                    fromIncoming ? _options.IncomingAuthor : _options.CurrentAuthor, _at, fromIncoming ? rightRevisions : leftRevisions));
                next += hunk.RevisedLength;
                old = hunk.End;
            }
            runs.AddRange(TextRevisions.Slice(original.Runs, old, original.Text.Length - old));
            return new(selected with
            {
                Id = destination.Id,
                NativeParagraphId = destination.NativeParagraphId,
                Numbering = numbering,
                Runs = runs.Count == 0 ? [new("")] : TextNavigation.JoinPlainRuns(runs.ToImmutable())
            }, revisions.ToImmutable(), format, Mark(choices, destination.Id));
        };

        PhysicalParagraphMark? Mark(Resolution choices, Guid id) =>
            (markSide(choices) ? rightMark : leftMark) is { } mark ? mark with { ParagraphId = id } : null;
    }

    private WordReviewContent LayoutContent(Branch branch) => branch == _left ? _currentContent : _incomingContent;

    private TextParagraphFormatRevision? TransferFormat(Branch source, Guid from, Branch destination, Guid to)
    {
        var format = source.Format(from);
        if (format is null) return null;
        var properties = LayoutContent(source).TransferParagraphProperties(format.Previous, to, LayoutContent(destination));
        return properties is null ? null : format with { Previous = properties };
    }

    private ImmutableArray<EditChoice> MergeChanges(TextParagraph original, TextParagraph current, TextParagraph incoming)
    {
        var events = Variants(current, false).Concat(Variants(incoming, true))
            .OrderBy(item => item.From).ThenBy(item => item.To).ToArray();
        var choices = ImmutableArray.CreateBuilder<EditChoice>();
        for (int index = 0; index < events.Length;)
        {
            _token.ThrowIfCancellationRequested();
            int start = events[index].From, end = events[index].To, stop = index + 1;
            while (stop < events.Length && WordReviewInline.Overlaps(start, end, events[stop].From, events[stop].To))
                end = Math.Max(end, events[stop++].To);
            var group = events[index..stop];
            var left = group.Where(item => !item.Incoming).OrderBy(item => item.Hunk.Start).ToImmutableArray();
            var right = group.Where(item => item.Incoming).OrderBy(item => item.Hunk.Start).ToImmutableArray();
            if (left.IsEmpty || right.IsEmpty || left.Length == right.Length && left.Zip(right).All(pair => pair.First.Hunk.Equivalent(pair.Second.Hunk)))
                choices.Add(new(null, left.IsEmpty ? right : left, []));
            else
            {
                var part = group.All(item => item.Hunk.Format) ? WordReviewPart.CharacterFormat : WordReviewPart.Text;
                var leftFragment = Fragment(_currentContent, current, left, part);
                var rightFragment = Fragment(_incomingContent, incoming, right, part);
                var id = Conflict(part, _baseContent.Location(original.Id), _baseContent.Paragraph(original, start, Math.Min(end, original.Text.Length) - start), leftFragment, rightFragment);
                choices.Add(new(id, left, right));
            }
            index = stop;
        }
        return choices.ToImmutable();

        IEnumerable<VariantHunk> Variants(TextParagraph version, bool fromIncoming)
        {
            var provenance = (fromIncoming ? _right : _left).Revisions(version.Id);
            var edits = WordReviewInline.FindForMerge(original, version, provenance);
            bool oneTextEdit = edits.Count(hunk => !hunk.Format) == 1;
            foreach (var hunk in edits)
            {
                int from = oneTextEdit && !hunk.Format ? TextComments.EarliestEquivalentEdit(original.Text, version.Text,
                    hunk.Start, hunk.End, hunk.RevisedStart + hunk.RevisedLength) : hunk.Start;
                int to = from < hunk.Start && hunk.Length == 0 ? hunk.Start + 1 : hunk.End;
                yield return new(hunk, fromIncoming, from, to);
            }
        }

        static WordReviewFragment Fragment(WordReviewContent owner, TextParagraph paragraph, ImmutableArray<VariantHunk> hunks, WordReviewPart part)
        {
            int first = hunks[0].Hunk.RevisedStart;
            int last = hunks[^1].Hunk.RevisedStart + hunks[^1].Hunk.RevisedLength;
            return owner.Paragraph(paragraph, first, last - first, part == WordReviewPart.CharacterFormat
                ? WordReviewContent.Format(hunks[0].Hunk.Runs) : null);
        }
    }

    private TablePlan PlanTable(TextTable original, TextTable? current, TextTable? incoming)
    {
        var baseBundle = Bundle(_baseline, original);
        var left = Bundle(_current, current);
        var right = Bundle(_incoming, incoming);
        var where = ChoosePlacement(original, current, incoming);
        bool sameGrid = current is not null && incoming is not null && baseBundle.Length == 1 && left.Length == 1 && right.Length == 1 &&
            !_left.HasRowRevisions(current.Id) && !_right.HasRowRevisions(incoming.Id) && CompatibleGrid(original, current, incoming);
        if (!sameGrid)
        {
            var choose = Pick(baseBundle, left, right, EqualBundle, WordReviewPart.TableStructure,
                () => _baseContent.Table(original), () => current is null ? null : _currentContent.Table(current),
                () => incoming is null ? null : _incomingContent.Table(incoming));
            return new(original.Id, (_, skeleton, choices) =>
            {
                var owner = choose(choices) ? _right : _left;
                var tables = owner == _right ? right : left;
                if (tables.IsEmpty) return new(tables, null, []);
                var table = current is null || incoming is null
                    ? Anchor(tables[0], owner, skeleton)
                    : tables[0] with { AfterParagraphId = ResolveAnchor(choices, skeleton) };
                return new(tables.SetItem(0, table), owner.Document, []);
            });
        }

        var oldTable = original;
        var local = current!;
        var other = incoming!;
        var properties = Pick(WordReviewContent.TableProperties(oldTable), WordReviewContent.TableProperties(local),
            WordReviewContent.TableProperties(other), WordReviewContent.Same, WordReviewPart.TableFormat,
            () => _baseContent.Table(original), () => _currentContent.Table(local), () => _incomingContent.Table(other));
        var rows = oldTable.Rows.Select((row, r) => PlanRow(row, local.Rows[r], other.Rows[r], oldTable, local, other)).ToArray();

        return new(original.Id, (existing, skeleton, choices) =>
        {
            var basis = existing!;
            var owner = properties(choices) ? _right : _left;
            var geometry = owner == _right ? other : local;
            var paragraphs = ImmutableArray.CreateBuilder<ParagraphResult>();
            var result = geometry with
            {
                Id = basis.Id,
                AfterParagraphId = ResolveAnchor(choices, skeleton),
                Rows = [.. rows.Select((row, index) => row(basis.Rows[index], skeleton, choices, paragraphs))]
            };
            return new([result], null, paragraphs.ToImmutable());
        });

        Guid? ResolveAnchor(Resolution choices, Branch skeleton)
        {
            var owner = where(choices) ? _right : _left;
            return Anchor(owner == _right ? incoming! : current!, owner, skeleton).AfterParagraphId;
        }
    }

    private Func<Resolution, bool> ChoosePlacement(TextTable original, TextTable? current, TextTable? incoming)
    {
        if (current is null || incoming is null) return _ => incoming is not null;
        string a = original.AfterParagraphId?.ToString("N") ?? "";
        return Pick(a, PlacementKey(_left, current), PlacementKey(_right, incoming), StringComparer.Ordinal.Equals, WordReviewPart.TableStructure,
            () => _baseContent.Table(original, "表格位置"), () => _currentContent.Table(current, "表格位置"),
            () => _incomingContent.Table(incoming, "表格位置"));
    }

    private static string PlacementKey(Branch branch, TextTable table) => table.AfterParagraphId is not { } anchor ? "" :
        branch.AfterToBefore.TryGetValue(anchor, out var original) ? original.ToString("N") :
        "+" + branch.Document.Paragraphs.First(paragraph => paragraph.Id == anchor).Text;

    private RowProjection PlanRow(TextTableRow original, TextTableRow current, TextTableRow incoming,
        TextTable oldTable, TextTable local, TextTable other)
    {
        var settings = Pick(WordReviewContent.RowProperties(original), WordReviewContent.RowProperties(current),
            WordReviewContent.RowProperties(incoming), WordReviewContent.Same, WordReviewPart.TableFormat,
            () => _baseContent.Table(oldTable, "行格式"), () => _currentContent.Table(local, "行格式"), () => _incomingContent.Table(other, "行格式"));
        var cells = new CellProjection[original.Cells.Length];
        for (int index = 0; index < cells.Length; index++)
            cells[index] = PlanCell(original.Cells[index], current.Cells[index], incoming.Cells[index]);
        return (row, skeleton, choices, revisions) => (settings(choices) ? incoming : current) with
        {
            Id = row.Id,
            Cells = [.. cells.Select((cell, index) => cell(row.Cells[index], skeleton, choices, revisions))]
        };
    }

    private CellProjection PlanCell(TextTableCell original, TextTableCell current, TextTableCell incoming)
    {
        var settings = Pick(WordReviewContent.CellProperties(original), WordReviewContent.CellProperties(current),
            WordReviewContent.CellProperties(incoming), WordReviewContent.Same, WordReviewPart.TableFormat,
            () => _baseContent.Paragraph(original.Paragraphs[0], summary: "单元格格式"),
            () => _currentContent.Paragraph(current.Paragraphs[0], summary: "单元格格式"),
            () => _incomingContent.Paragraph(incoming.Paragraphs[0], summary: "单元格格式"));
        var paragraphs = original.Paragraphs.Select((paragraph, index) =>
            PlanParagraph(paragraph, current.Paragraphs[index], incoming.Paragraphs[index])).ToArray();
        return (cell, skeleton, choices, revisions) => (settings(choices) ? incoming : current) with
        {
            Id = cell.Id, Paragraphs = [.. paragraphs.Select((project, index) =>
            {
                var result = project(cell.Paragraphs[index], skeleton, choices);
                revisions.Add(result);
                return result.Paragraph;
            })]
        };
    }

    private TextTable Anchor(TextTable table, Branch origin, Branch destination)
    {
        if (origin == destination || table.AfterParagraphId is null) return table;
        if (origin.AfterToBefore.TryGetValue(table.AfterParagraphId.Value, out Guid basis) &&
            destination.BeforeToAfter.TryGetValue(basis, out var paragraph)) return table with { AfterParagraphId = paragraph.Id };
        if (destination.Document.Paragraphs.Any(item => item.Id == table.AfterParagraphId)) return table;
        int index = DocumentValidation.FindIndex(origin.Document.Paragraphs, item => item.Id == table.AfterParagraphId);
        string text = origin.Document.Paragraphs[index].Text;
        var equivalent = destination.Document.Paragraphs.Where(item => item.Text == text).Take(2).ToArray();
        if (text.Length > 0 && equivalent is [var match]) return table with { AfterParagraphId = match.Id };
        for (int ordinal = index - 1; ordinal >= 0; ordinal--)
            if (origin.AfterToBefore.TryGetValue(origin.Document.Paragraphs[ordinal].Id, out basis) &&
                destination.BeforeToAfter.TryGetValue(basis, out paragraph)) return table with { AfterParagraphId = paragraph.Id };
        return table with { AfterParagraphId = null };
    }

    private Func<Resolution, bool> Pick<T>(T baseline, T current, T incoming, Func<T, T, bool> equal, WordReviewPart part,
        Func<WordReviewFragment?> beforePlace, Func<WordReviewFragment?> currentPlace, Func<WordReviewFragment?> incomingPlace)
    {
        if (equal(current, incoming) || equal(baseline, incoming)) return _ => false;
        if (equal(baseline, current)) return _ => true;
        var before = beforePlace();
        var left = currentPlace();
        var right = incomingPlace();
        var id = Conflict(part, (before ?? left ?? right)!.Location, before, left, right);
        return resolution => resolution.Incoming(id);
    }

    private Guid Conflict(WordReviewPart part, string location, WordReviewFragment? baseline, WordReviewFragment? current, WordReviewFragment? incoming)
    {
        var id = Guid.NewGuid();
        _conflicts.Add(new(id, part, location, baseline, current, incoming));
        return id;
    }

    private static bool Local(WordReviewContent owner, TextParagraph paragraph) =>
        CanTransplant(paragraph) && !owner.HasSpanningField(paragraph.Id) &&
        !owner.Document.Notes.Any(note => note.ParagraphId == paragraph.Id) &&
        owner.Document.EditingProtection is not { IsActive: true };

    private static bool CanTransplant(TextParagraph paragraph) => WordReviewInline.IsPlain(paragraph) &&
        paragraph.Bookmarks.IsEmpty && paragraph.Links.IsEmpty && paragraph.Fields.IsEmpty;

    private bool CompatibleGrid(TextTable original, TextTable current, TextTable incoming) =>
        WordReviewContent.SameGrid(original, current) && WordReviewContent.SameGrid(original, incoming) &&
        ParagraphCounts(original).SequenceEqual(ParagraphCounts(current)) && ParagraphCounts(original).SequenceEqual(ParagraphCounts(incoming)) &&
        Aligned(original, current) && Aligned(original, incoming);

    private bool Aligned(TextTable original, TextTable changed)
    {
        var rows = WordReviewAlignment.Rows(original.Rows, changed.Rows, _token);
        if (rows.Length != original.Rows.Length || rows.Any(row => row.Before != row.After)) return false;
        foreach (var row in rows)
        {
            var before = original.Rows[row.Before].Cells;
            var after = changed.Rows[row.After].Cells;
            var cells = WordReviewAlignment.Cells(before, after, _token);
            if (cells.Length != before.Length || cells.Any(cell => cell.Before != cell.After)) return false;
            foreach (var cell in cells)
            {
                var leftParagraphs = before[cell.Before].Paragraphs;
                var rightParagraphs = after[cell.After].Paragraphs;
                var paragraphs = WordReviewAlignment.Paragraphs(leftParagraphs, rightParagraphs, _token);
                if (paragraphs.Length != leftParagraphs.Length || paragraphs.Any(pair => pair.Before != pair.After)) return false;
            }
        }
        return true;
    }

    private static TextTable[] NewTables(Branch branch)
    {
        var aligned = branch.Tables.Values.Select(table => table.Id).ToHashSet();
        return [.. branch.Document.Tables.Where(table => table.ParentCellId is null && !aligned.Contains(table.Id))];
    }

    private static IEnumerable<int> ParagraphCounts(TextTable table) =>
        table.Rows.SelectMany(row => row.Cells).Select(cell => cell.Paragraphs.Length);

    private static ImmutableArray<TextTable> Bundle(TextDocument document, TextTable? root)
    {
        if (root is null) return [];
        var descendants = document.Tables.ToLookup(table => table.ParentCellId);
        var result = ImmutableArray.CreateBuilder<TextTable>();
        var pending = new Queue<TextTable>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out var table))
        {
            result.Add(table);
            foreach (var cell in table.Rows.SelectMany(row => row.Cells))
                foreach (var child in descendants[cell.Id]) pending.Enqueue(child);
        }
        return result.ToImmutable();
    }

    private static bool EqualBundle(ImmutableArray<TextTable> left, ImmutableArray<TextTable> right) => left.Length == right.Length &&
        left.Zip(right).All(pair => WordReviewContent.SameTable(pair.First, pair.Second));

    private sealed class Branch
    {
        private readonly ILookup<Guid, TextRevision> _revisions;
        private readonly Dictionary<Guid, TextParagraphFormatRevision> _formats;
        private readonly Dictionary<Guid, PhysicalParagraphMark> _marks;
        private readonly Dictionary<Guid, PhysicalParagraphMark> _sectionMarks;
        private readonly HashSet<Guid> _rowTables;
        internal TextDocument Document { get; }
        internal Dictionary<Guid, TextParagraph> BeforeToAfter { get; }
        internal Dictionary<Guid, Guid> AfterToBefore { get; }
        internal Dictionary<Guid, TextTable> Tables { get; }

        internal Branch(TextDocument origin, TextDocument document, ImmutableArray<PhysicalParagraphMark> marks, CancellationToken token)
        {
            Document = document;
            var pairs = WordReviewAlignment.Paragraphs(origin.Paragraphs, document.Paragraphs, token);
            BeforeToAfter = pairs.ToDictionary(pair => origin.Paragraphs[pair.Before].Id, pair => document.Paragraphs[pair.After]);
            AfterToBefore = pairs.ToDictionary(pair => document.Paragraphs[pair.After].Id, pair => origin.Paragraphs[pair.Before].Id);
            var oldTables = origin.Tables.Where(item => item.ParentCellId is null).ToImmutableArray();
            var tables = document.Tables.Where(item => item.ParentCellId is null).ToImmutableArray();
            Tables = WordReviewAlignment.Tables(oldTables, tables, token).ToDictionary(pair => oldTables[pair.Before].Id, pair => tables[pair.After]);
            _revisions = document.Revisions.ToLookup(item => item.ParagraphId);
            _formats = document.StructureRevisions.OfType<TextParagraphFormatRevision>().ToDictionary(item => item.ParagraphId);
            _marks = marks.Where(item => !item.HasSection).ToDictionary(item => item.ParagraphId);
            _sectionMarks = marks.Where(item => item.HasSection).ToDictionary(item => item.ParagraphId);
            _rowTables = document.StructureRevisions.OfType<TextTableRowRevision>().Select(item => item.TableId).ToHashSet();
        }

        internal string[] BodySequence() => [.. Document.Paragraphs.Select(item => AfterToBefore.TryGetValue(item.Id, out var id)
            ? id.ToString("N") : "+" + item.Role + "\u001f" + item.Text)];
        internal ImmutableArray<TextRevision> Revisions(Guid paragraph) => [.. _revisions[paragraph]];
        internal TextParagraphFormatRevision? Format(Guid paragraph) => _formats.GetValueOrDefault(paragraph);
        internal IEnumerable<PhysicalParagraphMark> Marks => _marks.Values;
        internal IEnumerable<PhysicalParagraphMark> SectionMarks => _sectionMarks.Values;
        internal PhysicalParagraphMark? SectionMark(Guid paragraph) => _sectionMarks.TryGetValue(paragraph, out var mark) ? mark : null;
        internal PhysicalParagraphMark? Mark(Guid paragraph) => _marks.TryGetValue(paragraph, out var mark) ? mark : null;
        internal bool HasRowRevisions(Guid table) => _rowTables.Contains(table);
    }

    private sealed record Resolution(IReadOnlyDictionary<Guid, WordReviewDecision> Choices, CancellationToken Token)
    {
        internal bool Incoming(Guid id) => Choices[id] == WordReviewDecision.UseIncoming;
    }

    private sealed record ParagraphResult(TextParagraph Paragraph, ImmutableArray<TextRevision> Revisions, TextParagraphFormatRevision? Format,
        PhysicalParagraphMark? Boundary);
    private sealed record TableResult(ImmutableArray<TextTable> Tables, TextDocument? Owner, ImmutableArray<ParagraphResult> Paragraphs);
    private sealed record VariantHunk(WordReviewHunk Hunk, bool Incoming, int From, int To);
    private sealed record EditChoice(Guid? Id, ImmutableArray<VariantHunk> Current, ImmutableArray<VariantHunk> Incoming)
    {
        internal ImmutableArray<VariantHunk> Select(Resolution choices) => Id is { } id && choices.Incoming(id) ? Incoming : Current;
    }

    private delegate ParagraphResult ParagraphProjection(TextParagraph destination, Branch skeleton, Resolution choices);
    private delegate TextTableRow RowProjection(TextTableRow destination, Branch skeleton, Resolution choices,
        ImmutableArray<ParagraphResult>.Builder revisions);
    private delegate TextTableCell CellProjection(TextTableCell destination, Branch skeleton, Resolution choices,
        ImmutableArray<ParagraphResult>.Builder revisions);
    private sealed record BodyParagraph(Guid Current, Guid Incoming, ParagraphProjection Build);
    private sealed record TablePlan(Guid Baseline, Func<TextTable?, Branch, Resolution, TableResult> Build);
}
