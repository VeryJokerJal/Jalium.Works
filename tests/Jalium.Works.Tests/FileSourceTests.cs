using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class FileSourceTests
{
    [Theory]
    [InlineData(DocumentKind.Text, Format.Docx, "家书.xlsx")]
    [InlineData(DocumentKind.Workbook, Format.Xlsx, "预算.eml")]
    [InlineData(DocumentKind.Presentation, Format.Pptx, "方案")]
    [InlineData(DocumentKind.Text, Format.Rtf, "备忘.txt")]
    public async Task SourceInfoReportsTheParsedFormatWithoutChangingTheInputName(DocumentKind kind, Format format, string fileName)
    {
        await using var author = WorksSdk.Create(kind);
        using var content = new MemoryStream();
        await author.SaveCopyAsync(content, format);
        content.Position = 0;
        await using var opened = await WorksSdk.OpenAsync(content, new(fileName, ReadOnly: true));

        Assert.Equal(kind, opened.Kind);
        Assert.Equal(new DocumentSourceInfo(fileName, null, format, true), opened.SourceInfo);
        Assert.True(opened.SourceInfo.ExtensionMismatch);
        Assert.Equal(format, opened.SourceFormat);

        var change = new ApplyRequest(opened.DocumentId, 0, Guid.NewGuid(), "reader", [new EditBatch([])]);
        Assert.Equal("PERMISSION_DENIED", Assert.Throws<WorksSdkException>(() => opened.ApplyCommands(change)).Diagnostic.Code);
    }

    [Fact]
    public async Task SavingToAnotherPathRefreshesFileIdentityAndKeepsOriginalBytes()
    {
        string directory = Directory.CreateTempSubdirectory("works-source-").FullName;
        try
        {
            string misleadingPath = Path.Combine(directory, "财务报表.docx");
            string expectedPath = Path.Combine(directory, "财务报表.xlsx");
            await using var author = WorksSdk.Create(DocumentKind.Workbook);
            using var bytes = new MemoryStream();
            await author.SaveCopyAsync(bytes, Format.Xlsx);
            await File.WriteAllBytesAsync(misleadingPath, bytes.ToArray());

            await using var workbook = await WorksSdk.OpenAsync(misleadingPath);
            Assert.True(workbook.SourceInfo.ExtensionMismatch);
            Assert.Equal(misleadingPath, workbook.SourceInfo.LocalPath);
            await workbook.SaveAsync(expectedPath);
            Assert.Equal(new DocumentSourceInfo("财务报表.xlsx", expectedPath, Format.Xlsx, false), workbook.SourceInfo);
            Assert.False(workbook.SourceInfo.ExtensionMismatch);
            Assert.Equal(bytes.ToArray(), await File.ReadAllBytesAsync(misleadingPath));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task ReadOnlyLocalFileKeepsItsDetectedFormat()
    {
        string directory = Directory.CreateTempSubdirectory("works-source-").FullName;
        string path = Path.Combine(directory, "只读文稿.docx");
        try
        {
            await using var source = WorksSdk.Create(DocumentKind.Text);
            await source.SaveAsync(path);
            new FileInfo(path).IsReadOnly = true;
            await using var user = await WorksSdk.OpenAsync(path);
            Assert.Equal(new DocumentSourceInfo("只读文稿.docx", path, Format.Docx, true), user.SourceInfo);
        }
        finally
        {
            if (File.Exists(path)) new FileInfo(path).IsReadOnly = false;
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("sample.htm", Format.Html, "<html><body><p>文档</p></body></html>")]
    [InlineData("sample.CSV", Format.Csv, "1,2")]
    [InlineData("sample.txt", Format.Text, "文档")]
    public async Task TextFormatsAndExtensionAliasesAreRecognized(string name, Format format, string text)
    {
        using var content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
        await using var opened = await WorksSdk.OpenAsync(content, new(name));
        Assert.Equal(format, opened.SourceInfo.Format);
        Assert.False(opened.SourceInfo.ExtensionMismatch);
    }
}
