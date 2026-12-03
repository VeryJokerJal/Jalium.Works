using System.Collections.Immutable;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using ModelPdf = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Pdf;

internal static partial class PdfAnnotationFile
{
    private const int MaximumPreviewMarks = 1024;
    private const int MaximumPreviewStrokePoints = 32_768;

    // Regenerate appearances from bounded coordinates. Original annotation dictionaries, actions and text never enter a preview.
    internal static Task<ModelPdf> BuildReviewPreviewAsync(ModelPdf source, ModelPdf sanitized, CancellationToken token) =>
        Task.Run(() =>
        {
            using var sourceInput = PdfEditableFile.Input(source);
            using var sourceFile = PdfEditableFile.Open(sourceInput, PdfDocumentOpenMode.Import);
            using var previewInput = PdfEditableFile.Input(sanitized);
            using var preview = PdfEditableFile.Open(previewInput, PdfDocumentOpenMode.Modify);
            if (sourceFile.PageCount != preview.PageCount) return sanitized;

            int marks = 0, points = 0;
            for (int index = 0; index < sourceFile.PageCount && marks < MaximumPreviewMarks; index++)
            {
                token.ThrowIfCancellationRequested();
                var page = sourceFile.Pages[index];
                if (PageAnnotations(page) is not { } annotations) continue;
                var geometry = new PdfAnnotationGeometry(page);
                var visited = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
                foreach (var entry in annotations.Elements)
                {
                    token.ThrowIfCancellationRequested();
                    if (marks >= MaximumPreviewMarks) break;
                    if (Direct(entry) is not PdfDictionary annotation || !visited.Add(annotation) ||
                        annotation.Elements.ContainsKey("/IRT") || Kind(annotation) is not { } kind ||
                        (AnnotationFlags(annotation) & (Hidden | NoView | Invisible)) != 0 ||
                        ReadBox(annotation) is not { } rectangle)
                        continue;
                    var box = geometry.FromPdf(rectangle);
                    if (box.Right <= box.Left || box.Bottom <= box.Top) continue;
                    if (kind != PdfAnnotationKind.Ink)
                    {
                        AddMark(new(kind, box));
                        continue;
                    }
                    if (Direct(annotation.Elements["/InkList"]) is not PdfArray paths) continue;
                    foreach (var path in paths.Elements)
                    {
                        if (marks >= MaximumPreviewMarks || points >= MaximumPreviewStrokePoints) break;
                        var stroke = ReadPreviewStroke(path, geometry);
                        if (stroke.Length < 2 || points + stroke.Length > MaximumPreviewStrokePoints ||
                            stroke.Any(point => point.X < box.Left || point.X > box.Right || point.Y < box.Top || point.Y > box.Bottom))
                            continue;
                        if (AddMark(new(kind, box, Stroke: stroke))) points += stroke.Length;
                    }

                    bool AddMark(PdfAnnotationDraft mark)
                    {
                        try { Add(preview, preview.Pages[index], mark, null); }
                        catch (ArgumentException) { return false; }
                        marks++;
                        return true;
                    }
                }
            }
            return marks == 0 ? sanitized : PdfEditableFile.SaveCopy(preview, token);
        }, token);

    private static ImmutableArray<PdfAnnotationPoint> ReadPreviewStroke(PdfItem value, PdfAnnotationGeometry geometry)
    {
        if (Direct(value) is not PdfArray coordinates || coordinates.Elements.Count is < 4 or > MaximumStrokePoints * 2 ||
            coordinates.Elements.Count % 2 != 0) return [];
        var stroke = ImmutableArray.CreateBuilder<PdfAnnotationPoint>(coordinates.Elements.Count / 2);
        var transform = geometry.Transform;
        for (int i = 0; i < coordinates.Elements.Count; i += 2)
        {
            double x = Number(coordinates.Elements[i]);
            double y = Number(coordinates.Elements[i + 1]);
            if (!double.IsFinite(x) || !double.IsFinite(y)) return [];
            stroke.Add(transform.FromPdf(x, y));
        }
        return stroke.MoveToImmutable();
    }

    private static double Number(PdfItem item) => Direct(item) switch
    {
        PdfInteger value => value.Value,
        PdfIntegerObject value => value.Value,
        PdfLongInteger value => value.Value,
        PdfReal value => value.Value,
        PdfRealObject value => value.Value,
        _ => double.NaN
    };
}
