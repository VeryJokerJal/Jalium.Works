using System.Collections.Immutable;
using Jalium.Works.Engine;
using PdfModel = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Output;

/// <summary>Insets in points against the source crop box before rotation.</summary>
public sealed record PdfCrop(double Left, double Top, double Right, double Bottom);

/// <summary>A selected source page, with a zero-based source index and a one-based page number.</summary>
public sealed record PdfPagePlacement(int SourceIndex, int PageNumber, int ClockwiseTurns = 0, PdfCrop? Crop = null);

public sealed record PdfPageComposition(PdfModel Document, int PageCount, SavePreview Compatibility);

public static partial class PdfPageComposer
{
    public const int MaximumPages = 500;
    public const int MaximumSources = 8;
    public const int MaximumBytes = 96 * 1024 * 1024;

    internal static NotSupportedException SignedComposition() =>
        new("带签名或认证权限的 PDF 无法整理。请保留签名原件。");

    internal static NotSupportedException ProtectedComposition() =>
        new("受保护的 PDF 无法整理。请使用具有相应权限的文档。");

    internal static void AddCompositionNotices(ImmutableArray<CompatibilityNotice>.Builder notices, int sourceIndex,
        Func<string, bool> catalog, bool pageAnnotations, bool complete, bool reordered,
        bool discardedArticles = false, bool discardedFiles = false, bool discardedActions = false,
        bool discardedDocumentStructure = false, bool discardedValidationData = false, bool discardedSeparations = false,
        bool discardedObjectStreamCollections = false, bool discardedHybridAttachments = false)
    {
        string location = $"源文件 {sourceIndex + 1}";
        if (discardedObjectStreamCollections)
            Loss("PDF-OBJECT-STREAM-COLLECTIONS", "整理会展开压缩对象，原有对象流集合链接将被移除。");
        if (complete)
        {
            if (reordered && catalog("PageLabels"))
                Loss("PDF-PAGE-LABELS", "自定义页标签可能仍按原页序显示。");
            if (reordered && catalog("StructTreeRoot"))
                Loss("PDF-STRUCTURE-ORDER", "文档的带标签阅读顺序可能仍按原页序读取。");
            return;
        }
        bool actionLoss = catalog("OpenAction") || discardedActions;
        bool collectionLoss = catalog("Collection");
        if (catalog("Outlines") || catalog("Dests") || catalog("Names") || collectionLoss || actionLoss || discardedArticles || discardedFiles)
        {
            string message = "合并或提取会移除文档级书签、命名目的地和附件索引";
            if (discardedArticles || discardedFiles) message += "、文章线索和关联文件";
            if (actionLoss) message += "、文档或页面动作";
            if (collectionLoss) message += "、附件组合布局";
            Loss("PDF-NAVIGATION", message + "。");
        }
        if (catalog("AcroForm") || pageAnnotations)
            Loss("PDF-ANNOTATIONS", "合并或提取会移除表单字段、批注和页面链接。");
        if (catalog("StructTreeRoot") || catalog("OCProperties") || catalog("OutputIntents") || catalog("PageLabels") ||
            discardedDocumentStructure || discardedSeparations)
        {
            string message = discardedDocumentStructure
                ? "合并或提取可能改变标签结构、图层、颜色配置、页标签、打印分部或源文档附带信息。"
                : "合并或提取可能改变标签结构、图层、颜色配置或页标签。";
            if (discardedSeparations) message += "输出会移除印前分色组和印版色料标识。";
            Loss("PDF-STRUCTURE", message);
        }
        if (discardedValidationData)
            Loss("PDF-VALIDATION-DATA", "合并或提取会移除源文件的签名验证资料。");
        if (discardedHybridAttachments)
            Loss("PDF-EDITABLE-SOURCE", "合并或提取会移除混合 PDF 中嵌入的可编辑 OpenDocument 源文件。");
        if (catalog("Metadata"))
            notices.Add(new("PDF-XMP", location, CompatibilityImpact.Limited, "输出会生成文档元数据，扩展 XMP 字段可能丢失。"));

        void Loss(string code, string message) => notices.Add(new(code, location, CompatibilityImpact.PotentialLoss, message));
    }

    internal static NativePdfBox ApplyCrop(NativePdfBox old, PdfCrop crop)
    {
        double left = old.Left + crop.Left, bottom = old.Bottom + crop.Bottom;
        double right = old.Right - crop.Right, top = old.Top - crop.Top;
        if (new[] { crop.Left, crop.Top, crop.Right, crop.Bottom }.Any(value => !double.IsFinite(value) || value < 0) ||
            right - left < 1 || top - bottom < 1)
            throw new ArgumentException("裁剪边距必须为非负数字，并至少保留 1 × 1 点。", nameof(crop));
        return new(left, bottom, right, top);
    }
}
