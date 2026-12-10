using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordEditingProtectionTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace StrictW = "http://purl.oclc.org/ooxml/wordprocessingml/main";
    private const string Relationships = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string SettingsPart = "word/settings.xml";

    [Fact]
    public async Task EveryoneRangeGatesCommandsAndProjectionAndSurvivesNativeAndWorksReopen()
    {
        var first = TextParagraph.Create("Protected title");
        var second = TextParagraph.Create("Name: Ivy. Locked");
        const int start = 6, length = 3;
        await using var session = Open(first, second);
        var everyone = new TextEditableRange(Guid.NewGuid(), new(second.Id, start), new(second.Id, start + length));
        var named = new TextEditableRange(Guid.NewGuid(), new(first.Id, 0), new(first.Id, first.Text.Length), Group: null, Editor: "Guest");
        WordSdk.SetEditableRanges(session, [named, everyone]);
        WordSdk.ReplaceEditableText(session, first.Id, 0, 0, [new("A ")], "Guest");
        WordSdk.SetEditingProtection(session, new(TextEditingMode.ReadOnly));
        Assert.False(session.Undo());
        Denied(() => WordSdk.ReviseText(session, first.Id, 0, 1, [new("B")], "Guest"));
        Denied(() => WordSdk.ReviseText(session, second.Id, start - 1, length + 1, [new(" Kim")], "Guest"));
        Denied(() => WordSdk.SetEditableRanges(session, []));
        Assert.True(WordSdk.ReplaceEditableText(session, second.Id, start, length, [new("Celeste")], "Guest").Changed);
        Assert.Empty(WordSdk.GetRevisions(session));
        Assert.Equal(start + 7, WordSdk.GetEditableRanges(session).Single(range => range.Id == everyone.Id).End.Offset);
        Assert.True(session.Undo());
        Assert.Equal(second.Text, WordSdk.GetDocument(session).Paragraphs[1].Text);
        Assert.True(session.Redo());
        var project = WordSdk.GetDocument(session).Paragraphs;
        Denied(() => Apply(session, new ReplaceParagraphs(project.SetItem(1, project[1] with { Alignment = ParagraphAlignment.Center }))));
        Denied(() => Apply(session, new ReplaceParagraphs(project.SetItem(0, project[0] with { Runs = [new("Changed title")] }))));
        Assert.True(Apply(session, new ReplaceParagraphs(project.SetItem(1, project[1] with { Runs = [new("Name: Reva. Locked")] }),
            UseSuppliedPictures: true)).Changed);

        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format);
            if (format == EngineFormat.Docx)
            {
                using var validator = WordprocessingDocument.Open(new MemoryStream(bytes.ToArray()), false);
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2013).Validate(validator));
            }
            bytes.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(bytes, new WorksOpenOptions("ranges" + DocumentStore.Extension(format)));
            Assert.Equal(TextEditingMode.ReadOnly, WordSdk.GetEditingProtection(reopened)?.Mode);
            var targets = WordSdk.GetEditingTargets(reopened);
            Assert.Equal([named.Id, everyone.Id], targets.Select(target => target.Id));
            Assert.False(targets[0].CanEdit);
            Assert.True(targets[1].CanEdit);
            Assert.Equal(new TextRangePoint(second.Id, start + 4), targets[1].End);
            Assert.True(WordSdk.ReviseText(reopened, second.Id, start, 4, [new("Leo")], "Guest").Changed);
            Denied(() => WordSdk.ReviseText(reopened, first.Id, 1, 0, [new("Unauthorized")], "Guest"));
        }
    }

    [Fact]
    public async Task FormsModeAllowsFieldValuesAndKeepsDefinitionsAndBoundLockedFieldsProtected()
    {
        var first = TextParagraph.Create("Recipient: ");
        var second = TextParagraph.Create("Locked mirror: ");
        var third = TextParagraph.Create("Confirmed: ");
        await using var session = Open(first, second, third);
        Guid store = Guid.NewGuid();
        WordSdk.SetCustomXmlItem(session, new(store, "<form><name>Original</name></form>"));
        var binding = new TextControlBinding(store, "/form/name");
        var client = new TextContentControl(Guid.NewGuid(), TextControlKind.PlainText, "Recipient")
            { Text = "Original", Binding = binding, Required = true, Lock = TextControlLock.Control };
        var mirror = client with { Id = Guid.NewGuid(), Title = "Mirror", Lock = TextControlLock.Content };
        var check = new TextContentControl(Guid.NewGuid(), TextControlKind.CheckBox, "Confirm") { Checked = false };
        WordSdk.SetContentControl(session, first.Id, client, first.Text.Length);
        WordSdk.SetContentControl(session, second.Id, mirror, second.Text.Length);
        WordSdk.SetContentControl(session, third.Id, check, third.Text.Length);
        WordSdk.SetEditingProtection(session, new(TextEditingMode.FillForms));
        long revision = session.GetSnapshot().Revision;
        Denied(() => WordSdk.RemoveContentControl(session, first.Id, client.Id));
        Denied(() => WordSdk.SetContentControl(session, first.Id, client with { Title = "Changed" }));
        Denied(() => WordSdk.SetCustomXmlItem(session, new(store, "<form><name>Override</name></form>")));
        Denied(() => WordSdk.ReviseText(session, first.Id, 0, 0, [new("Changed label")], "Guest"));
        var failed = Assert.Throws<WorksSdkException>(() => WordSdk.FillContentControl(session, first.Id, client.Id, new(Text: "Visitor")));
        Assert.Contains("锁", failed.InnerException?.Message);
        Assert.Equal(revision, session.GetSnapshot().Revision);
        Assert.True(WordSdk.FillContentControl(session, third.Id, check.Id, new(Checked: true)).Changed);
        var fields = WordSdk.GetEditingTargets(session);
        Assert.Equal(3, fields.Length);
        Assert.False(fields[1].CanEdit);
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, EngineFormat.Docx);
        using (var docx = WordprocessingDocument.Open(new MemoryStream(output.ToArray()), false))
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2013).Validate(docx));
        output.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(output, new WorksOpenOptions("forms.docx"));
        Assert.Equal(TextEditingMode.FillForms, WordSdk.GetEditingProtection(reopened)?.Mode);
        Assert.True(WordSdk.FillContentControl(reopened, third.Id, check.Id, new(Checked: false)).Changed);
        Assert.Equal(client, WordSdk.GetDocument(session).Paragraphs[0].Runs.Single(run => run.ContentControl is not null).ContentControl);
    }

    [Fact]
    public async Task CommentAndRevisionModesRejectPlainEditsAndNoPartOfRejectedBatchCommits()
    {
        var paragraph = TextParagraph.Create("Review draft");
        await using var session = Open(paragraph);
        WordSdk.SetEditingProtection(session, new(TextEditingMode.Comments));
        Guid id = Guid.NewGuid();
        var comment = new AddTextComment(id, paragraph.Id, 0, 6, new(Guid.NewGuid(), "Guest", "Check the title."));
        var prohibited = new ReplaceParagraphs([paragraph with { Runs = [new("Unchecked")] }]);
        Denied(() => Apply(session, new EditBatch([comment, prohibited])));
        Assert.Empty(WordSdk.GetDocument(session).CommentThreads);
        Assert.True(Apply(session, comment).Changed);
        Assert.Single(WordSdk.GetDocument(session).CommentThreads);
        WordSdk.SetEditingProtection(session, null);
        WordSdk.SetEditingProtection(session, new(TextEditingMode.TrackedChanges));
        Assert.True(WordSdk.GetDocument(session).TrackTextRevisions);
        Assert.False(session.Undo());
        Denied(() => Apply(session, prohibited));
        Denied(() => WordSdk.SetRevisionTracking(session, false));
        Assert.True(WordSdk.ReviseText(session, paragraph.Id, 7, 5, [new("final")], "Guest").Changed);
        Assert.True(session.Undo());
        Assert.True(session.Redo());
        var revisions = WordSdk.GetRevisions(session);
        Assert.Equal(2, revisions.Length);
        Denied(() => WordSdk.ReviewRevisions(session, revisions.Select(revision => revision.Id).ToImmutableArray(), true));
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, EngineFormat.Docx);
        output.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(output, new WorksOpenOptions("tracking.docx"));
        Assert.Equal(TextEditingMode.TrackedChanges, WordSdk.GetEditingProtection(reopened)?.Mode);
        Assert.True(WordSdk.GetDocument(reopened).TrackTextRevisions);
        Assert.Equal(2, WordSdk.GetRevisions(reopened).Length);
    }

    [Theory]
    [InlineData("readOnly", TextEditingMode.ReadOnly)]
    [InlineData("futureMode", TextEditingMode.Unsupported)]
    public async Task NativeVerifierAndUnknownProtectionArePreservedAndCannotBeCleared(string nativeMode, TextEditingMode expected)
    {
        var paragraph = TextParagraph.Create("Confidential draft");
        await using var session = Open(paragraph);
        WordSdk.SetEditingProtection(session, new(TextEditingMode.ReadOnly));
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, EngineFormat.Docx);
        using (var archive = new ZipArchive(output, ZipArchiveMode.Update, leaveOpen: true))
        {
            var settings = archive.GetEntry("word/settings.xml")!;
            XElement root;
            using (var input = settings.Open()) root = XElement.Load(input);
            settings.Delete();
            var protection = root.Element(W + "documentProtection")!;
            protection.SetAttributeValue(W + "edit", nativeMode);
            protection.SetAttributeValue(W + "hash", "AAAAAA==");
            using var target = archive.CreateEntry("word/settings.xml").Open();
            root.Save(target);
        }
        output.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(output, new WorksOpenOptions("native.docx"));
        Assert.Equal(expected, WordSdk.GetEditingProtection(reopened)?.Mode);
        Assert.True(WordSdk.GetEditingProtection(reopened)?.RequiresNativeUnlock);
        Assert.Contains(reopened.Compatibility, notice => notice.Code is "DOC-EDIT-PROTECTION-NATIVE" or "DOC-EDIT-PROTECTION-PASSWORD");
        Denied(() => WordSdk.SetEditingProtection(reopened, null));
        Denied(() => WordSdk.SetEditingProtection(reopened, new(TextEditingMode.Comments)));
        Assert.False(WordSdk.GetEditingProtection(reopened)?.CanVerifyPassword);
        await AssertPasswordError("WORD_EDIT_PASSWORD_UNSUPPORTED", () => WordSdk.RemoveEditingProtectionAsync(reopened, "whatever"));
        Denied(() => WordSdk.ReviseText(reopened, paragraph.Id, 0, 1, [new("X")], "Guest"));
        using var work = new MemoryStream();
        await reopened.SaveCopyAsync(work, EngineFormat.Works);
        work.Position = 0;
        await using var saved = await WordSdk.OpenAsync(work, new WorksOpenOptions("native.jwork"));
        using var nativeAgain = new MemoryStream();
        await saved.SaveCopyAsync(nativeAgain, EngineFormat.Docx);
        nativeAgain.Position = 0;
        using var package = new ZipArchive(nativeAgain, ZipArchiveMode.Read);
        using var native = package.GetEntry("word/settings.xml")!.Open();
        var properties = XElement.Load(native).Element(W + "documentProtection")!;
        Assert.Equal(nativeMode, properties.Attribute(W + "edit")?.Value);
        Assert.Equal("AAAAAA==", properties.Attribute(W + "hash")?.Value);
    }

    [Theory]
    [InlineData(EngineFormat.Docx)]
    [InlineData(EngineFormat.Works)]
    public async Task PasswordProtectionReopensAndAuthenticatesRemoval(EngineFormat format)
    {
        const string password = "Proof-Edit-42";
        var paragraph = TextParagraph.Create("Restricted draft");
        await using var session = Open(paragraph);
        var rules = new TextEditingProtection(TextEditingMode.ReadOnly, RestrictFormatting: true);
        var setup = await WordSdk.SetEditingProtectionWithPasswordAsync(session, rules, password, expectedRevision: 0);
        Assert.True(setup.Changed);
        Assert.Equal(1, setup.Revision);
        Assert.True(WordSdk.GetEditingProtection(session)?.CanVerifyPassword);
        Assert.False(session.Undo());

        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, format);
        if (format == EngineFormat.Docx)
        {
            using var package = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true);
            var properties = ReadSettings(package).Element(W + "documentProtection")!;
            Assert.Equal("SHA-512", (string?)properties.Attribute(W + "algorithmName"));
            Assert.Equal(64, Convert.FromBase64String((string)properties.Attribute(W + "hashValue")!).Length);
            Assert.Equal(16, Convert.FromBase64String((string)properties.Attribute(W + "saltValue")!).Length);
            Assert.NotNull(properties.Attribute(W + "spinCount"));
            Assert.Null(properties.Attribute(W + "hash"));
            foreach (var part in package.Entries)
            {
                using var reader = new StreamReader(part.Open());
                Assert.DoesNotContain(password, await reader.ReadToEndAsync(), StringComparison.Ordinal);
            }
            using var validator = WordprocessingDocument.Open(new MemoryStream(output.ToArray()), false);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2013).Validate(validator));
        }
        else
        {
            Assert.DoesNotContain(password, Encoding.UTF8.GetString(output.ToArray()), StringComparison.Ordinal);
        }
        output.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(output, new WorksOpenOptions("restricted" + DocumentStore.Extension(format)));
        Assert.False(reopened.IsPasswordProtected);
        Assert.True(WordSdk.GetEditingProtection(reopened) is
            { IsActive: true, Mode: TextEditingMode.ReadOnly, RestrictFormatting: true, CanVerifyPassword: true });
        var baseline = reopened.GetSnapshot();
        Denied(() => WordSdk.ReplaceEditableText(reopened, paragraph.Id, 0, 0, [new("Rejected edit ")], "Guest"));
        Denied(() => WordSdk.SetEditingProtection(reopened, new(TextEditingMode.Comments)));
        Denied(() => Apply(reopened, new EditBatch([new SetTextEditingProtection(null),
            new ReplaceParagraphs([paragraph with { Runs = [new("Rejected batch")] }])])));
        await AssertPasswordError("WORD_EDIT_PASSWORD_INCORRECT", () => WordSdk.RemoveEditingProtectionAsync(reopened, "wrong-password"));
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WordSdk.RemoveEditingProtectionAsync(reopened, password,
                cancellationToken: canceled.Token));
        }
        Assert.Same(baseline, reopened.GetSnapshot());
        Assert.True((await WordSdk.RemoveEditingProtectionAsync(reopened, password, baseline.Revision)).Changed);
        Assert.Null(WordSdk.GetEditingProtection(reopened));
        Assert.False(reopened.Undo());
        Assert.True(WordSdk.ReplaceEditableText(reopened, paragraph.Id, 0, "Restricted".Length, [new("Approved")], "Owner").Changed);

        using var edited = new MemoryStream();
        await reopened.SaveCopyAsync(edited, format);
        edited.Position = 0;
        await using var validated = await WordSdk.OpenAsync(edited, new WorksOpenOptions("approved" + DocumentStore.Extension(format)));
        Assert.Null(WordSdk.GetEditingProtection(validated));
        Assert.Equal("Approved draft", Assert.Single(WordSdk.GetDocument(validated).Paragraphs).Text);
    }

    [Fact]
    public async Task CanceledSetupAndStaleOperationsDoNotChangeProtection()
    {
        const string password = "Proof-Edit-42";
        var paragraph = TextParagraph.Create("Original text");
        var protection = new TextEditingProtection(TextEditingMode.ReadOnly);
        await using var session = Open(paragraph);
        var initial = session.GetSnapshot();
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WordSdk.SetEditingProtectionWithPasswordAsync(
                session, protection, password, cancellationToken: canceled.Token));
        }
        Assert.Same(initial, session.GetSnapshot());
        WordSdk.ReplaceEditableText(session, paragraph.Id, 0, 0, [new("Edited ")], "Owner");
        var edited = session.GetSnapshot();
        var staleSetup = await Assert.ThrowsAsync<WorksSdkException>(() => WordSdk.SetEditingProtectionWithPasswordAsync(
            session, protection, password, expectedRevision: initial.Revision));
        Assert.Equal("REVISION_CONFLICT", staleSetup.Diagnostic.Code);
        Assert.Same(edited, session.GetSnapshot());
        Assert.Null(WordSdk.GetEditingProtection(session));

        Assert.True((await WordSdk.SetEditingProtectionWithPasswordAsync(session, protection, password, edited.Revision)).Changed);
        var locked = session.GetSnapshot();
        var staleRemoval = await Assert.ThrowsAsync<WorksSdkException>(() => WordSdk.RemoveEditingProtectionAsync(
            session, password, expectedRevision: edited.Revision));
        Assert.Equal("REVISION_CONFLICT", staleRemoval.Diagnostic.Code);
        Assert.Same(locked, session.GetSnapshot());
        Assert.True((await WordSdk.RemoveEditingProtectionAsync(session, password, locked.Revision)).Changed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportedNativeWordVerifierCanBeRemovedInPlaceWithIndependentPassword(bool strict)
    {
        const string password = "Example";
        const string salt = "AAECAwQFBgcICQoLDA0ODw==";
        XNamespace ns = strict ? StrictW : W;
        // Synthetic vectors use the ECMA-376 Example prehash and Microsoft ISO UTF-16LE password method.
        // https://c-rex.net/samples/ooxml/e1/Part4/OOXML_P4_DOCX_documentProtection_topic_ID0EJVTX.html
        // https://learn.microsoft.com/en-us/openspecs/office_file_formats/ms-offcrypto/1357ea58-646e-4483-92ef-95d718079d6f
        var nativeProtection = new XElement(ns + "documentProtection", new XAttribute(ns + "enforcement", "1"),
            new XAttribute(ns + "edit", strict ? "trackedChanges" : "readOnly"),
            strict
                ? new[] { new XAttribute(ns + "algorithmName", "SHA-256"), new XAttribute(ns + "hashValue", "RBfrBDvmJs4r9FsJY+sTRJL7JkajChkCvXc/nke2+2A="),
                    new XAttribute(ns + "saltValue", salt), new XAttribute(ns + "spinCount", 3) }
                : new[] { new XAttribute(ns + "cryptProviderType", "rsaFull"), new XAttribute(ns + "cryptAlgorithmClass", "hash"),
                    new XAttribute(ns + "cryptAlgorithmType", "typeAny"), new XAttribute(ns + "cryptAlgorithmSid", 4),
                    new XAttribute(ns + "hash", "0K68UVI1bfI+OWEfDhRUlF1UXrs="), new XAttribute(ns + "salt", salt),
                    new XAttribute(ns + "cryptSpinCount", 3) });
        var zoom = new XElement(ns + "zoom", new XAttribute(ns + "percent", "92"));
        var tabStop = new XElement(ns + "defaultTabStop", new XAttribute(ns + "val", "760"));
        string path = Path.Combine(Path.GetTempPath(), $"works-word-editing-{Guid.NewGuid():N}.docx");
        try
        {
            CreateExternalWord(path, ns, new XElement(ns + "settings", zoom, nativeProtection, tabStop));
            var original = Parts(path);
            await using var session = await WordSdk.OpenAsync(path);
            Assert.True(WordSdk.GetEditingProtection(session) is { IsActive: true, CanVerifyPassword: true });
            Assert.DoesNotContain(session.Compatibility, notice => notice.Code.StartsWith("DOC-EDIT-PROTECTION-", StringComparison.Ordinal));
            Assert.Equal(strict, WordSdk.GetDocument(session).TrackTextRevisions);
            await AssertPasswordError("WORD_EDIT_PASSWORD_INCORRECT", () => WordSdk.RemoveEditingProtectionAsync(session, "example"));
            Assert.True((await WordSdk.RemoveEditingProtectionAsync(session, password)).Changed);
            AssertNativeSave(session, path);
            Assert.True((await session.SaveAsync(path)).SourceCommitted);
            var saved = Parts(path);
            foreach (var (name, data) in original)
                if (name is not (SettingsPart or "_rels/.rels" or "[Content_Types].xml")) Assert.Equal(data, saved[name]);
            using (var package = ZipFile.OpenRead(path))
            {
                var settings = ReadSettings(package);
                Assert.Equal(ns + "settings", settings.Name);
                Assert.Equal("92", (string?)settings.Element(zoom.Name)?.Attribute(ns + "percent"));
                Assert.Equal("760", (string?)settings.Element(tabStop.Name)?.Attribute(ns + "val"));
                Assert.Equal(strict ? new[] { "zoom", "trackRevisions", "defaultTabStop" } : new[] { "zoom", "defaultTabStop" },
                    settings.Elements().Select(element => element.Name.LocalName).ToArray());
            }
            await using var reopened = await WordSdk.OpenAsync(path);
            Assert.Null(WordSdk.GetEditingProtection(reopened));
            Assert.Equal(strict, WordSdk.GetDocument(reopened).TrackTextRevisions);
            if (strict)
                WordSdk.SetRevisionTracking(reopened, false);
            var paragraph = Assert.Single(WordSdk.GetDocument(reopened).Paragraphs);
            Assert.True(WordSdk.ReplaceEditableText(reopened, paragraph.Id, paragraph.Text.Length, 0, [new(" approved")], "Owner").Changed);
            AssertNativeSave(reopened, path);
            Assert.True((await reopened.SaveAsync(path)).SourceCommitted);
            await using var verified = await WordSdk.OpenAsync(path);
            Assert.Equal("Native draft approved", Assert.Single(WordSdk.GetDocument(verified).Paragraphs).Text);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task PasswordSetupCreatesSettingsInStrictNativePackageAndKeepsUnrelatedParts()
    {
        const string password = "Proof-Edit-42";
        string path = Path.Combine(Path.GetTempPath(), $"works-word-editing-{Guid.NewGuid():N}.docx");
        try
        {
            CreateExternalWord(path, StrictW, settings: null);
            var original = Parts(path);
            await using var session = await WordSdk.OpenAsync(path);
            var paragraph = Assert.Single(WordSdk.GetDocument(session).Paragraphs);
            Assert.True((await WordSdk.SetEditingProtectionWithPasswordAsync(session, new(TextEditingMode.TrackedChanges), password)).Changed);
            AssertNativeSave(session, path);
            Assert.True((await session.SaveAsync(path)).SourceCommitted);

            var saved = Parts(path);
            Assert.Equal(original["word/document.xml"], saved["word/document.xml"]);
            Assert.Equal(original["proof/opaque.bin"], saved["proof/opaque.bin"]);
            using (var package = ZipFile.OpenRead(path))
            {
                var settings = ReadSettings(package);
                Assert.Equal(StrictW + "settings", settings.Name);
                Assert.Equal(new[] { "trackRevisions", "documentProtection" }, settings.Elements().Select(element => element.Name.LocalName));
                var protection = settings.Element(StrictW + "documentProtection")!;
                Assert.Equal("SHA-512", (string?)protection.Attribute(StrictW + "algorithmName"));
                Assert.DoesNotContain(password, settings.ToString(), StringComparison.Ordinal);
                using var relationships = package.GetEntry("word/_rels/document.xml.rels")!.Open();
                var settingsEdge = Assert.Single(XElement.Load(relationships).Elements());
                Assert.Equal("http://purl.oclc.org/ooxml/officeDocument/relationships/settings", (string?)settingsEdge.Attribute("Type"));
            }

            await using var reopened = await WordSdk.OpenAsync(path);
            var restored = Assert.Single(WordSdk.GetDocument(reopened).Paragraphs);
            Assert.Equal(paragraph.Id, restored.Id);
            Assert.True(WordSdk.GetEditingProtection(reopened) is { Mode: TextEditingMode.TrackedChanges, CanVerifyPassword: true });
            Assert.True((await WordSdk.RemoveEditingProtectionAsync(reopened, password)).Changed);
            AssertNativeSave(reopened, path);
            Assert.True((await reopened.SaveAsync(path)).SourceCommitted);
            using var validated = ZipFile.OpenRead(path);
            Assert.Equal(StrictW + "trackRevisions", Assert.Single(ReadSettings(validated).Elements()).Name);
        }
        finally { File.Delete(path); }
    }

    private static void CreateExternalWord(string path, XNamespace ns, XElement? settings)
    {
        XNamespace types = "http://schemas.openxmlformats.org/package/2006/content-types";
        XNamespace relationships = Relationships;
        string prefix = ns == StrictW ? "http://purl.oclc.org/ooxml/officeDocument/relationships/" :
            "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";
        const string mime = "application/vnd.openxmlformats-officedocument.wordprocessingml.";
        using var package = ZipFile.Open(path, ZipArchiveMode.Create);
        AddXml("[Content_Types].xml", new XElement(types + "Types",
            new XElement(types + "Default", new XAttribute("Extension", "rels"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(types + "Default", new XAttribute("Extension", "bin"), new XAttribute("ContentType", "application/octet-stream")),
            new XElement(types + "Override", new XAttribute("PartName", "/word/document.xml"), new XAttribute("ContentType", mime + "document.main+xml")),
            settings is null ? null : new XElement(types + "Override", new XAttribute("PartName", "/" + SettingsPart),
                new XAttribute("ContentType", mime + "settings+xml"))));
        AddXml("_rels/.rels", new XElement(relationships + "Relationships",
            new XElement(relationships + "Relationship", new XAttribute("Id", "rId1"), new XAttribute("Type", prefix + "officeDocument"),
                new XAttribute("Target", "word/document.xml"))));
        AddXml("word/document.xml", new XElement(ns + "document", new XElement(ns + "body",
            new XElement(ns + "p", new XElement(ns + "r", new XElement(ns + "t", "Native draft"))))));
        if (settings is not null)
        {
            AddXml(SettingsPart, settings);
            AddXml("word/_rels/document.xml.rels", new XElement(relationships + "Relationships",
                new XElement(relationships + "Relationship", new XAttribute("Id", "settings"), new XAttribute("Type", prefix + "settings"),
                    new XAttribute("Target", "settings.xml"))));
        }
        using var opaque = package.CreateEntry("proof/opaque.bin").Open();
        opaque.Write([0, 17, 26, 255]);

        void AddXml(string name, XElement element)
        {
            using var input = package.CreateEntry(name).Open();
            element.Save(input);
        }
    }

    private static XElement ReadSettings(ZipArchive package)
    {
        using var stream = package.GetEntry(SettingsPart)!.Open();
        return XElement.Load(stream);
    }

    private static Dictionary<string, byte[]> Parts(string path)
    {
        using var package = ZipFile.OpenRead(path);
        return package.Entries.ToDictionary(part => part.FullName, part =>
        {
            using var input = part.Open();
            using var output = new MemoryStream();
            input.CopyTo(output);
            return output.ToArray();
        });
    }

    private static void AssertNativeSave(WorksSession session, string path)
    {
        var preview = session.PreviewSave(path);
        Assert.False(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == "DOC-PACKAGE-PRESERVED");
    }

    private static WorksSession Open(params TextParagraph[] paragraphs) =>
        WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), paragraphs.ToImmutableArray(), new PageSetup()));

    private static EditResult Apply(WorksSession session, DocumentEdit edit) =>
        session.ApplyCommands(new ApplyRequest(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "Guest", [edit]));

    private static void Denied(Action edit) =>
        Assert.Equal("PERMISSION_DENIED", Assert.Throws<WorksSdkException>(edit).Diagnostic.Code);

    private static async Task AssertPasswordError(string code, Func<Task> edit) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<WorksSdkException>(edit)).Diagnostic.Code);
}
