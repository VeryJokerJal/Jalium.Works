using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using static System.Buffers.Binary.BinaryPrimitives;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookPackageFormatTests
{
    [Theory]
    [InlineData(WorksFormat.Xlsx, SpreadsheetDocumentType.Workbook)]
    [InlineData(WorksFormat.Xlsm, SpreadsheetDocumentType.MacroEnabledWorkbook)]
    [InlineData(WorksFormat.Xltx, SpreadsheetDocumentType.Template)]
    [InlineData(WorksFormat.Xltm, SpreadsheetDocumentType.MacroEnabledTemplate)]
    public async Task WritesNativePackageTypeAndRecognizesItByContent(WorksFormat format, SpreadsheetDocumentType expected)
    {
        await using var document = ExcelSdk.FromDocument(Book());
        byte[] bytes = await Copy(document, format);
        using (var package = SpreadsheetDocument.Open(new MemoryStream(bytes), false))
        {
            Assert.Equal(expected, package.DocumentType);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(package));
        }
        await using var opened = await ExcelSdk.OpenAsync(new MemoryStream(bytes), new("renamed.data"));
        Assert.Equal(format, opened.SourceFormat);
        Assert.Equal(format, DocumentStore.FormatForPath("Workbook" + DocumentStore.Extension(format).ToUpperInvariant()));
        var book = ExcelSdk.GetDocument(opened);
        Assert.Equal(document.DocumentId, book.Id);
        Assert.Equal("Budget", book.Sheets[0].Name);
        Assert.Equal(bytes, await Copy(opened, format));
    }

    [Fact]
    public async Task MacroTemplateCreatesIndependentWorkbookWithProjectBytesAndStableModuleBindings()
    {
        var source = MacroBook();
        await using var seed = ExcelSdk.FromDocument(source);
        byte[] templateBytes = await Copy(seed, WorksFormat.Xltm);
        await using var template = await ExcelSdk.OpenAsync(new MemoryStream(templateBytes), new("Budget.xltm"));
        await using var instance = ExcelSdk.CreateFromTemplate(template);
        Assert.NotEqual(template.DocumentId, instance.DocumentId);
        Assert.Null(instance.SourceFormat);
        Guid sheet = source.Sheets[0].Id;
        Apply(instance, new RenameWorksheet(sheet, "年度预算"));
        Apply(instance, new SetCells(sheet, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(1, 0), new("23", CellValueKind.Number))));
        Assert.Equal("Budget", ExcelSdk.GetDocument(template).Sheets[0].Name);
        Assert.Equal(templateBytes, await Copy(template, WorksFormat.Xltm));
        foreach (var format in new[] { WorksFormat.Xlsm, WorksFormat.Xltm, WorksFormat.Works })
        {
            await using var opened = await ExcelSdk.OpenAsync(new MemoryStream(await Copy(instance, format)), new("edited.data"));
            var result = ExcelSdk.GetDocument(opened);
            Assert.Equal("年度预算", result.Sheets[0].Name);
            Assert.Equal("23", result.Sheets[0].Cells[new(1, 0)].Input);
            Assert.Equal("ThisWorkbook", result.VbaProject!.WorkbookCodeName);
            Assert.Equal("SheetBudget", result.VbaProject.SheetBindings[sheet].CodeName);
            Assert.Equal(source.VbaProject!.Bytes.ToArray(), result.VbaProject.Bytes.ToArray());
        }

        Assert.Contains(instance.PreviewSave(WorksFormat.Xlsx).Notices, notice => notice.Code == "EXPORT-XLS-VBA");
        using var blocked = new MemoryStream();
        await Assert.ThrowsAsync<WorksSdkException>(() => instance.SaveCopyAsync(blocked, WorksFormat.Xlsx));
        Assert.Equal(0, blocked.Length);
        var macroFree = await Copy(instance, WorksFormat.Xlsx, allowLoss: true);
        using var plainPackage = SpreadsheetDocument.Open(new MemoryStream(macroFree), false);
        Assert.Null(plainPackage.WorkbookPart!.VbaProjectPart);
        Assert.Null(plainPackage.WorkbookPart.Workbook.WorkbookProperties?.CodeName);

        Apply(instance, new DeleteWorksheet(sheet));
        Assert.True(instance.PreviewSave(WorksFormat.Xlsm).RequiresNewDestination);
        await Assert.ThrowsAsync<WorksSdkException>(() => instance.SaveCopyAsync(blocked, WorksFormat.Xltm, allowLoss: true));
        Assert.False(instance.PreviewSave(WorksFormat.Works).RequiresNewDestination);
        Assert.Equal(0, blocked.Length);
    }

    [Fact]
    public async Task ReportsImportedSignatureAndDropsItOnlyWhenWritingTheEditedCopy()
    {
        var source = MacroBook();
        await using var seed = ExcelSdk.FromDocument(source);
        using var packaged = new MemoryStream();
        await seed.SaveCopyAsync(packaged, WorksFormat.Xlsm);
        using (var archive = new ZipArchive(packaged, ZipArchiveMode.Update, leaveOpen: true))
        {
            XNamespace relationships = "http://schemas.openxmlformats.org/package/2006/relationships";
            using (var part = archive.CreateEntry("xl/_rels/vbaProject.bin.rels").Open())
                new XElement(relationships + "Relationships", new XElement(relationships + "Relationship",
                    new XAttribute("Id", "Sig"),
                    new XAttribute("Type", "http://schemas.microsoft.com/office/2006/relationships/vbaProjectSignatureV3"),
                    new XAttribute("Target", "unverified.bin"))).Save(part);
            using var signature = archive.CreateEntry("xl/unverified.bin").Open();
            signature.Write("signature-metadata-placeholder"u8);
        }
        byte[] original = packaged.ToArray();
        await using var session = await ExcelSdk.OpenAsync(new MemoryStream(original), new("Signed.xlsm"));
        Assert.Contains(session.Compatibility, notice => notice.Code == "XLS-VBA-SIGNATURE");
        Assert.Equal(original, await Copy(session, WorksFormat.Xlsm));

        Apply(session, new RenameWorksheet(source.Sheets[0].Id, "财务预算"));
        Assert.Contains(session.PreviewSave(WorksFormat.Xlsm).Notices, notice => notice.Code == "XLS-VBA-SIGNATURE");
        using var changed = new ZipArchive(new MemoryStream(await Copy(session, WorksFormat.Xlsm, allowLoss: true)), ZipArchiveMode.Read);
        Assert.Null(changed.GetEntry("xl/unverified.bin"));
        Assert.Null(changed.GetEntry("xl/_rels/vbaProject.bin.rels"));
        using var project = changed.GetEntry("xl/vbaProject.bin")!.Open();
        using var retained = new MemoryStream();
        await project.CopyToAsync(retained);
        Assert.Equal(source.VbaProject!.Bytes.ToArray(), retained.ToArray());
    }

    private static WorkbookDocument Book() => new(Guid.NewGuid(), [Worksheet.Create("Budget"), Worksheet.Create("Plan")]);

    private static WorkbookDocument MacroBook()
    {
        var book = Book();
        var bindings = book.Sheets.ToImmutableDictionary(sheet => sheet.Id, sheet => new WorkbookVbaSheet(sheet.Kind, "Sheet" + sheet.Name));
        return book with { VbaProject = new([.. OpaqueProject()], "ThisWorkbook", bindings) };
    }

    private static async Task<byte[]> Copy(WorksSession session, WorksFormat format, bool allowLoss = false)
    {
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, format, allowLoss);
        return output.ToArray();
    }

    private static void Apply(WorksSession session, DocumentEdit edit) =>
        Assert.True(session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "workbook-package-test", [edit])).Changed);

    internal static byte[] OpaqueProject()
    {
        const uint End = 0xffff_fffe, Free = 0xffff_ffff;
        var bytes = new byte[3 * 512];
        new byte[] { 0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1 }.CopyTo(bytes, 0);
        U16(24, 62);
        U16(26, 3);
        U16(28, 0xfffe);
        U16(30, 9);
        U16(32, 6);
        U32(44, 1);
        U32(48, 1);
        U32(56, 4096);
        U32(60, End);
        U32(68, End);
        bytes.AsSpan(76, 436 + 512).Fill(255);
        U32(76, 0);
        U32(512, 0xffff_fffd);
        U32(516, End);
        Entry(1024, "Root Entry", 5, 1);
        Entry(1152, "VBA", 1, Free);
        return bytes;

        void Entry(int offset, string name, byte type, uint child)
        {
            byte[] label = Encoding.Unicode.GetBytes(name);
            label.CopyTo(bytes, offset);
            U16(offset + 64, (ushort)(label.Length + 2));
            bytes[offset + 66] = type;
            bytes[offset + 67] = 1;
            U32(offset + 68, Free);
            U32(offset + 72, Free);
            U32(offset + 76, child);
            U32(offset + 116, End);
        }

        void U16(int offset, ushort value) => WriteUInt16LittleEndian(bytes.AsSpan(offset), value);
        void U32(int offset, uint value) => WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
    }
}
