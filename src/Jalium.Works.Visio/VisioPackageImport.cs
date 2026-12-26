using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;
using Jalium.Works.Engine;

namespace Jalium.Works.Visio;

/// <summary>Reads the published Visio 2011 XML vocabulary through the bounded OPC reader.</summary>
internal sealed partial class VisioPackageImport(CancellationToken token)
{
    internal const int MaximumBytes = 32 * 1024 * 1024;
    private const string Relations = "http://schemas.microsoft.com/visio/2010/relationships/";
    private const string MainType = "application/vnd.ms-visio.drawing.main+xml";
    private const string MacroType = "application/vnd.ms-visio.drawing.macroEnabled.main+xml";
    private static readonly XNamespace V = "http://schemas.microsoft.com/office/visio/2011/1/core";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private readonly List<DiagramImportIssue> issues = [];
    private readonly HashSet<string> parts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> pageNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, SourceMaster> masterIndex = [];
    private readonly List<DiagramMaster> library = [];
    private readonly HashSet<string> masterNames = new(StringComparer.OrdinalIgnoreCase);
    private int objects, retainedExpressions;
    private sealed record SourceMaster(DiagramMaster Template, XElement Source);

    internal DiagramMigration Read(byte[] input, DiagramImportFormat requested)
    {
        using var package = new OpenXmlFormat.PackageView(input, token);
        string root = Single(package, "", "document", true)!;
        var format = package.ContentTypeOf(root) switch
        {
            MainType => DiagramImportFormat.Vsdx,
            MacroType => DiagramImportFormat.Vsdm,
            _ => throw new InvalidDataException("文件不是受支持的 Visio 图示。")
        };
        ReadXml(package, root, "VisioDocument");
        if (requested != format) Warn("文件", "FORMAT", "原扩展名与图示类型不同，已按实际内容识别。");
        if (format == DiagramImportFormat.Vsdm || requested == DiagramImportFormat.Vsdm ||
            package.Parts.Any(name => name.EndsWith("vbaProject.bin", StringComparison.OrdinalIgnoreCase)) ||
            package.Related(root, "vbaProject") is not null)
            Warn("文件", "VBA", "宏和 VBA 不会运行或复制。请保留原文件。");
        if (package.HasExternalRelationships) Warn("文件", "EXTERNAL", "未访问或复制外部关系和超链接。");
        if (package.HasSignatures) Warn("文件", "SIGNATURE", "原文件签名不适用于新图示。");
        if (package.Parts.Any(name => name.Contains("/media/", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("/embeddings/", StringComparison.OrdinalIgnoreCase)))
            Warn("文件", "MEDIA", "图片和嵌入对象会使用占位形状，原数据留在源文件中。");
        Warn("文件", "STYLE", "使用本地基础形状近似呈现。主题、富文本、批注、绘图动作和自定义几何不会完整迁移。");
        library.AddRange(VisioSdk.Create("导入").Masters);
        if (Single(package, root, "masters", false) is { } mastersPath) ReadMasters(package, mastersPath);
        string pagesPath = Single(package, root, "pages", true)!;
        var pages = ReadXml(package, pagesPath, "Pages").Elements(V + "Page").Take(129).ToArray();
        if (pages.Length is 0 or > 128) throw new InvalidDataException("页数无效。");
        var drafts = ImmutableArray.CreateBuilder<DiagramPage>();
        var pageIds = new HashSet<int>();
        foreach (var definition in pages)
        {
            token.ThrowIfCancellationRequested();
            if (!pageIds.Add(Id(definition))) throw new InvalidDataException("页面标识重复。");
            string part = Related(package, pagesPath, "page", definition);
            var content = ReadXml(package, part, "PageContents");
            drafts.Add(ReadPage(definition, content));
        }
        if (retainedExpressions > 0) Warn("文件", "FORMULAS",
            $"已保留 {retainedExpressions} 条形状公式原文和缓存，不会按本地语法执行。母形状及页面公式只读取已保存的值。");
        var document = new DiagramDocument(Guid.NewGuid(), "导入的图示", [.. library], drafts.ToImmutable());
        VisioSdk.Validate(document, token);
        _ = VisioSdk.Serialize(document, token);
        return new(format, document, issues);
    }

    private void ReadMasters(OpenXmlFormat.PackageView package, string part)
    {
        var list = ReadXml(package, part, "Masters");
        foreach (var item in list.Elements(V + "Master"))
        {
            token.ThrowIfCancellationRequested();
            int number = Id(item);
            if (library.Count >= 512 || masterIndex.ContainsKey(number)) throw new InvalidDataException("母形状数量或编号无效。");
            var content = ReadXml(package, Related(package, part, "master", item), "MasterContents");
            string name = Unique(NameOf(item), $"母形状 {number}", masterNames);
            var shapes = content.Element(V + "Shapes")?.Elements(V + "Shape").Take(2).ToArray() ?? [];
            if (shapes.Length != 1 || shapes[0].Element(V + "Shapes") is not null)
                Warn(name, "MASTER_GROUP", "多部件母形状按边界框近似处理。");
            var shape = shapes.FirstOrDefault() ?? new XElement(V + "Shape");
            var basis = Infer((string?)item.Attribute("NameU") ?? name, shape);
            var master = basis with
            {
                Id = Guid.NewGuid(), Name = name, Stencil = "导入模具",
                Width = Math.Clamp(Number(shape, "Width", basis.Width / 72) * 72, 12, 14400),
                Height = Math.Clamp(Number(shape, "Height", basis.Height / 72) * 72, 12, 14400),
                Fill = Color(shape, "FillForegnd") ?? basis.Fill, Stroke = Color(shape, "LineColor") ?? basis.Stroke
            };
            masterIndex.Add(number, new(master, shape));
            library.Add(master);
        }
    }

    private DiagramMaster Infer(string? name, XElement shape)
    {
        string hint = (name ?? "").ToLowerInvariant();
        DiagramSymbol type = hint switch
        {
            _ when Has("decision", "判断", "判定", "diamond") => DiagramSymbol.Decision,
            _ when Has("terminator", "start/end", "开始", "结束") => DiagramSymbol.Terminator,
            _ when Has("document", "文档") => DiagramSymbol.Document,
            _ when Has("database", "数据库", "数据存储", "cylinder") => DiagramSymbol.Database,
            _ when Has("input/output", "输入输出", "parallelogram") => DiagramSymbol.Data,
            _ when Has("process", "流程", "处理") => DiagramSymbol.Process,
            _ when Has("server", "服务器") => DiagramSymbol.Server,
            _ when Has("ellipse", "circle", "椭圆") || shape.Elements(V + "Section").Any(section =>
                (string?)section.Attribute("N") == "Geometry" && section.Elements(V + "Row").Any(row => (string?)row.Attribute("T") == "Ellipse"))
                => DiagramSymbol.Ellipse,
            _ => DiagramSymbol.Rectangle
        };
        return library.First(master => master.Symbol == type);
        bool Has(params string[] words) => words.Any(x => hint.Contains(x, StringComparison.Ordinal));
    }

    private XElement ReadXml(OpenXmlFormat.PackageView package, string part, string root)
    {
        if (!parts.Add(part)) throw new InvalidDataException("Visio 部件重复使用。");
        var node = package.Xml(part);
        return node.Name == V + root ? node : throw new InvalidDataException("Visio 部件类型不符。");
    }

    private static string? Single(OpenXmlFormat.PackageView package, string owner, string type, bool required)
    {
        var targets = package.RelatedParts(owner, Relations + type).Take(2).ToArray();
        if (targets.Length == 0 && !required) return null;
        return targets.Length == 1 ? targets[0] : throw new InvalidDataException("Visio 部件关系缺失或存在歧义。");
    }

    private static string Related(OpenXmlFormat.PackageView package, string owner, string type, XElement definition)
    {
        string id = (string?)definition.Element(V + "Rel")?.Attribute(R + "id") ?? "";
        if (id.Length == 0) throw new InvalidDataException("缺少部件关系标识。");
        return package.Related(owner, Relations + type, id) ?? throw new InvalidDataException("找不到内部图示部件。");
    }

    private static int Id(XElement value, string key = "ID") =>
        int.TryParse((string?)value.Attribute(key), NumberStyles.None, Invariant, out int result) && result < int.MaxValue
            ? result : throw new InvalidDataException("图示标识无效。");

    private static string? NameOf(XElement element) => (string?)element.Attribute("Name") ?? (string?)element.Attribute("NameU");

    private static string Unique(string? raw, string fallback, HashSet<string> names)
    {
        var baseName = raw?.Trim();
        if (string.IsNullOrEmpty(baseName) || baseName.Length > 112 || baseName.Any(char.IsControl)) baseName = fallback;
        string name = baseName;
        for (int i = 2; !names.Add(name); i++) name = $"{baseName} {i}";
        return name;
    }

    private static XElement? Cell(XElement? parent, string name) =>
        parent?.Elements(V + "Cell").FirstOrDefault(x => (string?)x.Attribute("N") == name);
    private static string? Value(XElement? parent, string name) => (string?)Cell(parent, name)?.Attribute("V");
    private static double Number(XElement? parent, string name, double fallback)
    {
        string? raw = Value(parent, name);
        if (raw is null or "Inh" or "Themed") return fallback;
        return double.TryParse(raw, NumberStyles.Float, Invariant, out double value) && double.IsFinite(value)
            ? value : throw new InvalidDataException("图示数值无效。");
    }
    private static string? Color(XElement? parent, string name) => Value(parent, name) is { Length: 7 } color &&
        color[0] == '#' && color.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0 ? color.ToUpperInvariant() : null;

    private void Warn(string location, string code, string message)
    {
        if (issues.Count < 1000) issues.Add(new(DiagramImportSeverity.Loss, location, code, message));
        else if (issues.Count == 1000) issues.Add(new(DiagramImportSeverity.Loss, "文件", "LIMIT", "仅列出前 1000 项兼容性提示。"));
    }
}
