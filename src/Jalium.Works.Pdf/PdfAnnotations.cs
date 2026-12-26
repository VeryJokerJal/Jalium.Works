using System.Collections.Immutable;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using ModelPdf = Jalium.Works.Engine.PdfDocument;
using PdfFile = PdfSharp.Pdf.PdfDocument;

namespace Jalium.Works.Pdf;

public enum PdfAnnotationKind { Note, Highlight, Underline, Ink, Stamp }

/// <summary>Coordinates increase from the upper left of the rotated, visible page. One unit is a full page axis.</summary>
public readonly record struct PdfAnnotationPoint(double X, double Y);
public readonly record struct PdfAnnotationBox(double Left, double Top, double Right, double Bottom);

/// <summary>The annotation's position in the selected PDF revision. Read again after writing an edit.</summary>
public readonly record struct PdfAnnotationAddress(int PageNumber, int Index);

public sealed record PdfAnnotationDraft(PdfAnnotationKind Kind, PdfAnnotationBox Bounds, string Contents = "", string Author = "",
    ImmutableArray<PdfAnnotationPoint> Stroke = default);

public sealed record PdfAnnotation(PdfAnnotationAddress Address, PdfAnnotationKind Kind, PdfAnnotationBox Bounds,
    string Contents, string Author, PdfAnnotationAddress? ReplyTo, bool CanEdit)
{
    public DateTimeOffset? CreatedAt { get; init; }
    public bool IsVisible { get; init; } = true;
    public bool CanReply { get; init; }
    internal bool ContentsTruncated { get; init; }
}

public sealed record PdfPageAnnotations(int PageNumber, bool CanEdit, ImmutableArray<PdfAnnotation> Annotations);

public abstract record PdfAnnotationEdit
{
    private PdfAnnotationEdit() { }

    public sealed record Add(int PageNumber, PdfAnnotationDraft Draft) : PdfAnnotationEdit;
    public sealed record Reply(PdfAnnotationAddress To, string Contents, string Author = "") : PdfAnnotationEdit;
    public sealed record Update(PdfAnnotationAddress Address, string Contents, string Author) : PdfAnnotationEdit;
    public sealed record Remove(PdfAnnotationAddress Address) : PdfAnnotationEdit;
}

internal static partial class PdfAnnotationFile
{
    private const int MaximumPageAnnotations = 4096;
    private const int MaximumStrokePoints = 4096;
    private const int MaximumContents = 16_384;
    private const int MaximumAuthor = 256;
    private const int ReadOnly = 64, Locked = 128, LockedContents = 512, Invisible = 1, Hidden = 2, NoView = 32, Print = 4;

    internal static Task<PdfPageAnnotations> ReadAsync(ModelPdf source, int pageNumber, CancellationToken token) =>
        Task.Run(() =>
        {
            using var input = PdfEditableFile.Input(source);
            using var file = PdfEditableFile.Open(input, PdfDocumentOpenMode.Import);
            var page = Page(file, pageNumber);
            bool canEdit = !PdfEditableFile.ContainsSignatures(file, token);
            return ReadPage(page, pageNumber, canEdit, token);
        }, token);

    // Keep the import open for the whole scan. Disposing the iterator also closes the file on early budget exits.
    internal static IEnumerable<(PdfPageAnnotations Page, int PageCount)> SearchPages(ModelPdf source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input = PdfEditableFile.Input(source);
        using var file = PdfEditableFile.Open(input, PdfDocumentOpenMode.Import);
        int count = file.PageCount;
        if (count < 1) throw new InvalidDataException("PDF 缺少可读取的页面。");
        for (int number = 1; number <= Math.Min(count, PdfTextIndex.MaximumPages); number++)
        {
            token.ThrowIfCancellationRequested();
            yield return (ReadPage(Page(file, number), number, false, token), count);
        }
    }

    private static PdfPageAnnotations ReadPage(PdfPage page, int pageNumber, bool canEdit, CancellationToken token)
    {
        var annotations = PageAnnotations(page);
        if (annotations is null) return new PdfPageAnnotations(pageNumber, canEdit, []);
        var geometry = new PdfAnnotationGeometry(page);
        var seen = new Dictionary<PdfDictionary, int>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < annotations.Elements.Count; i++)
            if (Direct(annotations.Elements[i]) is PdfDictionary dictionary && Kind(dictionary).HasValue)
                seen.TryAdd(dictionary, i);
        var result = ImmutableArray.CreateBuilder<PdfAnnotation>(seen.Count);
        foreach (var (dictionary, index) in seen.OrderBy(pair => pair.Value))
        {
            token.ThrowIfCancellationRequested();
            if (ReadBox(dictionary) is not { } rect) continue;
            var bounds = geometry.FromPdf(rect);
            PdfAnnotationAddress? reply = Direct(dictionary.Elements["/IRT"]) is PdfDictionary parent &&
                seen.TryGetValue(parent, out int parentIndex) && parentIndex != index
                ? new(pageNumber, parentIndex) : null;
            result.Add(new(new(pageNumber, index), Kind(dictionary)!.Value, bounds, ReadString(dictionary, "/Contents", MaximumContents),
                ReadString(dictionary, "/T", MaximumAuthor), reply, canEdit && IsWritable(dictionary))
            {
                CreatedAt = ReadCreationDate(dictionary),
                ContentsTruncated = Direct(dictionary.Elements["/Contents"]) is PdfString { Value.Length: > MaximumContents },
                IsVisible = (AnnotationFlags(dictionary) & (Hidden | NoView | Invisible)) == 0 &&
                    (!dictionary.Elements.ContainsKey("/IRT") || reply.HasValue),
                CanReply = canEdit && IsWritable(dictionary) && dictionary.Reference is not null
            });
        }
        return new PdfPageAnnotations(pageNumber, canEdit, result.ToImmutable());
    }

    internal static Task<ModelPdf> EditAsync(ModelPdf source, PdfAnnotationEdit edit, CancellationToken token) =>
        Task.Run(() =>
        {
            ArgumentNullException.ThrowIfNull(edit);
            using var input = PdfEditableFile.Input(source);
            using var file = PdfEditableFile.Open(input, PdfDocumentOpenMode.Modify);
            if (PdfEditableFile.ContainsSignatures(file, token))
                throw new NotSupportedException("此 PDF 含有签名或认证权限，无法重写批注。");
            switch (edit)
            {
                case PdfAnnotationEdit.Add add:
                    Add(file, Page(file, add.PageNumber), add.Draft, null);
                    break;
                case PdfAnnotationEdit.Reply reply:
                {
                    var (annotation, page, _) = Find(file, reply.To);
                    if (annotation.Reference is not { } parent || ReadBox(annotation) is not { } parentBox)
                        throw new NotSupportedException("此批注无法承载回复。");
                    var bounds = new PdfAnnotationGeometry(page).FromPdf(parentBox);
                    double x = Math.Clamp(bounds.Right - .012, 0, .968);
                    double y = Math.Clamp(bounds.Top + .008, 0, .974);
                    Add(file, page, new(PdfAnnotationKind.Note, new(x, y, x + .032, y + .026), reply.Contents, reply.Author), parent);
                    break;
                }
                case PdfAnnotationEdit.Update update:
                    SetText(Find(file, update.Address).Annotation, update.Contents, update.Author);
                    break;
                case PdfAnnotationEdit.Remove remove:
                {
                    var (annotation, _, annotations) = Find(file, remove.Address);
                    if (annotations.Elements.Any(child => Direct(child) is PdfDictionary dictionary &&
                        ReferenceEquals(Direct(dictionary.Elements["/IRT"]), annotation)))
                        throw new InvalidOperationException("此批注含有回复，请先移除回复。");
                    var popup = Direct(annotation.Elements["/Popup"]);
                    annotations.Elements.RemoveAt(remove.Address.Index);
                    if (popup is PdfDictionary && Enumerable.Range(0, annotations.Elements.Count)
                        .FirstOrDefault(i => ReferenceEquals(Direct(annotations.Elements[i]), popup), -1) is >= 0 and var popupIndex)
                        annotations.Elements.RemoveAt(popupIndex);
                    break;
                }
            }
            file.Version = Math.Max(file.Version, 17);
            return PdfEditableFile.SaveCopy(file, token);
        }, token);

    private static PdfPage Page(PdfFile file, int number) => number >= 1 && number <= file.PageCount
        ? file.Pages[number - 1] : throw new ArgumentOutOfRangeException(nameof(number), "页码超出 PDF 范围。");

    private static PdfArray? PageAnnotations(PdfPage page)
    {
        if (!page.Elements.ContainsKey("/Annots")) return null;
        return Direct(page.Elements["/Annots"]) is PdfArray array && array.Elements.Count <= MaximumPageAnnotations
            ? array : throw new InvalidDataException("页面批注列表格式无效或超出预算。");
    }

    private static (PdfDictionary Annotation, PdfPage Page, PdfArray Annotations) Find(PdfFile file, PdfAnnotationAddress address)
    {
        var page = Page(file, address.PageNumber);
        var annotations = PageAnnotations(page);
        if (annotations is null || address.Index < 0 || address.Index >= annotations.Elements.Count ||
            Direct(annotations.Elements[address.Index]) is not PdfDictionary annotation || Kind(annotation) is null ||
            ReadBox(annotation) is null)
            throw new ArgumentException("未找到可编辑的批注，请重新读取当前 PDF 副本。", nameof(address));
        if (!IsWritable(annotation)) throw new InvalidOperationException("此批注已被锁定或隐藏。");
        return (annotation, page, annotations);
    }

    private static PdfAnnotationKind? Kind(PdfDictionary annotation) => Direct(annotation.Elements["/Subtype"]) switch
    {
        PdfName { Value: "/Text" } => PdfAnnotationKind.Note,
        PdfName { Value: "/Highlight" } => PdfAnnotationKind.Highlight,
        PdfName { Value: "/Underline" } => PdfAnnotationKind.Underline,
        PdfName { Value: "/Ink" } => PdfAnnotationKind.Ink,
        PdfName { Value: "/Stamp" } => PdfAnnotationKind.Stamp,
        _ => null
    };

    private static int AnnotationFlags(PdfDictionary annotation) =>
        Direct(annotation.Elements["/F"]) is PdfInteger flags ? flags.Value : 0;

    private static bool IsWritable(PdfDictionary annotation) =>
        (AnnotationFlags(annotation) & (ReadOnly | Locked | LockedContents | Hidden | NoView)) == 0;

    private static DateTimeOffset? ReadCreationDate(PdfDictionary annotation)
    {
        var date = annotation.Elements.GetDateTime("/CreationDate", DateTime.MinValue);
        return date == DateTime.MinValue ? null : new DateTimeOffset(date);
    }

    private static void Add(PdfFile file, PdfPage page, PdfAnnotationDraft draft, PdfReference? parent)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (!Enum.IsDefined(draft.Kind)) throw new ArgumentOutOfRangeException(nameof(draft));
        var geometry = new PdfAnnotationGeometry(page);
        var annotations = PageAnnotations(page);
        if (annotations is null)
        {
            annotations = new PdfArray(file);
            page.Elements.SetValue("/Annots", annotations);
        }
        if (annotations.Elements.Count >= MaximumPageAnnotations)
            throw new InvalidDataException("此页批注已达到数量上限。");
        var rectangle = geometry.ToPdf(draft.Bounds);
        var annotation = new PdfDictionary(file);
        var elements = annotation.Elements;
        elements.SetName("/Type", "/Annot");
        elements.SetRectangle("/Rect", rectangle);
        elements.SetInteger("/F", Print);
        elements.SetString("/NM", Guid.NewGuid().ToString("N"));
        elements.SetDateTime("/CreationDate", DateTime.UtcNow);
        if (page.Reference is { } pageReference) elements.SetValue("/P", pageReference);
        SetText(annotation, draft.Contents, draft.Author);

        if (parent is not null)
        {
            elements.SetValue("/IRT", parent);
            elements.SetName("/RT", "/R");
        }
        PdfAnnotationAppearance.Apply(file, annotation, draft, geometry, rectangle, MaximumStrokePoints);
        file.Internals.AddObject(annotation);
        annotations.Elements.Add(annotation.Reference!);
    }

    private static void SetText(PdfDictionary annotation, string contents, string author)
    {
        ArgumentNullException.ThrowIfNull(contents);
        ArgumentNullException.ThrowIfNull(author);
        if (contents.Length > MaximumContents || author.Length > MaximumAuthor)
            throw new ArgumentException("批注正文或作者名称超过长度上限。");
        annotation.Elements.SetValue("/Contents", new PdfString(contents, PdfStringEncoding.Unicode));
        annotation.Elements.SetValue("/T", new PdfString(author, PdfStringEncoding.Unicode));
        annotation.Elements.SetDateTime("/M", DateTime.UtcNow);
        annotation.Elements.Remove("/RC");
    }

    internal static PdfRectangle? ReadBox(PdfDictionary annotation)
    {
        if (Direct(annotation.Elements["/Rect"]) is not PdfArray rectangle || rectangle.Elements.Count != 4) return null;
        var values = rectangle.Elements.Select(item => Direct(item) switch
        {
            PdfInteger integer => integer.Value,
            PdfIntegerObject integer => integer.Value,
            PdfLongInteger integer => integer.Value,
            PdfReal real => real.Value,
            PdfRealObject real => real.Value,
            _ => double.NaN
        }).ToArray();
        if (values.Any(value => !double.IsFinite(value))) return null;
        return new PdfRectangle(new XPoint(Math.Min(values[0], values[2]), Math.Min(values[1], values[3])),
            new XPoint(Math.Max(values[0], values[2]), Math.Max(values[1], values[3])));
    }

    private static string ReadString(PdfDictionary dictionary, string key, int limit) =>
        Direct(dictionary.Elements[key]) is PdfString text ? text.Value[..RemoteSearchText.PrefixLength(text.Value, limit)] : "";

    private static PdfItem? Direct(PdfItem? item) => item is PdfReference reference ? reference.Value : item;
}

internal sealed class PdfAnnotationGeometry(PdfPage page)
{
    private readonly PdfRectangle _crop = page.EffectiveCropBoxReadOnly;
    private readonly int _rotation = (page.Rotate % 360 + 360) % 360;
    internal PdfAnnotationPageTransform Transform => new(new(_crop.X1, _crop.Y1, _crop.X2, _crop.Y2), _rotation);

    internal PdfAnnotationBox FromPdf(PdfRectangle rectangle)
    {
        var transform = Transform;
        PdfAnnotationPoint a = transform.FromPdf(rectangle.X1, rectangle.Y1), b = transform.FromPdf(rectangle.X2, rectangle.Y2);
        return new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
    }

    internal PdfRectangle ToPdf(PdfAnnotationBox bounds)
    {
        var a = ToPdf(new PdfAnnotationPoint(bounds.Left, bounds.Top));
        var b = ToPdf(new PdfAnnotationPoint(bounds.Right, bounds.Bottom));
        if (bounds.Left >= bounds.Right || bounds.Top >= bounds.Bottom ||
            Math.Abs(a.X - b.X) < .25 || Math.Abs(a.Y - b.Y) < .25)
            throw new ArgumentException("请选择一个位于页面内的批注区域。");
        return new PdfRectangle(new XPoint(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y)), new XPoint(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)));
    }

    internal XPoint ToPdf(PdfAnnotationPoint point)
    {
        var mapped = Transform.ToPdf(point);
        return new(mapped.X, mapped.Y);
    }
}

internal readonly record struct PdfAnnotationPageTransform(NativePdfBox Crop, int Rotation)
{
    private double Width => Crop.Right - Crop.Left;
    private double Height => Crop.Top - Crop.Bottom;

    internal PdfAnnotationPoint ToPdf(PdfAnnotationPoint point)
    {
        CheckPage();
        if (!Unit(point.X) || !Unit(point.Y)) throw new ArgumentOutOfRangeException(nameof(point), "批注坐标超出可见页面。");
        (double x, double y) = Rotation switch
        {
            90 => (point.Y, 1 - point.X),
            180 => (1 - point.X, 1 - point.Y),
            270 => (1 - point.Y, point.X),
            _ => (point.X, point.Y)
        };
        return new(Crop.Left + Width * x, Crop.Top - Height * y);
    }

    internal PdfAnnotationPoint FromPdf(double x, double y)
    {
        CheckPage();
        double u = Math.Clamp((x - Crop.Left) / Width, 0, 1);
        double v = Math.Clamp((Crop.Top - y) / Height, 0, 1);
        return Rotation switch
        {
            90 => new(1 - v, u),
            180 => new(1 - u, 1 - v),
            270 => new(v, 1 - u),
            _ => new(u, v)
        };
    }

    private static bool Unit(double value) => double.IsFinite(value) && value >= 0 && value <= 1;

    private void CheckPage()
    {
        if (Rotation % 90 != 0 || !double.IsFinite(Crop.Left + Crop.Bottom + Crop.Right + Crop.Top) ||
            Width <= 0 || Height <= 0 || Width > 1e6 || Height > 1e6)
            throw new InvalidDataException("此页面旋转或裁剪框无效。");
    }
}
