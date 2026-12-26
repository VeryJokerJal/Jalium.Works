using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Notes;

public enum NotesFormat { Unknown, Jnotes, OneNote, Html, Pdf, Png, Jpeg, PagePackage }
public sealed record NotesFormatSupport(NotesFormat Format, string Extensions, bool CanImportPage,
    bool CanExportPage, bool NativeRoundTrip, string Description);

public sealed record NotesMigrationReport(NotesFormat Format, string Title, bool CanProceed,
    int Objects, int Files, ImmutableArray<string> Notices)
{
    public string Summary => string.Join(Environment.NewLine, Notices);
}

public sealed record NotesPageFile(string Extension, string MediaType, byte[] Bytes, NotesMigrationReport Report);

/// <summary>Permissions granted to a consumer of a single revision. The consumer never receives a notebook snapshot.</summary>
[Flags]
public enum NotesShareRights
{
    None = 0,
    PageLink = 1,
    Text = 2,
    Presentation = 4,
    OriginalFiles = 8,
    All = PageLink | Text | Presentation | OriginalFiles
}

/// <summary>A revocable in-process share. Editing, locking or disposing its source invalidates the grant.</summary>
public sealed class NotesPageShare : IDisposable
{
    private NotesSession? _owner;
    private readonly Guid _page;
    public NotesShareRights Rights { get; }
    public long Revision { get; }

    internal NotesPageShare(NotesSession owner, Guid pageId, long revision, NotesShareRights rights)
    {
        _owner = owner;
        _page = pageId;
        Rights = rights;
        Revision = revision;
    }

    public string CreateLink() => NotesSdk.CreateLink(Acquire(NotesShareRights.PageLink), new(_page));

    public string ReadText()
    {
        var source = Acquire(NotesShareRights.Text);
        var text = NotesSdk.ExportPageText(NotesSdk.ProjectPage(source, _page, stripLinks: true), _page);
        Acquire(NotesShareRights.Text);
        return text;
    }

    public NotesMigrationReport Describe(NotesFormat format) =>
        NotesSdk.DescribeExport(Acquire(Required(format)), _page, format);

    public async Task<NotesPageFile> ExportAsync(NotesFormat format, FixedPageSettings? settings = null,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var rights = Required(format);
        var source = Acquire(rights);
        var report = NotesSdk.DescribeExport(source, _page, format);
        if (!report.CanProceed) throw new NotSupportedException(report.Summary);
        var file = await Task.Run(() => NotesSdk.BuildFileAsync(NotesSdk.ProjectPage(source, _page), _page,
            report, settings, token), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        Acquire(rights);
        return file;
    }

    public async Task SaveAsync(NotesFormat format, string path, FixedPageSettings? settings = null,
        CancellationToken token = default)
    {
        if (NotesSdk.IdentifyFormat(path) != format) throw new ArgumentException("扩展名与导出格式不符。", nameof(path));
        var file = await ExportAsync(format, settings, token).ConfigureAwait(false);
        await AtomicFile.WriteVerifiedAsync(Path.GetFullPath(path), file.Bytes, overwrite: false, cancellation =>
        {
            cancellation.ThrowIfCancellationRequested();
            Acquire(Required(format));
            return Task.CompletedTask;
        }, token).ConfigureAwait(false);
    }

    public void Dispose() => Interlocked.Exchange(ref _owner, null);

    private static NotesShareRights Required(NotesFormat format) => format switch
    {
        NotesFormat.PagePackage => NotesShareRights.Presentation | NotesShareRights.Text | NotesShareRights.OriginalFiles,
        NotesFormat.Html or NotesFormat.Pdf => NotesShareRights.Presentation | NotesShareRights.Text,
        _ => NotesShareRights.Presentation
    };

    private NotesSnapshot Acquire(NotesShareRights rights)
    {
        var owner = Volatile.Read(ref _owner) ?? throw new ObjectDisposedException(nameof(NotesPageShare));
        if ((Rights & rights) != rights) throw new UnauthorizedAccessException("此页面的共享授权不包含该操作。");
        var snapshot = owner.Snapshot;
        if (snapshot.Revision != Revision) throw new NotesConflictException("笔记已改变，请重新确认要分享的页面。");
        NotesSdk.RequirePage(snapshot, _page);
        return snapshot;
    }
}

public sealed partial class NotesSession
{
    public NotesPageShare SharePage(long expectedRevision, Guid pageId, NotesShareRights rights,
        bool allowProtectedContent = false)
    {
        if (rights == NotesShareRights.None || (rights & ~NotesShareRights.All) != 0)
            throw new ArgumentOutOfRangeException(nameof(rights));
        var snapshot = Snapshot;
        if (snapshot.Revision != expectedRevision) throw new NotesConflictException("笔记内容已经改变。");
        NotesSdk.RequirePage(snapshot, pageId);
        if (!allowProtectedContent && (rights & ~NotesShareRights.PageLink) != 0 && NotesSdk.IsPrivatePage(snapshot, pageId))
            throw new UnauthorizedAccessException("请先确认允许以明文分享当前受保护页面。");
        return new(this, pageId, expectedRevision, rights);
    }
}

public static partial class NotesSdk
{
    public static ImmutableArray<NotesFormatSupport> Formats { get; } =
    [
        new(NotesFormat.Jnotes, ".jnotes", false, false, true, "在原工作区中打开和保存，保留层级、附件、历史和分区保护。"),
        new(NotesFormat.OneNote, ".one .onetoc2 .onepkg", false, false, false,
            "暂不支持直接读写 OneNote 原生文件。可先从原应用导出为 PDF、HTML 或图片，再导入笔记。"),
        new(NotesFormat.Html, ".html .htm", true, true, false, "网页按阅读顺序转换。保留可编辑文字、简单表格和受支持的内嵌图片。"),
        new(NotesFormat.Pdf, ".pdf", true, true, false, "导入时保留原件，桌面可生成打印稿。导出保留页面布局。"),
        new(NotesFormat.Png, ".png", true, true, false, "导入为图片卡片，导出为整页图片。"),
        new(NotesFormat.Jpeg, ".jpg .jpeg", true, false, false, "导入为图片卡片。导出图片时请选择 PNG。"),
        new(NotesFormat.PagePackage, ".zip", true, true, false, "Works 页面包保留单页对象、标签、墨迹和原附件，导入时分配新标识。")
    ];

    public static NotesFormat IdentifyFormat(string name)
    {
        string extension = Path.GetExtension(name);
        foreach (var support in Formats)
            if (support.Extensions.Split(' ').Contains(extension, StringComparer.OrdinalIgnoreCase)) return support.Format;
        return NotesFormat.Unknown;
    }

    internal static bool IsPrivatePage(NotesSnapshot snapshot, Guid pageId) => !snapshot.UnlockedSections.IsEmpty &&
        snapshot.UnlockedSections.Contains(NotesProtection.PageSections(snapshot)[pageId]);

    public static NotesMigrationReport DescribeExport(NotesSnapshot snapshot, Guid pageId, NotesFormat format)
    {
        var page = RequirePage(snapshot, pageId);
        if (Formats.FirstOrDefault(s => s.Format == format) is not { CanExportPage: true })
            return new(format, page.Title, false, 0, 0, ["无法将单页导出为此格式。"]);
        var items = snapshot.Objects.Where(o => o.PageId == pageId).ToArray();
        int files = items.SelectMany(item => AssetIds(item.Content)).Distinct().Count();
        var notices = ImmutableArray.CreateBuilder<string>();
        if (IsPrivatePage(snapshot, pageId)) notices.Add("这是已解锁的受保护页面。导出的副本不受分区密码保护。");
        notices.Add("只导出当前页面，不含子页、历史版本或回收站。");
        notices.Add(format switch
        {
            NotesFormat.PagePackage => "包含原始附件、标签及已有的识别或转录文本。跨页链接只保留文字。",
            NotesFormat.Html => "按阅读顺序导出文字、表格、图片和笔迹，不保留卡片位置、原附件或笔迹压力。",
            NotesFormat.Pdf => "按画布位置输出单页 PDF，卡片超出边框的文字会裁切。附件仅呈现标题和可用预览。",
            _ => "合成为一幅 PNG 图片，按卡片边框裁切内容，不附带原件，文字不能直接编辑。"
        });
        return new(format, page.Title, true, items.Length, format == NotesFormat.PagePackage ? files : 0, notices.ToImmutable());
    }

    // Project a single page before any encoder runs. Never pass an entire notebook to an export writer.
    internal static NotesSnapshot ProjectPage(NotesSnapshot snapshot, Guid id, bool stripLinks = false)
    {
        var page = RequirePage(snapshot, id);
        var selected = snapshot.Objects.Where(o => o.PageId == id).ToArray();
        var objectIds = selected.Select(o => o.Id).ToHashSet();
        var assets = selected.SelectMany(o => AssetIds(o.Content)).ToHashSet();
        var isolated = CreateSnapshot();
        var section = isolated.Nodes[1];
        return isolated with
        {
            Revision = snapshot.Revision,
            Nodes = [isolated.Nodes[0], section, new NotesNode(page.Id, NotesNodeKind.Page, page.Title, section.Id)],
            Objects = [.. selected.Select(item => item.Content is NotesText text ? item with
            {
                Content = new NotesText([.. text.Blocks.Select(block => block.Target is null ? block :
                    block with { Target = Local(block.Target) })])
            } : item)],
            Assets = [.. snapshot.Assets.Where(a => assets.Contains(a.Id))]
        };

        NotesTarget? Local(NotesTarget target)
        {
            if (stripLinks) return null;
            if (target.ObjectId is { } oid) return objectIds.Contains(oid) ? new(id, oid) : null;
            return target.PageId == id ? target : null;
        }
    }

    internal static async Task<NotesPageFile> BuildFileAsync(NotesSnapshot page, Guid id, NotesMigrationReport report,
        FixedPageSettings? settings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        switch (report.Format)
        {
            case NotesFormat.PagePackage:
                return new(".zip", "application/zip", WritePagePackage(page, id, token), report);
            case NotesFormat.Html:
                return new(".html", "text/html", WritePageHtml(page, id, token), report);
            case NotesFormat.Pdf:
                var pdf = DocumentOutput.RenderVectorPdf(id, report.Title, page.Revision,
                    [PrintPage(page, report.Title, token)], settings, token);
                return new(".pdf", "application/pdf", pdf.Bytes, report);
            case NotesFormat.Png:
                using (var output = new MemoryStream())
                {
                    await DocumentOutput.RenderVectorPngAsync(page.Revision, PrintPage(page, report.Title, token), output,
                        new PngPageOptions(Dpi: 96), settings, token).ConfigureAwait(false);
                    return new(".png", "image/png", output.ToArray(), report);
                }
            default: throw new NotSupportedException("不支持此笔记输出格式。");
        }
    }
}
