using System.Buffers.Binary;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class PowerPointVideoExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var tile = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle,
            new(40, 18, 80, 54), Fill: "#6654DB");
        var intro = new Slide(Guid.NewGuid(), "#F7F7FE", [tile])
        {
            Animations = [new(Guid.NewGuid(), tile.Id, SlideAnimationKind.FadeIn, SlideAnimationTrigger.WithPrevious, 200)]
        };
        var next = new Slide(Guid.NewGuid(), "#163C31", []) { Transition = new(SlideTransitionKind.Push, 200) };
        var deck = new PresentationDocument(Guid.NewGuid(), [intro, next], 160, 90);
        await using var session = PowerPointSdk.FromDocument(deck);
        var plan = PowerPointSdk.PrepareVideo(session, new(160, 90, 10, 300), cancellationToken: token);
        var clock = new PowerPointVideoClock(plan);
        clock.Seek(TimeSpan.FromMilliseconds(600));
        var position = clock.Sample();
        var sample = await plan.RenderFrameAsync(position.Frame.Index, cancellationToken: token);
        if (position.Frame.TransitionProgress != .5 || position.AudioSampleFrame != 28800 ||
            !sample.Jpeg.Span.StartsWith((ReadOnlySpan<byte>)[0xff, 0xd8]) || sample.StereoPcm16.Length != 4800 * 4)
            throw new InvalidDataException("The video and audio timelines do not agree.");

        using var stream = new MemoryStream();
        var receipt = await plan.ExportAsync(stream, cancellationToken: token);
        var header = stream.GetBuffer();
        if (receipt.FrameCount != 10 || receipt.AudioSampleFrames != 48000 ||
            receipt.Length != stream.Length || BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)) + 8 != stream.Length ||
            !header.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !header.AsSpan(8, 4).SequenceEqual("AVI "u8))
            throw new InvalidDataException("Incomplete AVI output.");
        Console.WriteLine("WORKS_PPT_VIDEO_OK");
    }
}
