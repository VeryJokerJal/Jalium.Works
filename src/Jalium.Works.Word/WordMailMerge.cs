using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public enum WordMergeTest { Equal, NotEqual, Blank, NotBlank }

public sealed record WordMergeCondition(WordMergeTest Test, string Operand, string WhenTrue, string WhenFalse);
public sealed record WordMergeField(string Column, WordMergeCondition? Condition = null);
public sealed record WordMergePreview(int SourceRow, string? Group, TextDocument? Document, ImmutableArray<WordMergeProblem> Problems);
public sealed record WordMergeFile(int SourceRow, string? Group, string Path);
public sealed record WordMergeExport(ImmutableArray<WordMergeFile> Files, ImmutableArray<WordMergeProblem> Problems);

public static partial class WordSdk
{
    /// <summary>Inserts a native MERGEFIELD or IF field at a body paragraph's UTF-16 position.</summary>
    public static EditResult InsertMailMergeField(WorksSession session, Guid paragraphId, int offset,
        WordMergeField field, long? expectedRevision = null)
    {
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not TextDocument document) throw new ArgumentException("邮件合并需要 Word 文档。", nameof(session));
        return ApplyMergeEdit(session, MakeMailMergeFieldEdit(document, paragraphId, offset, field), snapshot.Revision);
    }

    internal static ReplaceParagraphs MakeMailMergeFieldEdit(TextDocument document, Guid paragraphId, int offset, WordMergeField field)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (!MergeColumnName(field.Column)) throw new InvalidDataException("请输入有效的数据列名。");
        if (field.Condition is { } condition && (!Enum.IsDefined(condition.Test) ||
            !MergeLiteral(condition.Operand) || !MergeLiteral(condition.WhenTrue) || !MergeLiteral(condition.WhenFalse) ||
            condition.Operand.IndexOfAny(['*', '?']) >= 0 ||
            condition.Test is WordMergeTest.Blank or WordMergeTest.NotBlank && condition.Operand.Length != 0))
            throw new InvalidDataException("请输入可写入原生条件域的比较值和结果。");
        if (document.TrackTextRevisions) throw new InvalidOperationException("请先关闭修订记录，再插入合并域。");
        int index = DocumentValidation.IndexOf(document.Paragraphs, paragraph => paragraph.Id == paragraphId);
        var paragraph = document.Paragraphs[index];
        if (!TextComments.ValidRange(paragraph.Text, offset, 0) || paragraph.Fields.Any(item =>
            item.Start < offset && offset < item.Start + item.Length || item.Start == offset && item.Length == 0))
            throw new InvalidDataException("请在现有域之外选择正文插入位置。");
        string placeholder = $"«{field.Column}»";
        var plain = new TextFieldDefinition($" MERGEFIELD \"{field.Column}\" ");
        var definition = plain;
        if (field.Condition is { } rule)
        {
            const string prefix = " IF ";
            string comparator = rule.Test is WordMergeTest.Equal or WordMergeTest.Blank ? "=" : "<>";
            definition = new TextFieldDefinition($"{prefix} {comparator} \"{rule.Operand}\" \"{rule.WhenTrue}\" \"{rule.WhenFalse}\" ")
            {
                Arguments = [new(prefix.Length, new(Guid.NewGuid(), 0, placeholder.Length, plain), placeholder)]
            };
        }
        var runs = TextFields.ReplaceRuns(paragraph, offset, offset, placeholder);
        var updated = TextNavigation.ReplaceRunsAt(paragraph, runs, offset, offset, placeholder.Length, preserveFields: true);
        updated = updated with
        {
            Fields = [.. updated.Fields.Add(new(Guid.NewGuid(), offset, placeholder.Length, definition)).OrderBy(item => item.Start)]
        };
        var next = TextNavigation.RemapBookmarkEdit(document, document with { Paragraphs = document.Paragraphs.SetItem(index, updated) },
            paragraph.Id, offset, 0, placeholder.Length);
        return new ReplaceParagraphs(next.Paragraphs, next.Tables, UseSuppliedPictures: true,
            UseSuppliedFields: true, UseSuppliedNavigation: true);
    }

    public static WordMergePreview PreviewMailMerge(WorksSession session, int sourceRow, long? revision = null)
        => PreviewMailMerge(GetDocument(session, revision), sourceRow);

    internal static WordMergePreview PreviewMailMerge(TextDocument document, int sourceRow)
    {
        var source = ReadMergeSource(document) ?? throw new InvalidOperationException("请先绑定邮件合并的数据源。");
        var row = source.Rows.FirstOrDefault(candidate => candidate.SourceRow == sourceRow)
            ?? throw new ArgumentOutOfRangeException(nameof(sourceRow), "数据源没有此行。");
        return ProjectMerge(PrepareMerge(document, source), row);
    }

    /// <summary>Writes one independent document per valid row. Group folders and row filenames do not include recipient data.</summary>
    public static Task<WordMergeExport> ExportMailMergeAsync(WorksSession session, string directory,
        DocumentFormat format = DocumentFormat.Docx, bool allowTemplateLoss = false, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        if (!allowTemplateLoss && session.Compatibility.Any(notice => notice.Impact == CompatibilityImpact.PotentialLoss))
            throw new InvalidOperationException("模板有未建模的原生内容。请确认兼容性差异后再生成。");
        return ExportMailMergeAsync(GetDocument(session, revision), directory, format, cancellationToken);
    }

    internal static async Task<WordMergeExport> ExportMailMergeAsync(TextDocument template, string directory,
        DocumentFormat format, CancellationToken cancellationToken)
    {
        if (format is not (DocumentFormat.Docx or DocumentFormat.Works)) throw new ArgumentOutOfRangeException(nameof(format));
        var source = ReadMergeSource(template) ?? throw new InvalidOperationException("请先绑定邮件合并的数据源。");
        var plan = PrepareMerge(template, source);
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        var files = ImmutableArray.CreateBuilder<WordMergeFile>();
        var issues = ImmutableArray.CreateBuilder<WordMergeProblem>();
        var groups = source.Rows.GroupBy(row => plan.GroupIndex is int index ? row.Values[index] : null, StringComparer.OrdinalIgnoreCase);
        int groupNumber = 0;
        foreach (var group in groups)
        {
            string output = plan.GroupIndex.HasValue ? Path.Combine(directory, $"group-{++groupNumber:D3}") : directory;
            foreach (var row in group)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = ProjectMerge(plan, row);
                if (result.Document is not { } document)
                {
                    issues.AddRange(result.Problems);
                    continue;
                }
                string path = Path.Combine(output, $"record-{row.SourceRow:D5}{DocumentStore.Extension(format)}");
                try
                {
                    Directory.CreateDirectory(output);
                    if (File.Exists(path))
                    {
                        issues.Add(new(row.SourceRow, null, "MERGE_OUTPUT_EXISTS", "输出文件已存在。"));
                        continue;
                    }
                    await using var created = FromDocument(document);
                    await created.SaveAsync(path, new SaveOptions(Overwrite: false), cancellationToken).ConfigureAwait(false);
                    files.Add(new(row.SourceRow, result.Group, path));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or WorksSdkException)
                {
                    issues.Add(new(row.SourceRow, null, "MERGE_OUTPUT_FAILED", "无法写入此行的结果文档。"));
                }
            }
        }
        return new(files.ToImmutable(), issues.ToImmutable());
    }

    private static MailMergePlan PrepareMerge(TextDocument document, WordMergeSource source)
    {
        if (document.EditingProtection?.IsActive == true || !document.Revisions.IsEmpty)
            throw new InvalidOperationException("请先解除编辑限制并审阅模板中的待处理修订。");
        if (TextContentControls.Controls(document.Paragraphs, document.Tables).Any(control => control.Binding?.StoreItemId == MergeStoreId))
            throw new InvalidDataException("内容控件与邮件合并的数据标识冲突。");
        if (source.PageLayout != WordMergePageLayout.Template && !document.SectionBreaks.IsEmpty)
            throw new InvalidDataException("标签和信封输出需要单节模板。");
        var page = source.PageLayout switch
        {
            WordMergePageLayout.LabelFourBySix => new PageSetup(288, 432, 18, 18, 18, 18),
            WordMergePageLayout.EnvelopeNumberTen => new PageSetup(684, 297, 36, 27, 36, 27),
            _ => document.Page
        };
        var fields = ImmutableArray.CreateBuilder<MergeSlot>();
        var columns = source.Columns.Select((column, index) => (column, index)).ToDictionary(item => item.column, item => item.index, StringComparer.OrdinalIgnoreCase);
        foreach (var paragraph in ParagraphsInReadingOrder(document))
        {
            foreach (var item in paragraph.Fields.Reverse())
            {
                var field = ParseMergeField(item);
                if (field is null) continue;
                if (item.Definition.Locked || OverlapsMergeObject(paragraph, item))
                    throw new InvalidDataException("合并域被锁定或与嵌入对象重叠，请先调整模板。");
                fields.Add(new(paragraph.Id, item.Id, field,
                    columns.TryGetValue(field.Column, out int column) ? column : null));
            }
        }
        if (fields.Count == 0) throw new InvalidOperationException("模板中没有可合并的数据域。");
        return new(document with { Page = page }, fields.ToImmutable(), source.GroupBy is { } group ? columns[group] : null);
    }

    private static WordMergePreview ProjectMerge(MailMergePlan plan, WordMergeRow row)
    {
        string? group = plan.GroupIndex is int index ? row.Values[index] : null;
        var errors = row.Problems.AddRange(plan.Slots.Where(slot => slot.ColumnIndex is null)
            .Select(slot => slot.Field.Column).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(column => new WordMergeProblem(row.SourceRow, column, "MERGE_COLUMN_MISSING", "数据源缺少模板使用的列。")));
        if (!errors.IsEmpty) return new(row.SourceRow, group, null, errors);
        var model = plan.Template;
        foreach (var slot in plan.Slots)
        {
            var original = ParagraphsInReadingOrder(model).First(paragraph => paragraph.Id == slot.Paragraph);
            var target = original.Fields.First(field => field.Id == slot.Id);
            string value = row.Values[slot.ColumnIndex!.Value];
            if (slot.Field.Condition is { } condition)
            {
                bool match = condition.Test switch
                {
                    WordMergeTest.Blank => value.Length == 0,
                    WordMergeTest.NotBlank => value.Length != 0,
                    WordMergeTest.Equal => value.Equals(condition.Operand, StringComparison.OrdinalIgnoreCase),
                    _ => !value.Equals(condition.Operand, StringComparison.OrdinalIgnoreCase)
                };
                value = match ? condition.WhenTrue : condition.WhenFalse;
            }
            // The same cache replacement preserves adjacent formatting, field offsets, links and bookmarks.
            var projected = TextFields.ApplyCache(original, target, value, []);
            projected = projected with { Fields = projected.Fields.Where(field => field.Id != slot.Id).ToImmutableArray() };
            var next = ReplaceMergeParagraph(model, projected);
            int end = target.Start + target.Length;
            int newEnd = target.Start + value.Length;
            next = TextNotes.Remap(model, TextComments.Remap(model, next, (original.Id, target.Start, end, newEnd)),
                (original.Id, target.Start, end, newEnd));
            if (!original.Text.AsSpan(target.Start, target.Length).SequenceEqual(value))
                next = TextNavigation.RemapBookmarkEdit(model, next, original.Id, target.Start, target.Length, value.Length);
            model = TextEditingProtectionPolicy.AfterEdit(model, next,
                new ReviseText(original.Id, target.Start, target.Length, [new TextRun(value)], "Mail merge", default, Guid.Empty));
        }
        model = model with { Id = Guid.NewGuid(), CustomXmlItems = model.CustomXmlItems.RemoveAll(item => item.Id == MergeStoreId) };
        try { DocumentValidation.Validate(model); }
        catch (InvalidDataException)
        {
            return new(row.SourceRow, group, null, [new(row.SourceRow, null, "MERGE_DOCUMENT_INVALID", "此行的结果超出文档结构或内容容量。")]);
        }
        return new(row.SourceRow, group, model, []);
    }

    private static TextDocument ReplaceMergeParagraph(TextDocument document, TextParagraph paragraph)
    {
        int body = DocumentValidation.FindIndex(document.Paragraphs, item => item.Id == paragraph.Id);
        return body >= 0 ? document with { Paragraphs = document.Paragraphs.SetItem(body, paragraph) } : document with
        {
            Tables = [.. document.Tables.Select(table => table with
            {
                Rows = [.. table.Rows.Select(row => row with
                {
                    Cells = [.. row.Cells.Select(cell => cell with
                    {
                        Paragraphs = [.. cell.Paragraphs.Select(item => item.Id == paragraph.Id ? paragraph : item)]
                    })]
                })]
            })]
        };
    }

    private static WordMergeField? ParseMergeField(TextField field)
    {
        var definition = field.Definition;
        string code = MergeInstruction(definition);
        if (ExternalInstructions.Contains(code)) throw new InvalidDataException("模板包含外部数据或程序域，无法安全生成合并结果。");
        if (code == "MERGEFIELD")
        {
            if (!field.ResultFields.IsEmpty || TextReferenceFields.Words(definition) is not { Count: 2 } words || !MergeColumnName(words[1]))
                throw new InvalidDataException("模板含有未支持的 MERGEFIELD 参数。");
            return new(words[1]);
        }
        if (code == "IF" && definition.Arguments.Length == 1 &&
            definition.Code[..definition.Arguments[0].CodeOffset].Trim().Equals("IF", StringComparison.OrdinalIgnoreCase) &&
            ParseMergeField(definition.Arguments[0].Field) is { Condition: null } condition &&
            TextReferenceFields.Words(new(definition.Code[definition.Arguments[0].CodeOffset..])) is { Count: 4 } tail &&
            tail[0] is "=" or "<>" && tail.Skip(1).All(MergeLiteral) && tail[1].IndexOfAny(['*', '?']) < 0 && field.ResultFields.IsEmpty)
            return condition with { Condition = new(tail[0] == "=" ? WordMergeTest.Equal : WordMergeTest.NotEqual, tail[1], tail[2], tail[3]) };

        if (UnmodeledMergeInstructions.Contains(code) ||
            field.ResultFields.Any(item => ParseMergeField(item) is not null) ||
            definition.Arguments.Any(argument => ParseMergeField(argument.Field) is not null))
            throw new InvalidDataException("模板含有未支持的合并规则、嵌套域或数据切换指令。");
        return null;
    }

    private static readonly HashSet<string> ExternalInstructions = ["DDE", "DDEAUTO", "DATABASE", "LINK", "INCLUDETEXT", "INCLUDEPICTURE", "MACROBUTTON"];
    private static readonly HashSet<string> UnmodeledMergeInstructions = ["NEXT", "NEXTIF", "SKIPIF", "MERGEREC", "MERGESEQ", "ADDRESSBLOCK", "GREETINGLINE", "ASK", "FILLIN", "SET"];

    private static string MergeInstruction(TextFieldDefinition definition) =>
        definition.Code.TrimStart().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToUpperInvariant() ?? "";

    private static bool MergeLiteral(string value) => MergeXmlText(value, 1800) &&
        !value.Any(character => char.IsControl(character) || character is '"' or '\\');

    private static bool OverlapsMergeObject(TextParagraph paragraph, TextField field)
    {
        int offset = 0;
        foreach (var run in paragraph.Runs)
        {
            if ((run.Picture is not null || run.Equation is not null || run.ContentControl is not null) &&
                offset >= field.Start && offset < field.Start + field.Length) return true;
            offset += run.Text.Length;
        }
        return false;
    }

    private sealed record MergeSlot(Guid Paragraph, Guid Id, WordMergeField Field, int? ColumnIndex);
    private sealed record MailMergePlan(TextDocument Template, ImmutableArray<MergeSlot> Slots, int? GroupIndex);
}
