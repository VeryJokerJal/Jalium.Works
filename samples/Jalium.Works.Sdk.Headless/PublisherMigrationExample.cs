using System.IO.Compression;
using Jalium.Works.Engine;
using Jalium.Works.Publisher;
using Jalium.Works.Sdk;

internal static class PublisherMigrationExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        byte[] source = new byte[5120];
        using var input = new MemoryStream(Convert.FromBase64String(Example));
        using (var zlib = new ZLibStream(input, CompressionMode.Decompress))
            await zlib.ReadExactlyAsync(source, token);

        var review = PublisherSdk.PreviewMigration(source, token);
        if (review is not { CanExport: true, RequiresConfirmation: true, PageCount: 1, TextBoxCount: 1, PictureCount: 1 } ||
            review.OriginalThumbnail is not { PixelWidth: 2 } || !review.Issues.Any(item => item.Code == "PUB-HIDDEN"))
            throw new InvalidDataException("Unexpected PUB review.");
        using var preview = new MemoryStream();
        await review.RenderPreviewAsync(preview, token: token);
        if (RasterAsset.Read(preview.ToArray()).PixelWidth <= 2) throw new InvalidDataException("Thumbnail replaced the page.");

        // This fixture has known losses. In a client, present GetReport() and take a fresh decision per source.
        var pdf = await review.RenderPdfAsync(acceptLoss: true, token);
        if (pdf.Pdf.PageCount != 1) throw new InvalidDataException("Unexpected migration PDF.");
        await using var session = review.CreateEditableCopy(acceptLoss: true);
        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, Jalium.Works.Engine.DocumentFormat.Pptx, cancellationToken: token);
        bytes.Position = 0;
        await using var reopened = await WorksSdk.OpenAsync(bytes, new("migrated.pptx"), token);
        if (reopened.GetSnapshot().Document is not PresentationDocument deck || deck.VisualAssets.Count != 1 ||
            deck.Slides.Single().Objects.Single(item => item.Kind == SlideObjectKind.Text).Text != "远山与海 · 0042")
            throw new InvalidDataException("Reopening the recovered picture and caption failed.");
        Console.WriteLine("WORKS_PUBLISHER_IMPORT_OK");
    }

    // ZLib of PublicationBinaryFixture.Build(Picture.Wmf). Generated from scratch, no external documents.
    private const string Example =
        "eNrtV91LFFEUP3dmP9TdbN3MTMWmEJU0EPEpqFZWqc1YzV3KIETNbCMtM8vyKUhhH4KMyqegj9ciiIiEXvoPqsfABwOJoIeG" +
        "ICionc45c2ddd11xp5ct9gz33rO/ufecO/d83LPv3pYtPXpe9RHSaD+okDCKwZWCCWwO64cPwC2xhGEYBBVhMwr0T9Hnp81s" +
        "zlaR7gHz6QDswqY8LCF2XMHOH/eRB2jwpR0UDZaPQzPPqOEZKvfsL+NO7smXXI2WIpLToHmlTzmSSC3297Gpc7yDqxCvIKla" +
        "B81aIA3OGAuQeJDxMOMiBWdvXZhmXMnAZzJwH+PxLPNvruCrKHgo3BUKd2np+A+hcixUQrSzL2pizKGIeuQrIRLtjZh4z5Gg" +
        "Vo94uYmfCHWYOHF7FQ61AuUpLd66eLI0PDWmwSvQoAWfNmiF3WfeR9T+mSuhGwemX57bN6NY2RGbR/Lk54R7JW+PNgPobTju" +
        "AKFTbAyBW69bZ77IWK/oI4JGVe/n0aFTLD32lui0yztygQoenX1V+HSK7xqO/DfxZUPRBroWDVULTFWDQwu8/mT0iDK9RMaz" +
        "iKlgSqUg8IMp9a6UugWlUlZwtIsssgOzX5Oyr3/XYLVsB2Tu+N5f79i5htR5YVrNvlTXmvYY2Fmtx9fAj61jQ3qXSAgoxu00" +
        "sU05JwPt26NYnFcZhmG+o38h1jKgySy7R5g7qlM5Q+MczP7Yq7b8L2Fk97Ol2QfffnbHfE9uF0FTw4sPLYj1yXdlZgkBB7EF" +
        "ZN1A59soo0LheZVZ9Rrc3G65sqiQiexRL1zAZxJzVyecx3ECruW0vgKcwqolnLksdMv7E7WT3tPcX8p5/35QhOU7hqxDN0JW" +
        "vXMULsNZGMXHHnlBJL/fTgSt6I8gN2Tj+1f0O2zoD0I3hCGK1qc+Yvv8LdrIGvKTw7KU6kSbn4IY2n/C1vmX4vcrMqe4bKxP" +
        "1R9BDxzLcX25/H53Dv6HdzY8E5n6O7AfhUGMwI3vpBYzZa7nT3XtXNIW5Hdj+Axy7IcwDkcwJicYmUTfpPjMTo029G+n4rqQ" +
        "evOChLxrVVkd0H95l0zPlFOLZf3ikZXqJo45c55P3uN+ruTM/y9b5btt/F/G5KtwrJZ8gfKLUu2fkHe4S/LUfheO6L+mP+x+" +
        "XAI=";
}
