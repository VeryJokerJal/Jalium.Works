using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public enum WorksTemplateScope { System, Personal, Organization }

/// <summary>Names a single immutable version within one library and document kind.</summary>
public sealed record WorksTemplateId(WorksTemplateScope Scope, string Title, DocumentKind Kind, int Version);

/// <summary>Versioned JWORK templates. Scope comes from the configured root, never the document.</summary>
public sealed class WorksTemplateLibrary
{
    private const int MaximumEntries = 4096;
    private readonly string _personal;
    private readonly string? _organization;

    public WorksTemplateLibrary(string personalFolder, string? organizationFolder = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(personalFolder);
        _personal = Path.TrimEndingDirectorySeparator(Path.GetFullPath(personalFolder));
        if (!string.IsNullOrWhiteSpace(organizationFolder))
        {
            _organization = Path.TrimEndingDirectorySeparator(Path.GetFullPath(organizationFolder));
            if (string.Equals(_personal, _organization, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("个人模板和组织模板需要使用不同目录。", nameof(organizationFolder));
        }
    }

    public bool HasOrganization => _organization is not null;

    public Task<ImmutableArray<WorksTemplateId>> ListAsync(WorksTemplateScope scope, CancellationToken cancellationToken = default)
        => WorksSdk.Guard(() => Task.Run(() => List(scope, cancellationToken), cancellationToken), "templates");

    private ImmutableArray<WorksTemplateId> List(WorksTemplateScope scope, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (scope == WorksTemplateScope.System) return WorksSystemTemplates.Items;
        if (scope == WorksTemplateScope.Organization && !HasOrganization) return [];
        string folder = Folder(scope);
        var items = new List<WorksTemplateId>();
        try
        {
            foreach (string path in Directory.EnumerateFiles(folder, "*.jwork", SearchOption.TopDirectoryOnly))
            {
                token.ThrowIfCancellationRequested();
                string file = Path.GetFileName(path);
                if (Parse(file, scope) is not { } id) continue;
                if (items.Count == MaximumEntries) throw new InvalidDataException("模板目录超过 4096 个版本的容量。");
                items.Add(id);
            }
        }
        catch (DirectoryNotFoundException) when (scope == WorksTemplateScope.Personal) { return []; }
        return [.. items.OrderBy(item => item.Title, StringComparer.Ordinal).ThenBy(item => item.Kind)
            .ThenByDescending(item => item.Version)];
    }

    public Task<WorksDocumentTemplate> OpenAsync(WorksTemplateId id, CancellationToken cancellationToken = default)
        => WorksSdk.Guard(() => Task.Run(async () =>
        {
            ArgumentNullException.ThrowIfNull(id);
            OfficeDocument document;
            if (id.Scope == WorksTemplateScope.System) document = WorksSystemTemplates.Load(id);
            else
            {
                var path = Path.Combine(Folder(id.Scope), FileName(id));
                if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                    throw new InvalidDataException("请选择模板目录中的普通文件。");
                byte[] content = await DocumentStore.ReadFileAsync(path, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                document = DocumentStore.DecodeNativeDocument(content).Document;
            }
            return new WorksDocumentTemplate(id, document, cancellationToken);
        }, cancellationToken), "template-open");

    /// <summary>Writes a new personal version without saving the source session or overwriting any version.</summary>
    public Task<WorksTemplateId> PublishAsync(WorksSession source, string title, int version,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        return WorksSdk.Guard(() => source.RunEditorOperationAsync(
            (engine, token) => PublishAsync(engine, title, version, token), cancellationToken), "template-publish");
    }

    internal async Task<WorksTemplateId> PublishAsync(DocumentSession source, string title, int version, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var snapshot = source.Snapshot;
        if (source.IsReadOnly || source.IsPasswordProtected)
            throw new UnauthorizedAccessException("只读或受密码保护的文档不能存为个人模板。");
        var id = new WorksTemplateId(WorksTemplateScope.Personal, title, snapshot.Document.Kind, version);
        var path = Path.Combine(_personal, FileName(id));
        using var output = new MemoryStream();
        var receipt = await DocumentStore.WriteCopyAsync(source, output, DocumentFormat.Works,
            cancellationToken: token).ConfigureAwait(false);
        if (receipt.Revision != snapshot.Revision) throw new EditConflictException("文档已变化，请重新保存模板。");
        var content = output.GetBuffer().AsMemory(0, checked((int)output.Length));
        await Task.Run(() =>
        {
            // Only publish content that can be read back and turned into a valid template.
            _ = new WorksDocumentTemplate(id, DocumentStore.DecodeNativeDocument(content.Span).Document, token);
            var existing = List(WorksTemplateScope.Personal, token);
            if (existing.Length == MaximumEntries) throw new InvalidDataException("个人模板目录已满。");
            if (existing.Any(item => item.Kind == id.Kind && item.Title == title && item.Version >= version))
                throw new EditConflictException("模板版本已变化，请刷新并选择新版本。");
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(_personal);
        }, token).ConfigureAwait(false);
        await AtomicFile.WriteAsync(path, content, overwrite: false, token).ConfigureAwait(false);
        return id;
    }

    private string Folder(WorksTemplateScope scope) => scope switch
    {
        WorksTemplateScope.Personal => _personal,
        WorksTemplateScope.Organization => _organization ?? throw new DirectoryNotFoundException("尚未配置组织模板目录。"),
        _ => throw new ArgumentOutOfRangeException(nameof(scope))
    };

    private static WorksTemplateId? Parse(string file, WorksTemplateScope scope)
    {
        var parts = file.Split('.');
        if (parts.Length < 4 || parts[^2] is not ['v', _, ..] ||
            !int.TryParse(parts[^2].AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int version)) return null;
        DocumentKind? kind = parts[^3] switch
        {
            "word" => DocumentKind.Text, "excel" => DocumentKind.Workbook, "powerpoint" => DocumentKind.Presentation, _ => null
        };
        if (kind is null || version < 1) return null;
        var title = string.Join(".", parts, 0, parts.Length - 3);
        var id = new WorksTemplateId(scope, title, kind.Value, version);
        return ValidTitle(title) && file == FileName(id) ? id : null;
    }

    internal static bool ValidTitle(string? title) =>
        title is { Length: > 0 and <= 80 } && title == title.Trim() && title[0] != '.' && title[^1] != '.' &&
        !title.Any(c => char.IsControl(c) || "<>:/\\\"|?*".Contains(c)) &&
        System.Text.Encoding.UTF8.GetByteCount(title) <= 210;

    private static string FileName(WorksTemplateId id)
    {
        if (!ValidTitle(id.Title)) throw new ArgumentException("模板名称需为 1 至 80 个字符，不能包含路径或特殊文件名字符。");
        if (id.Version < 1) throw new ArgumentOutOfRangeException(nameof(id.Version));
        string product = id.Kind switch
        {
            DocumentKind.Text => "word", DocumentKind.Workbook => "excel", DocumentKind.Presentation => "powerpoint",
            _ => throw new NotSupportedException("模板库支持文字文档、工作簿和演示文稿。")
        };
        return $"{id.Title}.{product}.v{id.Version.ToString(CultureInfo.InvariantCulture)}.jwork";
    }
}
