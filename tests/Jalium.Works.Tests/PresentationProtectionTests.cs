using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using NativeDeck = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class PresentationProtectionTests
{
    [Theory]
    [InlineData(Format.Ppsx)]
    [InlineData(Format.Ppsm)]
    [InlineData(Format.Pptx)]
    [InlineData(Format.Pptm)]
    public async Task FinalPublicationIsNativeRevisionBoundAndLeavesAnEditableSource(Format format)
    {
        await using var author = PowerPointSdk.Create();
        var before = author.GetSnapshot();
        var dirty = author.IsDirty;
        using var published = new MemoryStream();
        Assert.False(PowerPointSdk.PreviewFinalCopy(author, before.Revision, format).RequiresConfirmation);
        var receipt = await PowerPointSdk.SaveFinalCopyAsync(author, published, before.Revision, format);
        Assert.False(receipt.SourceCommitted);
        Assert.Equal(dirty, author.IsDirty);
        Assert.Same(before.Document, author.GetSnapshot().Document);
        published.Position = 0;
        using (var package = NativeDeck.Open(published, false))
        {
            Assert.Empty(new OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Office2019).Validate(package));
            var property = Assert.Single(package.CustomFilePropertiesPart!.Properties!.ChildElements);
            Assert.Equal("_MarkAsFinal", property.GetAttribute("name", "").Value);
            Assert.Equal("true", property.InnerText);
        }
        published.Position = 0;
        await using var view = await PowerPointSdk.OpenAsync(published, new("misleading.txt"));
        Assert.True(PowerPointSdk.GetProtection(view).IsMarkedAsFinal);
        Assert.Equal(format, view.SourceFormat);
        Assert.Empty(view.Compatibility);
        AssertReadOnly(view);
        Assert.NotEmpty(PowerPointSdk.GetSlideShowOrder(view));
        using var exact = new MemoryStream();
        await view.SaveCopyAsync(exact, format);
        Assert.Equal(published.ToArray(), exact.ToArray());
        using var editableFormat = new MemoryStream();
        await view.SaveCopyAsync(editableFormat, Format.Works);
        editableFormat.Position = 0;
        await using var native = await PowerPointSdk.OpenAsync(editableFormat, new("final.jwork"));
        AssertReadOnly(native);
        Assert.Contains(view.PreflightSave(Format.Odp).Notices, n => n.Code == "PPT-FINAL-FLAG");
        Assert.True(author.ApplyCommands(Edit(author)).Changed);
        using var stale = new MemoryStream();
        var error = await Assert.ThrowsAsync<WorksSdkException>(() =>
            PowerPointSdk.SaveFinalCopyAsync(author, stale, before.Revision, format));
        Assert.Equal("REVISION_CONFLICT", error.Diagnostic.Code);
        Assert.Equal(0, stale.Length);
        Assert.True(author.Undo());
    }

    [Fact]
    public async Task FinalFlagIsIndependentOfTheOpenPassword()
    {
        await using var author = PowerPointSdk.Create();
        using var bytes = new MemoryStream();
        var password = Guid.NewGuid().ToString("N");
        await PowerPointSdk.SaveFinalCopyAsync(author, bytes, author.GetSnapshot().Revision, password: password);
        bytes.Position = 0;
        var denied = await Assert.ThrowsAsync<WorksSdkException>(() => PowerPointSdk.OpenAsync(bytes, new("protected.ppsx")));
        Assert.Equal("OFFICE_PASSWORD_REQUIRED", denied.Diagnostic.Code);
        bytes.Position = 0;
        await using var opened = await PowerPointSdk.OpenProtectedAsync(bytes, new("protected.ppsx"), password);
        Assert.True(PowerPointSdk.GetProtection(opened) is { HasOpenPassword: true, IsMarkedAsFinal: true, HasModificationPassword: false });
        AssertReadOnly(opened);
    }

    [Theory]
    [InlineData(Format.Pptx)]
    [InlineData(Format.Potx)]
    [InlineData(Format.Ppsm)]
    public async Task NativeVerifierRequiresReadOnlyAccessAndCannotBeDroppedByRebuilding(Format format)
    {
        var bytes = await Package(format, modify: true, signature: true);
        await using var view = await PowerPointSdk.OpenAsync(new MemoryStream(bytes), new("locked.pptx"));
        var info = PowerPointSdk.GetProtection(view);
        Assert.True(info is { HasModificationPassword: true, IsMarkedAsFinal: false, HasOpenPassword: false,
            SignatureStatus: PresentationSignatureStatus.PresentUnverified });
        AssertReadOnly(view);
        var model = PowerPointSdk.GetDocument(view);
        await using var fromModel = PowerPointSdk.FromDocument(model);
        AssertReadOnly(fromModel);
        Assert.Throws<UnauthorizedAccessException>(() => new SetSlides(model.Slides).ApplyChecked(model));
        Assert.Throws<EditConflictException>(() => PresentationReconciliation.Merge(model, model, model));
        if (format == Format.Potx) Assert.Throws<UnauthorizedAccessException>(() => PowerPointSdk.CreateFromTemplate(view));
        using var exact = new MemoryStream();
        await view.SaveCopyAsync(exact, format);
        Assert.Equal(bytes, exact.ToArray());
        Assert.Equal(SavePreflightState.Unsupported, view.PreflightSave(Format.Works).State);
        using var blocked = new MemoryStream();
        await Assert.ThrowsAsync<WorksSdkException>(() => view.SaveCopyAsync(blocked, Format.Works, allowLoss: true));
        await Assert.ThrowsAsync<WorksSdkException>(() => PowerPointSdk.SaveFinalCopyAsync(view, blocked, view.GetSnapshot().Revision));
        Assert.Equal(0, blocked.Length);
    }

    [Fact]
    public async Task SignedSourceAndIndependentUnsignedCopyReportTheirOwnEvidence()
    {
        var bytes = await Package(Format.Pptx, signature: true);
        await using var author = await PowerPointSdk.OpenAsync(new MemoryStream(bytes), new("signed.pptx"));
        Assert.Equal(PresentationSignatureStatus.PresentUnverified, PowerPointSdk.GetProtection(author).SignatureStatus);
        var revision = author.GetSnapshot().Revision;
        Assert.Contains(PowerPointSdk.PreviewFinalCopy(author, revision).Notices, n => n.Code == "OOXML-SIGNATURE");
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<WorksSdkException>(() => PowerPointSdk.SaveFinalCopyAsync(author, output, revision));
        Assert.Equal(0, output.Length);
        await PowerPointSdk.SaveFinalCopyAsync(author, output, revision, allowLoss: true);
        output.Position = 0;
        await using var copy = await PowerPointSdk.OpenAsync(output, new("final.ppsx"));
        Assert.Equal(PresentationSignatureStatus.NoneDetected, PowerPointSdk.GetProtection(copy).SignatureStatus);
        Assert.Equal(PresentationSignatureStatus.PresentUnverified, PowerPointSdk.GetProtection(author).SignatureStatus);
    }

    [Theory]
    [InlineData(Format.Pptx, false)]
    [InlineData(Format.Ppsx, true)]
    [InlineData(Format.Ppsm, true)]
    public async Task OpeningForShowIsAnIndependentSessionAndHonorsActualFileType(Format format, bool autoShow)
    {
        var bytes = await Package(format);
        string path = Path.Combine(Path.GetTempPath(), $"works-{Guid.NewGuid():N}.pptx");
        try
        {
            await File.WriteAllBytesAsync(path, bytes);
            var launched = await DocumentStore.OpenFileAsync(path, null, default, readOnlySlideShows: true);
            Assert.Equal(autoShow, launched.IsReadOnly);
            await using var view = await PowerPointSdk.OpenForShowAsync(path);
            Assert.Equal(autoShow, PowerPointSdk.GetProtection(view).IsSlideShowFile);
            AssertReadOnly(view);
            Assert.Equal(SavePreflightState.ReadOnly, view.PreflightSave(path).State);
            await Assert.ThrowsAsync<WorksSdkException>(() => view.SaveAsync(path, new(Overwrite: true)));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            await using var author = await PowerPointSdk.OpenAsync(path);
            Assert.False(PowerPointSdk.GetProtection(author).IsReadOnly);
            Assert.True(author.ApplyCommands(Edit(author)).Changed);
            await using var streamed = await PowerPointSdk.OpenForShowAsync(new MemoryStream(bytes), new("stream.pptx"));
            AssertReadOnly(streamed);
        }
        finally { File.Delete(path); }
    }

    private static async Task<byte[]> Package(Format format, bool modify = false, bool signature = false)
    {
        await using var author = PowerPointSdk.Create();
        using var bytes = new MemoryStream();
        await author.SaveCopyAsync(bytes, format);
        if (modify || signature)
        {
            using var zip = new ZipArchive(bytes, ZipArchiveMode.Update, true);
            if (modify)
            {
                var main = zip.GetEntry("ppt/presentation.xml")!;
                XElement root;
                using (var input = main.Open()) root = XElement.Load(input);
                root.Add(new XElement(root.Name.Namespace + "modifyVerifier", new XAttribute("algorithmName", "unknown")));
                using var output = main.Open();
                output.SetLength(0);
                root.Save(output);
            }
            if (signature)
            {
                using var marker = zip.CreateEntry("_xmlsignatures/sig1.xml").Open();
                new XElement("Signature").Save(marker);
            }
        }
        return bytes.ToArray();
    }

    private static ApplyRequest Edit(WorksSession session)
    {
        var deck = PowerPointSdk.GetDocument(session);
        return new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "publisher",
            [new SetSlides(deck.Slides.SetItem(0, deck.Slides[0] with { Notes = "修改讲者备注" }))]);
    }

    private static void AssertReadOnly(WorksSession session)
    {
        var snapshot = session.GetSnapshot();
        Assert.Equal(WorksSessionState.ReadOnly, session.State);
        Assert.True(PowerPointSdk.GetProtection(session).IsReadOnly);
        Assert.Equal("PERMISSION_DENIED", Assert.Throws<WorksSdkException>(() => session.ApplyCommands(Edit(session))).Diagnostic.Code);
        Assert.Equal("PERMISSION_DENIED", Assert.Throws<WorksSdkException>(() => session.Undo()).Diagnostic.Code);
        Assert.Equal("PERMISSION_DENIED", Assert.Throws<WorksSdkException>(() => session.Redo()).Diagnostic.Code);
        var engine = session.GetEditorSession();
        Assert.Throws<InvalidOperationException>(() => engine.Execute(Edit(session).Edits[0]));
        Assert.Throws<InvalidOperationException>(() => engine.Undo());
        Assert.Throws<InvalidOperationException>(() => engine.Redo());
        Assert.Same(snapshot.Document, session.GetSnapshot().Document);
        Assert.Equal(snapshot.Revision, session.GetSnapshot().Revision);
    }
}
