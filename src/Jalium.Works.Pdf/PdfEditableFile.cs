using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Jalium.Works.Output;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using ModelPdf = Jalium.Works.Engine.PdfDocument;
using PdfFile = PdfSharp.Pdf.PdfDocument;
using PdfFileReader = PdfSharp.Pdf.IO.PdfReader;

namespace Jalium.Works.Pdf;

internal static class PdfEditableFile
{
    internal static MemoryStream Input(ModelPdf source)
    {
        if (source.Bytes.IsDefaultOrEmpty || source.Bytes.Length > PdfPageComposer.MaximumBytes)
            throw new InvalidDataException("输入无效或超过 PDF 文件预算。");
        return new MemoryStream(ImmutableCollectionsMarshal.AsArray(source.Bytes)!, writable: false);
    }

    internal static PdfFile Open(Stream input, PdfDocumentOpenMode mode)
    {
        try
        {
            var file = PdfFileReader.Open(input, mode);
            if (!PdfInputSecurity.IsEncrypted(file)) return file;
            file.Dispose();
            throw new NotSupportedException("受口令保护的 PDF 无法进行此操作。");
        }
        catch (PdfReaderException error)
        {
            throw new InvalidDataException("PDF 受口令保护、已损坏或无法读取。", error);
        }
    }

    internal static bool ContainsSignatures(PdfFile file, CancellationToken token)
    {
        var catalog = file.Internals.Catalog.Elements;
        if (catalog.ContainsKey("/Perms") ||
            (((Direct(catalog["/AcroForm"]) as PdfDictionary)?.Elements.GetInteger("/SigFlags") ?? 0) & 2) != 0 ||
            PdfSignatureValidator.HasSignatures(file, token))
            return true;
        foreach (var item in file.Internals.GetAllObjects())
        {
            token.ThrowIfCancellationRequested();
            if (item is PdfDictionary dictionary && dictionary.Elements.ContainsKey("/ByteRange") &&
                dictionary.Elements.ContainsKey("/Contents")) return true;
        }
        return false;
    }

    internal static ModelPdf SaveCopy(PdfFile file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var output = new MemoryStream();
        file.Save(output, closeStream: false);
        token.ThrowIfCancellationRequested();
        if (output.Length > PdfPageComposer.MaximumBytes)
            throw new InvalidDataException("副本超过 PDF 文件预算。");
        return new ModelPdf(Guid.NewGuid(), ImmutableCollectionsMarshal.AsImmutableArray(output.ToArray()));
    }

    internal static PdfItem? Direct(PdfItem? item) => item is PdfReference reference ? reference.Value : item;
}
