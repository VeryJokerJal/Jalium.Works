using System.Collections.Immutable;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using DocumentFormat.OpenXml.Wordprocessing;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordProofingTests
{
    [Fact]
    public async Task OfflineProofingUsesLanguagesSuppressionsAndExplicitSynonymOptions()
    {
        var english = TextParagraph.Create("Teh quick reply and and adn summary.") with { Proofing = new("en-GB") };
        var french = TextParagraph.Create("Bonjour, nous validons l’acceuil pour les participants.");
        var disabled = TextParagraph.Create("teh") with { Proofing = new("en-US", Disabled: true) };
        var unavailable = TextParagraph.Create("Новая редакция") with { Proofing = new("ru-RU") };
        var document = new TextDocument(Guid.NewGuid(), [english, french, disabled, unavailable], new())
        {
            Proofing = new() { IgnoredWords = [new("en", "adn")] }
        };
        await using var session = WordSdk.FromDocument(document);
        var report = await WordSdk.ProofreadAsync(session);
        Assert.Equal(session.GetSnapshot().Revision, report.Revision);
        Assert.Equal(3, report.Suggestions.Length);
        Assert.Contains(report.Suggestions, item => item.OriginalText == "Teh" && item.Replacements.SequenceEqual(["The"]) && item.Language == "en-GB");
        Assert.Contains(report.Suggestions, item => item.Kind == TextProofingKind.Grammar && item.ParagraphId == english.Id);
        Assert.Contains(report.Suggestions, item => item.OriginalText == "acceuil" && item.Language == "fr");
        Assert.Equal(new[] { "ru-RU" }, report.UnavailableLanguages);
        Assert.Equal(document, WordSdk.GetDocument(session));

        var synonyms = await WordSdk.ProofreadAsync(session, options: new(WordProofingFeatures.Synonyms, [english.Id]));
        var synonym = Assert.Single(synonyms.Suggestions);
        Assert.Equal("quick", synonym.OriginalText);
        Assert.Equal(new[] { "fast", "rapid" }, synonym.Replacements);
        var autoCorrection = await WordSdk.ProofreadAsync(session, options: new(WordProofingFeatures.AutoCorrection, [english.Id]));
        Assert.Equal(TextProofingKind.AutoCorrection, Assert.Single(autoCorrection.Suggestions).Kind);
    }

    [Fact]
    public async Task AcceptIsUndoablePreservesCoveredCommentEndpointsAndRejectsOldResults()
    {
        var paragraph = TextParagraph.Create("Please seperate the folders.");
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new()) { Proofing = new("en-US") };
        var session = DocumentSession.FromDocument(document);
        int start = paragraph.Text.IndexOf("seperate", StringComparison.Ordinal);
        int trailingAt = paragraph.Text.IndexOf("folders", StringComparison.Ordinal);
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        session.Execute(new AddTextComment(firstId, paragraph.Id, start, "seperate".Length, Message("Check this word")));
        session.Execute(new AddTextComment(secondId, paragraph.Id, trailingAt, "folders".Length, Message("Which folders?")));
        var before = session.Snapshot;
        var result = await WordSdk.ProofreadAsync(before);
        var suggestion = Assert.Single(result.Suggestions) with { Replacements = ["split"] };
        var edit = new ApplyTextProofingSuggestion(suggestion, 0, "Reviewer", DateTimeOffset.UtcNow, Guid.NewGuid());
        Assert.True(session.Execute(edit).Changed);

        var corrected = Assert.IsType<TextDocument>(session.Snapshot.Document);
        Assert.Equal("Please split the folders.", corrected.Paragraphs[0].Text);
        var anchor = corrected.CommentThreads.Single(thread => thread.Id == firstId).Anchor;
        Assert.True(anchor.CanLocate);
        Assert.Equal(start, anchor.Start);
        Assert.Equal("split".Length, anchor.Length);
        Assert.Equal("seperate", anchor.OriginalQuote);
        Assert.Equal(trailingAt - 3, corrected.CommentThreads.Single(thread => thread.Id == secondId).Anchor.Start);
        Assert.True(session.Undo());
        Assert.Equal(before.Document, session.Snapshot.Document);
        Assert.Throws<EditConflictException>(() => session.Execute(edit));
        Assert.Equal(before.Document, session.Snapshot.Document);
        Assert.True(session.Redo());
        Assert.Equal(corrected, session.Snapshot.Document);

        static TextCommentMessage Message(string body) => new(Guid.NewGuid(), "Reviewer", body, DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task RejectsProviderRangesThatSplitGraphemesOrEscapeSegment()
    {
        var paragraph = TextParagraph.Create("a\u0301 bc");
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new()) { Proofing = new("en-US") });
        var report = await WordSdk.ProofreadAsync(session, new MalformedProvider());
        var valid = Assert.Single(report.Suggestions);
        Assert.Equal("a\u0301", valid.OriginalText);
        Assert.Equal(0, valid.Start);
        var forged = valid with { Start = 1, OriginalText = "\u0301" };
        Assert.Throws<WorksSdkException>(() => WordSdk.AcceptProofingSuggestion(session, forged));
        Assert.Equal(paragraph.Text, WordSdk.GetDocument(session).Paragraphs[0].Text);
        Assert.True(WordSdk.AcceptProofingSuggestion(session, valid).Changed);
        Assert.Equal("A bc", WordSdk.GetDocument(session).Paragraphs[0].Text);
    }

    [Fact]
    public async Task KeepsLanguagesInNativeDocxAndRoundTripsDictionariesInWorks()
    {
        var paragraph = new TextParagraph(Guid.NewGuid(), [new TextRun("acceuil", new TextFormat(Bold: true))])
        { Proofing = new("fr-CA", Disabled: true) };
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new())
        {
            Proofing = new("en-GB") { DictionaryWords = [new("en", "teh")], IgnoredRules = [new("fr", "offline.common-spelling")] }
        };
        await using var session = WordSdk.FromDocument(document);
        using var native = new MemoryStream();
        var exported = await session.SaveCopyAsync(native, WorksFormat.Docx, allowLoss: true);
        Assert.Contains(exported.Preview.Notices, notice => notice.Code == "EXPORT-PROOFING");
        native.Position = 0;
        using (var package = WordprocessingDocument.Open(new MemoryStream(native.ToArray()), false))
        {
            Assert.Empty(new OpenXmlValidator().Validate(package));
            var run = package.MainDocumentPart!.Document!.Body!.Elements<Paragraph>().First().Elements<Run>().First();
            Assert.Equal("fr-CA", run.RunProperties!.GetFirstChild<Languages>()!.Val!.Value);
            Assert.NotNull(run.RunProperties!.GetFirstChild<NoProof>());
        }
        await using var docx = await WordSdk.OpenAsync(native, new WorksOpenOptions("proof.docx"));
        var reopened = WordSdk.GetDocument(docx);
        Assert.Equal(paragraph.Proofing, reopened.Paragraphs[0].Proofing);
        Assert.Equal("en-GB", reopened.Proofing?.DefaultLanguage);

        using var works = new MemoryStream();
        await session.SaveCopyAsync(works, WorksFormat.Works);
        works.Position = 0;
        await using var jwork = await WordSdk.OpenAsync(works, new WorksOpenOptions("proof.jwork"));
        var options = WordSdk.GetDocument(jwork).Proofing!;
        Assert.Equal(document.Proofing.DictionaryWords.AsEnumerable(), options.DictionaryWords);
        Assert.Equal(document.Proofing.IgnoredRules.AsEnumerable(), options.IgnoredRules);
        using var dictionary = new MemoryStream();
        await WordSdk.WriteProofingDictionaryAsync(dictionary, [new("en-US", "teh")]);
        dictionary.Position = 0;
        var personal = await WordSdk.ReadProofingDictionaryAsync(dictionary);
        Assert.Equal(new TextProofingTerm("en-US", "teh"), Assert.Single(personal));
    }

    private sealed class MalformedProvider : IWordProofingProvider
    {
        public WordProofingFeatures GetFeatures(string language) => WordProofingFeatures.Spelling;
        public ValueTask<string?> DetectLanguageAsync(string sample, CancellationToken cancellationToken) => new("en-US");

        public ValueTask<ImmutableArray<WordProofingFinding>> InspectAsync(WordProofingSegment segment, CancellationToken cancellationToken) =>
            new([
                new(0, 1, TextProofingKind.Spelling, "test.split-tail", "Invalid end.", ["A"]),
                new(1, 1, TextProofingKind.Spelling, "test.split-start", "Invalid start.", ["A"]),
                new(1, 50, TextProofingKind.Spelling, "test.out-of-range", "Invalid range.", ["A"]),
                new(0, 2, TextProofingKind.Spelling, "test.valid", "Complete grapheme.", ["A"])
            ]);
    }
}
