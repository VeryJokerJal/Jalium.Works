using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

[Flags]
public enum WordProofingFeatures { None = 0, Spelling = 1, Grammar = 2, AutoCorrection = 4, Synonyms = 8, All = 15 }

public sealed record WordProofingSegment(string Language, string Text, WordProofingFeatures Features);

/// <summary>Offsets and lengths refer to the UTF-16 text of the supplied segment.</summary>
public sealed record WordProofingFinding(int Start, int Length, TextProofingKind Kind, string RuleId,
    string Explanation, ImmutableArray<string> Replacements);

/// <summary>Providers receive only the text and language needed for a single check.</summary>
public interface IWordProofingProvider
{
    WordProofingFeatures GetFeatures(string language);
    ValueTask<string?> DetectLanguageAsync(string sample, CancellationToken cancellationToken);
    ValueTask<ImmutableArray<WordProofingFinding>> InspectAsync(WordProofingSegment segment, CancellationToken cancellationToken);
}

public sealed record WordProofingOptions(WordProofingFeatures Features = WordProofingFeatures.Spelling | WordProofingFeatures.Grammar |
    WordProofingFeatures.AutoCorrection, ImmutableArray<Guid> ParagraphIds = default)
{
    public ImmutableArray<TextProofingTerm> PersonalDictionary { get; init; } = [];
}

public sealed record WordProofingReport(Guid DocumentId, long Revision, ImmutableArray<TextProofingSuggestion> Suggestions,
    ImmutableArray<string> UnavailableLanguages, bool Enabled, bool HasMore);

public static partial class WordSdk
{
    private const int WordProofingSegmentLimit = 8_192;
    private const int WordProofingResultLimit = 512;

    public static Task<WordProofingReport> ProofreadAsync(WorksSession session, IWordProofingProvider? provider = null,
        WordProofingOptions? options = null, long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return ProofreadAsync(session.GetSnapshot(revision), provider, options, cancellationToken);
    }

    public static Task<WordProofingReport> ProofreadAsync(DocumentSnapshot snapshot, IWordProofingProvider? provider = null,
        WordProofingOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Document is not TextDocument text) throw new ArgumentException("仅文字文档支持校对。", nameof(snapshot));
        return Task.Run(() => InspectProofingAsync(snapshot.Revision, text, provider ?? OfflineWordProofingProvider.Instance,
            options ?? new WordProofingOptions(), cancellationToken), cancellationToken);
    }

    public static EditResult AcceptProofingSuggestion(WorksSession session, TextProofingSuggestion suggestion, int replacementIndex = 0,
        string author = "本机用户")
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(suggestion);
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, suggestion.Revision, Guid.NewGuid(), "word.proofing",
            [new ApplyTextProofingSuggestion(suggestion, replacementIndex, author, DateTimeOffset.UtcNow, Guid.NewGuid())]));
    }

    public static async Task<ImmutableArray<TextProofingTerm>> ReadProofingDictionaryAsync(Stream input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        const int maximumBytes = 4 * 1024 * 1024;
        using var data = new MemoryStream();
        var buffer = new byte[16_384];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (data.Length + read > maximumBytes) throw new InvalidDataException("校对词典超出文件容量。");
            data.Write(buffer, 0, read);
        }
        data.Position = 0;
        var words = (await JsonSerializer.DeserializeAsync(data, WordProofingJson.Default.ProofingDictionary, cancellationToken)
            .ConfigureAwait(false))?.Words ?? throw new InvalidDataException("校对词典内容无效。");
        TextProofing.ValidateTerms(words);
        return words;
    }

    public static Task WriteProofingDictionaryAsync(Stream output, ImmutableArray<TextProofingTerm> words, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        TextProofing.ValidateTerms(words);
        return JsonSerializer.SerializeAsync(output, new ProofingDictionary(words), WordProofingJson.Default.ProofingDictionary, cancellationToken);
    }

    private static async Task<WordProofingReport> InspectProofingAsync(long revision, TextDocument text,
        IWordProofingProvider provider, WordProofingOptions options, CancellationToken token)
    {
        if ((options.Features & ~WordProofingFeatures.All) != 0 || !options.ParagraphIds.IsDefault && options.ParagraphIds.Length > 10_000)
            throw new ArgumentException("校对功能或段落范围无效。", nameof(options));
        TextProofing.ValidateTerms(options.PersonalDictionary);
        var settings = text.Proofing ?? new TextProofingSettings();
        if (!settings.Enabled) return new(text.Id, revision, [], [], false, false);
        var ignored = new HashSet<(string Language, string Word)>(settings.IgnoredWords.Concat(settings.DictionaryWords)
            .Concat(options.PersonalDictionary).Select(word => WordKey(word.Language, word.Word)));
        var rules = settings.IgnoredRules.Select(rule => WordKey(rule.Language, rule.RuleId)).ToHashSet();
        var scope = options.ParagraphIds.IsDefault ? null : options.ParagraphIds.ToHashSet();
        var found = ImmutableArray.CreateBuilder<TextProofingSuggestion>();
        var unavailable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reported = new HashSet<(Guid Paragraph, int Start, int Length, string Rule)>();
        foreach (var paragraph in TextComments.Paragraphs(text))
        {
            token.ThrowIfCancellationRequested();
            if (paragraph.Proofing?.Disabled == true || scope is not null && !scope.Contains(paragraph.Id)) continue;
            string content = paragraph.Text;
            if (string.IsNullOrWhiteSpace(content)) continue;
            var boundaries = StringInfo.ParseCombiningCharacters(content);
            int sampleEnd = ChunkEnd(content, boundaries, 0, 1024);
            string? language = paragraph.Proofing?.Language ?? settings.DefaultLanguage;
            if (language is null && sampleEnd <= 1024)
                language = await provider.DetectLanguageAsync(content[..sampleEnd], token).ConfigureAwait(false);
            if (!TextProofing.ValidLanguage(language)) language = "und";
            var selected = options.Features & provider.GetFeatures(language!);
            if (selected == WordProofingFeatures.None)
            {
                if (options.Features != WordProofingFeatures.None) unavailable.Add(language!);
                continue;
            }

            int offset = 0;
            while (offset < content.Length)
            {
                token.ThrowIfCancellationRequested();
                int end = ChunkEnd(content, boundaries, offset, WordProofingSegmentLimit);
                if (end - offset > WordProofingSegmentLimit)
                {
                    offset = end;
                    continue;
                }
                var segment = new WordProofingSegment(language!, content[offset..end], selected);
                var candidates = await provider.InspectAsync(segment, token).ConfigureAwait(false);
                if (!candidates.IsDefault)
                    foreach (var candidate in candidates.Take(4_096))
                    {
                        token.ThrowIfCancellationRequested();
                        if (candidate is null || candidate.Start < 0 || candidate.Length is < 1 or > TextProofing.MaximumRange ||
                            candidate.Start > segment.Text.Length - candidate.Length ||
                            (selected & Feature(candidate.Kind)) == 0 || !TextProofing.ValidRule(candidate.RuleId) ||
                            !TextProofing.ValidText(candidate.Explanation, TextProofing.MaximumRange) || string.IsNullOrWhiteSpace(candidate.Explanation) ||
                            candidate.Replacements.IsDefaultOrEmpty || candidate.Replacements.Length > 12) continue;
                        int start = offset + candidate.Start, stop = start + candidate.Length;
                        string original = content[start..stop];
                        if (Array.BinarySearch(boundaries, start) < 0 || stop < content.Length && Array.BinarySearch(boundaries, stop) < 0 ||
                            !TextProofing.ValidText(original, TextProofing.MaximumRange) ||
                            candidate.Kind is TextProofingKind.Spelling or TextProofingKind.AutoCorrection &&
                            (ignored.Contains(WordKey(segment.Language, original)) || ignored.Contains(WordKey(PrimaryLanguage(segment.Language), original))) ||
                            rules.Contains(WordKey(segment.Language, candidate.RuleId)) || rules.Contains(WordKey(PrimaryLanguage(segment.Language), candidate.RuleId)) ||
                            !TextProofing.IsPlainRange(paragraph, start, stop) || !reported.Add((paragraph.Id, start, candidate.Length, candidate.RuleId))) continue;
                        var replacements = candidate.Replacements.Where(value => value != original && TextProofing.ValidText(value, TextProofing.MaximumRange))
                            .Distinct(StringComparer.Ordinal).ToImmutableArray();
                        if (replacements.IsEmpty) continue;
                        if (found.Count == WordProofingResultLimit) return Report(hasMore: true);
                        found.Add(new(text.Id, revision, paragraph.Id, start, original, segment.Language, candidate.Kind,
                            candidate.RuleId, candidate.Explanation, replacements));
                    }
                offset = end;
            }
        }
        return Report(hasMore: false);

        WordProofingReport Report(bool hasMore) => new(text.Id, revision, found.ToImmutable(),
            unavailable.Order(StringComparer.OrdinalIgnoreCase).ToImmutableArray(), true, hasMore);
    }

    internal static string PrimaryLanguage(string language) => language.Split('-', 2)[0];
    private static (string, string) WordKey(string language, string value) => (language.ToUpperInvariant(), value.ToUpperInvariant());

    private static int ChunkEnd(string content, int[] boundaries, int start, int maximum)
    {
        if (content.Length - start <= maximum) return content.Length;
        int end = start + maximum;
        int limit = end - Math.Min(256, maximum / 4);
        while (end > limit && !char.IsWhiteSpace(content[end - 1])) end--;
        if (end == limit) end = start + maximum;
        int boundary = Array.BinarySearch(boundaries, end);
        if (boundary >= 0) return end;
        int index = ~boundary;
        return boundaries[index - 1] > start ? boundaries[index - 1] : index < boundaries.Length ? boundaries[index] : content.Length;
    }

    private static WordProofingFeatures Feature(TextProofingKind kind) => kind switch
    {
        TextProofingKind.Spelling => WordProofingFeatures.Spelling,
        TextProofingKind.Grammar => WordProofingFeatures.Grammar,
        TextProofingKind.AutoCorrection => WordProofingFeatures.AutoCorrection,
        TextProofingKind.Synonym => WordProofingFeatures.Synonyms,
        _ => WordProofingFeatures.None
    };
}

internal sealed record ProofingDictionary(ImmutableArray<TextProofingTerm> Words);

[JsonSerializable(typeof(ProofingDictionary))]
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
internal sealed partial class WordProofingJson : JsonSerializerContext;
