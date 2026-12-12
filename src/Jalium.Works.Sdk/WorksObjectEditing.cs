using System.Collections.Immutable;
using System.Globalization;
using System.Xml;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using static Jalium.Works.Sdk.WorksObjectSnapshot;

namespace Jalium.Works.Sdk;

public enum WorksObjectAction { SetText, ReplaceRange, SetNumber, SetBoolean, SetFormula, ClearCell, RenameSheet, SetSlideHidden }

/// <summary>A proposal, not an engine command. Text written to a cell is always literal, including a leading '='.</summary>
public sealed class WorksObjectEdit
{
    private WorksObjectEdit(WorksDocumentObject target, WorksObjectAction action, string value, int start = 0, int length = 0)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(value);
        Target = target;
        Action = action;
        Value = value;
        Start = start;
        Length = length;
    }

    public WorksDocumentObject Target { get; }
    public WorksObjectAction Action { get; }
    public string Value { get; }
    public int Start { get; }
    public int Length { get; }

    public static WorksObjectEdit SetText(WorksDocumentObject target, string text) => new(target, WorksObjectAction.SetText, text);
    public static WorksObjectEdit ReplaceRange(WorksDocumentObject paragraph, int start, int length, string text) =>
        new(paragraph, WorksObjectAction.ReplaceRange, text, start, length);
    public static WorksObjectEdit SetNumber(WorksDocumentObject cell, double value) => double.IsFinite(value)
        ? new(cell, WorksObjectAction.SetNumber, value.ToString("R", CultureInfo.InvariantCulture)) : throw Invalid("请输入有限数字。");
    public static WorksObjectEdit SetBoolean(WorksDocumentObject cell, bool value) => new(cell, WorksObjectAction.SetBoolean, value ? "TRUE" : "FALSE");
    public static WorksObjectEdit SetFormula(WorksDocumentObject cell, string formula) => new(cell, WorksObjectAction.SetFormula, formula);
    public static WorksObjectEdit ClearCell(WorksDocumentObject cell) => new(cell, WorksObjectAction.ClearCell, "");
    public static WorksObjectEdit RenameSheet(WorksDocumentObject sheet, string name) => new(sheet, WorksObjectAction.RenameSheet, name);
    public static WorksObjectEdit SetSlideHidden(WorksDocumentObject slide, bool hidden) => new(slide, WorksObjectAction.SetSlideHidden, hidden ? "TRUE" : "FALSE");
}

/// <summary>A checked, immutable batch. Replaying the same batch uses the originating session's idempotency window.</summary>
public sealed class WorksObjectBatch
{
    internal WorksObjectBatch(object owner, ApplyRequest request, ImmutableArray<WorksObjectEdit> changes,
        WorksExtensionManifest? extension, CancellationToken revoked)
    {
        Owner = owner;
        Request = request;
        Changes = changes;
        Extension = extension;
        Revoked = revoked;
    }

    internal object Owner { get; }
    internal ApplyRequest Request { get; }
    internal WorksExtensionManifest? Extension { get; }
    internal CancellationToken Revoked { get; }
    public Guid DocumentId => Request.DocumentId;
    public Guid IdempotencyKey => Request.IdempotencyKey;
    public long BaseRevision => Request.BaseRevision;
    public string Origin => Request.Origin;
    public ImmutableArray<WorksObjectEdit> Changes { get; }
}

public sealed partial class WorksSession
{
    public WorksObjectBatch PrepareObjects(WorksObjectSnapshot snapshot, ImmutableArray<WorksObjectEdit> changes,
        Guid idempotencyKey, string actorId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.IsExtensionView) throw Denied("扩展只能通过宿主审核并提交建议的修改。");
        return PrepareObjectsCore(snapshot, changes, idempotencyKey, actorId, null, default, cancellationToken);
    }

    internal WorksObjectBatch PrepareObjectsCore(WorksObjectSnapshot snapshot, ImmutableArray<WorksObjectEdit> changes,
        Guid idempotencyKey, string actorId, WorksExtensionManifest? extension, CancellationToken revoked, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        using var lease = Enter(token, out var session);
        if (!ReferenceEquals(snapshot.Owner, _objectOwner)) throw Invalid("只能在取得对象的会话中准备修改。");
        if (session.IsReadOnly) throw Denied("文档为只读。");
        if (idempotencyKey == Guid.Empty || !TextRevisions.IsAuthor(actorId) || actorId.Length > 128)
            throw Invalid("请提供有效的幂等键与操作者。");
        if (session.Snapshot.Revision != snapshot.Revision)
            throw WorksSdk.Error("REVISION_CONFLICT", "objects", "文档已经更新。", "重新读取对象并核对修改。", true);
        try
        {
            var edits = ObjectEdits.Compile(snapshot, changes, actorId, lease.Token);
            DocumentSession.PrepareEdit(snapshot.Source, new EditBatch(edits), lease.Token);
            string origin = extension is null ? "Objects" : "Extension/" + extension.Id;
            return new(_objectOwner, new(DocumentId, snapshot.Revision, idempotencyKey, actorId, edits, origin), changes, extension, revoked);
        }
        catch (Exception ex) when (ex is not (WorksSdkException or OperationCanceledException or OutOfMemoryException))
        {
            throw WorksSdk.Fault(ex, "objects");
        }
    }

    public EditResult ApplyObjects(WorksObjectBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (!ReferenceEquals(batch.Owner, _objectOwner)) throw Invalid("不能跨会话应用对象修改。");
        if (batch.Revoked.IsCancellationRequested) throw Denied("此扩展的授权已撤销。");
        if (batch.Extension is { } extension && !AcceptsFormat(extension)) throw Denied("当前文件格式已超出扩展授权范围。");
        return ApplyCommands(batch.Request);
    }
}

internal static class ObjectEdits
{
    internal const int MaximumChanges = 1024;
    internal const int MaximumCharacters = 1_048_576;

    internal static ImmutableArray<DocumentEdit> Compile(WorksObjectSnapshot view, ImmutableArray<WorksObjectEdit> changes,
        string actor, CancellationToken token)
    {
        if (changes.IsDefaultOrEmpty || changes.Length > MaximumChanges)
            throw Invalid("每批须包含 1 至 1,024 项修改。");
        var targets = new HashSet<WorksObjectKey>();
        int remaining = MaximumCharacters;
        foreach (var change in changes)
        {
            token.ThrowIfCancellationRequested();
            if (change is null || !view.Issued(change.Target)) throw Invalid("每个目标都必须来自同一个对象快照。");
            if (change.Target.IsRestricted) throw Denied($"「{change.Target.Label}」受保护或不可编辑。");
            if (!targets.Add(change.Target.Key) && change.Action != WorksObjectAction.ReplaceRange)
                throw Invalid("同一对象不能重复写入。");
            if (change.Value.Length > remaining) throw Invalid("写入文字总量超过本次操作上限。");
            remaining -= change.Value.Length;
            try { XmlConvert.VerifyXmlChars(change.Value); }
            catch (XmlException) { throw Invalid("文字包含无效字符或不完整的 Unicode 字符。"); }
            var access = (change.Target.Kind, change.Action) switch
            {
                (WorksObjectKind.Paragraph or WorksObjectKind.TableParagraph, WorksObjectAction.SetText or WorksObjectAction.ReplaceRange) =>
                    WorksObjectPermissions.WriteText,
                (WorksObjectKind.Worksheet, WorksObjectAction.RenameSheet) => WorksObjectPermissions.RenameSheets,
                (WorksObjectKind.Cell, WorksObjectAction.SetFormula) => WorksObjectPermissions.WriteFormulas,
                (WorksObjectKind.Cell, WorksObjectAction.SetText or WorksObjectAction.SetNumber or WorksObjectAction.SetBoolean or WorksObjectAction.ClearCell) =>
                    WorksObjectPermissions.WriteValues,
                (WorksObjectKind.Slide, WorksObjectAction.SetSlideHidden) => WorksObjectPermissions.WriteSlides,
                (WorksObjectKind.SlideNotes or WorksObjectKind.SlideElement or WorksObjectKind.SlideTableCell, WorksObjectAction.SetText) =>
                    WorksObjectPermissions.WriteSlides,
                _ => throw Invalid($"「{change.Target.Label}」不支持该操作。")
            };
            if (change.Target.IsFormula) access |= WorksObjectPermissions.WriteFormulas;
            if (!view.Allows(access)) throw Denied($"未授权修改「{change.Target.Label}」。");
        }
        return view.Source.Document switch
        {
            TextDocument text => Word(text, changes, actor, token),
            WorkbookDocument book => Excel(book, changes, token),
            PresentationDocument deck => Slides(deck, changes, token),
            _ => throw Invalid("文档类型不支持对象修改。")
        };
    }

    private static ImmutableArray<DocumentEdit> Word(TextDocument text, ImmutableArray<WorksObjectEdit> changes, string actor,
        CancellationToken token)
    {
        var result = ImmutableArray.CreateBuilder<DocumentEdit>();
        var paragraphs = TextComments.Paragraphs(text).ToDictionary(p => p.Id);
        var now = DateTimeOffset.UtcNow;
        foreach (var group in changes.GroupBy(c => c.Target.Key.Id))
        {
            token.ThrowIfCancellationRequested();
            var paragraph = paragraphs[group.Key];
            string original = paragraph.Text;
            int boundary = original.Length + 1;
            if (group.Count() > 1 && group.Any(c => c.Action != WorksObjectAction.ReplaceRange))
                throw Invalid("整段替换不能与片段修改同时应用。");
            foreach (var change in group.OrderByDescending(c => c.Start))
            {
                int start = change.Start, length = change.Action == WorksObjectAction.SetText ? original.Length : change.Length;
                if (!TextComments.ValidRange(original, start, length) || start + length > boundary || start == boundary ||
                    change.Value.Contains('\r') || change.Value.Contains('\n'))
                    throw Invalid("段落范围重叠、跨段或不在有效字符边界上。");
                boundary = start;
                if (original.AsSpan(start, length).SequenceEqual(change.Value)) continue;
                result.Add(new ReviseText(paragraph.Id, start, length, Replacement(paragraph, start, length, change.Value),
                    actor, now, Guid.NewGuid()) { RespectTracking = true });
            }
        }
        if (result.Count == 0) throw Invalid("没有需要写入的文字变化。");
        return result.ToImmutable();

        // One-to-one edits such as width conversion can span multiple formatting runs.
        static ImmutableArray<TextRun> Replacement(TextParagraph paragraph, int start, int length, string value)
        {
            if (value.Length == 0) return [];
            var runs = ImmutableArray.CreateBuilder<TextRun>();
            TextFormat? first = null;
            foreach (var (offset, run, _) in TextNavigation.Segments(paragraph))
            {
                if (offset + run.Text.Length <= start) continue;
                first ??= run.Format;
                if (value.Length != length || offset >= start + length) break;
                int left = Math.Max(0, offset - start);
                int right = Math.Min(length, offset + run.Text.Length - start);
                if (right <= left) continue;
                if (!TextComments.ValidRange(value, left, right - left)) break;
                runs.Add(new(value[left..right], run.Format));
                if (right == length) return runs.ToImmutable();
            }
            return [new(value, first ?? paragraph.Runs.LastOrDefault()?.Format ?? new())];
        }
    }

    private static ImmutableArray<DocumentEdit> Excel(WorkbookDocument book, ImmutableArray<WorksObjectEdit> changes, CancellationToken token)
    {
        var commands = ImmutableArray.CreateBuilder<DocumentEdit>();
        var edits = ImmutableArray.CreateBuilder<SetCells>();
        foreach (var group in changes.Where(c => c.Target.Kind == WorksObjectKind.Cell).GroupBy(c => c.Target.ContainerId))
        {
            var sheet = book.Sheets.Single(s => s.Id == group.Key);
            var values = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
            foreach (var change in group)
            {
                token.ThrowIfCancellationRequested();
                var address = change.Target.Key.Address!.Value;
                var current = sheet.Cells.GetValueOrDefault(address);
                var style = current?.Style;
                if (change.Value.Length > 32767) throw Invalid("单元格内容超过 32,767 个字符。");
                values[address] = change.Action switch
                {
                    WorksObjectAction.ClearCell => style is null ? null : new("", Style: style),
                    WorksObjectAction.SetText when current?.RichText is { } rich => current.WithRichText(EditText(rich, change.Value)),
                    WorksObjectAction.SetText => new(change.Value, CellValueKind.Text, style),
                    WorksObjectAction.SetNumber => new(change.Value, CellValueKind.Number, style),
                    WorksObjectAction.SetBoolean => new(change.Value, CellValueKind.Boolean, style),
                    WorksObjectAction.SetFormula when change.Value.Length > 1 && change.Value[0] == '=' =>
                        new(change.Value, CellValueKind.Auto, style),
                    _ => throw Invalid("公式必须以等号开头并包含表达式。")
                };
            }
            edits.Add(new(sheet.Id, values.ToImmutable()));
        }
        // Validate every sheet against the same final cell state. Names in formulas refer to the pre-rename revision.
        if (edits.Count != 0) commands.Add(new SetWorkbookCells(edits.ToImmutable()));
        foreach (var change in changes.Where(c => c.Action == WorksObjectAction.RenameSheet))
            commands.Add(new RenameWorksheet(change.Target.Key.Id, change.Value));
        return commands.ToImmutable();
    }

    private static bool CanReuseRuns(string before, string after)
    {
        if (before.Length != after.Length) return false;
        for (int i = 0; i < before.Length; i++)
            if ((before[i] == '\n') != (after[i] == '\n')) return false;
        return StringInfo.ParseCombiningCharacters(before).AsSpan().SequenceEqual(StringInfo.ParseCombiningCharacters(after));
    }

    private static WorksheetRichText EditText(WorksheetRichText rich, string value)
    {
        if (!CanReuseRuns(rich.PlainText, value)) return rich.EditText(value);
        int offset = 0;
        var runs = rich.Runs.ToBuilder();
        for (int i = 0; i < runs.Count; i++)
        {
            var run = runs[i];
            runs[i] = run with { Text = value.Substring(offset, run.Text.Length) };
            offset += run.Text.Length;
        }
        return new(runs.MoveToImmutable());
    }

    private static SlideTableCell EditText(SlideTableCell cell, string value)
    {
        if (cell.RichText is not { } rich || !CanReuseRuns(cell.Text, value)) return cell.WithText(value);
        int offset = 0;
        var paragraphs = rich.Paragraphs.ToBuilder();
        for (int p = 0; p < paragraphs.Count; p++)
        {
            if (p > 0) offset++; // Paragraph separator in SlideRichText.PlainText.
            var runs = paragraphs[p].Runs.ToBuilder();
            for (int i = 0; i < runs.Count; i++)
            {
                var run = runs[i];
                runs[i] = run with { Text = value.Substring(offset, run.Text.Length) };
                offset += run.Text.Length;
            }
            paragraphs[p] = paragraphs[p] with { Runs = runs.MoveToImmutable() };
        }
        return cell.WithRichText(new(paragraphs.MoveToImmutable()));
    }

    private static ImmutableArray<DocumentEdit> Slides(PresentationDocument deck, ImmutableArray<WorksObjectEdit> changes, CancellationToken token)
    {
        var bySlide = changes.ToLookup(c => c.Target.Kind == WorksObjectKind.Slide ? c.Target.Key.Id : c.Target.ContainerId);
        var slides = deck.Slides.ToBuilder();
        for (int i = 0; i < slides.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var slide = slides[i];
            if (!bySlide.Contains(slide.Id)) continue;
            var actions = bySlide[slide.Id];
            var byObject = actions.Where(c => c.Target.Kind is WorksObjectKind.SlideElement or WorksObjectKind.SlideTableCell)
                .ToLookup(c => c.Target.Key.Id);
            var objects = SlideObjectTree.Map(slide.Objects, item =>
            {
                foreach (var change in byObject[item.Id])
                {
                    token.ThrowIfCancellationRequested();
                    string value = change.Value.ReplaceLineEndings("\n");
                    if (value.Length > SlideRichText.MaximumCharacters || value.Contains(TextEquation.Anchor))
                        throw Invalid("文本超过演示文稿容量或包含公式占位符。");
                    if (change.Target.Kind == WorksObjectKind.SlideTableCell)
                    {
                        var at = change.Target.Key.Address!.Value;
                        var table = item.Table!;
                        var next = EditText(table.Rows[at.Row].Cells[at.Column], value);
                        item = item with { Table = table.WithCell(at.Row, at.Column, next) };
                    }
                    else
                    {
                        if (item.Kind is not (SlideObjectKind.Text or SlideObjectKind.Rectangle or SlideObjectKind.Ellipse))
                            throw Invalid("该对象没有可编辑的文本框。");
                        var updated = EditText(new SlideTableCell(item.Text) { RichText = item.RichText }, value);
                        item = DocumentOutput.FitSlideTextFrame(item with { Text = updated.Text, RichText = updated.RichText });
                    }
                }
                return item;
            });
            slides[i] = slide with
            {
                Objects = objects,
                Notes = actions.FirstOrDefault(c => c.Target.Kind == WorksObjectKind.SlideNotes)?.Value ?? slide.Notes,
                Hidden = actions.FirstOrDefault(c => c.Target.Kind == WorksObjectKind.Slide) is { } hide ? hide.Value == "TRUE" : slide.Hidden
            };
        }
        return [new SetSlides(slides.MoveToImmutable())];
    }
}
