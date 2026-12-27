using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;

namespace Jalium.Works.Publisher;

public enum PublicationDataMode { Single, TabSeparated, CommaSeparated }

/// <summary>A local draft for a built-in layout. A saved draft contains both the fields and any pasted list.</summary>
public sealed record PublicationDraft(PublicationKind Kind, PublicationRecord Single, string List = "",
    PublicationDataMode Mode = PublicationDataMode.Single, bool CropMarks = false, int Version = 1)
{
    public static PublicationDraft Create(PublicationKind kind) => new(kind,
        PublisherSdk.SampleRecord(PublisherSdk.CreateTemplate(kind)));

    public PublicationProof Compose(CancellationToken token = default) => Prepare(token).Proof;

    internal (PublicationProof Proof, ImmutableArray<PublicationRecord> Records) Prepare(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var template = Check();
        var records = Mode == PublicationDataMode.Single ? ImmutableArray.Create(Single)
            : PublisherSdk.ReadRecords(List, Mode == PublicationDataMode.TabSeparated ? '\t' : ',', token);
        return (PublisherSdk.Compose(template, records, token), records);
    }

    public string GetListHeader()
    {
        var template = Check();
        char separator = Mode == PublicationDataMode.CommaSeparated ? ',' : '\t';
        return string.Join(separator, template.Fields.Select(field => DelimitedText.Escape(field.Name, separator)));
    }

    internal PublicationTemplate Check()
    {
        if (Version != 1 || !PublisherSdk.BuiltIns.Contains(Kind) || !Enum.IsDefined(Mode) ||
            Single?.Values is not { } values || !PublisherSdk.ValidText(List, PublisherSdk.MaximumDataLength))
            throw new InvalidDataException("无法读取此版本的出版草稿或名单过长。");
        var template = PublisherSdk.CreateTemplate(Kind);
        if (values.Count != template.Fields.Length ||
            !values.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(template.Fields.Select(field => field.Name)) ||
            !values.Values.All(text => PublisherSdk.ValidText(text)))
            throw new InvalidDataException("出版草稿字段与模板不匹配。");
        return template with { CropMarks = CropMarks };
    }
}

public static partial class PublisherSdk
{
    private const int DraftByteLimit = 8 * 1024 * 1024;

    public static byte[] SerializeDraft(PublicationDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        draft.Check();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(draft, PublicationJson.Default.PublicationDraft);
        if (bytes.Length > DraftByteLimit) throw new InvalidDataException("出版草稿超过 8 MB。");
        return bytes;
    }

    public static PublicationDraft ReadDraft(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > DraftByteLimit) throw new InvalidDataException("出版草稿为空或超过 8 MB。");
        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 8 });
            using var document = JsonDocument.ParseValue(ref reader);
            if (reader.Read()) throw new InvalidDataException("草稿末尾有多余数据。");
            VerifyKeys(document.RootElement);
            var draft = document.Deserialize(PublicationJson.Default.PublicationDraft)
                ?? throw new InvalidDataException("缺少出版草稿。");
            draft.Check();
            return draft;
        }
        catch (JsonException error) { throw new InvalidDataException("出版草稿格式无效。", error); }

        static void VerifyKeys(JsonElement item)
        {
            if (item.ValueKind != JsonValueKind.Object) return;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in item.EnumerateObject())
            {
                if (names.Count >= 64 || !names.Add(entry.Name)) throw new InvalidDataException("出版草稿的字段重复或过多。");
                VerifyKeys(entry.Value);
            }
        }
    }

    public static async Task<PublicationDraft> OpenDraftAsync(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16_384, true);
        if (stream.Length is 0 or > DraftByteLimit) throw new InvalidDataException("出版草稿为空或超过 8 MB。");
        byte[] bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return ReadDraft(bytes);
    }

    public static Task SaveDraftAsync(PublicationDraft draft, string path, bool overwrite = false, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return AtomicFile.WriteAsync(path, SerializeDraft(draft), overwrite, token);
    }
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(PublicationDraft))]
internal sealed partial class PublicationJson : JsonSerializerContext;
