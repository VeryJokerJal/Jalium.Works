using System.Collections.Immutable;
using System.Text.Json.Serialization;
using System.Xml;

namespace Jalium.Works.Engine;

/// <summary>Source identity and provenance only. Contains no credentials, endpoints, or callbacks.</summary>
public sealed record WorksheetValueSource(string Provider, string EntityId, string Version,
    DateTimeOffset? CapturedAt = null, int? ServiceId = null, string? Culture = null)
{
    public bool MatchesIdentity(WorksheetValueSource other) =>
        Provider == other.Provider && EntityId == other.EntityId && ServiceId == other.ServiceId && Culture == other.Culture;
}

/// <summary>A cached scalar. Neither a text field nor a display name is executable formula input.</summary>
public sealed record WorksheetValueField(string Name, FormulaValue Value);

/// <summary>A local card, linked entity snapshot, or embedded image. All content travels with the cell.</summary>
public sealed record WorksheetRichValue(string DisplayName, string TypeName,
    ImmutableArray<WorksheetValueField> Fields, WorksheetValueSource? Source = null,
    RasterAsset? Picture = null, string? AlternateText = null)
{
    public const int MaximumFields = 128;
    public const string ImageType = "_localImage";

    [JsonIgnore] public bool IsImage => TypeName == ImageType;

    public static WorksheetRichValue Image(RasterAsset picture, string alternateText) =>
        new(alternateText, ImageType, [], Picture: picture ?? throw new ArgumentNullException(nameof(picture)), AlternateText: alternateText);

    /// <summary>Fit the embedded picture within the cell using the same aspect ratio in the grid and on fixed pages.</summary>
    public (double Width, double Height) FitPicture(double width, double height)
    {
        if (Picture is null || !double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0) return default;
        double scale = Math.Min(width / Picture.PixelWidth, height / Picture.PixelHeight);
        return (Picture.PixelWidth * scale, Picture.PixelHeight * scale);
    }

    public WorksheetValueField? FindField(string name) => Fields.FirstOrDefault(field =>
        string.Equals(field.Name, name, StringComparison.OrdinalIgnoreCase));

    public bool Equals(WorksheetRichValue? other) => ReferenceEquals(this, other) ||
        other is not null && DisplayName == other.DisplayName && TypeName == other.TypeName &&
        Source == other.Source && Picture?.Id == other.Picture?.Id && AlternateText == other.AlternateText &&
        Fields.AsSpan().SequenceEqual(other.Fields.AsSpan());

    public override int GetHashCode() => HashCode.Combine(DisplayName, TypeName, Source, Picture?.Id, AlternateText);

    public void Validate()
    {
        Label(DisplayName, 32767);
        Label(TypeName, 255);
        if (Fields.IsDefault || Fields.Length > MaximumFields || IsImage &&
            (Picture is null || !Fields.IsEmpty || Source is not null || AlternateText != DisplayName) ||
            !IsImage && (TypeName[0] == '_' || Fields.IsEmpty && Source is null) ||
            Picture is null && AlternateText is not null)
            throw new InvalidDataException("单元格数据类型、图像或字段数量不合法。");
        if (Source is { } source)
        {
            Label(source.Provider, 512);
            Label(source.EntityId, 2048);
            Label(source.Version, 512);
            if (source.Culture is { } culture) Label(culture, 128);
            if (source.ServiceId is < 0 || source.ServiceId is not null && source.Culture is null)
                throw new InvalidDataException("链接实体缺少有效的服务编号或区域。");
        }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in Fields)
        {
            if (field is null) throw new InvalidDataException("数据卡片包含空字段。");
            Label(field.Name, 255);
            if (field.Name[0] is '_' or '%' || !names.Add(field.Name))
                throw new InvalidDataException("数据字段名称重复或使用了保留前缀。");
            var value = field.Value;
            bool valid = value.Kind switch
            {
                FormulaValueKind.Text => value.Text is { Length: <= 32767 } text && ValidXml(text) && value.Number == 0,
                FormulaValueKind.Boolean => value.Text is null && value.Number is 0 or 1,
                FormulaValueKind.Number => value.Text is null && double.IsFinite(value.Number),
                _ => false
            };
            if (!valid) throw new InvalidDataException("数据字段必须是文本、有限数值或逻辑值。");
        }
        if (AlternateText is { } alt) Label(alt, 32767);
        Picture?.Validate();

        static void Label(string text, int length)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > length || text.Any(char.IsControl) || !ValidXml(text))
                throw new InvalidDataException("数据卡片的名称、来源或替代文本无效。");
        }
    }

    private static bool ValidXml(string text)
    {
        try { XmlConvert.VerifyXmlChars(text); return true; }
        catch (XmlException) { return false; }
    }
}

internal sealed class WorksheetRichValueBudget
{
    internal const int MaximumCells = 10000;
    private int _cells, _fields;
    private long _bytes, _characters;

    internal void Include(WorksheetRichValue value)
    {
        _characters += value.DisplayName.Length + value.TypeName.Length + (value.AlternateText?.Length ?? 0);
        if (value.Source is { } source)
            _characters += source.Provider.Length + source.EntityId.Length + source.Version.Length + (source.Culture?.Length ?? 0);
        foreach (var field in value.Fields) _characters += field.Name.Length + (field.Value.Text?.Length ?? 0);
        _bytes += value.Picture?.Bytes.Length ?? 0;
        _fields += value.Fields.Length;
        if (++_cells > MaximumCells || _fields > 200000 || _characters > 8L << 20 || _bytes > 32L << 20)
            throw new InvalidDataException("丰富数据单元格的数量、字段、文字或嵌入图片超过工作簿预算。");
    }

    internal static void Check(ImmutableArray<Worksheet> sheets)
    {
        var budget = new WorksheetRichValueBudget();
        foreach (var sheet in sheets)
            foreach (var cell in sheet.Cells.Values)
                if (cell.RichValue is { } value) budget.Include(value);
    }
}

internal static class WorksheetRichValueExport
{
    internal static bool UsesField(Cell cell) => cell.IsFormula && cell.Input.Contains("FIELDVALUE", StringComparison.OrdinalIgnoreCase)
        && WorkbookReferences.FunctionNames(cell.Input).Contains("FIELDVALUE", StringComparer.OrdinalIgnoreCase);

    internal static void ReportMaterialization(WorkbookDocument book, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        foreach (var sheet in book.Sheets)
        {
            int cards = 0, fields = 0, images = 0;
            foreach (var cell in sheet.Cells.Values)
            {
                if (cell.RichValue is { IsImage: false }) cards++;
                if (cell.RichValue?.Picture is not null) images++;
                if (UsesField(cell)) fields++;
            }
            if (cards > 0) notices.Add(new("XLS-RICHVALUE-ENTITY", sheet.Name, CompatibilityImpact.PotentialLoss,
                $"{cards} 个数据卡片只保留显示名称，字段、类型、来源和版本不会写入。"));
            if (fields > 0) notices.Add(new("XLS-RICHVALUE-FIELDS", sheet.Name, CompatibilityImpact.PotentialLoss,
                $"{fields} 个字段公式只保留当前计算结果，不能再随数据卡片更新。"));
            if (images > 0) notices.Add(new("XLS-RICHVALUE-IMAGE", sheet.Name, CompatibilityImpact.PotentialLoss,
                $"{images} 个数据图片不会写入。图像单元格改用替代文本。"));
        }
    }

}
