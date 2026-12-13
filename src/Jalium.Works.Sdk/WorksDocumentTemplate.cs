using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Sdk;

public sealed record WorksTemplateField(string Name, string? DefaultValue, int Occurrences);

public sealed record WorksTemplateResources(ImmutableArray<string> Fonts, int EmbeddedFontFaces, int Pictures,
    int Media, int Graphics, int ExternalWorkbooks);

/// <summary>A pinned, path-independent snapshot. Each creation starts a new history at revision zero.</summary>
public sealed class WorksDocumentTemplate
{
    private readonly OfficeDocument _document;
    private readonly record struct Slot(int Start, string Original, string Name, string? DefaultValue);

    internal WorksDocumentTemplate(WorksTemplateId id, OfficeDocument document, CancellationToken token)
    {
        if (document.Kind != id.Kind) throw new InvalidDataException("模板标记与文档类型不符。");
        if (document is not (TextDocument or WorkbookDocument or PresentationDocument))
            throw new NotSupportedException("仅支持文字、表格和演示模板。");
        if (document is TextDocument { VbaProject: not null } or WorkbookDocument { VbaProject: not null }
            or PresentationDocument { VbaProject: not null })
            throw new NotSupportedException("请先将文件另存为无宏副本。");
        if (document is PresentationDocument { IsEditRestricted: true } or TextDocument { EditingProtection.IsActive: true })
            throw new UnauthorizedAccessException("受限文档不能用作可编辑模板。");
        Id = id;
        _document = document;
        (Fields, Resources) = Inspect(document, token);
    }

    public WorksTemplateId Id { get; }
    public ImmutableArray<WorksTemplateField> Fields { get; }
    public WorksTemplateResources Resources { get; }

    public WorksSession Create(IReadOnlyDictionary<string, string>? values = null) => new(CreateSession(values));

    internal DocumentSession CreateSession(IReadOnlyDictionary<string, string>? values, CancellationToken token = default)
        => new(Fill(values, false, token), displayName: Id.Title + " 副本", cancellationToken: token);

    /// <summary>Renders page one in memory using field defaults or names for unfilled required fields.</summary>
    public Task<PngPageReceipt> RenderCoverAsync(Stream output, CancellationToken cancellationToken = default)
        => RenderCoverAsync(output, null, cancellationToken);

    public Task<PngPageReceipt> RenderCoverAsync(Stream output, IReadOnlyDictionary<string, string>? values,
        CancellationToken cancellationToken = default)
        => WorksSdk.Guard(() => Task.Run(() => DocumentOutput.RenderPagePngAsync(
            new DocumentSnapshot(0, Fill(values, true, cancellationToken)), output, new PngPageOptions(Dpi: 72),
            cancellationToken), cancellationToken), "template-cover");

    private OfficeDocument Fill(IReadOnlyDictionary<string, string>? values, bool preview, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        if (values is not null)
            foreach (var (key, value) in values)
            {
                if (!Fields.Any(field => field.Name == key)) throw new ArgumentException("模板中没有此字段。", nameof(values));
                if (string.IsNullOrWhiteSpace(value) || value.Length > 1024 || value.Any(char.IsControl))
                    throw new ArgumentException($"请为「{key}」填写 1 至 1024 个字符的单行文字。", nameof(values));
                resolved.Add(key, value);
            }
        foreach (var field in Fields)
            if (!resolved.ContainsKey(field.Name))
                resolved.Add(field.Name, field.DefaultValue ?? (preview ? field.Name :
                    throw new ArgumentException($"请填写「{field.Name}」。", nameof(values))));

        var copy = _document with { Id = Guid.NewGuid() };
        if (resolved.Count == 0) return copy;
        DocumentEdit edit = copy switch
        {
            TextDocument word => new ReplaceTextRanges(
                [.. from paragraph in TextComments.Paragraphs(word) let content = paragraph.Text
                    from slot in Slots(content)
                    select new TextRangeReplacement(paragraph.Id, slot.Start, slot.Original, resolved[slot.Name])],
                "Jalium Works", DateTimeOffset.UtcNow),
            WorkbookDocument book => new SetWorkbookCells([.. WorkbookEdits(book)]),
            PresentationDocument deck => new SetSlides([.. deck.Slides.Select(slide => slide with
            {
                Objects = [.. slide.Objects.Select(FillObject)], Notes = Substitute(slide.Notes)
            })]),
            _ => throw new NotSupportedException()
        };
        return DocumentSession.PrepareEdit(new DocumentSnapshot(0, copy), edit, token);

        // Use positions in the original content. A value that contains braces is always literal.
        string Substitute(string text, Action<string>? changed = null)
        {
            if (!text.Contains("{{", StringComparison.Ordinal)) return text;
            foreach (var slot in Slots(text).Reverse())
            {
                text = string.Concat(text.AsSpan(0, slot.Start), resolved[slot.Name],
                    text.AsSpan(slot.Start + slot.Original.Length));
                changed?.Invoke(text);
            }
            return text;
        }

        IEnumerable<SetCells> WorkbookEdits(WorkbookDocument book)
        {
            foreach (var sheet in book.Sheets)
            {
                token.ThrowIfCancellationRequested();
                var updates = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
                foreach (var (address, cell) in sheet.Cells)
                {
                    if (cell.IsFormula || !cell.Input.Contains("{{", StringComparison.Ordinal)) continue;
                    var rich = cell.RichText;
                    string text = Substitute(cell.Input, next => rich = rich?.EditText(next));
                    if (text != cell.Input) updates.Add(address, rich is null
                        ? new Cell(text, CellValueKind.Text, cell.Style) : cell.WithRichText(rich));
                }
                if (updates.Count != 0) yield return new(sheet.Id, updates.ToImmutable());
            }
        }

        SlideObject FillObject(SlideObject item)
        {
            if (item.Table is { } table)
            {
                var updated = table;
                for (int row = 0; row < table.RowCount; row++)
                for (int col = 0; col < table.ColumnCount; col++)
                {
                    var cell = table.Rows[row].Cells[col];
                    var changed = cell;
                    Substitute(cell.Text, next => changed = changed.WithText(next));
                    if (cell != changed) updated = updated.WithCell(row, col, changed);
                }
                return updated == table ? item : item with { Table = updated };
            }
            if (!item.Text.Contains("{{", StringComparison.Ordinal)) return item;
            if (item.RichText is not { } rich) return item with { Text = Substitute(item.Text) };
            return item.WithRichText(new([.. rich.Paragraphs.Select(paragraph =>
            {
                var changed = paragraph;
                Substitute(paragraph.PlainText, next => changed = changed.EditText(next));
                return changed;
            })]));
        }
    }

    private static IEnumerable<Slot> Slots(string text)
    {
        int cursor = 0;
        int start;
        while ((start = text.IndexOf("{{", cursor, StringComparison.Ordinal)) >= 0)
        {
            int end = text.IndexOf("}}", start + 2, StringComparison.Ordinal);
            if (end < 0) yield break;
            cursor = end + 2;
            int length = end - start - 2;
            if (length is < 1 or > 1089) continue;
            var parts = text.Substring(start + 2, length).Split('|', 2);
            string name = parts[0];
            string? fallback = parts.Length == 2 ? parts[1] : null;
            if (fallback is not null && (string.IsNullOrWhiteSpace(fallback) || fallback.Length > 1024 ||
                fallback.Any(c => char.IsControl(c) || c is '{' or '}'))) continue;
            if (name.Length is > 0 and <= 64 && name == name.Trim() &&
                name.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or ' ' or '.'))
                yield return new(start, text[start..cursor], name, fallback);
        }
    }

    private static (ImmutableArray<WorksTemplateField>, WorksTemplateResources) Inspect(OfficeDocument document,
        CancellationToken token)
    {
        var fields = new Dictionary<string, WorksTemplateField>(StringComparer.Ordinal);
        var fonts = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        int occurrences = 0, faces = 0, pictures = 0, media = 0, graphics = 0, links = 0;
        switch (document)
        {
            case TextDocument word:
                pictures = word.Assets.Count;
                if (word.FontTable is { } fontTable)
                    foreach (var family in fontTable.Families)
                    {
                        Font(family.Family);
                        faces += family.Faces.Length;
                    }
                if (word.Styles is { } styles)
                {
                    Style(styles.Defaults);
                    foreach (var style in styles.ParagraphStyles) Style(style.Properties);
                    foreach (var style in styles.CharacterStyles) Style(style.Properties);
                }
                foreach (var paragraph in TextComments.Paragraphs(word))
                {
                    Read(paragraph.Text);
                    foreach (var run in paragraph.Runs) Font(run.Format.Font, run.Format.Fonts);
                }
                break;
            case WorkbookDocument book:
                Font(book.GridFont?.Family);
                links = book.ExternalLinks.Length;
                pictures = book.Sheets.SelectMany(sheet => sheet.Drawings).Where(d => d.Picture is not null)
                    .Select(d => d.Picture!.Id).Distinct().Count();
                foreach (var sheet in book.Sheets)
                foreach (var cell in sheet.Cells.Values)
                {
                    if (!cell.IsFormula) Read(cell.Input);
                    Font(cell.Style?.FontFamily);
                    if (cell.RichText is { } rich)
                        foreach (var run in rich.Runs) Font(run.Style?.FontFamily);
                }
                break;
            case PresentationDocument deck:
                pictures = deck.Assets.Count;
                media = deck.MediaAssets.Count;
                graphics = deck.VisualAssets.Count;
                foreach (var slide in deck.Slides)
                {
                    foreach (var item in slide.Objects)
                    {
                        Read(item.Text);
                        RichFonts(item.RichText);
                        if (item.Table is not { } table) continue;
                        foreach (var row in table.Rows)
                        foreach (var cell in row.Cells) { Read(cell.Text); RichFonts(cell.RichText); }
                    }
                    Read(slide.Notes);
                }
                break;
        }
        return ([.. fields.Values], new([.. fonts], faces, pictures, media, graphics, links));

        void Read(string text)
        {
            token.ThrowIfCancellationRequested();
            if (!text.Contains("{{", StringComparison.Ordinal)) return;
            int perText = 0;
            foreach (var slot in Slots(text))
            {
                if (fields.TryGetValue(slot.Name, out var field))
                {
                    if (field.DefaultValue is not null && slot.DefaultValue is not null && field.DefaultValue != slot.DefaultValue)
                        throw new InvalidDataException($"模板字段「{slot.Name}」有多个不同的默认值。");
                    fields[slot.Name] = field with
                    {
                        DefaultValue = field.DefaultValue ?? slot.DefaultValue, Occurrences = field.Occurrences + 1
                    };
                }
                else fields.Add(slot.Name, new(slot.Name, slot.DefaultValue, 1));
                if (fields.Count > 32 || ++occurrences > 4096 || ++perText > 64)
                    throw new InvalidDataException("模板最多支持 32 个字段、4096 个位置，每段最多 64 处。");
            }
        }

        void Style(TextStyleProperties? style) => Font(style?.Font, style?.Fonts);

        void Font(string? family, TextScriptFonts? scripts = null)
        {
            if (!string.IsNullOrWhiteSpace(family)) fonts.Add(family);
            if (scripts is null) return;
            Font(scripts.Latin?.Family);
            Font(scripts.EastAsian?.Family);
            Font(scripts.ComplexScript?.Family);
            Font(scripts.HighAnsi?.Family);
        }

        void RichFonts(SlideRichText? rich)
        {
            if (rich is null) return;
            foreach (var paragraph in rich.Paragraphs)
            foreach (var run in paragraph.Runs) { Font(run.Style?.LatinFont); Font(run.Style?.EastAsianFont); }
        }
    }
}
