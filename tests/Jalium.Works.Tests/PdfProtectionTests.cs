using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using Jalium.Works.Sdk;
using PdfSharp.Pdf.IO;
using PdfFileReader = PdfSharp.Pdf.IO.PdfReader;

namespace Jalium.Works.Tests;

public sealed class PdfProtectionTests
{
    private const string Marker = "Synthetic protected page 0.23";

    [Theory]
    [InlineData(PdfEncryptionAlgorithm.Aes128)]
    [InlineData(PdfEncryptionAlgorithm.Aes256)]
    public async Task AuthenticatedReadHonorsUserPermissionsAndKeepsTheEncryptedSource(PdfEncryptionAlgorithm algorithm)
    {
        await using var plain = PdfSdk.FromDocument(await Fixture());
        var options = new PdfProtectionOptions(algorithm, PdfPrintPermission.LowResolution, AllowFormFilling: true);
        var secured = await PdfSdk.ProtectCopyAsync(plain, "fixture-reader".AsMemory(), "fixture-owner".AsMemory(), options);
        Assert.False(secured.Bytes.AsSpan().SequenceEqual(PdfSdk.GetDocument(plain).Bytes.AsSpan()));
        Assert.False(NativePdfStructure.TryValidateProtectedInput(secured.Bytes.AsMemory()));
        await Assert.ThrowsAsync<NotSupportedException>(() => PdfPageComposer.GetPageCountAsync(secured));
        await Assert.ThrowsAsync<NotSupportedException>(() => PdfPageComposer.ComposeAsync([secured], [new(0, 1)], "Protected"));
        await using var untrusted = PdfSdk.FromDocument(secured);

        Assert.Equal(PdfAccessError.PasswordRequired, (await Assert.ThrowsAsync<PdfAccessException>(() =>
            PdfReadAccess.OpenAsync(secured.Bytes, null, default))).Error);
        Assert.Equal(PdfAccessError.InvalidPassword, (await Assert.ThrowsAsync<PdfAccessException>(() =>
            PdfSdk.AuthorizeAsync(untrusted, "wrong-key".AsMemory()))).Error);
        Assert.Equal(PdfAccessError.PasswordRequired, (await Assert.ThrowsAsync<PdfAccessException>(() =>
            DocumentOutput.ReadPdfTextAsync(secured.Bytes, 1))).Error);
        Assert.Equal(PdfAccessError.PasswordRequired, (await Assert.ThrowsAsync<PdfAccessException>(() =>
            DocumentOutput.FindPdfAsync(secured.Bytes, Marker))).Error);
        Assert.Equal(PdfAccessError.PasswordRequired, (await Assert.ThrowsAsync<PdfAccessException>(() =>
            DocumentOutput.RenderPdfAsync(untrusted.GetSnapshot(), "Synthetic"))).Error);

        char[] credential = "fixture-reader".ToCharArray();
        var accessTask = PdfSdk.AuthorizeAsync(untrusted, credential.AsMemory());
        Array.Clear(credential);
        using var reader = await accessTask;
        Assert.Equal(PdfAccessRole.User, reader.Info.Role);
        Assert.Equal(1, reader.Info.PageCount);
        Assert.False(reader.Info.MayExtract);
        Assert.True(reader.Info.MayPrint);
        Assert.False(reader.Info.MayPrintHighQuality);
        Assert.True(reader.Info.MayFillForms);
        Assert.False(reader.Info.MayAnnotate);
        Assert.Equal(PdfAccessError.PermissionDenied, (await Assert.ThrowsAsync<PdfAccessException>(() =>
            reader.ReadPageTextAsync(1))).Error);
        Assert.Equal(PdfAccessError.PermissionDenied, (await Assert.ThrowsAsync<PdfAccessException>(() =>
            reader.FindTextAsync(Marker))).Error);

        using var owner = await PdfSdk.AuthorizeAsync(untrusted, "fixture-owner".AsMemory());
        Assert.Equal(PdfAccessRole.Owner, owner.Info.Role);
        Assert.True(owner.Info.MayPrintHighQuality);
        Assert.Contains(Marker, await owner.ReadPageTextAsync(1));
        Assert.Equal(1, Assert.Single(await owner.FindTextAsync("protected page")).PageNumber);
        owner.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => owner.ReadPageTextAsync(1));

        using var copied = new MemoryStream();
        await untrusted.SaveCopyAsync(copied, Engine.DocumentFormat.Pdf);
        Assert.True(secured.Bytes.AsSpan().SequenceEqual(copied.ToArray()));
    }

    [Theory]
    [InlineData(PdfEncryptionAlgorithm.Aes128)]
    [InlineData(PdfEncryptionAlgorithm.Aes256)]
    public async Task EmptyUserCredentialStillChecksPermissionsAndRequiresExplicitAuthorization(PdfEncryptionAlgorithm algorithm)
    {
        await using var source = PdfSdk.FromDocument(await Fixture());
        var encrypted = await PdfSdk.ProtectCopyAsync(source, ReadOnlyMemory<char>.Empty, "owner-only".AsMemory(),
            new(algorithm, AllowExtraction: true));
        Assert.True(NativePdfStructure.TryValidateProtectedInput(encrypted.Bytes.AsMemory()));
        Assert.False(NativePdfStructure.TryReadUnencrypted(encrypted.Bytes.AsMemory(), out _));
        await using var session = PdfSdk.FromDocument(encrypted);
        Assert.Equal(PdfAccessError.PasswordRequired, (await Assert.ThrowsAsync<PdfAccessException>(() =>
            DocumentOutput.ReadPdfTextAsync(encrypted.Bytes, 1))).Error);
        Assert.Equal(PdfAccessError.PasswordRequired, (await Assert.ThrowsAsync<PdfAccessException>(() =>
            DocumentOutput.FindPdfAsync(encrypted.Bytes, Marker))).Error);
        Assert.Equal(PdfAccessError.PasswordRequired, (await Assert.ThrowsAsync<PdfAccessException>(() =>
            DocumentOutput.RecoverPdfTextAsync(session.GetSnapshot()))).Error);
        Assert.Equal(PdfAccessError.PasswordRequired, (await Assert.ThrowsAsync<PdfAccessException>(() =>
            DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Protected fixture"))).Error);
        Assert.Equal(PdfAccessError.PasswordRequired, (await Assert.ThrowsAsync<PdfAccessException>(() =>
            PdfReadAccess.OpenAsync(encrypted.Bytes, null, default))).Error);
        Assert.Equal(PdfAccessError.InvalidPassword, (await Assert.ThrowsAsync<PdfAccessException>(() =>
            PdfSdk.AuthorizeAsync(session, "not-the-empty-password".AsMemory()))).Error);
        using var user = await PdfSdk.AuthorizeAsync(session, ReadOnlyMemory<char>.Empty);
        Assert.Equal(PdfAccessRole.User, user.Info.Role);
        Assert.False(user.Info.MayPrint);
        Assert.Contains(Marker, await user.ReadPageTextAsync(1));
        await Assert.ThrowsAsync<NotSupportedException>(() => PdfSdk.ReadNavigationAsync(session));
        await Assert.ThrowsAsync<NotSupportedException>(() => PdfSdk.ValidateSignaturesAsync(session));
        await Assert.ThrowsAsync<NotSupportedException>(() => PdfSdk.ReadFormAsync(session));
        await Assert.ThrowsAsync<NotSupportedException>(() => PdfPageComposer.GetPageCountAsync(encrypted));
        Assert.Equal("FEATURE_UNSUPPORTED", (await Assert.ThrowsAsync<WorksSdkException>(() =>
            PdfSdk.ComposePagesAsync([encrypted], [new(0, 1)], "Protected fixture"))).Diagnostic.Code);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            PdfSdk.ProtectCopyAsync(session, "new-reader".AsMemory(), "new-owner".AsMemory()));
    }

    [Fact]
    public async Task Aes256RejectsPreparedOwnerCredentialsThatMatchTheReaderOrBecomeEmpty()
    {
        await using var source = PdfSdk.FromDocument(await Fixture());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            PdfSdk.ProtectCopyAsync(source, "reader".AsMemory(), "ｒｅａｄｅｒ".AsMemory()));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            PdfSdk.ProtectCopyAsync(source, "reader".AsMemory(), "\u00AD".AsMemory()));
        string expandingPrefix = new('\ufdfa', 8);
        await Assert.ThrowsAsync<ArgumentException>(() => PdfSdk.ProtectCopyAsync(source,
            (expandingPrefix + "س").AsMemory(), (expandingPrefix + "ص").AsMemory()));
    }

    [Theory]
    [InlineData("I\u00adX", "IX")]
    [InlineData("Cafe\u0301\u00a0ＰＤＦ", "Café PDF")]
    [InlineData("A\u200bB", "A B")]
    [InlineData("文本鍵", "文本鍵")]
    [InlineData("鍵\U00020000", "鍵\U00020000")]
    [InlineData("ا١٢ب", "ا١٢ب")]
    public void Aes256PasswordPreparationMapsAndNormalizesBeforeEncoding(string password, string expected)
    {
        Span<byte> prepared = stackalloc byte[127];
        Assert.True(NativePdfSaslPrep.TryEncode(password, allowUnicode: true, prepared, out int length));
        Assert.Equal(expected, System.Text.Encoding.UTF8.GetString(prepared[..length]));
    }

    [Theory]
    [InlineData("\u0627a\u0628")]
    [InlineData("\u0627\u0031")]
    [InlineData("\u0221")]
    [InlineData("user\tpass")]
    [InlineData("\u206a")]
    [InlineData("\U0002f868")]
    public void Aes256PasswordPreparationDeclinesUnprovenUnicodeProfiles(string password)
    {
        Span<byte> prepared = stackalloc byte[127];
        Assert.False(NativePdfSaslPrep.TryEncode(password, allowUnicode: true, prepared, out _));
    }

    [Fact]
    public void Aes256PasswordPreparationTruncatesEncodedBytesAt127()
    {
        Span<byte> prepared = stackalloc byte[127];
        Assert.True(NativePdfSaslPrep.TryEncode(new string('a', 126) + "é", allowUnicode: true, prepared, out int length));
        Assert.Equal(127, length);
        Assert.Equal(0xc3, prepared[^1]);
    }

    [Fact]
    public async Task ManagedAes256InteroperatesWithTheLegacyReaderForUnicodePasswords()
    {
        await using var source = PdfSdk.FromDocument(await Fixture());
        const string user = "Cafe\u0301\u00a0ＰＤＦ", owner = "持有人\u2168";
        var encrypted = await PdfSdk.ProtectCopyAsync(source, user.AsMemory(), owner.AsMemory(), new(AllowExtraction: true));
        using var pdf = PdfFileReader.Open(new MemoryStream(encrypted.Bytes.ToArray()), "Café PDF", PdfDocumentOpenMode.Import);
        Assert.Equal(1, pdf.PageCount);
        await using var reopened = PdfSdk.FromDocument(encrypted);
        using var authorizedUser = await PdfSdk.AuthorizeAsync(reopened, user.AsMemory());
        using var authorizedOwner = await PdfSdk.AuthorizeAsync(reopened, "持有人IX".AsMemory());
        Assert.Equal(PdfAccessRole.User, authorizedUser.Info.Role);
        Assert.Equal(PdfAccessRole.Owner, authorizedOwner.Info.Role);
        Assert.Contains(Marker, await authorizedUser.ReadPageTextAsync(1));
    }

    [Theory]
    [InlineData(40)]
    [InlineData(80)]
    [InlineData(128)]
    public async Task OpensLegacyStandardSecurityWithCredentialsAndBlocksUnsafeWriterArguments(int keyBits)
    {
        var original = await Fixture();
        using var input = new MemoryStream(original.Bytes.ToArray());
        using var parsed = PdfFileReader.Open(input, PdfDocumentOpenMode.Modify);
        if (keyBits == 40) parsed.SecurityHandler.SetEncryptionToV1();
        else parsed.SecurityHandler.SetEncryptionToV2(keyBits);
        parsed.SecuritySettings.UserPassword = "legacy-user";
        parsed.SecuritySettings.OwnerPassword = "legacy-owner";
        using var writer = new MemoryStream();
        parsed.Save(writer, closeStream: false);
        writer.Position = 0;
        await using var protectedSession = await PdfSdk.OpenAsync(writer, new WorksOpenOptions("legacy.pdf"));
        var protectedCopy = PdfSdk.GetDocument(protectedSession);
        await Assert.ThrowsAsync<NotSupportedException>(() => PdfPageComposer.GetPageCountAsync(protectedCopy));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            PdfPageComposer.ComposeAsync([protectedCopy], [new(0, 1, 1)], "Legacy encryption"));
        using var access = await PdfSdk.AuthorizeAsync(protectedSession, "legacy-user".AsMemory());
        Assert.Equal(PdfAccessRole.User, access.Info.Role);
        Assert.True(NativePdfStructure.TryReadAuthorizedPageText(protectedCopy.Bytes.AsMemory(), "legacy-user".AsMemory(),
            1, out var native, default));
        Assert.Contains(Marker, native);
        Assert.True(NativePdfStructure.TryReadAuthorizedSearchPages(protectedCopy.Bytes.AsMemory(), "legacy-owner".AsMemory(),
            500, out var pages, default));
        Assert.Contains(Marker, string.Concat(Assert.Single(pages).Glyphs.Select(glyph => glyph.Value)));
        Assert.False(NativePdfStructure.TryReadAuthorizedPageText(protectedCopy.Bytes.AsMemory(), "incorrect".AsMemory(),
            1, out _, default));
        Assert.Contains(Marker, await access.ReadPageTextAsync(1));
        await using var plain = PdfSdk.FromDocument(original);
        await Assert.ThrowsAsync<ArgumentException>(() => PdfSdk.ProtectCopyAsync(plain, "same".AsMemory(), "same".AsMemory()));
        await Assert.ThrowsAsync<ArgumentException>(() => PdfSdk.ProtectCopyAsync(plain, "用户".AsMemory(), "owner".AsMemory(),
            new(PdfEncryptionAlgorithm.Aes128)));
    }

    [Theory]
    [InlineData(PdfEncryptionAlgorithm.Aes128)]
    [InlineData(PdfEncryptionAlgorithm.Aes256)]
    public async Task ManagedProtectionEncryptsNestedStringsAndIndirectLengthStreams(PdfEncryptionAlgorithm algorithm)
    {
        byte[] plain = ProtectionObjectFixture();
        const string viewer = "fixture-viewer", owner = "fixture-owner";
        Assert.True(NativePdfStructure.TryWriteProtectedCopy(plain, viewer, owner, algorithm == PdfEncryptionAlgorithm.Aes256,
            unchecked((int)0xfffff2d0), default, out var encrypted));
        Assert.DoesNotContain("remove-this-clear-comment", System.Text.Encoding.Latin1.GetString(encrypted));
        Assert.DoesNotContain("Nested secret value", System.Text.Encoding.Latin1.GetString(encrypted));
        Assert.DoesNotContain("Sensitive stream marker", System.Text.Encoding.Latin1.GetString(encrypted));
        Assert.DoesNotContain("Confidential field value", System.Text.Encoding.Latin1.GetString(encrypted));

        using var pdf = PdfFileReader.Open(new MemoryStream(encrypted), viewer, PdfDocumentOpenMode.Import);
        Assert.Equal("Review (author) %", pdf.Info.Author);
        Assert.Equal("HexTitle", pdf.Info.Title);
        var fields = pdf.Internals.Catalog.Elements.GetDictionary("/AcroForm")!.Elements.GetArray("/Fields")!;
        Assert.Equal("Confidential field value", fields.Elements.GetDictionary(0)!.Elements.GetString("/V"));
        Assert.True(pdf.SecuritySettings.PermitExtractContent);
        Assert.False(pdf.SecuritySettings.PermitPrint);
        using var opened = await PdfReadAccess.OpenAsync([.. encrypted], viewer.AsMemory(), default);
        Assert.Equal(PdfAccessRole.User, opened.Info.Role);
        Assert.Contains("Sensitive stream marker", await opened.ReadPageTextAsync(1));
    }

    private static byte[] ProtectionObjectFixture()
    {
        using var output = new MemoryStream();
        var pdf = new NativePdfObjects(output, default);
        int root = pdf.Reserve(), pages = pdf.Reserve(), page = pdf.Reserve(), contents = pdf.Reserve(2),
            length = pdf.Reserve(3), font = pdf.Reserve(), info = pdf.Reserve(4), field = pdf.Reserve();
        pdf.Begin("1.5");
        pdf.Object(root, $"<< /Type /Catalog /Pages {pages} 0 R /AcroForm << /Fields [{field} 0 R] >> >>");
        pdf.Object(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        pdf.Object(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 300 200] /Contents {contents} 2 R /Resources << /Font << /F1 {font} 0 R >> >> /Annots [{field} 0 R] >>");
        ReadOnlySpan<byte> text = "BT /F1 12 Tf 20 45 Td (Sensitive stream marker) Tj ET\n"u8;
        pdf.RawObject(contents, System.Text.Encoding.ASCII.GetBytes($"<< /Length {length} 3 R >>"), text, stream: true);
        pdf.Object(length, text.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        pdf.Object(font, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        pdf.Object(info, "<< /Author (Review \\(author\\) \\045) /Title <4865785469746C65>\n% remove-this-clear-comment\n/Private << /Values [(Nested secret value)] >> >>");
        pdf.Object(field, $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (Notes) /V (Confidential field value) /P {page} 0 R /Rect [15 75 190 94] >>");
        pdf.Finish(root, info);
        return output.ToArray();
    }

    private static async Task<PdfDocument> Fixture()
    {
        var source = new TextDocument(Guid.NewGuid(), [TextParagraph.Create(Marker)], new PageSetup());
        var pdf = await DocumentOutput.RenderPdfAsync(new(0, source), "Synthetic protection test");
        return new PdfDocument(Guid.NewGuid(), ImmutableArray.Create(pdf.Bytes));
    }
}
