using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Jalium.Works.Engine;

/// <summary>Reconciles edits to a shared presentation using slide and object identities.</summary>
internal static class PresentationReconciliation
{
    internal static PresentationDocument Merge(PresentationDocument basis, PresentationDocument draft,
        PresentationDocument head, CancellationToken token = default)
    {
        if (basis.Id != draft.Id || basis.Id != head.Id)
            throw new EditConflictException("演示文稿的合并基线不一致。");
        if (basis.IsEditRestricted || draft.IsEditRestricted || head.IsEditRestricted)
            throw new EditConflictException("演示文稿已限制编辑，不能合并更改。");

        var size = Pick((basis.Width, basis.Height), (draft.Width, draft.Height), (head.Width, head.Height), "页面尺寸");
        var design = Pick(basis.Design, draft.Design, head.Design, "主题、母版和版式", Same);
        if (LayoutChanged(basis, draft) && ContentUsesOldLayout(basis, draft, head) ||
            LayoutChanged(basis, head) && ContentUsesOldLayout(basis, head, draft))
            throw new EditConflictException("页面尺寸或母版已调整，需要在当前版式下核对对象。");

        var slides = MergeOrdered(basis.Slides, draft.Slides, head.Slides, slide => slide.Id,
            (old, local, shared) => MergeSlide(old, local, shared, token), "幻灯片", token);
        var notes = Pick(basis.NotesMaster, draft.NotesMaster, head.NotesMaster, "备注母版", Same);
        var handout = Pick(basis.HandoutMaster, draft.HandoutMaster, head.HandoutMaster, "讲义母版", Same);
        var document = head with { NotesMaster = notes, HandoutMaster = handout };
        var objects = document.SourceObjects(slides, design).ToArray();
        var result = document with
        {
            Slides = slides,
            Width = size.Width,
            Height = size.Height,
            Design = design,
            NotesPaper = Pick(basis.NotesPaper, draft.NotesPaper, head.NotesPaper, "备注纸张"),
            HandoutPaper = Pick(basis.HandoutPaper, draft.HandoutPaper, head.HandoutPaper, "讲义纸张"),
            VbaProject = Pick(basis.VbaProject, draft.VbaProject, head.VbaProject, "宏项目", Same),
            ViewSettings = Pick(basis.ViewSettings, draft.ViewSettings, head.ViewSettings, "参考线和网格", Same),
            Sections = Pick(basis.Sections, draft.Sections, head.Sections, "分节", Same),
            CommentThreads = MergeComments(basis, draft, head, token),
            Assets = MergeAssets(basis.Assets, draft.Assets, head.Assets, SlidePictureAssets.References(objects, design),
                (left, right) => (left with { Bytes = default }) == (right with { Bytes = default }) &&
                    left.Bytes.AsSpan().SequenceEqual(right.Bytes.AsSpan()), token),
            MediaAssets = MergeAssets(basis.MediaAssets, draft.MediaAssets, head.MediaAssets,
                objects.Select(item => item.Media?.EmbeddedAssetId).OfType<Guid>(),
                (left, right) => (left with { Bytes = default }) == (right with { Bytes = default }) &&
                    left.Bytes.AsSpan().SequenceEqual(right.Bytes.AsSpan()), token),
            VisualAssets = MergeAssets(basis.VisualAssets, draft.VisualAssets, head.VisualAssets,
                objects.Select(item => item.Visual?.AssetId).OfType<Guid>(),
                (left, right) => (left with { Bytes = default }) == (right with { Bytes = default }) &&
                    left.Bytes.AsSpan().SequenceEqual(right.Bytes.AsSpan()), token)
        };

        try
        {
            result = result with { Slides = SlideConnectorGeometry.Reconcile(result.Slides, basis.Slides) };
            DocumentValidation.Validate(result);
            if (design is not null)
            {
                var resolved = new SlideDesignProjection(design).Resolve(result.Slides, result.Width);
                result = result with { Slides = SlideConnectorGeometry.Reconcile(resolved, result.Slides) };
            }
            return result;
        }
        catch (InvalidDataException)
        {
            throw new EditConflictException("合并后的幻灯片关系或对象属性需要核对。");
        }
    }

    internal static bool RequiresWriteLease(PresentationDocument before, PresentationDocument after)
    {
        if (LayoutChanged(before, after) || !Same(before.Sections, after.Sections) || before.Slides.Length != after.Slides.Length)
            return true;
        for (int index = 0; index < before.Slides.Length; index++)
        {
            var old = before.Slides[index];
            var next = after.Slides[index];
            if (old.Id != next.Id || !Same(old.Design, next.Design) || !Same(old.Animations, next.Animations) ||
                !SameArrangement(old.Objects, next.Objects)) return true;
        }
        return false;
    }

    private static bool SameArrangement(ImmutableArray<SlideObject> before, ImmutableArray<SlideObject> after)
    {
        if (before == after) return true;
        if (before.Length != after.Length) return false;
        for (int index = 0; index < before.Length; index++)
        {
            var item = before[index];
            var next = after[index];
            if (item.Id != next.Id || item.Kind != next.Kind
                || !SameArrangement(item.Group?.Children ?? [], next.Group?.Children ?? [])) return false;
        }
        return true;
    }

    private static bool LayoutChanged(PresentationDocument basis, PresentationDocument next) =>
        basis.Width != next.Width || basis.Height != next.Height || !Same(basis.Design, next.Design);

    private static bool ContentUsesOldLayout(PresentationDocument basis, PresentationDocument layout, PresentationDocument edits) =>
        LayoutChanged(layout, edits) && !Same(basis.Slides, edits.Slides);

    private static Slide MergeSlide(Slide basis, Slide draft, Slide head, CancellationToken token)
    {
        var location = $"幻灯片 {basis.Id:N}";
        if (!Same(basis.Design, draft.Design) && !Same(draft.Design, head.Design) && !Same(basis.Objects, head.Objects) ||
            !Same(basis.Design, head.Design) && !Same(head.Design, draft.Design) && !Same(basis.Objects, draft.Objects))
            throw Conflict($"{location} 的版式");

        return head with
        {
            Background = Pick(basis.Background, draft.Background, head.Background, $"{location} 的背景"),
            Notes = Pick(basis.Notes, draft.Notes, head.Notes, $"{location} 的备注"),
            Hidden = Pick(basis.Hidden, draft.Hidden, head.Hidden, $"{location} 的显示状态"),
            Design = Pick(basis.Design, draft.Design, head.Design, $"{location} 的版式", Same),
            Transition = Pick(basis.Transition, draft.Transition, head.Transition, $"{location} 的切换", Same),
            Animations = Pick(basis.Animations, draft.Animations, head.Animations, $"{location} 的动画顺序", Same),
            ReadingOrder = Pick(basis.ReadingOrder, draft.ReadingOrder, head.ReadingOrder, $"{location} 的阅读顺序", Same),
            Rehearsal = Pick(basis.Rehearsal, draft.Rehearsal, head.Rehearsal, $"{location} 的排练计时", Same),
            Objects = MergeOrdered(basis.Objects, draft.Objects, head.Objects, item => item.Id,
                (old, local, shared) => MergeObject(old, local, shared, token), "对象", token)
        };
    }

    internal static SlideObject MergeObject(SlideObject basis, SlideObject draft, SlideObject head, CancellationToken token = default)
    {
        string location = $"对象 {basis.Id:N}";
        if (basis.Kind != draft.Kind || basis.Kind != head.Kind)
            return Pick(basis, draft, head, location, Same);

        var connector = MergeConnector(basis.Connector, draft.Connector, head.Connector, location);
        var derived = MergeConnectorFrame(basis, draft, head, location);
        var position = derived is not null ? (derived.Bounds.X, derived.Bounds.Y) :
            Pick((basis.Bounds.X, basis.Bounds.Y), (draft.Bounds.X, draft.Bounds.Y), (head.Bounds.X, head.Bounds.Y), $"{location} 的位置");
        var dimensions = derived is not null ? (derived.Bounds.Width, derived.Bounds.Height) :
            Pick((basis.Bounds.Width, basis.Bounds.Height), (draft.Bounds.Width, draft.Bounds.Height),
                (head.Bounds.Width, head.Bounds.Height), $"{location} 的尺寸");
        var text = Pick((basis.Text, basis.RichText), (draft.Text, draft.RichText), (head.Text, head.RichText),
            $"{location} 的文字", (first, second) => first.Text == second.Text && Same(first.RichText, second.RichText));
        var picture = Pick(Picture(basis), Picture(draft), Picture(head), $"{location} 的图片或裁剪",
            (left, right) => left.AssetId == right.AssetId && left.OriginalPictureAssetId == right.OriginalPictureAssetId &&
                left.Crop == right.Crop && left.PictureMask == right.PictureMask &&
                left.PictureMaskAdjustments.AsSpan().SequenceEqual(right.PictureMaskAdjustments.AsSpan()) && Same(left.PictureOutline, right.PictureOutline));
        return head with
        {
            Bounds = new(position.X, position.Y, dimensions.Width, dimensions.Height),
            Rotation = derived?.Rotation ?? Pick(basis.Rotation, draft.Rotation, head.Rotation, $"{location} 的旋转"),
            FlipHorizontal = derived?.FlipHorizontal ?? Pick(basis.FlipHorizontal, draft.FlipHorizontal, head.FlipHorizontal, $"{location} 的水平翻转"),
            FlipVertical = derived?.FlipVertical ?? Pick(basis.FlipVertical, draft.FlipVertical, head.FlipVertical, $"{location} 的垂直翻转"),
            Connector = connector,
            Text = text.Text,
            RichText = text.RichText,
            PointSize = Pick(basis.PointSize, draft.PointSize, head.PointSize, $"{location} 的字号"),
            Bold = Pick(basis.Bold, draft.Bold, head.Bold, $"{location} 的字重"),
            Color = Pick(basis.Color, draft.Color, head.Color, $"{location} 的文字颜色"),
            Alignment = Pick(basis.Alignment, draft.Alignment, head.Alignment, $"{location} 的文字对齐"),
            Fill = Pick(basis.Fill, draft.Fill, head.Fill, $"{location} 的填充"),
            Stroke = Pick(basis.Stroke, draft.Stroke, head.Stroke, $"{location} 的描边"),
            Effects = Pick(basis.Effects, draft.Effects, head.Effects, $"{location} 的形状效果"),
            TextBox = Pick(basis.TextBox, draft.TextBox, head.TextBox, $"{location} 的文本框设置", Same),
            Design = MergeObjectDesign(basis.Design, draft.Design, head.Design, location),
            AlternateText = Pick(basis.AlternateText, draft.AlternateText, head.AlternateText, $"{location} 的替代文字"),
            Name = Pick(basis.Name, draft.Name, head.Name, $"{location} 的对象名称"),
            Hidden = Pick(basis.Hidden, draft.Hidden, head.Hidden, $"{location} 的显示状态"),
            ClickAction = Pick(basis.ClickAction, draft.ClickAction, head.ClickAction, $"{location} 的点击操作"),
            IsDecorative = Pick(basis.IsDecorative, draft.IsDecorative, head.IsDecorative, $"{location} 的装饰标记"),
            MorphKey = Pick(basis.MorphKey, draft.MorphKey, head.MorphKey, $"{location} 的变形配对"),
            AssetId = picture.AssetId,
            OriginalPictureAssetId = picture.OriginalPictureAssetId,
            Crop = picture.Crop,
            PictureMask = picture.PictureMask,
            PictureMaskAdjustments = picture.PictureMaskAdjustments,
            PictureOutline = picture.PictureOutline,
            PictureOpacity = Pick(basis.PictureOpacity, draft.PictureOpacity, head.PictureOpacity, $"{location} 的图片透明度"),
            Table = Pick(basis.Table, draft.Table, head.Table, $"{location} 的表格", Same),
            Chart = Pick(basis.Chart, draft.Chart, head.Chart, $"{location} 的图表", Same),
            Media = Pick(basis.Media, draft.Media, head.Media, $"{location} 的媒体设置", Same),
            Visual = Pick(basis.Visual, draft.Visual, head.Visual, $"{location} 的视觉资源", Same),
            Group = MergeGroup(basis.Group, draft.Group, head.Group, location, token)
        };
    }

    private static SlideConnector? MergeConnector(SlideConnector? basis, SlideConnector? draft, SlideConnector? head, string location)
    {
        if (basis is null || draft is null || head is null)
            return Pick(basis, draft, head, $"{location} 的连接线");
        return new(
            Pick(basis.Kind, draft.Kind, head.Kind, $"{location} 的连接线路径"),
            Pick(basis.Start, draft.Start, head.Start, $"{location} 的连接线起点"),
            Pick(basis.End, draft.End, head.End, $"{location} 的连接线终点"),
            Pick(basis.BendAdjustment, draft.BendAdjustment, head.BendAdjustment, $"{location} 的折弯位置"));
    }

    private static SlideObject? MergeConnectorFrame(SlideObject basis, SlideObject draft, SlideObject head, string location)
    {
        if (basis.Connector is not { } original || draft.Connector is not { } local || head.Connector is not { } shared ||
            original.Start is null && original.End is null && local.Start is null && local.End is null &&
            shared.Start is null && shared.End is null)
            return null;

        var oldPoints = SlideConnectorGeometry.GetEndpoints(basis);
        var localPoints = SlideConnectorGeometry.GetEndpoints(draft);
        var headPoints = SlideConnectorGeometry.GetEndpoints(head);
        var start = Pick((original.Start, oldPoints.Start), (local.Start, localPoints.Start), (shared.Start, headPoints.Start),
            $"{location} 的连接线起点位置", SameEndpoint).Item2;
        var end = Pick((original.End, oldPoints.End), (local.End, localPoints.End), (shared.End, headPoints.End),
            $"{location} 的连接线终点位置", SameEndpoint).Item2;
        var frame = head with { Rotation = Pick(basis.Rotation, draft.Rotation, head.Rotation, $"{location} 的旋转") };
        // Attached endpoints are derived from their target shapes after merging the layer.
        return SlideConnectorGeometry.Reposition(frame, start, end);

        static bool SameEndpoint((SlideConnectorAnchor? Anchor, SlideConnectorPoint Point) a,
            (SlideConnectorAnchor? Anchor, SlideConnectorPoint Point) b) =>
            a.Anchor == b.Anchor && (a.Anchor is not null || a.Point == b.Point);
    }

    private static (Guid? AssetId, Guid? OriginalPictureAssetId, ImageCrop? Crop, SlidePictureMask PictureMask,
        ImmutableArray<SlidePictureMaskAdjustment> PictureMaskAdjustments, SlidePicturePath? PictureOutline) Picture(SlideObject item) =>
        (item.AssetId, item.OriginalPictureAssetId, item.Crop, item.PictureMask, item.PictureMaskAdjustments, item.PictureOutline);

    private static SlideObjectDesign? MergeObjectDesign(SlideObjectDesign? basis, SlideObjectDesign? draft,
        SlideObjectDesign? head, string location)
    {
        if (basis is null || draft is null || head is null) return Pick(basis, draft, head, $"{location} 的主题绑定");
        var placeholder = Pick((basis.PlaceholderIndex, basis.PlaceholderType), (draft.PlaceholderIndex, draft.PlaceholderType),
            (head.PlaceholderIndex, head.PlaceholderType), $"{location} 的占位符");
        // Each branch can override different inherited properties. Combining the
        // changed flags keeps a concurrent geometry and formatting override.
        var inherited = basis.Inherited ^ ((basis.Inherited ^ draft.Inherited) | (basis.Inherited ^ head.Inherited));
        return new(placeholder.PlaceholderIndex, placeholder.PlaceholderType, inherited,
            Pick(basis.TextColor, draft.TextColor, head.TextColor, $"{location} 的主题文字颜色"),
            Pick(basis.Fill, draft.Fill, head.Fill, $"{location} 的主题填充"),
            Pick(basis.Line, draft.Line, head.Line, $"{location} 的主题描边"),
            Pick(basis.LatinFont, draft.LatinFont, head.LatinFont, $"{location} 的西文字体"),
            Pick(basis.EastAsianFont, draft.EastAsianFont, head.EastAsianFont, $"{location} 的东亚字体"));
    }

    private static SlideObjectGroup? MergeGroup(SlideObjectGroup? basis, SlideObjectGroup? draft, SlideObjectGroup? head,
        string location, CancellationToken token)
    {
        if (basis is null || draft is null || head is null) return Pick(basis, draft, head, $"{location} 的组合", Same);
        return new(Pick(basis.Name, draft.Name, head.Name, $"{location} 的组合名称"),
            Pick(basis.ChildBounds, draft.ChildBounds, head.ChildBounds, $"{location} 的组合坐标系"),
            MergeOrdered(basis.Children, draft.Children, head.Children, item => item.Id,
                (old, local, shared) => MergeObject(old, local, shared, token), "组合成员", token))
        {
            Diagram = Pick(basis.Diagram, draft.Diagram, head.Diagram, $"{location} 的图示层级", Same)
        };
    }

    private static ImmutableArray<T> MergeOrdered<T>(ImmutableArray<T> basis, ImmutableArray<T> draft,
        ImmutableArray<T> head, Func<T, Guid> identity, Func<T, T, T, T> merge, string label, CancellationToken token)
        where T : class
    {
        var previous = basis.ToDictionary(identity);
        var local = draft.ToDictionary(identity);
        var current = head.ToDictionary(identity);
        var order = Pick(basis.Select(identity).ToArray(), draft.Select(identity).ToArray(), head.Select(identity).ToArray(),
            $"{label}的加入、删除或顺序", (left, right) => left.AsSpan().SequenceEqual(right));
        var remaining = order.ToHashSet();
        foreach (var id in previous.Keys)
        {
            if (remaining.Contains(id)) continue;
            token.ThrowIfCancellationRequested();
            if ((local.GetValueOrDefault(id) ?? current.GetValueOrDefault(id)) is { } survivor && !Same(previous[id], survivor))
                throw new EditConflictException($"{label} {id:N} 已删除，另一个版本仍含对此项目的编辑。");
        }

        var result = ImmutableArray.CreateBuilder<T>(order.Length);
        foreach (Guid id in order)
        {
            token.ThrowIfCancellationRequested();
            var old = previous.GetValueOrDefault(id);
            var edit = local.GetValueOrDefault(id);
            var saved = current.GetValueOrDefault(id);
            if (old is null || edit is null || saved is null)
                result.Add(Pick(old, edit, saved, $"{label} {id:N}", Same) ??
                    throw Conflict($"{label} {id:N}"));
            else if (Same(old, edit)) result.Add(saved);
            else if (Same(old, saved) || Same(edit, saved)) result.Add(edit);
            else result.Add(merge(old, edit, saved));
        }
        return result.MoveToImmutable();
    }

    private static ImmutableArray<SlideCommentThread> MergeComments(PresentationDocument basis,
        PresentationDocument draft, PresentationDocument head, CancellationToken token)
    {
        var before = basis.CommentThreads.ToDictionary(item => item.Id);
        var local = draft.CommentThreads.ToDictionary(item => item.Id);
        var current = head.CommentThreads.ToDictionary(item => item.Id);
        var result = ImmutableArray.CreateBuilder<SlideCommentThread>();
        foreach (var id in current.Keys.Concat(local.Keys).Distinct())
        {
            token.ThrowIfCancellationRequested();
            if (Pick(before.GetValueOrDefault(id), local.GetValueOrDefault(id), current.GetValueOrDefault(id),
                "同一批注线程", Same) is { } thread) result.Add(thread);
        }
        return result.ToImmutable();
    }

    private static ImmutableDictionary<Guid, T> MergeAssets<T>(ImmutableDictionary<Guid, T> basis,
        ImmutableDictionary<Guid, T> draft, ImmutableDictionary<Guid, T> head, IEnumerable<Guid> used,
        Func<T, T, bool> equal, CancellationToken token) where T : class
    {
        var result = ImmutableDictionary.CreateBuilder<Guid, T>();
        foreach (var id in used.Distinct())
        {
            token.ThrowIfCancellationRequested();
            var old = basis.GetValueOrDefault(id);
            // A snapshot can drop an unreferenced asset. A surviving object in
            // either branch still needs that asset.
            var chosen = Pick(old, draft.GetValueOrDefault(id) ?? old, head.GetValueOrDefault(id) ?? old, "对象的嵌入资源",
                (first, second) => ReferenceEquals(first, second) || first is not null && second is not null && equal(first, second));
            result.Add(id, chosen ?? throw Conflict("对象的嵌入资源"));
        }
        return result.ToImmutable();
    }

    private static T Pick<T>(T basis, T draft, T head, string field, Func<T, T, bool>? equal = null)
    {
        equal ??= EqualityComparer<T>.Default.Equals;
        if (equal(basis, draft)) return head;
        if (equal(basis, head) || equal(draft, head)) return draft;
        throw Conflict(field);
    }

    private static bool Same<T>(T left, T right)
    {
        if (EqualityComparer<T>.Default.Equals(left, right)) return true;
        if (left is null || right is null) return false;
        var metadata = (JsonTypeInfo<T>)DocumentJson.Default.GetTypeInfo(typeof(T))!;
        return JsonSerializer.SerializeToUtf8Bytes(left, metadata).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right, metadata));
    }

    internal static bool EqualModel(PresentationDocument first, PresentationDocument second) =>
        ReferenceEquals(first, second) || Hash(first).AsSpan().SequenceEqual(Hash(second));

    private static byte[] Hash(PresentationDocument document)
    {
        using var algorithm = SHA256.Create();
        using var output = new CryptoStream(Stream.Null, algorithm, CryptoStreamMode.Write);
        JsonSerializer.Serialize(output, (OfficeDocument)document, DocumentJson.Default.OfficeDocument);
        output.FlushFinalBlock();
        return algorithm.Hash!;
    }

    private static EditConflictException Conflict(string field) => new($"{field} 在两个版本中都有不同修改。");
}
