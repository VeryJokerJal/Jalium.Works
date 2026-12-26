using System.Text;
using Jalium.Works.Visio;
using static VisioPackageFixture;

namespace Jalium.Works.Tests;

public sealed class VisioMigrationTests
{
    [Fact]
    public void SourceRelationshipIdsDeterminePageOrderAndMasterAndTwoGluedEndsSurviveConversion()
    {
        var result = VisioSdk.PreviewMigration(Drawing(), DiagramImportFormat.Vsdx);
        Assert.True(result.CanSave);
        Assert.True(result.RequiresConfirmation);
        Assert.Equal(DiagramImportFormat.Vsdx, result.Format);
        Assert.DoesNotContain(result.Issues, issue => issue.Code == "VBA");
        var doc = result.Draft!;
        Assert.Equal(2, doc.Pages.Length);
        var p = doc.Pages[0];
        Assert.Equal("采购", p.Name);
        Assert.Equal(720, p.Width);
        Assert.Equal(576, p.Height);
        Assert.Equal(20, p.Scale);
        Assert.Equal(2, p.Shapes.Length);
        var first = p.Shapes[0];
        var next = p.Shapes[1];
        var master = doc.Masters.Single(m => m.Id == first.MasterId);
        Assert.Equal("审核节点", master.Name);
        Assert.Equal(DiagramSymbol.Decision, master.Symbol);
        Assert.Equal(144, master.Width);
        Assert.Equal("#BBDDEE", master.Fill);
        Assert.Equal(72, first.X);
        Assert.Equal(180, first.Y);
        Assert.Equal("审批 & 归档", first.Label);
        Assert.Equal(72, next.Height);
        Assert.Equal("6", Assert.Single(first.Fields).Value);
        Assert.Null(first.WidthFormula);
        Assert.Contains(first.SourceFormulas, f => f.Cell == "Width" && f.Expression == "GUARD(2 in)" && f.CachedValue == "2");
        Assert.Contains(first.SourceFormulas, f => f.Cell == "Property.数量.Value" && f.Expression == "1+5");
        Assert.Contains(result.Issues, issue => issue.Code == "FORMULAS");
        var connection = Assert.Single(p.Connectors);
        Assert.Equal(first.Id, connection.From.ShapeId);
        Assert.Equal(next.Id, connection.To.ShapeId);
        Assert.Equal("通过", connection.Label);
        Assert.Single(VisioSdk.GetScene(doc, p.Id).Routes);
        Assert.Empty(VisioSdk.GetScene(doc, p.Id, DiagramTarget.Print).Routes);
        Assert.Single(VisioSdk.GetScene(doc, p.Id, DiagramTarget.Print).Figures);
        Assert.Empty(doc.Pages[1].Shapes);
        Assert.Equal("备用", doc.Pages[1].Name);
        var back = VisioSdk.Deserialize(VisioSdk.Serialize(doc));
        Assert.Empty(VisioSdk.ComparePage(doc, back, p.Id));
        Assert.Equal(first.SourceFormulas.ToArray(), back.Pages[0].Shapes[0].SourceFormulas.ToArray());
    }

    [Fact]
    public async Task MacroPackagesArePreviewedOnlyAndTheOriginalIsNeverOverwritten()
    {
        var sample = Drawing(macro: true);
        var preview = VisioSdk.PreviewMigration(sample, DiagramImportFormat.Vsdx);
        Assert.True(preview.CanSave);
        Assert.Equal(DiagramImportFormat.Vsdm, preview.Format);
        Assert.Contains(preview.Issues, x => x.Code == "VBA");
        Assert.Contains(preview.Issues, x => x.Code == "FORMAT");
        Assert.Contains(preview.Issues, x => x.Code == "EXTERNAL");
        Assert.DoesNotContain("placeholder macro bytes", Encoding.UTF8.GetString(VisioSdk.Serialize(preview.Draft!)));
        var dir = Directory.CreateTempSubdirectory("works-visio-migration-");
        try
        {
            var source = Path.Combine(dir.FullName, "原件.vsdm");
            var target = Path.Combine(dir.FullName, "新图示.jdiagram");
            var report = Path.Combine(dir.FullName, "迁移.txt");
            await File.WriteAllBytesAsync(source, sample);
            var loaded = await VisioSdk.PreviewMigrationAsync(source);
            await Assert.ThrowsAsync<InvalidOperationException>(() => loaded.SaveCopyAsync(target));
            Assert.False(File.Exists(target));
            await Assert.ThrowsAsync<ArgumentException>(() => loaded.SaveCopyAsync(source, true));
            await loaded.SaveCopyAsync(target, true);
            await Assert.ThrowsAsync<IOException>(() => loaded.SaveCopyAsync(target, true));
            Assert.Equal(loaded.Draft!.Id, (await VisioSdk.OpenAsync(target)).Current.Id);
            await loaded.SaveReportAsync(report);
            Assert.Contains("VBA", await File.ReadAllTextAsync(report));
            Assert.Equal(sample, await File.ReadAllBytesAsync(source));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void InvalidXmlAndUnsupportedPackagesCannotCreateEditableFiles()
    {
        foreach (var bytes in new[] { Drawing(duplicate: true), Drawing(dtd: true), Drawing(duplicateIds: true),
            Drawing(externalPage: true), Drawing(wrongPath: true), new byte[] { 1, 2, 3 }, Array.Empty<byte>() })
        {
            var preview = VisioSdk.PreviewMigration(bytes, DiagramImportFormat.Vsdx);
            Assert.False(preview.CanSave);
            Assert.Null(preview.Draft);
            Assert.Contains(preview.Issues, issue => issue.Severity == DiagramImportSeverity.Blocked);
        }
        var old = VisioSdk.PreviewMigration(default, DiagramImportFormat.Vsd);
        Assert.False(old.CanSave);
        Assert.Equal("BINARY_VSD", Assert.Single(old.Issues).Code);
        Assert.Throws<OperationCanceledException>(() => VisioSdk.PreviewMigration(Drawing(), DiagramImportFormat.Vsdx, new(true)));
    }
}
