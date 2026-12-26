using System.Collections.Immutable;
using Jalium.Works.Pdf;
using Jalium.Works.Sdk;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using ModelPdf = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class PdfAnnotationTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public async Task CropAndRotationPreservePlacementAndUnrelatedPageLinks(int rotation)
    {
        var document = PdfFixture(rotation);
        var bounds = new PdfAnnotationBox(.151, .209, .497, .262);
        var updated = await Edit(document, new PdfAnnotationEdit.Add(1,
            new(PdfAnnotationKind.Highlight, bounds, "第一个批注", "编辑者")));

        Assert.Empty((await Read(document)).Annotations);
        var reopened = Assert.Single((await Read(updated)).Annotations);
        Assert.Equal("第一个批注", reopened.Contents);
        Assert.Equal("编辑者", reopened.Author);
        Assert.Equal(PdfAnnotationKind.Highlight, reopened.Kind);
        Assert.Equal(bounds.Left, reopened.Bounds.Left, 5);
        Assert.Equal(bounds.Top, reopened.Bounds.Top, 5);
        Assert.Equal(bounds.Right, reopened.Bounds.Right, 5);
        Assert.Equal(bounds.Bottom, reopened.Bounds.Bottom, 5);
        using var file = PdfReader.Open(new MemoryStream(updated.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        Assert.Equal(2, file.PageCount);
        Assert.Equal(rotation, file.Pages[0].Rotate);
        var entries = file.Pages[0].Elements.GetArray("/Annots")!.Elements;
        Assert.Equal("/Link", entries.GetDictionary(0)!.Elements.GetName("/Subtype"));
        var linkDestination = entries.GetDictionary(0)!.Elements.GetArray("/Dest")!.Elements.GetReference(0);
        Assert.Equal(file.Pages[1].Reference!.ObjectID, linkDestination!.ObjectID);
        var highlight = entries.GetDictionary(1)!.Elements;
        Assert.Equal(8, highlight.GetArray("/QuadPoints")!.Elements.Count);
        Assert.NotNull(highlight.GetDictionary("/AP")!.Elements.GetDictionary("/N")!.Stream);
    }

    [Fact]
    public async Task StandardMarkupKindsRetainAppearancesAuthorsAndRepliesAfterReopen()
    {
        var source = PdfFixture(90);
        foreach (var kind in Enum.GetValues<PdfAnnotationKind>())
        {
            var bounds = new PdfAnnotationBox(.22, .34, .52, .49);
            ImmutableArray<PdfAnnotationPoint> ink = kind == PdfAnnotationKind.Ink ? [new(.24, .36), new(.41, .45), new(.49, .38)] : [];
            source = await Edit(source, new PdfAnnotationEdit.Add(1, new(kind, bounds, kind.ToString(), "编辑者", ink)));
        }
        var items = (await Read(source)).Annotations;
        Assert.Equal(Enum.GetValues<PdfAnnotationKind>(), items.Select(item => item.Kind));
        var note = items[0];
        var reply = await Edit(source, new PdfAnnotationEdit.Reply(note.Address, "已处理", "审阅者"));
        items = (await Read(reply)).Annotations;
        var savedReply = items[^1];
        Assert.Equal(items[0].Address, savedReply.ReplyTo);
        Assert.Equal("审阅者", savedReply.Author);
        Assert.Empty((await Read(reply, 2)).Annotations);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Edit(reply, new PdfAnnotationEdit.Remove(items[0].Address)));

        var changed = await Edit(reply, new PdfAnnotationEdit.Update(items[0].Address, "更新正文", "王编辑"));
        var loaded = (await Read(changed)).Annotations;
        Assert.Equal("更新正文", loaded[0].Contents);
        Assert.Equal("王编辑", loaded[0].Author);
        Assert.Equal(note.Bounds, loaded[0].Bounds);
        Assert.Equal(loaded[0].Address, loaded[^1].ReplyTo);
        var withoutReply = await Edit(changed, new PdfAnnotationEdit.Remove(loaded[^1].Address));
        Assert.Equal(5, (await Read(withoutReply)).Annotations.Length);

        using var file = PdfReader.Open(new MemoryStream(changed.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        var entries = file.Pages[0].Elements.GetArray("/Annots")!.Elements;
        for (int i = 1; i < entries.Count; i++)
            Assert.NotNull(entries.GetDictionary(i)!.Elements.GetDictionary("/AP")!.Elements.GetDictionary("/N")!.Stream);
        var inkList = entries.GetDictionary(4)!.Elements.GetArray("/InkList");
        Assert.Equal(6, inkList!.Elements.GetArray(0)!.Elements.Count);
        Assert.Equal("/Approved", entries.GetDictionary(5)!.Elements.GetName("/Name"));
        Assert.Equal("/R", entries.GetDictionary(6)!.Elements.GetName("/RT"));
    }

    [Fact]
    public async Task RejectsInvalidCoordinatePageAndSignedMaterialBeforeWriting()
    {
        var source = PdfFixture(0);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Edit(source,
            new PdfAnnotationEdit.Add(2, new(PdfAnnotationKind.Note, new(-.2, .1, .4, .5)))));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Read(source, 0));
        await Assert.ThrowsAsync<ArgumentException>(() => Edit(source,
            new PdfAnnotationEdit.Add(1, new(PdfAnnotationKind.Ink, new(.1, .1, .2, .2), Stroke: [new(.6, .7)]))));
        var certified = PdfFixture(0, certification: true);
        Assert.False((await Read(certified)).CanEdit);
        await Assert.ThrowsAsync<NotSupportedException>(() => Edit(certified,
            new PdfAnnotationEdit.Add(1, new(PdfAnnotationKind.Note, new(.2, .2, .4, .4)))));
    }

    [Fact]
    public async Task RemoteAnnotationSearchResolvesTheReplyOnTheOriginalRotatedPage()
    {
        var source = await Edit(PdfFixture(270), new PdfAnnotationEdit.Add(1,
            new(PdfAnnotationKind.Highlight, new(.25, .48, .52, .53), "核对预算", "审阅人")));
        var root = Assert.Single((await Read(source)).Annotations);
        var pdf = await Edit(source, new PdfAnnotationEdit.Reply(root.Address, "👩‍💻预算已确认", "林锐"));
        await using var session = PdfSdk.FromDocument(pdf);
        var documentId = Guid.NewGuid();
        var notes = await PdfSdk.ReadAnnotationsAsync(session, 1);
        var reply = PdfReviewMessages.Project(documentId, notes).Single(row => row.Annotation.ReplyTo.HasValue);
        var location = new RemoteSearchLocation(RemoteSearchLocationKind.PdfAnnotation, reply.MessageId,
            reply.ThreadId, Start: "👩‍💻".Length, Length: 2) { PageNumber = 1 };
        var navigation = new RemoteSearchNavigation(documentId, 3, pdf.Id, location);
        var match = Assert.IsType<PdfAnnotationMatch>(await PdfSdk.ResolveAnnotationSearchResultAsync(session, navigation));
        Assert.Equal("预算", match.MatchedText);
        Assert.Equal("林锐", match.Annotation.Author);
        Assert.Equal(root.Address, match.Root.Address);
        Assert.Equal(reply.Annotation.Bounds, match.Annotation.Bounds);
        foreach (var invalid in new[] { location with { ContainerId = Guid.NewGuid() }, location with { PageNumber = 2 },
            location with { PageNumber = 9 }, location with { Start = 0 }, location with { TargetId = Guid.NewGuid() } })
            Assert.Null(await PdfSdk.ResolveAnnotationSearchResultAsync(session, navigation with { Location = invalid }));
        Assert.Null(await PdfSdk.ResolveAnnotationSearchResultAsync(session, navigation with { DocumentId = Guid.NewGuid() }));
        Assert.Null(await PdfSdk.ResolveAnnotationSearchResultAsync(session, navigation with { ModelId = Guid.NewGuid() }));
        var missing = notes with { Annotations = [reply.Annotation] };
        Assert.Empty(PdfReviewMessages.Project(documentId, missing));
        var hidden = notes with { Annotations = [root with { IsVisible = false }, reply.Annotation] };
        Assert.Empty(PdfReviewMessages.Project(documentId, hidden));
        Assert.Null(PdfReviewMessages.Resolve(pdf.Id, navigation, hidden));
        var cycle = notes with { Annotations = [root with { ReplyTo = reply.Annotation.Address }, reply.Annotation] };
        Assert.Empty(PdfReviewMessages.Project(documentId, cycle));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => PdfAnnotationFile.SearchPages(pdf, canceled.Token).ToArray());
    }

    private static async Task<PdfPageAnnotations> Read(ModelPdf document, int page = 1)
    {
        await using var session = PdfSdk.FromDocument(document);
        return await PdfSdk.ReadAnnotationsAsync(session, page);
    }

    private static async Task<ModelPdf> Edit(ModelPdf document, PdfAnnotationEdit edit)
    {
        await using var session = PdfSdk.FromDocument(document);
        return await PdfSdk.EditAnnotationsAsync(session, edit);
    }

    private static ModelPdf PdfFixture(int rotation, bool certification = false)
    {
        using var document = new PdfDocument();
        var page = document.AddPage();
        document.AddPage();
        page.MediaBox = new PdfRectangle(new XPoint(0, 0), new XPoint(480, 780));
        page.CropBox = new PdfRectangle(new XPoint(20, 43), new XPoint(411, 712));
        page.Rotate = rotation;
        page.AddDocumentLink(new PdfRectangle(new XPoint(30, 370), new XPoint(65, 390)), 2);
        if (certification) document.Internals.Catalog.Elements.SetValue("/Perms", new PdfDictionary(document));
        using var stream = new MemoryStream();
        document.Save(stream, false);
        return new ModelPdf(Guid.NewGuid(), ImmutableArray.Create(stream.ToArray()));
    }
}
