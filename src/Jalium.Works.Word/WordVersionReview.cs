using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public enum WordReviewPart { Text, CharacterFormat, ParagraphFormat, ParagraphStructure, TableStructure, TableFormat, Comment, DocumentLayout, SectionFormat, SectionStructure }
public enum WordReviewDecision { KeepCurrent, UseIncoming, KeepBoth }

/// <summary>A location in the source version that owns the position.</summary>
public sealed record WordReviewFragment(string Location, string Summary, TextRangePoint? Position = null, int Length = 0);

public sealed record WordReviewChange(WordReviewPart Part, DocumentChangeKind Kind, WordReviewFragment? Original,
    WordReviewFragment? Revised, bool HasRevision = false);

public sealed record WordReviewConflict(Guid Id, WordReviewPart Part, string Location, WordReviewFragment? Baseline,
    WordReviewFragment? Current, WordReviewFragment? Incoming);

public sealed record WordReviewOptions(string CurrentAuthor = "本方审阅", string IncomingAuthor = "另一版审阅", DateTimeOffset? At = null);

/// <summary>An immutable copy of a source or result which can be opened independently.</summary>
public sealed record WordReviewVersion(string Name, TextDocument Document)
{
    public WorksSession Open() => WordSdk.FromDocument(Document with { Id = Guid.NewGuid() });
}

public sealed record WordVersionComparison(WordReviewVersion Original, WordReviewVersion Revised, WordReviewVersion Review,
    ImmutableArray<WordReviewChange> Changes);

public sealed record WordReviewMergeResult(WordReviewVersion Merged, ImmutableArray<WordReviewVersion> RetainedVersions);

/// <summary>A three-way review plan. Applying a decision never edits any of the input sessions.</summary>
public sealed class WordVersionMerge
{
    private readonly Func<IReadOnlyDictionary<Guid, WordReviewDecision>, CancellationToken, TextDocument> _materialize;

    internal WordVersionMerge(WordReviewVersion baseline, WordReviewVersion current, WordReviewVersion incoming,
        ImmutableArray<WordReviewConflict> conflicts,
        Func<IReadOnlyDictionary<Guid, WordReviewDecision>, CancellationToken, TextDocument> materialize)
    {
        Baseline = baseline;
        Current = current;
        Incoming = incoming;
        Conflicts = conflicts;
        _materialize = materialize;
    }

    public WordReviewVersion Baseline { get; }
    public WordReviewVersion Current { get; }
    public WordReviewVersion Incoming { get; }
    public ImmutableArray<WordReviewConflict> Conflicts { get; }

    /// <summary>Creates an editable merged document. KeepBoth also returns the two captured review versions.</summary>
    public WordReviewMergeResult Resolve(IReadOnlyDictionary<Guid, WordReviewDecision>? decisions = null,
        CancellationToken cancellationToken = default)
    {
        var choices = decisions?.ToImmutableDictionary() ?? ImmutableDictionary<Guid, WordReviewDecision>.Empty;
        if (choices.Count != Conflicts.Length || Conflicts.Any(conflict => !choices.TryGetValue(conflict.Id, out var choice) || !Enum.IsDefined(choice)))
            throw new ArgumentException("请为每处冲突选定处理方式。", nameof(decisions));
        cancellationToken.ThrowIfCancellationRequested();
        var merged = _materialize(choices, cancellationToken);
        return new(new("合并结果", merged), choices.Values.Contains(WordReviewDecision.KeepBoth) ? [Current, Incoming] : []);
    }
}

public static partial class WordSdk
{
    /// <summary>Compares two captured versions and produces an independent document with reviewable text and formatting revisions.</summary>
    public static WordVersionComparison CompareVersions(WorksSession original, WorksSession revised, WordReviewOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return CompareReviewVersions(new("原稿", GetDocument(original)), new("修订稿", GetDocument(revised)),
            options ?? new(IncomingAuthor: "版本比较"), cancellationToken);
    }

    /// <summary>Prepares a three-way merge from the common original and two independently reviewed versions.</summary>
    public static WordVersionMerge PrepareVersionMerge(WorksSession baseline, WorksSession current, WorksSession incoming,
        WordReviewOptions? options = null, CancellationToken cancellationToken = default)
    {
        return MergeReviewVersions(new("共同原稿", GetDocument(baseline)), new("本方", GetDocument(current)),
            new("另一版", GetDocument(incoming)), options ?? new(), cancellationToken);
    }

    internal static WordVersionComparison CompareReviewVersions(WordReviewVersion original, WordReviewVersion revised, WordReviewOptions options,
        CancellationToken token)
    {
        ValidateReviewOptions(options);
        return WordReviewComparison.Build(original, revised, options, token);
    }

    internal static WordVersionMerge MergeReviewVersions(WordReviewVersion baseline, WordReviewVersion current,
        WordReviewVersion incoming, WordReviewOptions options, CancellationToken token)
    {
        ValidateReviewOptions(options);
        return WordReviewMergePlanner.Build(baseline, current, incoming, options, token);
    }

    private static void ValidateReviewOptions(WordReviewOptions options)
    {
        if (!TextRevisions.IsAuthor(options.CurrentAuthor) || !TextRevisions.IsAuthor(options.IncomingAuthor))
            throw new ArgumentException("请输入有效的审阅者姓名。", nameof(options));
    }
}
