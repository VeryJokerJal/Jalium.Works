using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

internal static class FileSourceExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        await using var book = WorksSdk.Create(DocumentKind.Workbook);
        if (book.SourceInfo is not { Format: null, LocalPath: null, IsReadOnly: false })
            throw new InvalidDataException("An unsaved workbook has source file metadata.");

        using var artifact = new MemoryStream();
        await book.SaveCopyAsync(artifact, Format.Xlsx, cancellationToken: token);
        artifact.Position = 0;
        await using var incoming = await WorksSdk.OpenAsync(artifact, new("经费清单.eml", ReadOnly: true), token);
        if (incoming.Kind != DocumentKind.Workbook || incoming.SourceInfo is not
            { Format: Format.Xlsx, FileName: "经费清单.eml", LocalPath: null, ExtensionMismatch: true, IsReadOnly: true })
            throw new InvalidDataException("Source metadata did not follow the signed document contents.");

        using var corrected = new MemoryStream();
        await incoming.SaveCopyAsync(corrected, Format.Xlsx, cancellationToken: token);
        corrected.Position = 0;
        await using var copy = await WorksSdk.OpenAsync(corrected, new("经费清单.xlsx"), token);
        if (copy.SourceInfo is not { Format: Format.Xlsx, ExtensionMismatch: false, IsReadOnly: false })
            throw new InvalidDataException("Opening the verified copy lost its format or editability.");

        Console.WriteLine("WORKS_FILE_SOURCE_SDK_OK");
    }
}
