using System.Security.Cryptography;

namespace Jalium.Works.Notes;

internal static class NotesValidation
{
    internal const int MaximumAssetBytes = 8 * 1024 * 1024;
    internal const int MaximumStoreBytes = 64 * 1024 * 1024;
    internal const int MaximumPoints = 250_000;
    internal const int MaximumHistoricalObjects = 32768;
    internal const int MaximumTotalAssets = 32 * 1024 * 1024;
    internal const int MaximumTotalText = 2_000_000;
    internal const double CoordinateLimit = 100_000;

    internal static void Validate(NotesSnapshot snapshot)
    {
        if (snapshot.Id == Guid.Empty || snapshot.Revision < 0 || snapshot.Nodes.IsDefaultOrEmpty ||
            snapshot.Nodes.Length > 8192 || snapshot.Objects.IsDefault || snapshot.Objects.Length > 8192 ||
            snapshot.Assets.IsDefault || snapshot.Assets.Length > 1024 || snapshot.History.IsDefault ||
            snapshot.History.Length > 128 || snapshot.UnlockedSections.IsDefault || snapshot.LockedSections.IsDefault) Invalid();
        var ids = new HashSet<Guid>();
        var nodes = new Dictionary<Guid, NotesNode>();
        foreach (var node in snapshot.Nodes)
        {
            if (node is null || node.Id == Guid.Empty || !ids.Add(node.Id) || !Enum.IsDefined(node.Kind) ||
                !Text(node.Title, 256, singleLine: true) || string.IsNullOrWhiteSpace(node.Title)) Invalid();
            if (node.DeletedUtc is { } deleted && (node.Kind != NotesNodeKind.Page || deleted.Offset != TimeSpan.Zero)) Invalid();
            nodes.Add(node.Id, node);
        }
        foreach (var node in snapshot.Nodes)
        {
            if (node.Kind == NotesNodeKind.Notebook)
            {
                if (node.ParentId is not null) Invalid();
                continue;
            }
            if (node.ParentId is not { } parent || !nodes.TryGetValue(parent, out var owner))
                throw new InvalidDataException("笔记层级缺少上级。");
            if (node.Kind == NotesNodeKind.Page
                ? owner.Kind is not (NotesNodeKind.Section or NotesNodeKind.Page)
                : owner.Kind is not (NotesNodeKind.Notebook or NotesNodeKind.SectionGroup)) Invalid();
            int depth = 1;
            while (owner.ParentId is { } ancestor)
            {
                if (++depth > 24 || !nodes.TryGetValue(ancestor, out owner) || owner.Id == node.Id) Invalid();
            }
        }
        var hidden = NotesProtection.ValidateHeaders(snapshot, nodes, ids);
        long bytes = hidden.AssetBytes;
        var media = new Dictionary<Guid, NotesAsset>();
        var recordings = new Dictionary<Guid, NotesAudioClip>();
        foreach (var asset in snapshot.Assets)
        {
            if (asset is null || asset.Id == Guid.Empty || !ids.Add(asset.Id) ||
                !Text(asset.FileName, 255, singleLine: true) || string.IsNullOrWhiteSpace(asset.FileName) ||
                asset.FileName.Contains('/') || asset.FileName.Contains('\\') || asset.FileName is "." or ".." ||
                !Text(asset.MediaType, 128, singleLine: true) || asset.Bytes.IsDefaultOrEmpty ||
                asset.Bytes.Length > MaximumAssetBytes || (bytes += asset.Bytes.Length) > MaximumTotalAssets ||
                !string.Equals(asset.Sha256, Convert.ToHexString(SHA256.HashData(asset.Bytes.AsSpan())), StringComparison.Ordinal))
                Invalid();
            media.Add(asset.Id, asset);
        }
        var objects = new Dictionary<Guid, NotesObject>();
        foreach (var item in snapshot.Objects)
        {
            if (item is null || item.Id == Guid.Empty || !ids.Add(item.Id) ||
                !nodes.TryGetValue(item.PageId, out var page) || page.Kind != NotesNodeKind.Page || !Bounds(item.Bounds)) Invalid();
            objects.Add(item.Id, item);
        }
        long characters = hidden.Characters;
        long points = hidden.InkPoints;
        foreach (var item in snapshot.Objects) ValidateObject(item);
        int versions = hidden.HistoricalObjects;
        var perPage = new Dictionary<Guid, int>();
        foreach (var version in snapshot.History)
        {
            if (version is null || version.Id == Guid.Empty || !ids.Add(version.Id) ||
                !nodes.TryGetValue(version.PageId, out var page) || page.Kind != NotesNodeKind.Page ||
                !Text(version.Title, 256, true) || string.IsNullOrWhiteSpace(version.Title) ||
                !Text(version.Label, 100, true) || string.IsNullOrWhiteSpace(version.Label) ||
                version.Revision < 0 || version.Revision > snapshot.Revision ||
                version.CapturedUtc.Offset != TimeSpan.Zero || version.Objects.IsDefault ||
                version.Objects.Length > 8192 || (versions += version.Objects.Length) > MaximumHistoricalObjects) Invalid();
            perPage[version.PageId] = perPage.GetValueOrDefault(version.PageId) + 1;
            if (perPage[version.PageId] > 16) Invalid();
            var previousIds = new HashSet<Guid>();
            foreach (var item in version.Objects)
            {
                if (item is null || item.Id == Guid.Empty || !previousIds.Add(item.Id) || item.PageId != version.PageId ||
                    !Bounds(item.Bounds)) Invalid();
                ValidateObject(item);
            }
        }
        NotesProtection.ValidateAssets(snapshot);

        void ValidateObject(NotesObject item)
        {
            if (item.Tags.IsDefault || item.Tags.Length > 24 || item.Tags.Any(tag => !Text(tag, 80, singleLine: true) || string.IsNullOrWhiteSpace(tag)) ||
                item.Tags.Distinct(StringComparer.OrdinalIgnoreCase).Count() != item.Tags.Length ||
                item.SourceText.IsDefault || item.SourceText.Length > 128) Invalid();
            foreach (var source in item.SourceText)
            {
                if (source is null || !Enum.IsDefined(source.Kind) ||
                    source.SourcePage is < 1 || source.StartsAt < TimeSpan.Zero ||
                    (source.Kind is NotesSourceKind.Transcript or NotesSourceKind.TimeNote) != source.StartsAt.HasValue) Invalid();
                if (source.Kind == NotesSourceKind.TimeNote || source.EndsAt.HasValue)
                {
                    if (source.SourcePage.HasValue || string.IsNullOrWhiteSpace(source.Text) || source.StartsAt is null ||
                        item.Content is not NotesAttachment file || !media.TryGetValue(file.AssetId, out var asset))
                        throw new InvalidDataException("录音时间标记缺少对应的声音或文字。");
                    if (!recordings.TryGetValue(file.AssetId, out var clip))
                        recordings.Add(file.AssetId, clip = NotesAudioClip.Read(asset));
                    if (!clip.IsValidRange(source.StartsAt.Value, source.EndsAt ?? clip.Duration))
                        throw new InvalidDataException("时间标记超出录音范围。");
                }
                AddText(source.Text, 20_000);
            }
            switch (item.Content)
            {
                case NotesText text when !text.Blocks.IsDefaultOrEmpty && text.Blocks.Length <= 1024:
                    foreach (var block in text.Blocks)
                    {
                        if (block is null || !Enum.IsDefined(block.Kind) || block.Checked && block.Kind != NotesBlockKind.Task ||
                            block.Target is { } target && (block.Url is not null || !TargetExists(target)) ||
                            block.Url is { } url && !Link(url)) Invalid();
                        AddText(block.Text, 60_000);
                    }
                    break;
                case NotesTable table when !table.Rows.IsDefaultOrEmpty && table.Rows.Length <= 64 &&
                    !table.Rows[0].IsDefault && table.Rows[0].Length is > 0 and <= 16:
                    foreach (var row in table.Rows)
                    {
                        if (row.IsDefault || row.Length != table.Rows[0].Length) Invalid();
                        foreach (string value in row) AddText(value, 8192);
                    }
                    break;
                case NotesImage image when IsImage(image.AssetId):
                    AddText(image.Caption, 2048);
                    break;
                case NotesAttachment attachment when media.ContainsKey(attachment.AssetId) &&
                    (attachment.PreviewAssetId is null || IsImage(attachment.PreviewAssetId.Value)):
                    AddText(attachment.Caption, 2048);
                    break;
                case NotesInk ink when !ink.Strokes.IsDefault && ink.Strokes.Length <= 4096:
                    var strokeIds = new HashSet<Guid>();
                    foreach (var stroke in ink.Strokes)
                    {
                        if (stroke is null || stroke.Id == Guid.Empty || !strokeIds.Add(stroke.Id) ||
                            stroke.Color is not { Length: 7 } color || color[0] != '#' || color.Skip(1).Any(value => !char.IsAsciiHexDigit(value)) ||
                            !double.IsFinite(stroke.Width) || stroke.Width is < .1 or > 256 ||
                            stroke.Points.IsDefaultOrEmpty || stroke.Points.Length > 4096 || (points += stroke.Points.Length) > MaximumPoints ||
                            stroke.Points.Any(point => !double.IsFinite(point.X) || !double.IsFinite(point.Y) || !float.IsFinite(point.Pressure) ||
                                point.X < 0 || point.X > item.Bounds.Width || point.Y < 0 || point.Y > item.Bounds.Height || point.Pressure is < 0 or > 1))
                            Invalid();
                    }
                    break;
                default: Invalid(); break;
            }
        }

        void AddText(string value, int maximum)
        {
            if (!Text(value, maximum) || (characters += value.Length) > MaximumTotalText) Invalid();
        }

        bool TargetExists(NotesTarget target) => target.ObjectId is { } objectId
            ? objects.ContainsKey(objectId) || hidden.Objects.Contains(objectId)
            : hidden.Pages.Contains(target.PageId) || nodes.TryGetValue(target.PageId, out var page) && page.Kind == NotesNodeKind.Page;
        bool IsImage(Guid id) => media.TryGetValue(id, out var asset) && asset.MediaType is "image/png" or "image/jpeg";
    }

    private static bool Bounds(NotesBounds bounds) =>
        double.IsFinite(bounds.X) && double.IsFinite(bounds.Y) && double.IsFinite(bounds.Width) && double.IsFinite(bounds.Height) &&
        bounds.X >= 0 && bounds.Y >= 0 && bounds.Width >= 1 && bounds.Height >= 1 &&
        bounds.X + bounds.Width <= CoordinateLimit && bounds.Y + bounds.Height <= CoordinateLimit;

    private static bool Text(string? value, int maximum, bool singleLine = false)
    {
        if (value is null || value.Length > maximum) return false;
        for (int index = 0; index < value.Length; index++)
        {
            char current = value[index];
            if (char.IsControl(current) && (singleLine || current is not ('\n' or '\r' or '\t'))) return false;
            if (char.IsSurrogate(current))
            {
                if (index + 1 == value.Length || !char.IsSurrogatePair(current, value[index + 1])) return false;
                index++;
            }
        }
        return true;
    }

    internal static bool Link(string value) => Text(value, 4096, singleLine: true) &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == "mailto" ||
            uri.Scheme is "http" or "https" && uri.Host.Length != 0 && uri.UserInfo.Length == 0);

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    internal static void Invalid() => throw new InvalidDataException("笔记结构、位置或内容无效，或超出本地工作区容量。");
}
