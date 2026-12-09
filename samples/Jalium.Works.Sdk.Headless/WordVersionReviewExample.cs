using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class WordVersionReviewExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var paragraph = TextParagraph.Create("Initial report for September");
        var model = new TextDocument(Guid.NewGuid(), [paragraph], new());
        await using var original = WordSdk.FromDocument(model);
        await using var left = WordSdk.FromDocument(model);
        await using var right = WordSdk.FromDocument(model);
        WordSdk.ReviseText(left, paragraph.Id, 0, "Initial".Length, [new("Revised")], "Lin");
        WordSdk.ReviseText(right, paragraph.Id, "Initial report for ".Length, "September".Length, [new("October")], "Chen");

        var comparison = WordSdk.CompareVersions(original, left, cancellationToken: token);
        if (comparison.Changes.IsEmpty || !comparison.Changes.Any(item => item.HasRevision))
            throw new InvalidDataException("Comparing the versions produced no reviewable changes.");

        var merge = WordSdk.PrepareVersionMerge(original, left, right, cancellationToken: token);
        if (!merge.Conflicts.IsEmpty) throw new InvalidDataException("Independent Word review edits conflicted.");
        await using var merged = merge.Resolve(cancellationToken: token).Merged.Open();
        using var file = new MemoryStream();
        await merged.SaveCopyAsync(file, DocumentFormat.Docx, cancellationToken: token);
        file.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(file, new WorksOpenOptions("merged-review.docx"), token);
        if (WordSdk.GetDocument(reopened).Paragraphs.Single().Text != "Revised report for October" ||
            !WordSdk.GetRevisions(reopened).Select(item => item.Author).Distinct().Order().SequenceEqual(["Chen", "Lin"]))
            throw new InvalidDataException("The merged Word DOCX did not retain both reviewers.");

        WordSdk.ReviewRevisions(reopened, [.. WordSdk.GetRevisions(reopened).Select(item => item.Id)], accept: false);
        if (WordSdk.GetDocument(reopened).Paragraphs.Single().Text != paragraph.Text)
            throw new InvalidDataException("Rejecting the merged Word revisions did not recover the baseline.");
        Console.WriteLine("Compared Word versions and reopened a merged DOCX with review revisions from both authors.");
    }
}
