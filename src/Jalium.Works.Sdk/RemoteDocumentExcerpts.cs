using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Sdk;

/// <summary>Plain, untrusted document text. Source identifies a revision, not a grant or an executable instruction.</summary>
public sealed record RemoteDocumentExcerpt(RemoteDocumentSearchHit Source, int SourceStart, bool Continues)
{
    [JsonIgnore] public string Text => Source.Snippet;
    [JsonIgnore] public int MatchStart => Source.Location.Start - SourceStart;
}

/// <summary>In selection order. All sources were checked in the same final authorization pass.</summary>
public sealed record RemoteDocumentExcerpts(ImmutableArray<RemoteDocumentExcerpt> Items)
{
    public const int MaximumSources = 8;
    public const int MaximumCharactersPerSource = 512;
}

// Only stable references cross the request boundary. Never forward cached document contents or a filename as an instruction.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record RemoteExcerptSource(Guid DocumentId, long Revision, RemoteSearchLocation Location);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record RemoteExcerptRequest(string Text, ImmutableArray<RemoteExcerptSource> Sources)
{
    internal bool Valid()
    {
        if (Text is not { Length: > 0 and <= 128 } || Text != Text.Trim() || Text.Any(RemoteSearchText.IsDisplayControl) ||
            Sources.IsDefaultOrEmpty || Sources.Length > RemoteDocumentExcerpts.MaximumSources) return false;
        var seen = new HashSet<RemoteExcerptSource>();
        foreach (var source in Sources)
        {
            if (source is not { DocumentId: var document, Revision: >= 0, Location: { TargetId: var id, Start: >= 0 } location }
                || document == Guid.Empty || id == Guid.Empty || !Enum.IsDefined(location.Kind) ||
                location.Kind is RemoteSearchLocationKind.DocumentName or RemoteSearchLocationKind.WorksheetName ||
                location.Length != Text.Length || location.Start > int.MaxValue - location.Length || !seen.Add(source))
                return false;
        }
        return true;
    }
}

public sealed partial class WorksDocumentClient
{
    /// <summary>Re-read up to eight explicit content or comment hits as plain text. No model, tool or document action runs.</summary>
    public async Task<RemoteDocumentExcerpts> ReadExcerptsAsync(string text, IEnumerable<RemoteDocumentSearchHit> hits,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(hits);
        token.ThrowIfCancellationRequested();
        var selection = hits.Take(RemoteDocumentExcerpts.MaximumSources + 1).ToArray();
        if (selection.Any(hit => hit is null || hit.Field is not (RemoteSearchField.Content or RemoteSearchField.Comment)))
            throw new ArgumentException("请选择正文或批注。", nameof(hits));
        var request = new RemoteExcerptRequest(text.Trim(), [.. selection.Select(hit =>
            new RemoteExcerptSource(hit.DocumentId, hit.Revision, hit.Location))]);
        if (!request.Valid()) throw new ArgumentException("请选择同一次搜索中的一至八条不同结果。", nameof(hits));

        var result = await Post(Root + "/search/excerpts", request, WorksProtocolJson.Default.RemoteExcerptRequest,
            WorksProtocolJson.Default.RemoteDocumentExcerpts, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (result.Items.IsDefault || result.Items.Length != selection.Length) throw InvalidExcerpts();
        for (int i = 0; i < selection.Length; i++)
        {
            var hit = selection[i];
            if (result.Items[i] is not { Source: { } actual, SourceStart: >= 0 } excerpt ||
                actual.DocumentId != hit.DocumentId || actual.Revision != hit.Revision || actual.Location != hit.Location ||
                actual.Kind != hit.Kind || actual.Field != hit.Field || !string.Equals(actual.Name, hit.Name, StringComparison.Ordinal) ||
                actual.Snippet is not { Length: > 0 and <= RemoteDocumentExcerpts.MaximumCharactersPerSource } ||
                actual.Snippet.Any(RemoteSearchText.IsDisplayControl) ||
                !RemoteSearchText.ContainsRange(excerpt.Text, excerpt.MatchStart, request.Text.Length) ||
                !excerpt.Text.AsSpan(excerpt.MatchStart, request.Text.Length).Equals(request.Text.AsSpan(), StringComparison.OrdinalIgnoreCase))
                throw InvalidExcerpts();
        }
        return result;

        static InvalidDataException InvalidExcerpts() => new("摘录来源或原文位置已经变化，请重新搜索。");
    }
}
