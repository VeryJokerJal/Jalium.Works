using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public enum SlideLayoutPreset { Blank, TitleAndContent, TwoContent }

public sealed record SlideDesignAddition(EditResult Edit, Guid MasterId, Guid LayoutId);

public static partial class PowerPointSdk
{
    /// <summary>Adds a starter master or copies a master's theme, layouts and artwork into independent design parts.</summary>
    public static SlideDesignAddition AddSlideMaster(WorksSession session, string? name = null, Guid? copyFrom = null, long? expectedRevision = null)
        => AddDesign(session, expectedRevision, deck => PrepareAddMaster(deck, name, copyFrom));

    /// <summary>Adds a preset layout or copies a layout under the requested master.</summary>
    public static SlideDesignAddition AddSlideLayout(WorksSession session, Guid masterId, string? name = null,
        SlideLayoutPreset preset = SlideLayoutPreset.Blank, Guid? copyFrom = null, long? expectedRevision = null)
        => AddDesign(session, expectedRevision, deck => PrepareAddLayout(deck, masterId, name, preset, copyFrom));

    public static EditResult RenameSlideMaster(WorksSession session, Guid masterId, string name, long? expectedRevision = null)
        => EditLibrary(session, expectedRevision, deck => PrepareRenameMaster(deck, masterId, name));

    public static EditResult RenameSlideLayout(WorksSession session, Guid layoutId, string name, long? expectedRevision = null)
        => EditLibrary(session, expectedRevision, deck => PrepareRenameLayout(deck, layoutId, name));

    /// <summary>Removes the master and its layouts, reassigning affected slides in the same revision if required.</summary>
    public static EditResult RemoveSlideMaster(WorksSession session, Guid masterId, Guid? replacementLayoutId = null, long? expectedRevision = null)
        => EditLibrary(session, expectedRevision, deck => PrepareRemoveMaster(deck, masterId, replacementLayoutId));

    /// <summary>Removes a layout. A layout in use requires an explicit surviving replacement.</summary>
    public static EditResult RemoveSlideLayout(WorksSession session, Guid layoutId, Guid? replacementLayoutId = null, long? expectedRevision = null)
        => EditLibrary(session, expectedRevision, deck => PrepareRemoveLayout(deck, layoutId, replacementLayoutId));

    private static SlideDesignAddition AddDesign(WorksSession session, long? revision,
        Func<PresentationDocument, (SetPresentationDesign Edit, Guid MasterId, Guid LayoutId)> prepare)
    {
        var (deck, current) = LibrarySnapshot(session, revision);
        var (edit, master, layout) = prepare(deck);
        return new(ApplyDesignEdit(session, edit, current), master, layout);
    }

    private static EditResult EditLibrary(WorksSession session, long? revision, Func<PresentationDocument, SetPresentationDesign> prepare)
    {
        var (deck, current) = LibrarySnapshot(session, revision);
        return ApplyDesignEdit(session, prepare(deck), current);
    }

    private static (PresentationDocument Deck, long Revision) LibrarySnapshot(WorksSession session, long? revision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        return snapshot.Document is PresentationDocument deck ? (deck, snapshot.Revision)
            : throw new ArgumentException("仅演示文稿支持母版和版式。", nameof(session));
    }

    internal static (SetPresentationDesign Edit, Guid MasterId, Guid LayoutId) PrepareAddMaster(PresentationDocument deck,
        string? name, Guid? copyFrom, Guid? sourceLayoutId = null)
    {
        var design = deck.Design;
        var source = copyFrom is { } id ? FindMaster(RequireDesign(deck), id) : null;
        string title = SelectName(name, CopyLabel(source?.Name, "新建母版"), design?.Masters.Select(master => master.Name) ?? []);
        var origin = source is null ? CreateDesign(deck) : design!;
        source ??= origin.Masters[0];
        var theme = origin.Themes.First(item => item.Id == source.ThemeId);
        var master = source with { Id = Guid.NewGuid(), Name = title, ThemeId = Guid.NewGuid(), Artwork = CopyArtwork(source.Artwork) };
        var newTheme = theme with { Id = master.ThemeId };
        var originalLayouts = origin.Layouts.Where(layout => layout.MasterId == source.Id).ToImmutableArray();
        int selection = Math.Max(0, originalLayouts.IndexOf(originalLayouts.FirstOrDefault(layout => layout.Id == sourceLayoutId)!));
        var layouts = originalLayouts
            .Select(layout => layout with { Id = Guid.NewGuid(), MasterId = master.Id, Artwork = CopyArtwork(layout.Artwork) }).ToImmutableArray();
        var changed = design is null ? new PresentationDesign([newTheme], [master], layouts) :
            design with { Themes = design.Themes.Add(newTheme), Masters = design.Masters.Add(master), Layouts = design.Layouts.AddRange(layouts) };
        return (new(changed, design is null ? layouts[0].Id : null), master.Id, layouts[selection].Id);
    }

    internal static (SetPresentationDesign Edit, Guid MasterId, Guid LayoutId) PrepareAddLayout(PresentationDocument deck, Guid masterId,
        string? name, SlideLayoutPreset preset, Guid? copyFrom)
    {
        var design = RequireDesign(deck);
        var master = FindMaster(design, masterId);
        var source = copyFrom is { } id ? FindLayout(design, id) : null;
        var layout = source ?? LayoutFromPreset(deck, master, preset);
        var existing = design.Layouts.Where(item => item.MasterId == masterId).ToArray();
        string title = SelectName(name, CopyLabel(source?.Name, source is null ? layout.Name : "新版式"), existing.Select(item => item.Name));
        layout = layout with { Id = Guid.NewGuid(), MasterId = masterId, Name = title, Artwork = CopyArtwork(layout.Artwork) };
        int position = design.Layouts.IndexOf(existing[^1]) + 1;
        return (new(design with { Layouts = design.Layouts.Insert(position, layout) }), masterId, layout.Id);
    }

    internal static SetPresentationDesign PrepareRenameMaster(PresentationDocument deck, Guid masterId, string name)
    {
        var design = RequireDesign(deck);
        var master = FindMaster(design, masterId);
        string title = ValidateName(name, master.Name, design.Masters.Where(item => item.Id != masterId).Select(item => item.Name));
        return new(title == master.Name ? design : design with { Masters = design.Masters.Replace(master, master with { Name = title }) });
    }

    internal static SetPresentationDesign PrepareRenameLayout(PresentationDocument deck, Guid layoutId, string name)
    {
        var design = RequireDesign(deck);
        var layout = FindLayout(design, layoutId);
        string title = ValidateName(name, layout.Name,
            design.Layouts.Where(item => item.MasterId == layout.MasterId && item.Id != layoutId).Select(item => item.Name));
        return new(title == layout.Name ? design : design with { Layouts = design.Layouts.Replace(layout, layout with { Name = title }) });
    }

    internal static SetPresentationDesign PrepareRemoveMaster(PresentationDocument deck, Guid masterId, Guid? replacement)
    {
        var design = RequireDesign(deck);
        var master = FindMaster(design, masterId);
        if (design.Masters.Length == 1) throw new InvalidOperationException("演示文稿至少需要一个母版。");
        var removed = design.Layouts.Where(layout => layout.MasterId == masterId).Select(layout => layout.Id).ToHashSet();
        var masters = design.Masters.Remove(master);
        var layouts = design.Layouts.RemoveAll(layout => removed.Contains(layout.Id));
        var themes = masters.Any(item => item.ThemeId == master.ThemeId) ? design.Themes : design.Themes.RemoveAll(theme => theme.Id == master.ThemeId);
        return new(design with { Masters = masters, Layouts = layouts, Themes = themes })
        {
            ReplacementLayouts = FindReplacements(deck, removed, layouts, replacement)
        };
    }

    internal static SetPresentationDesign PrepareRemoveLayout(PresentationDocument deck, Guid layoutId, Guid? replacement)
    {
        var design = RequireDesign(deck);
        var layout = FindLayout(design, layoutId);
        var layouts = design.Layouts.Remove(layout);
        if (!layouts.Any(item => item.MasterId == layout.MasterId)) throw new InvalidOperationException("每个母版至少需要一个版式。");
        return new(design with { Layouts = layouts })
        {
            ReplacementLayouts = FindReplacements(deck, [layoutId], layouts, replacement)
        };
    }

    private static ImmutableDictionary<Guid, Guid>? FindReplacements(PresentationDocument deck, HashSet<Guid> removed,
        ImmutableArray<SlideLayoutDesign> surviving, Guid? replacement)
    {
        if (replacement is { } id)
        {
            if (!surviving.Any(item => item.Id == id)) throw new ArgumentException("请选择保留的替代版式。", nameof(replacement));
            return removed.ToImmutableDictionary(layoutId => layoutId, _ => id);
        }
        if (deck.Slides.Any(slide => slide.Design is { } binding && removed.Contains(binding.LayoutId)))
            throw new InvalidOperationException("有幻灯片使用要移除的版式，请选择替代版式。");
        return null;
    }

    private static SlideLayoutDesign LayoutFromPreset(PresentationDocument deck, SlideMasterDesign master, SlideLayoutPreset preset)
    {
        if (preset == SlideLayoutPreset.Blank) return new(Guid.Empty, "空白版式", master.Id, []);
        double left = deck.Width * .08, width = deck.Width * .84;
        var titleBounds = new LogicalBounds(left, deck.Height * .10, width, deck.Height * .16);
        var bodyBounds = new LogicalBounds(left, deck.Height * .31, width, deck.Height * .59);
        var title = master.Placeholders.FirstOrDefault(item => SlideDesignProjection.IsTitle(item.Type));
        var body = master.Placeholders.FirstOrDefault(item => item.Type == "obj") ?? master.Placeholders.FirstOrDefault(item => item.Type == "body");
        var heading = new SlidePlaceholderDefinition(0, title?.Type ?? "title", new(title?.Formatting.Bounds is null ? titleBounds : null));
        if (preset == SlideLayoutPreset.TitleAndContent)
            return new(Guid.Empty, "标题和内容", master.Id, [heading, new(1, "obj", new(body?.Formatting.Bounds is null ? bodyBounds : null))], Type: "obj");
        if (preset != SlideLayoutPreset.TwoContent) throw new ArgumentOutOfRangeException(nameof(preset));

        var frame = body?.Formatting.Bounds is { Width: >= 3 } bodyFrame ? bodyFrame : bodyBounds;
        double gap = Math.Min(deck.Width * .04, frame.Width / 4);
        double columnWidth = (frame.Width - gap) / 2;
        return new(Guid.Empty, "双栏内容", master.Id,
            [heading, new(1, "obj", new(frame with { Width = columnWidth })),
                new(2, "obj", new(frame with { X = frame.X + columnWidth + gap, Width = columnWidth }))], Type: "twoObj");
    }

    private static PresentationDesign RequireDesign(PresentationDocument deck) =>
        deck.Design ?? throw new InvalidOperationException("演示文稿没有可用的母版和版式。");

    private static SlideMasterDesign FindMaster(PresentationDesign design, Guid id) =>
        design.Masters.FirstOrDefault(item => item.Id == id) ?? throw new EditConflictException("指定的幻灯片母版不存在。");

    private static SlideLayoutDesign FindLayout(PresentationDesign design, Guid id) =>
        design.Layouts.FirstOrDefault(item => item.Id == id) ?? throw new EditConflictException("指定的幻灯片版式不存在。");

    private static ImmutableArray<SlideObject> CopyArtwork(ImmutableArray<SlideObject> artwork) =>
        SlideObjectTree.Map(artwork, item => item with { Id = Guid.NewGuid() });

    private static string CopyLabel(string? original, string fallback)
        => original is { Length: <= 242 } ? $"{original} 副本" : fallback;

    private static string SelectName(string? requested, string suggested, IEnumerable<string> names)
    {
        if (!string.IsNullOrWhiteSpace(requested)) return ValidateName(requested, null, names);
        var used = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        string name = suggested;
        for (int suffix = 2; used.Contains(name); suffix++) name = $"{suggested} {suffix.ToString(CultureInfo.InvariantCulture)}";
        return name;
    }

    private static string ValidateName(string? name, string? current, IEnumerable<string> names)
    {
        string? value = name?.Trim();
        if (!SlideObjectTree.ValidName(value)) throw new ArgumentException("请输入 1–255 个字符的名称。", nameof(name));
        if (value != current && names.Contains(value!, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("该名称已在当前母版或版式库中使用。", nameof(name));
        return value!;
    }
}
