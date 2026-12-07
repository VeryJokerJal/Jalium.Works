using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class PresentationPlaceholderLayoutTests
{
    [Theory]
    [InlineData(WorksFormat.Pptx)]
    [InlineData(WorksFormat.Works)]
    public async Task PartialLayoutDeclarationsAndExplicitResetsSurviveMasterChangesAndSave(WorksFormat format)
    {
        await using var source = PowerPointSdk.Create();
        var seed = PowerPointSdk.CreateDesign(source);
        var master = seed.Masters[0];
        var layout = seed.Layouts[1];
        var parent = master.Placeholders[1];
        var child = layout.Placeholders[1];
        var fit = new SlideTextAutoFit(SlideTextFit.ShrinkText, .9, .04);
        master = master with
        {
            BodyStyle = new()
            {
                Paragraphs = Styles(
                    (SlideParagraphFormatting.DefaultLevel, new(SpaceBefore: 5)),
                    (1, new(LeftIndent: 64, FirstLineIndent: -18, LineSpacing: new(25, InPoints: true),
                        Bullet: new(SlideBulletKind.ArabicPeriod, StartAt: 3))))
            },
            Placeholders = master.Placeholders.Replace(parent, parent with
            {
                Formatting = parent.Formatting with
                {
                    Bounds = new(55, 130, 750, 310),
                    TextBody = new(LeftInset: 18, TopInset: 10, RightInset: 14, BottomInset: 8, AutoFit: fit, ColumnGap: 24)
                    {
                        Direction = SlideTextDirection.Rotate90, RightToLeftColumns = true
                    },
                    Paragraphs = Styles((1, new(SpaceAfter: 11)))
                }
            })
        };
        layout = layout with
        {
            Placeholders = layout.Placeholders.Replace(child, child with
            {
                Formatting = child.Formatting with
                {
                    TextBody = new(LeftInset: 0, Columns: 2),
                    Paragraphs = Styles((1, new(RightIndent: 17, Alignment: ParagraphAlignment.Right)))
                }
            })
        };
        PowerPointSdk.SetDesign(source, seed with { Masters = [master], Layouts = [layout] }, layout.Id);
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(0, 0, 1, 1))
        {
            Design = new(1, "obj", SlideInheritedFormatting.All)
            {
                TextBody = new(Anchor: SlideTextAnchor.Bottom, Wrap: false),
                Paragraphs = Styles((1, new(SpaceBefore: 9)))
            }
        };
        shape = shape.WithRichText(new([
            new SlideRichParagraph([new("Regional forecast")]) { Placeholder = new(0) },
            new SlideRichParagraph([new("Operating income")]) { Placeholder = new(1) },
            new SlideRichParagraph([new("Sensitivity assumptions")])
            {
                Placeholder = new(1, new(LeftIndent: 0, Bullet: new(SlideBulletKind.None)))
            }
        ]));
        var other = shape with
        {
            Id = Guid.NewGuid(), Design = shape.Design! with
            {
                TextBody = new(RightInset: 0) { Direction = SlideTextDirection.Horizontal, RightToLeftColumns = false }
            }
        };
        Apply(source, new SetSlides([
            new Slide(Guid.NewGuid(), null, [shape]) { Design = new(layout.Id) },
            new Slide(Guid.NewGuid(), null, [other]) { Design = new(layout.Id) }
        ]));

        using var saved = new MemoryStream();
        await source.SaveCopyAsync(saved, format);
        saved.Position = 0;
        if (format == WorksFormat.Pptx) CheckSlideSource(saved);
        saved.Position = 0;
        await using var opened = await PowerPointSdk.OpenAsync(saved, new("placeholder-layout" + DocumentStore.Extension(format)));
        var deck = PowerPointSdk.GetDocument(opened);
        var before = Assert.Single(deck.Slides[0].Objects);
        Assert.Equal(new SlideTextBox(0, 10, 14, 8, SlideTextAnchor.Bottom, false, SlideTextFit.ShrinkText, .9, .04,
            LatinFont: before.TextBox!.LatinFont, EastAsianFont: before.TextBox.EastAsianFont, Columns: 2, ColumnGap: 24)
        {
            Direction = SlideTextDirection.Rotate90, RightToLeftColumns = true
        }, before.TextBox);
        var second = before.RichText!.Paragraphs[1];
        Assert.Equal((64d, 17d, -18d, 9d, 11d), (second.LeftIndent, second.RightIndent, second.FirstLineIndent, second.SpaceBefore, second.SpaceAfter));
        Assert.Equal(ParagraphAlignment.Right, second.Alignment);
        Assert.Equal(25, second.LineSpacingPoints);
        Assert.Equal(SlideBulletKind.ArabicPeriod, second.Bullet);
        Assert.Equal(3, second.StartAt);
        var unbulleted = before.RichText.Paragraphs[2];
        Assert.Equal(SlideBulletKind.None, unbulleted.Bullet);
        Assert.Equal(0, unbulleted.LeftIndent);
        Assert.Equal(5, before.RichText.Paragraphs[0].SpaceBefore);

        var secondPage = deck.Slides[1];
        var local = Assert.Single(secondPage.Objects);
        Assert.Equal(SlideTextDirection.Horizontal, local.TextBox!.Direction);
        Assert.False(local.TextBox.RightToLeftColumns);
        Assert.Equal(SlideTextDirection.Horizontal, local.Design!.TextBody!.Direction);
        Assert.False(local.Design.TextBody.RightToLeftColumns);
        var localText = local.RichText! with
        {
            Paragraphs = local.RichText.Paragraphs.SetItem(1, local.RichText.Paragraphs[1] with { RightIndent = 0 })
        };
        Apply(opened, new SetSlides(deck.Slides.SetItem(1, secondPage with
        {
            Objects = [local.WithRichText(localText) with { TextBox = local.TextBox! with { BottomInset = 15 } }]
        })));

        var catalog = PowerPointSdk.GetDesign(opened)!;
        var loadedMaster = Assert.Single(catalog.Masters);
        var loadedPlaceholder = loadedMaster.Placeholders.Single(item => item.Index == 1);
        var changedMaster = loadedMaster with
        {
            Placeholders = loadedMaster.Placeholders.Replace(loadedPlaceholder, loadedPlaceholder with
            {
                Formatting = loadedPlaceholder.Formatting with
                {
                    TextBody = loadedPlaceholder.Formatting.TextBody! with
                    {
                        BottomInset = 28, RightInset = 36, Direction = SlideTextDirection.EastAsianVertical
                    }
                }
            }),
            BodyStyle = loadedMaster.BodyStyle! with
            {
                Paragraphs = loadedMaster.BodyStyle.Paragraphs!.SetItem(1,
                    loadedMaster.BodyStyle.Paragraphs[1] with { LeftIndent = 82, Bullet = new(SlideBulletKind.Character, "–") })
            }
        };
        Assert.True(PowerPointSdk.SetDesign(opened, catalog with { Masters = [changedMaster] }).Changed);
        var after = PowerPointSdk.GetDocument(opened);
        var inherited = after.Slides[0].Objects[0];
        var retained = after.Slides[1].Objects[0];
        Assert.Equal((0d, 36d, 28d), (inherited.TextBox!.LeftInset, inherited.TextBox.RightInset, inherited.TextBox.BottomInset));
        Assert.Equal((0d, 0d, 15d), (retained.TextBox!.LeftInset, retained.TextBox.RightInset, retained.TextBox.BottomInset));
        Assert.Equal(SlideTextDirection.EastAsianVertical, inherited.TextBox.Direction);
        Assert.True(inherited.TextBox.RightToLeftColumns);
        Assert.Equal(SlideTextDirection.Horizontal, retained.TextBox.Direction);
        Assert.False(retained.TextBox.RightToLeftColumns);
        Assert.Equal(82, retained.RichText!.Paragraphs[1].LeftIndent);
        Assert.Equal(0, retained.RichText.Paragraphs[1].RightIndent);
        Assert.Equal("–", retained.RichText.Paragraphs[1].BulletCharacter);
        Assert.Equal(SlideBulletKind.None, retained.RichText.Paragraphs[2].Bullet);
        Assert.Equal(0, retained.RichText.Paragraphs[2].LeftIndent);

        Apply(opened, new SetPresentationPageSize(after.Width * 2, after.Height * 2));
        var resized = PowerPointSdk.GetDocument(opened).Slides[1].Objects[0];
        Assert.Equal(30, resized.TextBox!.BottomInset);
        Assert.Equal(48, resized.TextBox.ColumnGap);
        Assert.Equal(164, resized.RichText!.Paragraphs[1].LeftIndent);
        Assert.Equal(50, resized.RichText.Paragraphs[1].LineSpacingPoints);
        Assert.True(opened.Undo());
        Assert.Same(after, PowerPointSdk.GetDocument(opened));
    }

    [Fact]
    public void NumberedLevelsKeepTheirCountersWhenAChildListStarts()
    {
        var formats = new SlideParagraphFormatting(Bullet: new(SlideBulletKind.ArabicPeriod, StartAt: 3));
        var nested = formats with { Bullet = new(SlideBulletKind.ArabicPeriod, StartAt: 1) };
        SlideRichParagraph Paragraph(string text, int level) => (level == 0 ? formats : nested).Apply(
            SlideRichParagraph.FromPlainText(text) with { Placeholder = new(level) });
        var text = new SlideRichText([Paragraph("Alpha", 0), Paragraph("First child", 1), Paragraph("Second child", 1),
            Paragraph("Beta", 0), Paragraph("New child", 1)]);
        var box = new SlideTextBox();
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(0, 0, 600, 400));
        var result = SlideRichTextLayout.Layout(shape, box, text,
            (runs, _) => new SlideTextMeasurement<string>(string.Concat(runs.Select(run => run.Text)), 10, 8, 10));
        Assert.Equal(["3.", "1.", "2.", "4.", "1."], result.Lines.Select(line => line.Measure.Content)
            .Where(value => value.EndsWith('.')));
    }

    private static void CheckSlideSource(Stream stream)
    {
        using (var native = Pptx.Open(stream, false))
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2021).Validate(native).Select(error => error.Description));
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
        using var page = zip.GetEntry("ppt/slides/slide1.xml")!.Open();
        var content = XElement.Load(page);
        var body = Assert.Single(content.Descendants(p + "txBody"));
        var box = body.Element(a + "bodyPr")!;
        Assert.Equal("b", (string?)box.Attribute("anchor"));
        Assert.Equal("none", (string?)box.Attribute("wrap"));
        Assert.Null(box.Attribute("lIns"));
        Assert.Null(box.Attribute("rIns"));
        Assert.Null(box.Attribute("numCol"));
        Assert.Null(box.Attribute("vert"));
        Assert.Null(box.Attribute("rtlCol"));
        Assert.Empty(box.Elements());
        var paragraphs = body.Elements(a + "p").Select(para => para.Element(a + "pPr")!).ToArray();
        Assert.Equal("1", (string?)paragraphs[1].Attribute("lvl"));
        Assert.Null(paragraphs[1].Attribute("marL"));
        Assert.Null(paragraphs[1].Element(a + "buAutoNum"));
        Assert.Equal("0", (string?)paragraphs[2].Attribute("marL"));
        Assert.NotNull(paragraphs[2].Element(a + "buNone"));
        using var secondPage = zip.GetEntry("ppt/slides/slide2.xml")!.Open();
        var reset = Assert.Single(XElement.Load(secondPage).Descendants(a + "bodyPr"));
        Assert.Equal("horz", (string?)reset.Attribute("vert"));
        Assert.Equal("0", (string?)reset.Attribute("rtlCol"));
    }

    private static ImmutableDictionary<int, SlideParagraphFormatting> Styles(params (int Level, SlideParagraphFormatting Format)[] styles) =>
        styles.ToImmutableDictionary(item => item.Level, item => item.Format);

    private static EditResult Apply(WorksSession session, DocumentEdit edit) => session.ApplyCommands(new(session.DocumentId,
        session.GetSnapshot().Revision, Guid.NewGuid(), "test", [edit]));
}
