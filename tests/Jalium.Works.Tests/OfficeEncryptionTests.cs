using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class OfficeEncryptionTests
{
    private const string Password = "样例预算-🔒";
    private const string NewPassword = "新的打开密码-27!";

    [Theory]
    [InlineData(DocumentKind.Text, WorksFormat.Docx)]
    [InlineData(DocumentKind.Workbook, WorksFormat.Xlsx)]
    [InlineData(DocumentKind.Presentation, WorksFormat.Pptx)]
    public async Task OpensAndCopiesProtectedPackagesInProductSdk(DocumentKind kind, WorksFormat format)
    {
        using var stream = new MemoryStream();
        await using var source = WorksSdk.Create(kind);
        var receipt = await source.SaveProtectedCopyAsync(stream, format, Password);
        byte[] original = stream.ToArray();
        Assert.False(receipt.SourceCommitted);
        Assert.False(source.IsPasswordProtected);
        Assert.True(CompoundFileReader.Matches(original));

        var options = new WorksOpenOptions("sample" + DocumentStore.Extension(format));
        var required = await Assert.ThrowsAsync<WorksSdkException>(() => WorksSdk.OpenAsync(new MemoryStream(original), options));
        Assert.Equal("OFFICE_PASSWORD_REQUIRED", required.Diagnostic.Code);
        var rejected = await Assert.ThrowsAsync<WorksSdkException>(() => WorksSdk.OpenProtectedAsync(new MemoryStream(original), options, NewPassword));
        Assert.Equal("OFFICE_PASSWORD_INCORRECT", rejected.Diagnostic.Code);
        Assert.DoesNotContain(NewPassword, rejected.ToString());

        stream.Position = 0;
        await using var opened = await (kind switch
        {
            DocumentKind.Text => WordSdk.OpenProtectedAsync(stream, options, Password),
            DocumentKind.Workbook => ExcelSdk.OpenProtectedAsync(stream, options, Password),
            _ => PowerPointSdk.OpenProtectedAsync(stream, options, Password)
        });
        Assert.True(opened.IsPasswordProtected);
        Assert.Equal(kind, opened.Kind);
        Assert.Equal(format, opened.SourceFormat);
        using var copy = new MemoryStream();
        await opened.SaveCopyAsync(copy, format);
        Assert.Equal(original, copy.ToArray());
    }

    [Fact]
    public async Task EditsExternalWorkbookAndChangesPasswordWithoutRebuildingThePackage()
    {
        string path = Path.Combine(Path.GetTempPath(), $"Works-{Guid.NewGuid():N}.xlsx");
        try
        {
            await using var created = ExcelSdk.Create();
            Guid sheetId = ExcelSdk.GetDocument(created).Sheets[0].Id;
            created.ApplyCommands(new(created.DocumentId, 0, Guid.NewGuid(), "test",
                [new SetCells(sheetId, ImmutableDictionary<CellAddress, Cell?>.Empty
                    .Add(new(0, 0), new("21")).Add(new(0, 1), new("=A1*2")))]));
            await created.SaveProtectedAsync(path, Password);
            Assert.True(created.IsPasswordProtected);

            await using var opened = await ExcelSdk.OpenProtectedAsync(path, Password);
            var sheet = ExcelSdk.GetDocument(opened).Sheets[0];
            opened.ApplyCommands(new(opened.DocumentId, 0, Guid.NewGuid(), "test",
                [new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(0, 0), new("23")))]));
            await opened.SaveAsync(path);
            Assert.False(opened.IsDirty);
            var previous = await File.ReadAllBytesAsync(path);
            var originalZip = ReadPackage(previous, Password);

            await opened.SaveProtectedAsync(path, NewPassword);
            var changed = await File.ReadAllBytesAsync(path);
            Assert.NotEqual(DocumentStore.Digest(previous), DocumentStore.Digest(changed));
            Assert.Equal(originalZip, ReadPackage(changed, NewPassword));
            var wrong = await Assert.ThrowsAsync<WorksSdkException>(() => ExcelSdk.OpenProtectedAsync(path, Password));
            Assert.Equal("OFFICE_PASSWORD_INCORRECT", wrong.Diagnostic.Code);

            await using var reopened = await ExcelSdk.OpenProtectedAsync(path, NewPassword);
            var workbook = ExcelSdk.GetDocument(reopened);
            Assert.Equal("23", workbook.Sheets[0].Cells[new(0, 0)].Input);
            Assert.Equal(46, new WorkbookCalculation(workbook).Value(workbook.Sheets[0].Id, new(0, 1)).Number);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task RejectsAlteredCiphertextBeforeLoadingTheDocument()
    {
        await using var session = WordSdk.Create();
        using var output = new MemoryStream();
        await session.SaveProtectedCopyAsync(output, WorksFormat.Docx, Password);
        var storage = new CompoundFileReader(output.ToArray(), default);
        byte[] package = storage.Stream("EncryptedPackage", DocumentStore.MaximumFileBytes)!;
        package[^1] ^= 1;
        byte[] changed = OfficeEncryptionStorage.Write(storage.Stream("EncryptionInfo", 65_536)!, package, default);
        using var input = new MemoryStream(changed);
        var error = await Assert.ThrowsAsync<WorksSdkException>(() => WordSdk.OpenProtectedAsync(input, new("edited.docx"), Password));
        Assert.Equal("OFFICE_ENCRYPTION_INTEGRITY", error.Diagnostic.Code);
    }

    [Fact]
    public async Task RejectsMalformedUnicodeBeforeWritingThePassword()
    {
        await using var session = WordSdk.Create();
        using var output = new MemoryStream();
        var error = await Assert.ThrowsAsync<WorksSdkException>(() => session.SaveProtectedCopyAsync(output, WorksFormat.Docx, "\uD800"));
        Assert.Equal("INVALID_ARGUMENT", error.Diagnostic.Code);
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task GuardsPlainRecoveryAndOutputsThatCannotKeepThePassword()
    {
        using var encrypted = new MemoryStream();
        await using var source = WordSdk.Create();
        await source.SaveProtectedCopyAsync(encrypted, WorksFormat.Docx, Password);
        encrypted.Position = 0;
        await using var session = await WordSdk.OpenProtectedAsync(encrypted, new("sample.docx"), Password);

        Assert.Throws<InvalidOperationException>(() => DocumentStore.CaptureRecovery(session.GetEditorSession(), "sample"));
        Assert.Contains(session.PreviewSave(WorksFormat.Works).Notices, notice => notice.Code == "OFFICE-ENCRYPTION-REMOVED");
        using var output = new MemoryStream();
        var blocked = await Assert.ThrowsAsync<WorksSdkException>(() => session.SaveCopyAsync(output, WorksFormat.Works));
        Assert.Contains(blocked.Notices, notice => notice.Code == "OFFICE-ENCRYPTION-REMOVED");
        var export = await Assert.ThrowsAsync<WorksSdkException>(() => session.ExportAsync(output, "sample"));
        Assert.Contains(export.Notices, notice => notice.Code == "OFFICE-ENCRYPTION-REMOVED");
        Assert.Equal(0, output.Length);

        await session.SaveCopyAsync(output, WorksFormat.Works, allowLoss: true);
        output.Position = 0;
        await using var unprotected = await WordSdk.OpenAsync(output, new("sample.jwork"));
        Assert.False(unprotected.IsPasswordProtected);
        Assert.True(session.IsPasswordProtected);
    }

    [Fact]
    public async Task CarriesTemplateProtectionToAnIndependentWorkbook()
    {
        await using var created = ExcelSdk.Create();
        using var input = new MemoryStream();
        await created.SaveProtectedCopyAsync(input, WorksFormat.Xltx, Password);
        input.Position = 0;
        await using var template = await ExcelSdk.OpenProtectedAsync(input, new("budget.xltx"), Password);
        await using var workbook = ExcelSdk.CreateFromTemplate(template);
        Assert.True(workbook.IsPasswordProtected);
        Assert.Null(workbook.SourceFormat);
        Assert.NotEqual(template.DocumentId, workbook.DocumentId);
        using var output = new MemoryStream();
        await workbook.SaveCopyAsync(output, WorksFormat.Xlsx);
        output.Position = 0;
        await using var reopened = await ExcelSdk.OpenProtectedAsync(output, new("budget.xlsx"), Password);
        Assert.True(reopened.IsPasswordProtected);
    }

    [Fact]
    public void LargeEncryptedPackagesUseExtendedCompoundFileAllocation()
    {
        byte[] plaintext = new byte[8 * 1024 * 1024 + 7];
        new Random(7).NextBytes(plaintext);
        byte[] protectedBytes = OfficePackageEncryption.Create(Password, default).WritePackage(plaintext, default);
        Assert.Equal(DocumentStore.Digest(plaintext), DocumentStore.Digest(ReadPackage(protectedBytes, Password)));
    }

    private static byte[] ReadPackage(byte[] data, string password) =>
        OfficePackageEncryption.Open(new CompoundFileReader(data, default), password, DocumentStore.MaximumFileBytes, default).Package;
}
