using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;
using System.Xml.XPath;

namespace Jalium.Works.Engine;

public enum TextControlKind { PlainText, RichText, Date, DropDown, ComboBox, CheckBox, Picture, RepeatingSection, Native }
public enum TextControlLock { None, Content, Control, Both }
public sealed record TextControlChoice(string DisplayName, string Value);
public sealed record TextControlBinding(Guid StoreItemId, string XPath, string? PrefixMappings = null);
public sealed record TextCustomXmlItem(Guid Id, string Xml, string? PropertiesXml = null);

/// <summary>A Word structured document tag with a typed value and a stable identity.</summary>
public sealed record TextContentControl(Guid Id, TextControlKind Kind, string Title = "", string Tag = "")
{
    public const char Anchor = '\uFFFC';
    public string? Text { get; init; }
    public DateOnly? Date { get; init; }
    public string? DateFormat { get; init; }
    public bool? Checked { get; init; }
    public TextPicture? Picture { get; init; }
    public ImmutableArray<TextRun> RichRuns { get; init; } = [];
    public ImmutableArray<TextControlChoice> Choices { get; init; } = [];
    public string? Placeholder { get; init; }
    public bool Required { get; init; }
    public TextControlLock Lock { get; init; }
    public TextControlBinding? Binding { get; init; }
    public bool Block { get; init; }
    public bool Multiline { get; init; }
    public int? NativeId { get; init; }
    public string? NativePropertiesXml { get; init; }
    public string? PreservedMarkup { get; init; }
    public string? PlaceholderPart { get; init; }

    [JsonIgnore]
    public bool AllowsValueEdit => Kind is not (TextControlKind.RepeatingSection or TextControlKind.Native) && Lock is not (TextControlLock.Content or TextControlLock.Both);
    [JsonIgnore]
    public bool AllowsRemoval => Lock is not (TextControlLock.Control or TextControlLock.Both);
    [JsonIgnore]
    public bool HasValue => Kind switch
    {
        TextControlKind.Date => Date.HasValue,
        TextControlKind.CheckBox => Checked.HasValue,
        TextControlKind.Picture => Picture is not null,
        TextControlKind.RichText => RichRuns.Any(run => run.Text.Length != 0) || !string.IsNullOrWhiteSpace(Text),
        _ => !string.IsNullOrWhiteSpace(Text)
    };

    public string DisplayText()
    {
        if (!HasValue) return Placeholder ?? (Title.Length == 0 ? "填写内容" : Title);
        return Kind switch
        {
            TextControlKind.Date => DateText(),
            TextControlKind.CheckBox => Checked == true ? "☒" : "☐",
            TextControlKind.Picture => Picture!.AlternateText.Length == 0 ? "图片" : Picture.AlternateText,
            TextControlKind.RichText when !RichRuns.IsEmpty => string.Concat(RichRuns.Select(run => run.Text)),
            TextControlKind.DropDown or TextControlKind.ComboBox => Choices.FirstOrDefault(choice => choice.Value == Text)?.DisplayName ?? Text!,
            _ => Text ?? ""
        };

        string DateText()
        {
            try { return Date!.Value.ToString(DateFormat ?? "yyyy-MM-dd", CultureInfo.InvariantCulture); }
            catch (FormatException) { return Date!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }
        }
    }
}

public sealed record SetParagraphContentControl(Guid ParagraphId, TextContentControl Control, int? Offset = null, RasterAsset? Asset = null) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ParagraphId, Control.Id];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var text = TextContentControls.Editable(document);
        var paragraph = text.Paragraphs[DocumentValidation.IndexOf(text.Paragraphs, item => item.Id == ParagraphId)];
        TextContentControls.Validate(Control);
        if (Asset is { } supplied)
        {
            supplied.Validate();
            if (Control.Picture?.AssetId != supplied.Id) throw new InvalidDataException("图片控件与提供的资源不一致。");
            text = text with { Assets = text.Assets.SetItem(supplied.Id, supplied) };
        }
        int at = 0;
        foreach (var run in paragraph.Runs)
        {
            if (run.ContentControl is { } old && old.Id == Control.Id)
            {
                if (Offset is not null) throw new InvalidDataException("现有内容控件需要通过其标识更新。");
                if (old == Control) return text;
                if (!old.AllowsValueEdit && TextContentControls.ValueChanged(old, Control))
                    throw new InvalidOperationException("请先解锁内容，再修改字段值。");
                return Change(at, 1);
            }
            at += run.Text.Length;
        }
        return Offset is { } offset ? Change(offset, 0) : throw new InvalidDataException("新内容控件需要正文插入位置。");

        TextDocument Change(int start, int length)
        {
            var updated = TextRevisions.ApplyContentControl(text, paragraph, start, length, [TextRun.FromContentControl(Control)]);
            updated = TextContentControls.WriteBinding(text, updated, Control);
            DocumentValidation.AssetBudget(updated.Assets);
            return TextPictures.Prune(updated);
        }
    }
}

public sealed record DeleteParagraphContentControl(Guid ParagraphId, Guid ControlId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ParagraphId, ControlId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var text = TextContentControls.Editable(document);
        int index = DocumentValidation.FindIndex(text.Paragraphs, item => item.Id == ParagraphId);
        if (index < 0) return text;
        var paragraph = text.Paragraphs[index];
        int offset = 0;
        foreach (var run in paragraph.Runs)
        {
            if (run.ContentControl is { } control && control.Id == ControlId)
            {
                if (!control.AllowsRemoval) throw new InvalidOperationException("请先解锁控件，再移除它。");
                return TextPictures.Prune(TextRevisions.ApplyContentControl(text, paragraph, offset, 1, []));
            }
            offset += run.Text.Length;
        }
        return text;
    }
}

public sealed record SetTextCustomXmlItem(TextCustomXmlItem Item) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [Item.Id];
    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var text = TextContentControls.Editable(document);
        TextContentControls.ValidateItem(Item);
        int index = DocumentValidation.FindIndex(text.CustomXmlItems, item => item.Id == Item.Id);
        if (index >= 0 && text.CustomXmlItems[index] == Item) return text;
        var updated = text with { CustomXmlItems = index >= 0 ? text.CustomXmlItems.SetItem(index, Item) : text.CustomXmlItems.Add(Item) };
        TextContentControls.ValidateItems(updated.CustomXmlItems);
        return TextContentControls.UpdateBoundValues(updated, Item.Id);
    }
}

internal static class TextContentControls
{
    internal const int Maximum = 4096;
    internal const int MaximumItemLength = 256_000;
    internal static readonly XNamespace W14 = "http://schemas.microsoft.com/office/word/2010/wordml";
    internal static readonly XNamespace W15 = "http://schemas.microsoft.com/office/word/2012/wordml";

    internal static TextDocument Editable(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("当前文档不支持内容控件。");
        if (text.TrackTextRevisions) throw new InvalidOperationException("请关闭追踪修订后编辑内容控件。");
        return text;
    }

    internal static void Validate(TextContentControl control)
    {
        if (control is null || control.Id == Guid.Empty || !Enum.IsDefined(control.Kind) || !Enum.IsDefined(control.Lock) ||
            !XmlText(control.Title, 256) || !XmlText(control.Tag, 256) || !XmlText(control.Text, 8192, optional: true) ||
            !XmlText(control.Placeholder, 2048, optional: true) || !XmlText(control.PlaceholderPart, 256, optional: true) ||
            !XmlText(control.DateFormat, 80, optional: true) || control.Choices.IsDefault || control.Choices.Length > 100 ||
            control.Choices.Any(choice => choice is null || !XmlText(choice.Value, 512) || !XmlText(choice.DisplayName, 512)) ||
            control.Choices.Select(choice => choice.Value).Distinct(StringComparer.Ordinal).Count() != control.Choices.Length ||
            control.RichRuns.IsDefault || control.RichRuns.Length > 256 || control.RichRuns.Any(run => run is null || run.Format is null ||
                run.Picture is not null || run.Equation is not null || run.ContentControl is not null || !XmlText(run.Text, 8192) ||
                run.Format.PointSize is { } points && (!double.IsFinite(points) || points is < 1 or > 400)) ||
            control.RichRuns.Sum(run => run.Text.Length) > 8192 ||
            control.Kind == TextControlKind.DropDown && control.Text is { } selected && !control.Choices.Any(choice => choice.Value == selected) ||
            control.Picture is not null && control.Kind != TextControlKind.Picture ||
            control.Binding is { } bind && (bind.StoreItemId == Guid.Empty || string.IsNullOrWhiteSpace(bind.XPath) || !XmlText(bind.XPath, 1024) ||
                !XmlText(bind.PrefixMappings, 4096, optional: true)))
            throw new InvalidDataException("内容控件的类型、属性、值或选项无效。");
        if (control.NativePropertiesXml is not null) ReadNative(control.NativePropertiesXml, "sdtPr");
        if (control.PreservedMarkup is not null) ReadNative(control.PreservedMarkup, "sdt");
    }

    internal static bool ValueChanged(TextContentControl before, TextContentControl after) => before.Kind != after.Kind || before.Text != after.Text ||
        before.Date != after.Date || before.Checked != after.Checked || before.Picture != after.Picture || !before.RichRuns.SequenceEqual(after.RichRuns) ||
        before.PreservedMarkup != after.PreservedMarkup;

    internal static void CheckLocks(TextDocument previous, ImmutableArray<TextParagraph> paragraphs, ImmutableArray<TextTable> tables)
    {
        if (FindLockConflict(previous, paragraphs, tables) is { } conflict)
            throw new InvalidOperationException(conflict.Message);
    }

    internal static (Guid ControlId, string Message)? FindLockConflict(TextDocument previous,
        ImmutableArray<TextParagraph> paragraphs, ImmutableArray<TextTable> tables)
    {
        var original = Controls(previous.Paragraphs, previous.Tables).Where(control => control.Lock != TextControlLock.None).ToArray();
        if (original.Length == 0) return null;
        var replacement = Controls(paragraphs, tables).ToDictionary(control => control.Id);
        foreach (var control in original)
        {
            if (!replacement.TryGetValue(control.Id, out var after) && !control.AllowsRemoval)
                return (control.Id, "请先解锁控件，再移除它。");
            if (after is not null && !control.AllowsValueEdit && ValueChanged(control, after))
                return (control.Id, "请先解锁内容，再修改字段值。");
        }
        return null;
    }

    internal static IEnumerable<TextContentControl> Controls(ImmutableArray<TextParagraph> paragraphs, ImmutableArray<TextTable> tables) =>
        paragraphs.Concat(tables.SelectMany(table => table.Rows).SelectMany(row => row.Cells).SelectMany(cell => cell.Paragraphs))
            .SelectMany(paragraph => paragraph.Runs).Select(run => run.ContentControl).OfType<TextContentControl>();

    internal static void ValidateItems(ImmutableArray<TextCustomXmlItem> items)
    {
        if (items.IsDefault || items.Length > 64 || items.Select(item => item?.Id).Distinct().Count() != items.Length)
            throw new InvalidDataException("自定义 XML 项的数量或标识无效。");
        foreach (var item in items) ValidateItem(item);
    }

    internal static void ValidateItem(TextCustomXmlItem item)
    {
        if (item is null || item.Id == Guid.Empty) throw new InvalidDataException("自定义 XML 标识无效。");
        _ = ReadXml(item.Xml, MaximumItemLength);
        if (item.PropertiesXml is not null) _ = ReadXml(item.PropertiesXml, 32_000);
    }

    internal static XElement ReadXml(string xml, int limit)
    {
        if (string.IsNullOrWhiteSpace(xml) || xml.Length > limit) throw new InvalidDataException("XML 内容超出支持范围。");
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
            { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = limit });
            return XElement.Load(reader, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException error) { throw new InvalidDataException("XML 内容无效。", error); }
    }

    internal static XElement ReadNative(string xml, string root)
    {
        var element = ReadXml(xml, 128_000);
        string ns = element.Name.NamespaceName;
        if (!TextEquations.IsWordNamespace(ns) || element.Name.LocalName != root || element.DescendantsAndSelf().Any(node =>
            node.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && attribute.Name.NamespaceName.EndsWith("/relationships", StringComparison.Ordinal)) ||
            node.Name.LocalName is "object" or "altChunk" or "sectPr"))
            throw new InvalidDataException("内容控件原生标记包含无法保留的外部关系。");
        return element;
    }

    private static bool XmlText(string? text, int limit, bool optional = false)
    {
        if (text is null) return optional;
        if (text.Length > limit) return false;
        try { XmlConvert.VerifyXmlChars(text); return true; } catch (XmlException) { return false; }
    }

    internal static TextDocument WriteBinding(TextDocument before, TextDocument document, TextContentControl control)
    {
        if (control.Binding is not { } binding || control.Kind is TextControlKind.Picture or TextControlKind.RichText or TextControlKind.RepeatingSection or TextControlKind.Native)
            return document;
        int index = DocumentValidation.FindIndex(document.CustomXmlItems, item => item.Id == binding.StoreItemId);
        if (index < 0) return document;
        var item = document.CustomXmlItems[index];
        var old = Controls(before.Paragraphs, before.Tables).FirstOrDefault(candidate => candidate.Id == control.Id);
        if (old is not null && old.Binding == binding && !ValueChanged(old, control)) return document;
        if (!control.HasValue && old?.Binding != binding) return UpdateBoundValues(document, item.Id);
        var store = ReadXml(item.Xml, MaximumItemLength);
        string value = BindingValue(control);
        switch (Select(store, binding))
        {
            case XAttribute attribute: attribute.Value = value; break;
            case XElement { HasElements: false } element: element.Value = value; break;
            default: return document;
        }
        string xml = store.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
        if (xml.Length > MaximumItemLength) throw new InvalidDataException("自定义 XML 超出支持范围。");
        document = document with { CustomXmlItems = document.CustomXmlItems.SetItem(index, item with { Xml = xml }) };
        return UpdateBoundValues(document, item.Id, skip: control.Id);
    }

    internal static TextDocument UpdateBoundValues(TextDocument document, Guid itemId, Guid? skip = null)
    {
        var item = document.CustomXmlItems.FirstOrDefault(candidate => candidate.Id == itemId);
        if (item is null) return document;
        var store = ReadXml(item.Xml, MaximumItemLength);
        return document with
        {
            Paragraphs = document.Paragraphs.Select(UpdateParagraph).ToImmutableArray(),
            Tables = document.Tables.Select(table => table with
            {
                Rows = table.Rows.Select(row => row with
                {
                    Cells = row.Cells.Select(cell => cell with { Paragraphs = cell.Paragraphs.Select(UpdateParagraph).ToImmutableArray() }).ToImmutableArray()
                }).ToImmutableArray()
            }).ToImmutableArray()
        };

        TextParagraph UpdateParagraph(TextParagraph paragraph)
        {
            if (!paragraph.Runs.Any(run => run.ContentControl?.Binding?.StoreItemId == itemId)) return paragraph;
            var runs = paragraph.Runs.Select(Update).ToImmutableArray();
            return runs.SequenceEqual(paragraph.Runs) ? paragraph : paragraph with { Runs = runs };
        }

        TextRun Update(TextRun run)
        {
            if (run.ContentControl is not { Binding: { } binding } control || control.Id == skip || binding.StoreItemId != itemId) return run;
            string? value = Select(store, binding) switch { XAttribute attribute => attribute.Value, XElement { HasElements: false } node => node.Value, _ => null };
            if (value is null or { Length: > 8192 }) return run;
            var updated = control.Kind switch
            {
                TextControlKind.PlainText or TextControlKind.ComboBox => control with { Text = value },
                TextControlKind.DropDown when control.Choices.Any(choice => choice.Value == value) => control with { Text = value },
                TextControlKind.CheckBox when value is "0" or "1" or "true" or "false" => control with { Checked = value is "1" or "true" },
                TextControlKind.Date when DateOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) => control with { Date = date },
                _ => control
            };
            return run with { ContentControl = updated };
        }
    }

    private static string BindingValue(TextContentControl control) => control.Kind switch
    {
        TextControlKind.Date => control.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "",
        TextControlKind.CheckBox => control.Checked == true ? "true" : "false",
        _ => control.Text ?? ""
    };

    private static XObject? Select(XElement store, TextControlBinding binding)
    {
        try
        {
            var ns = new XmlNamespaceManager(new NameTable());
            if (binding.PrefixMappings is { Length: > 0 } mappings)
                foreach (var attribute in ReadXml("<prefixes " + mappings + " />", 4200).Attributes().Where(attribute => attribute.IsNamespaceDeclaration))
                    ns.AddNamespace(attribute.Name.LocalName == "xmlns" ? "" : attribute.Name.LocalName, attribute.Value);
            // XPath with an absolute location evaluates against the synthetic document root.
            if (store.Document is null) _ = new XDocument(store);
            var nodes = store.XPathEvaluate(binding.XPath, ns) as System.Collections.IEnumerable;
            return nodes?.Cast<object>().Take(2).ToArray() is [XObject single] ? single : null;
        }
        catch (Exception error) when (error is XPathException or XmlException or ArgumentException or InvalidDataException) { return null; }
    }
}
