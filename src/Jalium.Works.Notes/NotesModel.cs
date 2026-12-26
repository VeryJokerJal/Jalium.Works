using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Jalium.Works.Notes;

public enum NotesNodeKind { Notebook, SectionGroup, Section, Page }
public enum NotesBlockKind { Paragraph, Heading, Bullet, Numbered, Task, Code }
public enum NotesSourceKind { Text, Ocr, Transcript, TimeNote }
public enum NotesSearchKind { PageTitle, Text, TableCell, MediaCaption, Tag, AttachmentName, Ocr, Transcript, TimeNote }

public sealed record NotesNode(Guid Id, NotesNodeKind Kind, string Title, Guid? ParentId = null)
{
    [JsonInclude]
    public DateTimeOffset? DeletedUtc { get; internal init; }
}
public sealed record NotesTarget(Guid PageId, Guid? ObjectId = null);
public sealed record NotesBlock(string Text, NotesBlockKind Kind = NotesBlockKind.Paragraph, bool Checked = false,
    NotesTarget? Target = null, string? Url = null);
public sealed record NotesSourceText(NotesSourceKind Kind, string Text, int? SourcePage = null, TimeSpan? StartsAt = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TimeSpan? EndsAt { get; init; }
}
public sealed record NotesHit(NotesTarget Target, NotesSearchKind Kind, string Excerpt, int Offset, int? ItemIndex = null,
    int? SourcePage = null, TimeSpan? StartsAt = null);

public readonly record struct NotesBounds(double X, double Y, double Width, double Height)
{
    public bool Contains(double x, double y) => x >= X && x < X + Width && y >= Y && y < Y + Height;
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(NotesText), "text")]
[JsonDerivedType(typeof(NotesTable), "table")]
[JsonDerivedType(typeof(NotesImage), "image")]
[JsonDerivedType(typeof(NotesAttachment), "attachment")]
[JsonDerivedType(typeof(NotesInk), "ink")]
public abstract record NotesContent;

public sealed partial record NotesText(ImmutableArray<NotesBlock> Blocks) : NotesContent
{
    public static NotesText FromText(string text) => new([new(text)]);
}

public sealed record NotesTable(ImmutableArray<ImmutableArray<string>> Rows) : NotesContent;
public sealed record NotesImage(Guid AssetId, string Caption = "") : NotesContent;
public sealed record NotesAttachment(Guid AssetId, string Caption = "", Guid? PreviewAssetId = null) : NotesContent;
public sealed record NotesInk(ImmutableArray<NotesStroke> Strokes) : NotesContent;
public readonly record struct NotesInkPoint(double X, double Y, float Pressure);
public sealed record NotesStroke(Guid Id, string Color, double Width, ImmutableArray<NotesInkPoint> Points);

/// <summary>Objects are painted in the order in which they appear in the snapshot. Each object has a document-space rectangle.</summary>
public sealed record NotesObject(Guid Id, Guid PageId, NotesBounds Bounds, NotesContent Content)
{
    public ImmutableArray<string> Tags { get; init; } = [];
    public ImmutableArray<NotesSourceText> SourceText { get; init; } = [];
}

public sealed record NotesAsset(Guid Id, string FileName, string MediaType,
    [property: JsonConverter(typeof(NotesAssetBytesConverter))] ImmutableArray<byte> Bytes, string Sha256)
{
    public static NotesAsset Create(string fileName, string mediaType, ReadOnlySpan<byte> data)
    {
        if (data.Length is < 1 or > NotesValidation.MaximumAssetBytes) throw new InvalidDataException("笔记附件超出容量。");
        return new(Guid.NewGuid(), fileName, mediaType, [.. data], Convert.ToHexString(SHA256.HashData(data)));
    }
}

public sealed record NotesSnapshot(Guid Id, long Revision, ImmutableArray<NotesNode> Nodes, ImmutableArray<NotesObject> Objects,
    ImmutableArray<NotesAsset> Assets)
{
    private readonly ImmutableArray<NotesPageVersion> _history = [];
    private readonly ImmutableArray<NotesLockedSection> _lockedSections = [];

    // Version 1 files omit both arrays. Source-generated readers may supply default instead of an empty array.
    public ImmutableArray<NotesPageVersion> History
    {
        get => _history;
        init => _history = value.IsDefault ? [] : value;
    }
    public ImmutableArray<NotesLockedSection> LockedSections
    {
        get => _lockedSections;
        init => _lockedSections = value.IsDefault ? [] : value;
    }

    [JsonIgnore]
    public ImmutableArray<Guid> UnlockedSections { get; internal init; } = [];

    public NotesObject? HitTest(Guid pageId, double x, double y)
    {
        if (NotesSdk.TrashedPages(this).Contains(pageId)) return null;
        for (int index = Objects.Length - 1; index >= 0; index--)
        {
            var item = Objects[index];
            if (item.PageId == pageId && item.Content is not NotesInk { Strokes.IsEmpty: true } && item.Bounds.Contains(x, y)) return item;
        }
        return null;
    }
}
