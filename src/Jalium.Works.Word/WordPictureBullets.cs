using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    /// <summary>Applies a raster bullet to selected paragraphs, retaining a common list level when one is selected.</summary>
    public static EditResult ApplyPictureBullets(WorksSession session, IReadOnlyCollection<Guid> paragraphs, RasterAsset asset,
        string? alternateText = null, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var document = snapshot.Document as TextDocument ?? throw new ArgumentException("图片项目符号需要正文会话。", nameof(session));
        var edit = CreatePictureBulletEdit(document, paragraphs, asset, alternateText);
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.picture-bullet", [edit]));
    }

    /// <summary>Sets a picture to the specified dimensions on one list level. Null restores the level's text marker.</summary>
    public static EditResult SetListLevelPicture(WorksSession session, Guid listId, int level, TextPictureBullet? bullet,
        RasterAsset? asset = null, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var document = snapshot.Document as TextDocument ?? throw new ArgumentException("图片项目符号需要正文会话。", nameof(session));
        var edit = CreateListLevelPictureEdit(document, listId, level, bullet, asset);
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.picture-bullet", [edit]));
    }

    internal static SetTextList CreatePictureBulletEdit(TextDocument document, IReadOnlyCollection<Guid> paragraphs,
        RasterAsset asset, string? alternateText = null)
    {
        ArgumentNullException.ThrowIfNull(paragraphs);
        ArgumentNullException.ThrowIfNull(asset);
        asset.Validate();
        if (paragraphs.Count is 0 or > 100_000)
            throw new ArgumentException("请选择要设置为图片项目符号的段落。", nameof(paragraphs));
        var remaining = paragraphs.ToHashSet();
        var selected = TextNavigation.Story(document).Where(paragraph => remaining.Remove(paragraph.Id)).ToArray();
        if (remaining.Count != 0) throw new ArgumentException("找不到选区内的段落。", nameof(paragraphs));
        double scale = Math.Min(.75, Math.Min(24d / asset.PixelWidth, 11d / asset.PixelHeight));
        var bullet = new TextPictureBullet(asset.Id, Math.Round(asset.PixelWidth * scale, 3), Math.Round(asset.PixelHeight * scale, 3),
            alternateText);
        if (!bullet.IsValid) throw new ArgumentException("图片项目符号的尺寸或替代文字无效。", nameof(alternateText));

        if (selected[0].Numbering is { } common && selected.All(paragraph =>
            paragraph.Numbering is { } other && other.ListId == common.ListId && other.Level == common.Level))
            return CreateListLevelPictureEdit(document, common.ListId, common.Level, bullet, asset);

        var style = TextListStyle.Create(TextListFormat.Bullet);
        style = style with { Levels = style.Levels.SetItem(0, style.Levels[0] with { PictureBullet = bullet }) };
        var instance = new TextListInstance(Guid.NewGuid(), style.Id, []);
        var assignments = selected.ToImmutableDictionary(paragraph => paragraph.Id,
            _ => (TextListAssignment?)new TextListAssignment(instance.Id, 0));
        return new SetTextList(assignments, style, instance) { AddPictureAsset = asset };
    }

    internal static SetTextList CreateListLevelPictureEdit(TextDocument document, Guid listId, int level,
        TextPictureBullet? bullet, RasterAsset? asset)
    {
        if (bullet?.IsValid == false || asset is not null && bullet?.AssetId != asset.Id)
            throw new ArgumentException("图片项目符号的资源或尺寸无效。", nameof(bullet));
        var (list, style, currentOverride) = ListLevel(document, listId, level);
        if (list is null || (currentOverride?.Definition ?? style) is not { } current)
            throw new ArgumentException("找不到要设置图片的列表级别。", nameof(level));
        var next = bullet is null ? current with { PictureBullet = null } : current with
        {
            Format = TextListFormat.Bullet,
            Pattern = current.Format == TextListFormat.Bullet && current.Pattern.Length > 0 ? current.Pattern : "•",
            MarkerFont = current.Format == TextListFormat.Bullet ? current.MarkerFont : null,
            PictureBullet = bullet
        };
        var added = asset is not null && !document.Assets.ContainsKey(asset.Id) ? asset : null;
        return EditListLevel(list, style, currentOverride, current, next, added);
    }
}
