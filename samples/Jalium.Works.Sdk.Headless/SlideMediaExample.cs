using System.Buffers.Binary;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class SlideMediaExample
{
    internal const string Verified = "Reopened native PPTX embedded and linked media with original bytes and poster.";

    internal static async Task VerifyAsync(CancellationToken token = default)
    {
        var wave = CreateWave();
        var sound = SlideMediaAsset.Read(wave, "recording.wav");
        var poster = RasterAsset.Read(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a5ioAAAAASUVORK5CYII="));
        await using var session = PowerPointSdk.Create();
        Guid slide = PowerPointSdk.GetDocument(session).Slides[0].Id;
        var recording = new SlideObject(Guid.NewGuid(), SlideObjectKind.Media, new(70, 90, 260, 76), AssetId: poster.Id)
        {
            Media = new(SlideMediaKind.Audio, "recording.wav", sound.Id, TrimStartMilliseconds: 50,
                TrimEndMilliseconds: 75, Volume: .65, Loop: true)
        };
        var linked = new SlideObject(Guid.NewGuid(), SlideObjectKind.Media, new(350, 90, 420, 235))
        {
            Media = new(SlideMediaKind.Video, "reference.mp4", LinkedSource: "https://example.com/reference.mp4", ShowCaptions: true)
        };
        PowerPointSdk.SetMediaObject(session, slide, recording, sound, poster);
        PowerPointSdk.SetMediaObject(session, slide, linked);

        foreach (var format in new[] { DocumentFormat.Pptx, DocumentFormat.Works })
        {
            using var copy = new MemoryStream();
            await session.SaveCopyAsync(copy, format, cancellationToken: token);
            copy.Position = 0;
            if (format == DocumentFormat.Pptx)
            {
                using var archive = new ZipArchive(copy, ZipArchiveMode.Read, leaveOpen: true);
                using var relationships = archive.GetEntry("ppt/slides/_rels/slide1.xml.rels")!.Open();
                XElement[] edges = XDocument.Load(relationships).Root!.Elements().ToArray();
                if (!edges.Any(edge => ((string?)edge.Attribute("Type"))?.EndsWith("/audio", StringComparison.Ordinal) == true) ||
                    !edges.Any(edge => (string?)edge.Attribute("TargetMode") == "External" &&
                        (string?)edge.Attribute("Target") == linked.Media.LinkedSource))
                    throw new InvalidDataException("PowerPoint media relationships are missing.");
            }
            copy.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(copy,
                new WorksOpenOptions("media" + DocumentStore.Extension(format)), token);
            var deck = PowerPointSdk.GetDocument(reopened);
            var items = PowerPointSdk.GetMedia(reopened, slide);
            if (!items.SequenceEqual([recording, linked]) || !reopened.Compatibility.IsEmpty ||
                !deck.MediaAssets[sound.Id].Bytes.AsSpan().SequenceEqual(wave) || !deck.Assets[poster.Id].Bytes.AsSpan().SequenceEqual(poster.Bytes.AsSpan()))
                throw new InvalidDataException("Media settings, payload, link or poster changed on reopen.");
        }
        Console.WriteLine(Verified);
    }

    private static byte[] CreateWave()
    {
        var bytes = new byte[44 + 16_000];
        "RIFF"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), bytes.Length - 8);
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), 8000);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(28), 16_000);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(34), 16);
        "data"u8.CopyTo(bytes.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(40), bytes.Length - 44);
        return bytes;
    }
}
