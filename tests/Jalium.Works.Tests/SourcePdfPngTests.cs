using System.Runtime.InteropServices;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class SourcePdfPngTests
{
    [Fact]
    public async Task SourcePdfCropKeepsPageRotationTransparencyAndPixelsAcrossNativeTiles()
    {
        if (NativeBackendAvailable())
            await SourcePdfPngExample.VerifyAsync(CancellationToken.None);
    }

    [Fact]
    public async Task PortableTargetReportsTheMissingRendererExplicitly()
    {
        if (NativeBackendAvailable()) return;
        await using var session = PdfSdk.FromDocument(SourcePdfPngExample.CreateDocument());
        await AssertCode("FEATURE_UNSUPPORTED", () =>
            PdfSdk.PreflightPagePngAsync(session, SourcePdfPngExample.RegionOptions()));
    }

    [Fact]
    public async Task ExportPageSizeMatchesTheRotatedCropAndAllowsSizingAnOversizedPaper()
    {
        if (!NativeBackendAvailable()) return;
        await using var session = PdfSdk.FromDocument(SourcePdfPngExample.CreateDocument(oversizedFirstPage: true));
        var snapshot = session.GetSnapshot();

        var request = SourcePdfPngExample.RegionOptions();
        var rotated = await PdfSdk.GetSourcePngPageSizeAsync(snapshot, request.PageNumber, null, CancellationToken.None);
        var rotatedPlan = await PdfSdk.PreflightPagePngAsync(session, request);
        Assert.Equal((548d, 232d), rotated);
        Assert.Equal(rotated, (rotatedPlan.PageWidth, rotatedPlan.PageHeight));

        var large = await PdfSdk.GetSourcePngPageSizeAsync(snapshot, 1, null, CancellationToken.None);
        Assert.Equal((14_000d, 14_000d), large);
        var region = new LogicalBounds(large.Width - 12, large.Height - 6, 12, 6);
        var crop = await PdfSdk.PreflightPagePngAsync(session, new(1, 600, region));
        Assert.Equal(large, (crop.PageWidth, crop.PageHeight));
        Assert.Equal(region, crop.Image.Region);
        Assert.Equal((100, 50), (crop.Image.PixelWidth, crop.Image.PixelHeight));
    }

    [Fact]
    public async Task PreflightRejectsMissingPageInvalidClipAndOversizedImage()
    {
        if (!NativeBackendAvailable()) return;
        await using var session = PdfSdk.FromDocument(SourcePdfPngExample.CreateDocument(oversizedFirstPage: true));
        var request = SourcePdfPngExample.RegionOptions();
        await AssertCode("INVALID_ARGUMENT", () => PdfSdk.PreflightPagePngAsync(session, request with { Dpi = 35 }));
        await AssertCode("INVALID_ARGUMENT", () => PdfSdk.PreflightPagePngAsync(session, request with { PageNumber = 3 }));
        await AssertCode("INVALID_ARGUMENT", () =>
            PdfSdk.PreflightPagePngAsync(session, request with { Clip = new(534, 220, 30, 14) }));
        await AssertCode("RESOURCE_LIMIT", () =>
            PdfSdk.PreflightPagePngAsync(session, request with { PageNumber = 1, Clip = null, Dpi = 600 }));
    }

    [Fact]
    public async Task WrongSourceTamperedApprovalAndCancellationLeaveStreamAndFileUntouched()
    {
        if (!NativeBackendAvailable()) return;
        var document = SourcePdfPngExample.CreateDocument();
        await using var session = PdfSdk.FromDocument(document);
        var changedBytes = SourcePdfPngExample.CreateDocument(oversizedFirstPage: true).Bytes;
        await using var sameIdentity = PdfSdk.FromDocument(new PdfDocument(document.Id, changedBytes));
        var plan = await PdfSdk.PreflightPagePngAsync(session, SourcePdfPngExample.RegionOptions());
        Assert.Equal(session.DocumentId, sameIdentity.DocumentId);
        Assert.Equal(session.GetSnapshot().Revision, sameIdentity.GetSnapshot().Revision);
        var tampered = plan with { RendererVersion = "unapproved-pdf-renderer" };

        byte[] original = "retained caller bytes"u8.ToArray();
        using var stream = new MemoryStream();
        stream.Write(original);
        stream.Position = 3;
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        await AssertCode("REVISION_CONFLICT", () => PdfSdk.RenderPagePngWithPreflightAsync(sameIdentity, stream, plan));
        await AssertCode("REVISION_CONFLICT", () => PdfSdk.RenderPagePngWithPreflightAsync(session, stream, tampered));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PdfSdk.RenderPagePngWithPreflightAsync(session, stream, plan, stopped.Token));
        Assert.Equal(3, stream.Position);
        Assert.Equal(original, stream.ToArray());

        var folder = Directory.CreateTempSubdirectory("works-source-pdf-png-");
        string path = Path.Combine(folder.FullName, "retained.png");
        try
        {
            await File.WriteAllBytesAsync(path, original);
            await AssertCode("REVISION_CONFLICT", () =>
                PdfSdk.ExportPagePngWithPreflightAsync(sameIdentity, path, plan, overwrite: true));
            await AssertCode("REVISION_CONFLICT", () =>
                PdfSdk.ExportPagePngWithPreflightAsync(session, path, tampered, overwrite: true));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                PdfSdk.ExportPagePngWithPreflightAsync(session, path, plan, overwrite: true, cancellationToken: stopped.Token));
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
            Assert.Empty(folder.EnumerateFiles(".jalium-*.tmp"));

            using var reference = new MemoryStream();
            Assert.Equal(plan.Image, await PdfSdk.RenderPagePngWithPreflightAsync(session, reference, plan));
            Assert.Equal(plan.Image, await PdfSdk.ExportPagePngWithPreflightAsync(session, path, plan, overwrite: true));
            Assert.Equal(reference.ToArray(), await File.ReadAllBytesAsync(path));
            Assert.Empty(folder.EnumerateFiles(".jalium-*.tmp"));
        }
        finally
        {
            foreach (var file in folder.EnumerateFiles()) file.Delete();
            folder.Delete();
        }
    }

    [Fact]
    public async Task EncryptedSourceRequiresMatchingLiveExtractionAuthorization()
    {
        await using var plain = PdfSdk.FromDocument(SourcePdfPngExample.CreateDocument());
        var document = await PdfSdk.ProtectCopyAsync(plain, "proof-reader".AsMemory(), "proof-owner".AsMemory(),
            new(PdfEncryptionAlgorithm.Aes128, PdfPrintPermission.LowResolution));
        await using var session = PdfSdk.FromDocument(document);
        var request = SourcePdfPngExample.RegionOptions() with { Clip = new(13, 12, 88, 60), Dpi = 72 };
        await AssertCode("PDF_PASSWORD_REQUIRED", () => PdfSdk.PreflightPagePngAsync(session, request));
        using var reader = await PdfSdk.AuthorizeAsync(session, "proof-reader".AsMemory());
        Assert.False(reader.Info.MayExtract);
        await AssertCode("PDF_PERMISSION_DENIED", () =>
            PdfSdk.PreflightPagePngAsync(session, request, authorization: reader));

        if (!NativeBackendAvailable()) return;
        using var owner = await PdfSdk.AuthorizeAsync(session, "proof-owner".AsMemory());
        using var anotherOwner = await PdfSdk.AuthorizeAsync(session, "proof-owner".AsMemory());
        var plan = await PdfSdk.PreflightPagePngAsync(session, request, authorization: owner);
        using var output = new MemoryStream();
        await AssertCode("REVISION_CONFLICT", () =>
            PdfSdk.RenderPagePngWithPreflightAsync(session, output, plan, authorization: anotherOwner));
        Assert.Equal(0, output.Length);
        Assert.Equal(plan.Image, await PdfSdk.RenderPagePngWithPreflightAsync(session, output, plan, authorization: owner));
        var image = RasterAsset.Read(output.ToArray());
        Assert.Equal((88, 60), (image.PixelWidth, image.PixelHeight));
    }

    private static async Task AssertCode(string code, Func<Task> attempt)
    {
        var error = await Assert.ThrowsAsync<WorksSdkException>(attempt);
        Assert.Equal(code, error.Diagnostic.Code);
    }

    private static bool NativeBackendAvailable()
    {
#if WINDOWS
        if (OperatingSystem.IsWindows()) return true;
#endif
        if (!OperatingSystem.IsLinux()) return false;
        foreach (string library in new[] { "libpoppler-glib.so.8", "libcairo.so.2", "libglib-2.0.so.0", "libgobject-2.0.so.0" })
        {
            if (NativeLibrary.TryLoad(library, out nint handle))
            {
                NativeLibrary.Free(handle);
                continue;
            }
            Assert.False(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true",
                $"Linux CI must provision the source PDF PNG renderer, including {library}.");
            return false;
        }
        return true;
    }
}
