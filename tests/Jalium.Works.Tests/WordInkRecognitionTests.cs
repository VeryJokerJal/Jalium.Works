using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

namespace Jalium.Works.Tests;

public sealed class WordInkRecognitionTests
{
    private sealed class Recognizer(Func<WordInkRecognitionRequest, string?> recognition) : IWordInkRecognizer
    {
        public ValueTask<string?> RecognizeAsync(WordInkRecognitionRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(recognition(request));
    }

    [Fact]
    public async Task RecognitionIsReviewableAndInsertsAtCaretWithoutReplacingSource()
    {
        var paragraph = TextParagraph.Create("请核对。");
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new(300, 230, 24, 24, 24, 24)));
        Guid id = WordSdk.AddInk(session, paragraph.Id, [new(40, 90), new(50, 104)]);
        WordSdk.AddInk(session, paragraph.Id, [new(50, 90), new(86, 128)]);
        var snapshot = session.GetSnapshot();
        var preview = await WordSdk.RecognizeInkAsync(session, [id], new Recognizer(request =>
        {
            Assert.Equal(id, Assert.Single(request.Strokes).Root.Id);
            return "预算";
        }));
        Assert.Same(snapshot, session.GetSnapshot());
        Assert.Equal("预算", preview.Value);
        var edit = WordSdk.InsertInkText(session, preview, new(paragraph.Id, 3), "年度预算");
        Assert.True(edit.Change.Changed);
        Assert.Equal("请核对年度预算。", WordSdk.GetDocument(session).Paragraphs[0].Text);
        Assert.Equal(2, WordSdk.GetInk(session).Length);
        Assert.Throws<EditConflictException>(() => WordSdk.InsertInkText(session, preview, edit.Caret));
        Assert.True(session.Undo());
        Assert.Equal(paragraph.Text, WordSdk.GetDocument(session).Paragraphs[0].Text);
        Assert.Equal(2, WordSdk.GetInk(session).Length);
        Assert.Throws<EditConflictException>(() => WordSdk.InsertInkText(session, preview, new(paragraph.Id, 0)));
    }

    [Fact]
    public async Task RejectsCrossSessionStaleEmptyAndCancelledRecognition()
    {
        await using var session = WordSdk.Create();
        Guid anchor = WordSdk.GetDocument(session).Paragraphs[0].Id;
        var id = WordSdk.AddInk(session, anchor, [new(1, 2)]);
        var snapshot = session.GetSnapshot();
        var preview = await WordSdk.RecognizeInkAsync(session, [id], new Recognizer(_ => null));
        Assert.Null(preview.Value);
        Assert.Throws<InvalidDataException>(() => WordSdk.InsertInkText(session, preview, new(anchor, 0)));
        await using var other = WordSdk.FromDocument(WordSdk.GetDocument(session));
        Assert.Throws<EditConflictException>(() => WordSdk.InsertInkText(other, preview, new(anchor, 0), "text"));
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WordSdk.RecognizeInkAsync(session, [id],
            new Recognizer(_ => { cancellation.Cancel(); return "late"; }), cancellationToken: cancellation.Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => WordSdk.RecognizeInkAsync(session, [id],
            new Recognizer(_ => new string('x', 16_385))));
        Assert.Same(snapshot, session.GetSnapshot());
        var delayed = await WordSdk.RecognizeInkAsync(session, [id], new Recognizer(_ =>
        {
            WordSdk.EraseInk(session, [id]);
            return "late";
        }));
        Assert.Throws<EditConflictException>(() => WordSdk.InsertInkText(session, delayed, new(anchor, 0)));
    }

    [Fact]
    public async Task RejectsInvalidSamplesAndForgedNodesBeforeMutation()
    {
        await using var session = WordSdk.Create();
        Guid anchor = WordSdk.GetDocument(session).Paragraphs[0].Id;
        var before = session.GetSnapshot();
        foreach (var point in new TextInkPoint[] { new(double.NaN, 0), new(0, double.PositiveInfinity), new(1, 1, -1),
            new(1, 1, 2), new(1, 1, float.NaN), new(1, 1, TiltX: 91), new(1, 1, TiltY: -91), new(1, 1, Milliseconds: -1) })
            Assert.Throws<InvalidDataException>(() => WordSdk.AddInk(session, anchor, [point]));
        Assert.Throws<InvalidDataException>(() => WordSdk.AddInk(session, anchor, []));
        Assert.Throws<InvalidDataException>(() => WordSdk.AddInk(session, anchor, [new(0, 0, Milliseconds: 8), new(1, 1)]));
        Assert.Throws<InvalidDataException>(() => WordSdk.AddInk(session, anchor, [new(1, 1)], width: 0));
        Assert.Throws<InvalidDataException>(() => WordSdk.AddInk(session, anchor, [new(1, 1)], "red"));
        Assert.Throws<InvalidDataException>(() => WordSdk.AddInk(session, anchor,
            Enumerable.Repeat(new TextInkPoint(1, 1), TextInk.MaximumSamplesPerStroke + 1).ToImmutableArray()));
        var figure = TextInk.Create(Guid.NewGuid(), anchor, [new(2, 2)]);
        Assert.Throws<InvalidDataException>(() => WorksClipboard.EncodeShape(new(figure.Root, [])));
        Assert.Throws<InvalidDataException>(() => WorksClipboard.EncodeShape(new(figure.Root with { Kind = TextFigureKind.Rectangle }, [])));
        Assert.Same(before, session.GetSnapshot());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExternallyReshapedOrCorruptDocxInkIsPreservedAsUnknownContent(bool corrupt)
    {
        await using var session = WordSdk.Create();
        Guid anchor = WordSdk.GetDocument(session).Paragraphs[0].Id;
        WordSdk.AddInk(session, anchor, [new(30, 38), new(75, 112)]);
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, Jalium.Works.Engine.DocumentFormat.Docx);
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            var part = archive.GetEntry("word/document.xml")!;
            XDocument main;
            using (var input = part.Open()) main = XDocument.Load(input);
            if (corrupt) main.Descendants().Single(node => node.Name.LocalName == "trace").Value = "*";
            else main.Descendants().First(node => node.Name.LocalName == "pt").SetAttributeValue("x", 550500);
            using var output = part.Open();
            output.SetLength(0);
            main.Save(output);
        }
        stream.Position = 0;
        await using var loaded = await WordSdk.OpenAsync(stream, new WorksOpenOptions("external.docx"));
        Assert.Empty(WordSdk.GetInk(loaded));
        Assert.Contains(loaded.Compatibility, notice => notice.Code == "DOC-FIGURE");
    }
}
