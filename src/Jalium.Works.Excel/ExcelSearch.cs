using System.Collections.Immutable;
using System.Globalization;
using System.Xml;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public enum ExcelSearchTarget { Cells, Values, Formulas, Notes, ThreadedComments }

/// <summary>Searches populated cells, calculated ranges, notes, or threaded comments. A null sheet searches the workbook.</summary>
public sealed record ExcelSearchOptions(string Query = "", ExcelSearchTarget Target = ExcelSearchTarget.Cells,
    Guid? SheetId = null, CellRange? Selection = null, bool MatchCase = false, bool MatchWholeCell = false,
    bool Wildcards = false, bool VisibleOnly = true, CellStyle? Format = null,
    WorksheetFormulaLocale FormulaLocale = WorksheetFormulaLocale.EnUs, string? CultureName = null)
{
    /// <summary>Limits the threaded comment search to a single root message or reply.</summary>
    public Guid? CommentMessageId { get; init; }
    /// <summary>Overrides the workbook's reference style for formula search and replacement.</summary>
    public WorkbookReferenceStyle? ReferenceStyle { get; init; }
    /// <summary>Uses a bounded, non-backtracking regular expression. Replacement text is literal.</summary>
    public bool UseRegularExpression { get; init; }
    /// <summary>Requires a boundary on both sides of each match, including within a longer cell or comment.</summary>
    public bool MatchWholeWord { get; init; }
}

public sealed record ExcelCommentSearchLocation(Guid ThreadId, Guid MessageId, string Author)
{
    public bool IsReply => ThreadId != MessageId;
}

public sealed record ExcelSearchMatch(Guid SheetId, string SheetName, CellAddress Address, ExcelSearchTarget Target,
    string Text, int Occurrences, int FirstMatch, bool IsVisible)
{
    public ExcelCommentSearchLocation? Comment { get; init; }
}

public sealed record ExcelSearchResults(Guid DocumentId, long Revision, ImmutableArray<ExcelSearchMatch> Matches);

public sealed record ExcelReplacement(ExcelSearchMatch Match, string After, string? BlockedReason, bool WillChange)
{
    public int RemovedMentionCount { get; init; }
}

public sealed class ExcelReplacePreview
{
    private readonly Guid _sessionId;

    internal ExcelReplacePreview(Guid sessionId, DocumentSnapshot snapshot, ImmutableArray<ExcelReplacement> rows,
        DocumentEdit? command, int relatedCellChanges = 0, string? batchError = null)
    {
        _sessionId = sessionId;
        DocumentId = snapshot.Document.Id;
        Revision = snapshot.Revision;
        Replacements = rows;
        ChangeCount = command is null ? 0 : rows.Count(row => row.WillChange);
        OccurrenceCount = rows.Sum(row => (long)row.Match.Occurrences);
        RemovedMentionCount = rows.Where(row => row.WillChange).Sum(row => row.RemovedMentionCount);
        RelatedCellChanges = relatedCellChanges;
        BatchError = batchError;
        Command = command;
    }

    public Guid DocumentId { get; }
    public long Revision { get; }
    public ImmutableArray<ExcelReplacement> Replacements { get; }
    public int MatchCount => Replacements.Length;
    public long OccurrenceCount { get; }
    public int ChangeCount { get; }
    public int RemovedMentionCount { get; }
    public int RelatedCellChanges { get; }
    public string? BatchError { get; }
    internal DocumentEdit? Command { get; }

    internal void RequireOwner(DocumentSession session)
    {
        if (_sessionId != session.SaveSessionId)
            throw new EditConflictException("替换预览来自另一个工作簿会话，请在当前工作簿重新预览。");
    }
}

public static partial class ExcelSdk
{
    /// <summary>Finds matches in worksheet order, then in row and column order.</summary>
    public static Task<ExcelSearchResults> FindMatchesAsync(WorksSession session, ExcelSearchOptions options,
        long? revision = null, IProgress<WorksheetSearchProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        return Task.Run(() => FindMatches(snapshot, options, progress, cancellationToken), cancellationToken);
    }

    /// <summary>Stages replacements against a workbook revision and validates the completed multi-sheet change.</summary>
    public static Task<ExcelReplacePreview> PreviewReplaceAsync(WorksSession session, ExcelSearchOptions options, string replacement,
        long? revision = null, IProgress<WorksheetSearchProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        var sessionId = session.GetEditorSession().SaveSessionId;
        return Task.Run(() => PreviewReplace(sessionId, snapshot, options, replacement, progress, cancellationToken), cancellationToken);
    }

    /// <summary>Commits the exact preview as one undo entry. Reuse the same command key to retry an acknowledged operation.</summary>
    public static EditResult ApplyReplace(WorksSession session, ExcelReplacePreview preview, Guid? idempotencyKey = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        preview.RequireOwner(session.GetEditorSession());
        if (preview.BatchError is { } issue) throw new InvalidOperationException(issue);
        // ApplyCommands checks the revision after recognizing retries of an acknowledged command.
        if (preview.Command is { } edit)
            return session.ApplyCommands(new(preview.DocumentId, preview.Revision, idempotencyKey ?? Guid.NewGuid(), "excel.search", [edit]));
        var current = session.GetSnapshot();
        if (current.Document.Id != preview.DocumentId || current.Revision != preview.Revision)
            throw new EditConflictException("工作簿已更新，请重新预览替换。");
        return new(preview.Revision, false, []);
    }

    internal static ExcelSearchResults FindMatches(DocumentSnapshot snapshot, ExcelSearchOptions options,
        IProgress<WorksheetSearchProgress>? progress, CancellationToken token)
    {
        var book = SearchWorkbook(snapshot, options);
        var sources = new WorkbookSearch(book, options, replace: null, progress, token);
        return new(book.Id, snapshot.Revision, [.. sources.Scan().Select(hit => hit.Match)]);
    }

    internal static ExcelReplacePreview PreviewReplace(Guid sessionId, DocumentSnapshot snapshot, ExcelSearchOptions options, string replacement,
        IProgress<WorksheetSearchProgress>? progress, CancellationToken token)
    {
        var book = SearchWorkbook(snapshot, options);
        ArgumentNullException.ThrowIfNull(replacement);
        if (options.Query.Length == 0) throw new ArgumentException("请输入要替换的文字。", nameof(options));
        replacement = replacement.ReplaceLineEndings("\n");
        try { XmlConvert.VerifyXmlChars(replacement); }
        catch (XmlException error) { throw new ArgumentException("替换文字包含无效字符。", nameof(replacement), error); }
        if (replacement.Length > 32_767) throw new ArgumentException("替换文字超出单元格容量。", nameof(replacement));
        var search = new WorkbookSearch(book, options, replacement, progress, token);
        var hits = search.Scan();
        var rows = ImmutableArray.CreateBuilder<ExcelReplacement>(hits.Count);
        var cells = ImmutableArray.CreateBuilder<SetCells>();
        var notes = ImmutableArray.CreateBuilder<DocumentEdit>();
        var comments = ImmutableArray.CreateBuilder<WorksheetCommentTextChange>();
        foreach (var group in hits.GroupBy(hit => hit.Match.SheetId))
        {
            var sheet = search.Sheet(group.Key);
            var sheetCells = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
            var sheetNotes = ImmutableDictionary.CreateBuilder<CellAddress, WorksheetNote?>();
            foreach (var hit in group)
            {
                token.ThrowIfCancellationRequested();
                var match = hit.Match;
                string after = hit.TextMatch.Replacement ?? match.Text;
                if (hit.Note is not null && string.IsNullOrWhiteSpace(after)) after = "";
                string? reason = hit.TextMatch.TooLong ?
                    (match.Comment is null ? "替换后的文字超出单元格容量。" : "替换后的正文超出批注容量。") : null;
                bool changed = false;
                if (reason is null && after != match.Text)
                {
                    if (hit.CommentChange is { } comment)
                    {
                        reason = sheet.Protection is not null ? "工作表保护了批注。" : null;
                        if (reason is null)
                        {
                            comments.Add(comment);
                            changed = true;
                        }
                    }
                    else if (hit.Note is { } note)
                    {
                        reason = sheet.Protection is not null ? "工作表保护了备注。" : null;
                        if (reason is null)
                        {
                            sheetNotes.Add(match.Address, after.Length == 0 ? null : note with { Text = after });
                            changed = true;
                        }
                    }
                    else
                    {
                        reason = search.CellRestriction(sheet, hit);
                        if (reason is null)
                        {
                            var updated = search.ReplacementCell(sheet, hit, after, out reason);
                            if (reason is null && Cell.ContentChanged(hit.Cell, updated))
                            {
                                sheetCells.Add(match.Address, updated);
                                changed = true;
                            }
                        }
                    }
                }
                rows.Add(new(match, after, reason, changed) { RemovedMentionCount = changed ? hit.RemovedMentions : 0 });
            }
            if (sheetCells.Count != 0) cells.Add(new(sheet.Id, sheetCells.ToImmutable()));
            if (sheetNotes.Count != 0) notes.Add(new SetWorksheetNotes(sheet.Id, sheetNotes.ToImmutable()));
        }
        DocumentEdit? command = cells.Count != 0 ? new SetWorkbookCells(cells.ToImmutable()) :
            notes.Count != 0 ? new EditBatch(notes.ToImmutable()) :
            comments.Count != 0 ? new SetWorkbookCommentTexts(comments.ToImmutable()) : null;
        if (command is null) return new(sessionId, snapshot, rows.MoveToImmutable(), null);

        WorkbookDocument candidate;
        try { candidate = (WorkbookDocument)command.ApplyChecked(book); }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
        {
            for (int index = 0; index < rows.Count; index++)
            {
                var row = rows[index];
                if (!row.WillChange) continue;
                string? blocked = error is WorksheetValidationException validation && row.Match.Address == validation.Address &&
                    search.Sheet(row.Match.SheetId).Validations.Any(rule => rule.Id == validation.RuleId) ? validation.Message : null;
                rows[index] = row with { WillChange = false, BlockedReason = blocked, RemovedMentionCount = 0 };
            }
            return new(sessionId, snapshot, rows.MoveToImmutable(), null, batchError: error.Message);
        }
        token.ThrowIfCancellationRequested();
        int related = 0;
        if (cells.Count != 0)
        {
            var proposed = candidate.Sheets.ToDictionary(sheet => sheet.Id);
            int direct = 0;
            for (int index = 0; index < rows.Count; index++)
            {
                var row = rows[index];
                if (!row.WillChange) continue;
                var sheet = proposed[row.Match.SheetId];
                var cell = sheet.Cells.GetValueOrDefault(row.Match.Address);
                bool changed = Cell.ContentChanged(search.Sheet(sheet.Id).Cells.GetValueOrDefault(row.Match.Address), cell);
                if (changed) direct++;
                rows[index] = row with { WillChange = changed, After = search.PresentResult(sheet, row.Match.Address, cell, row.Match.Target) };
            }
            if (candidate.Sheets.Any(sheet => sheet.Tables != search.Sheet(sheet.Id).Tables))
                related = CountRelatedEdits(book, proposed, direct, token);
        }
        return new(sessionId, snapshot, rows.MoveToImmutable(), command, related);
    }

    private static WorkbookDocument SearchWorkbook(DocumentSnapshot snapshot, ExcelSearchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (snapshot.Document is not WorkbookDocument book) throw new ArgumentException("当前文档不是工作簿。", nameof(snapshot));
        if (options.Wildcards && options.UseRegularExpression)
            throw new ArgumentException("通配符与正则表达式只能选择一种。", nameof(options));
        if (options.Query is null || options.Query.Length > 1_024 || !Enum.IsDefined(options.Target) || !Enum.IsDefined(options.FormulaLocale) ||
            options.ReferenceStyle is { } style && !Enum.IsDefined(style) ||
            options.SheetId is { } sheetId && !book.Sheets.Any(sheet => sheet.Id == sheetId) ||
            options.CommentMessageId is { } messageId && (messageId == Guid.Empty || options.Target != ExcelSearchTarget.ThreadedComments) ||
            options.Selection is { } selection && (options.SheetId is null || !selection.Start.IsValid || !selection.End.IsValid))
            throw new ArgumentException("查找文字、方式或范围无效。", nameof(options));
        return book;
    }

    private static int CountRelatedEdits(WorkbookDocument before, Dictionary<Guid, Worksheet> after, int direct, CancellationToken token)
    {
        int changes = 0;
        foreach (var prior in before.Sheets)
        {
            var current = after[prior.Id];
            if (ReferenceEquals(current.Cells, prior.Cells)) continue;
            foreach (var (address, value) in current.Cells)
            {
                token.ThrowIfCancellationRequested();
                if (Cell.ContentChanged(prior.Cells.GetValueOrDefault(address), value)) changes++;
            }
            foreach (var (address, value) in prior.Cells)
            {
                token.ThrowIfCancellationRequested();
                if (value.Input.Length != 0 && !current.Cells.ContainsKey(address)) changes++;
            }
        }
        return Math.Max(0, changes - direct);
    }
}
