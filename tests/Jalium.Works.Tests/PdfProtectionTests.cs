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

    [Fact]
    public async Task EmptyUserCredentialStillChecksPermissionsAndRequiresExplicitAuthorization()
    {
        await using var source = PdfSdk.FromDocument(await Fixture());
        var encrypted = await PdfSdk.ProtectCopyAsync(source, ReadOnlyMemory<char>.Empty, "owner-only".AsMemory(),
            new(PdfEncryptionAlgorithm.Aes128, AllowExtraction: true));
        await using var session = PdfSdk.FromDocument(encrypted);
        Assert.Equal(PdfAccessError.PasswordRequired, (await Assert.ThrowsAsync<PdfAccessException>(() =>
            DocumentOutput.FindPdfAsync(encrypted.Bytes, Marker))).Error);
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
    }

    [Fact]
    public async Task OpensLegacyStandardSecurityWithCredentialsAndBlocksUnsafeWriterArguments()
    {
        var original = await Fixture();
        using var input = new MemoryStream(original.Bytes.ToArray());
        using var parsed = PdfFileReader.Open(input, PdfDocumentOpenMode.Modify);
        parsed.SecurityHandler.SetEncryptionToV2With128Bits();
        parsed.SecuritySettings.UserPassword = "legacy-user";
        parsed.SecuritySettings.OwnerPassword = "legacy-owner";
        using var writer = new MemoryStream();
        parsed.Save(writer, closeStream: false);
        writer.Position = 0;
        await using var protectedSession = await PdfSdk.OpenAsync(writer, new WorksOpenOptions("legacy.pdf"));
        using var access = await PdfSdk.AuthorizeAsync(protectedSession, "legacy-user".AsMemory());
        Assert.Equal(PdfAccessRole.User, access.Info.Role);
        Assert.Contains(Marker, await access.ReadPageTextAsync(1));
        await using var plain = PdfSdk.FromDocument(original);
        await Assert.ThrowsAsync<ArgumentException>(() => PdfSdk.ProtectCopyAsync(plain, "same".AsMemory(), "same".AsMemory()));
        await Assert.ThrowsAsync<ArgumentException>(() => PdfSdk.ProtectCopyAsync(plain, "用户".AsMemory(), "owner".AsMemory(),
            new(PdfEncryptionAlgorithm.Aes128)));
    }

    private static async Task<PdfDocument> Fixture()
    {
        var source = new TextDocument(Guid.NewGuid(), [TextParagraph.Create(Marker)], new PageSetup());
        var pdf = await DocumentOutput.RenderPdfAsync(new(0, source), "Synthetic protection test");
        return new PdfDocument(Guid.NewGuid(), ImmutableArray.Create(pdf.Bytes));
    }
}
