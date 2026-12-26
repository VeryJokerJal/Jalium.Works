using System.Text;
using System.Xml.Linq;
using Jalium.Works.Visio;
using PdfReader = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class VisioOutputTests
{
    [Fact]
    public async Task PublicHeadlessDrawingExampleRunsWithoutAnEditor() =>
        Assert.Equal(0, await VisioDrawingExample.VerifyAsync(default));

    [Fact]
    public void SvgKeepsTextAsDataIncludesTheJumpAndOmitsNonprintingLayers()
    {
        var doc = VisioSdk.Create("打印");
        var p = doc.Pages.Single();
        var id = p.Layers.Single().Id;
        var a = new DiagramShape(Guid.NewGuid(), id, doc.Masters[0].Id, 20, 200, "A&B<1>");
        var b = a with { Id = Guid.NewGuid(), X = 750, Label = "部门" };
        var c = a with { Id = Guid.NewGuid(), X = 370, Y = 24, Label = "来源" };
        var d = c with { Id = Guid.NewGuid(), Y = 385, Label = "交付" };
        var secret = new DiagramLayer(Guid.NewGuid(), "内部", Printable: false);
        var notes = a with { Id = Guid.NewGuid(), X = 42, Y = 363, Label = "INTERNAL", LayerId = secret.Id };
        p = p with
        {
            Name = "进度 <script>alert(1)</script>",
            Layers = p.Layers.Add(secret), Shapes = [a, b, c, d, notes],
            Connectors = [new(Guid.NewGuid(), id, new(a.Id), new(b.Id)), new(Guid.NewGuid(), id, new(c.Id), new(d.Id)),
                new(Guid.NewGuid(), id, new(notes.Id), new(a.Id), "Private")]
        };
        doc = doc with { Pages = [p] };
        var content = Encoding.UTF8.GetString(VisioSdk.RenderSvg(doc, p.Id));
        var svg = XElement.Parse(content);
        XNamespace ns = "http://www.w3.org/2000/svg";
        Assert.Equal(ns + "svg", svg.Name);
        Assert.Equal("0 0 940 516", (string?)svg.Attribute("viewBox"));
        Assert.Equal(p.Name, (string?)svg.Element(ns + "title"));
        Assert.Empty(svg.Descendants(ns + "script"));
        Assert.DoesNotContain("INTERNAL", content);
        Assert.DoesNotContain("Private", content);
        Assert.Contains(svg.Descendants(ns + "text"), e => e.Value == a.Label);
        var crossing = svg.Elements(ns + "g").Single(g => (string?)g.Attribute("id") == "item-" + p.Connectors[1].Id.ToString("N"));
        Assert.Contains("C", crossing.Elements(ns + "path").First().Attribute("d")!.Value);
        Assert.Equal(6, svg.Elements(ns + "g").Count());
    }

    [Fact]
    public async Task PdfPreservesSearchableTextAndEachPagePaperSizeWithoutLeakingPrivateLayers()
    {
        var doc = VisioSdk.Create("审批", DiagramTemplate.Flowchart);
        doc = VisioSdk.AddPage(doc, "团队", DiagramTemplate.Organization);
        var p = doc.Pages[0];
        var org = doc.Pages[1];
        var hidden = new DiagramLayer(Guid.NewGuid(), "工作区", Visible: false);
        var privateItem = p.Shapes[0] with { Id = Guid.NewGuid(), SheetId = 0, LayerId = hidden.Id, Label = "Private" };
        doc = doc with
        {
            Revision = 8,
            Pages = [p with { Shapes = p.Shapes.Add(privateItem), Layers = p.Layers.Add(hidden) },
                org with { Paper = new(612, 792, 32) }]
        };
        var pdf = await VisioSdk.RenderPdfAsync(doc);
        Assert.Equal(8, pdf.Revision);
        Assert.Equal(2, pdf.PageCount);
        using var reader = PdfReader.Open(pdf.Bytes);
        Assert.Equal(2, reader.NumberOfPages);
        var first = reader.GetPage(1);
        var second = reader.GetPage(2);
        Assert.Equal(842, (double)first.Width, 3);
        Assert.Equal(595, (double)first.Height, 3);
        Assert.Equal(612, (double)second.Width, 3);
        Assert.Equal(792, (double)second.Height, 3);
        Assert.Contains("核对预算", first.Text);
        Assert.Contains("超出预算", first.Text);
        Assert.Contains("工程研发", second.Text);
        Assert.DoesNotContain("Private", first.Text);
        Assert.Empty(first.GetImages());
        Assert.All(first.Letters, letter =>
        {
            Assert.InRange(letter.GlyphRectangle.Left, 23, 819);
            Assert.InRange(letter.GlyphRectangle.Bottom, 23, 572);
        });
    }

    [Fact]
    public async Task ExportDoesNotOverwriteOtherFilesAndCancellationLeavesNoPartialFile()
    {
        var dir = Directory.CreateTempSubdirectory("works-diagram-output-");
        try
        {
            var doc = VisioSdk.Create("白纸");
            var path = Path.Combine(dir.FullName, "drawing.svg");
            await File.WriteAllTextAsync(path, "Keep");
            await Assert.ThrowsAnyAsync<IOException>(() => VisioSdk.ExportSvgAsync(doc, doc.Pages[0].Id, path));
            Assert.Equal("Keep", await File.ReadAllTextAsync(path));
            await VisioSdk.ExportSvgAsync(doc, doc.Pages[0].Id, path, true);
            Assert.Equal("svg", XElement.Load(path).Name.LocalName);
            var target = Path.Combine(dir.FullName, "drawing.pdf");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => VisioSdk.ExportPdfAsync(doc, target, token: new(true)));
            Assert.False(File.Exists(target));
        }
        finally { dir.Delete(true); }
    }
}
