using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed class TemplateRow(WorksTemplateId[] versions, Action<WorksTemplateId> select) : Bindable
{
    private bool _current;
    internal WorksTemplateId[] Versions { get; } = versions;
    internal WorksTemplateId Latest => Versions[0];
    public string Title => Latest.Title;
    public string Detail => FileAppearance.KindLabel(Latest.Kind) + (Versions.Length > 1 ? $" · {Versions.Length} 版" : "");
    public string Icon => FileAppearance.Icon(Latest.Kind);
    public Brush Accent => FileAppearance.Brush(Latest.Kind, false);
    public Brush Tint => FileAppearance.Brush(Latest.Kind, true);
    public bool Current
    {
        get => _current;
        internal set { if (Set(ref _current, value)) Notify(nameof(SelectedVisibility)); }
    }
    public Visibility SelectedVisibility => UiState.Visible(_current);
    public WorksCommand Select { get; } = new(() => select(versions[0]));
    internal void RefreshAppearance()
    {
        Notify(nameof(Accent));
        Notify(nameof(Tint));
    }
}

internal sealed class TemplateInput(WorksTemplateField descriptor, Action changed) : Bindable
{
    private string _value = descriptor.DefaultValue ?? "";
    public string Name => descriptor.Name;
    public string Label => descriptor.Occurrences > 1 ? $"{descriptor.Name}  ·  {descriptor.Occurrences} 处" : descriptor.Name;
    public string Value
    {
        get => _value;
        set { if (Set(ref _value, value ?? "")) changed(); }
    }
}

internal sealed class TemplateGalleryModel : Bindable, IDisposable
{
    private readonly WorkspaceModel _owner;
    private readonly LatestUiRequest _list = new(), _selection = new(), _preview = new();
    private WorksTemplateLibrary? _currentLibrary;
    private string _folder = "";
    private bool _connecting;
    private WorksTemplateScope _scope;
    private WorksTemplateId? _preferred;
    private WorksTemplateId? _selected;
    private TemplateRow? _row;
    private WorksDocumentTemplate? _template;
    private BitmapImage? _cover;
    private bool _loading;
    private bool _creating;
    private string _message = "";
    private string _previewMessage = "";
    private TemplateRow[] _all = [];

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TemplateGalleryModel))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TemplateRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TemplateInput))]
    internal TemplateGalleryModel(WorkspaceModel owner)
    {
        _owner = owner;
        Library = new(owner.PersonalTemplatesFolder);
        Connect = new(() => _ = owner.Run(ConnectAsync), () => !Managed && !_connecting);
        SystemTemplates = new(() => ChangeScope(WorksTemplateScope.System));
        PersonalTemplates = new(() => ChangeScope(WorksTemplateScope.Personal));
        OrganizationTemplates = new(() => ChangeScope(WorksTemplateScope.Organization));
        Refresh = new(() => _ = owner.Run(RefreshAsync));
        Older = new(() => Step(1), () => CanStep(1));
        Newer = new(() => Step(-1), () => CanStep(-1));
        Create = new(() => _ = owner.Run(CreateAsync), () => CanCreate);
    }

    internal WorksTemplateLibrary Library { get; }
    private static string? ManagedFolder => Environment.GetEnvironmentVariable("JALIUM_WORKS_ORGANIZATION_TEMPLATES");
    private static bool Managed => !string.IsNullOrWhiteSpace(ManagedFolder);
    private string? SavedFolder => Managed ? ManagedFolder : _owner.OrganizationTemplateFolder;
    public string Folder
    {
        get => _folder;
        set { if (Set(ref _folder, value ?? "")) Notify(nameof(ConnectLabel)); }
    }
    public string ConnectLabel => string.IsNullOrEmpty(SavedFolder) ? "连接目录" :
        string.IsNullOrWhiteSpace(_folder) ? "断开目录" : _folder.Trim() == SavedFolder ? "已连接" : "切换目录";
    public Visibility FolderVisibility => UiState.Visible(OrganizationCurrent);
    public Visibility ConnectVisibility => UiState.Visible(!Managed);
    public bool FolderReadOnly => Managed || _connecting;
    public WorksCommand Connect { get; }
    public WorksCommand OpenLocalTemplateCommand => _owner.OpenLocalTemplateCommand;
    public WorksCommand SystemTemplates { get; }
    public WorksCommand PersonalTemplates { get; }
    public WorksCommand OrganizationTemplates { get; }
    public WorksCommand Refresh { get; }
    public WorksCommand Older { get; }
    public WorksCommand Newer { get; }
    public WorksCommand Create { get; }
    public bool SystemCurrent => _scope == WorksTemplateScope.System;
    public bool PersonalCurrent => _scope == WorksTemplateScope.Personal;
    public bool OrganizationCurrent => _scope == WorksTemplateScope.Organization;
    public TemplateRow[] Rows { get; private set; } = [];
    public TemplateInput[] Fields { get; private set; } = [];
    public BitmapImage? Cover => _cover;
    public string CoverMessage => _previewMessage;
    public string Title => _selected?.Title ?? "";
    public string Version => _selected is { } id ? $"第 {id.Version} 版" : "";
    public string Format => _selected is { } id ? FileAppearance.KindLabel(id.Kind) : "";
    public string Count => _loading ? "正在读取…" : $"{Rows.Length} 个模板";
    public string Message => _message;
    public string FieldCaption => Fields.Length > 0 ? "填写内容" : "无需填写，可直接创建";
    public string FontNames => _template?.Resources is { Fonts.Length: > 0 } res ? string.Join("、", res.Fonts) : "文档默认字体";
    public string Assets
    {
        get
        {
            if (_template?.Resources is not { } r) return "";
            var labels = new List<string>();
            if (r.Pictures > 0) labels.Add($"{r.Pictures} 张图片");
            if (r.Media > 0) labels.Add($"{r.Media} 个媒体文件");
            if (r.Graphics > 0) labels.Add($"{r.Graphics} 个图形");
            if (r.EmbeddedFontFaces > 0) labels.Add($"{r.EmbeddedFontFaces} 个嵌入字体");
            if (r.ExternalWorkbooks > 0) labels.Add($"{r.ExternalWorkbooks} 个外部工作簿");
            return labels.Count == 0 ? "无附加资源" : string.Join("、", labels);
        }
    }

    public Visibility EmptyVisibility => UiState.Visible(_selected is null && _message.Length > 0);
    public Visibility SelectionVisibility => UiState.Visible(_selected is not null);
    public Visibility FormVisibility => UiState.Visible(_template is not null);
    public Visibility MessageVisibility => UiState.Visible(_message.Length > 0);
    public Visibility VersionNavigation => UiState.Visible(_row?.Versions.Length > 1);
    public Visibility RequiredVisibility => UiState.Visible(_template is not null && !CanCreate && !_creating);
    public bool CanEditFields => !_creating;
    public bool CanCreate => _template is not null && !_creating &&
        Fields.All(input => !string.IsNullOrWhiteSpace(input.Value) && input.Value.Length <= 1024 && !input.Value.Any(char.IsControl));

    internal void Remember(WorksTemplateId id)
    {
        _preferred = id;
        _scope = id.Scope;
    }

    private void ChangeScope(WorksTemplateScope scope)
    {
        if (scope == _scope) return;
        _scope = scope;
        _preferred = null;
        _ = _owner.Run(RefreshAsync);
    }

    internal void OrganizationFolderChanged()
    {
        if (OrganizationCurrent && _owner.TemplatesCurrent && !Managed) _ = _owner.Run(RefreshAsync);
    }

    private async Task ConnectAsync()
    {
        if (!OrganizationCurrent || _connecting || Managed) return;
        string? folder = Folder.Trim();
        if (folder.Length == 0 && SavedFolder is not null) folder = null;
        if (folder is not null && !Path.IsPathFullyQualified(folder))
            throw new ArgumentException("请输入组织模板目录的完整路径。");
        _connecting = true;
        Connect.Requery();
        Notify(nameof(FolderReadOnly));
        try
        {
            if (folder is not null)
            {
                folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
                await new WorksTemplateLibrary(_owner.PersonalTemplatesFolder, folder).ListAsync(WorksTemplateScope.Organization);
            }
            if (!OrganizationCurrent || !_owner.TemplatesCurrent || Managed) return;
            if (folder == SavedFolder) await RefreshAsync();
            else await _owner.SetTemplateFolderAsync(folder);
        }
        finally
        {
            _connecting = false;
            Connect.Requery();
            Notify(nameof(FolderReadOnly));
        }
    }

    internal async Task RefreshAsync()
    {
        using var request = _list.Begin();
        if (request is null) return;
        Reset();
        _loading = true;
        Rows = _all = [];
        Folder = OrganizationCurrent ? SavedFolder ?? "" : "";
        Notify(nameof(FolderVisibility)); Notify(nameof(ConnectVisibility)); Notify(nameof(FolderReadOnly)); Notify(nameof(ConnectLabel));
        Notify(nameof(SystemCurrent)); Notify(nameof(PersonalCurrent)); Notify(nameof(OrganizationCurrent));
        Notify(nameof(Rows)); Notify(nameof(Count));
        try
        {
            _currentLibrary = OrganizationCurrent ? new WorksTemplateLibrary(_owner.PersonalTemplatesFolder, SavedFolder) : Library;
            var items = await _currentLibrary.ListAsync(_scope, request.Token);
            if (!request.IsCurrent) return;
            _all = [.. items.GroupBy(item => (item.Kind, item.Title))
                .Select(group => new TemplateRow(group.ToArray(), id => _ = _owner.Run(() => SelectAsync(id))))];
            _loading = false;
            await FilterAsync(_owner.SearchText);
        }
        catch (OperationCanceledException) when (!request.IsCurrent) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!request.IsCurrent) return;
            _loading = false;
            Notify(nameof(Count));
            SetMessage("无法载入模板。请检查目录后刷新。\n" + error.Message);
        }
    }

    internal async Task FilterAsync(string search)
    {
        if (_loading || !_owner.TemplatesCurrent) return;
        string query = search.Trim();
        Rows = query.Length == 0 ? _all : [.. _all.Where(row =>
            row.Title.Contains(query, StringComparison.OrdinalIgnoreCase) || row.Detail.Contains(query, StringComparison.OrdinalIgnoreCase))];
        Notify(nameof(Rows)); Notify(nameof(Count));
        if (Rows.Length == 0)
        {
            Reset();
            SetMessage(query.Length > 0 ? "没有匹配的模板。请尝试其他关键词。" : PersonalCurrent ?
                "还没有个人模板。\n打开可编辑的本地文档，在标签栏的更多菜单中选择「存为个人模板」。" :
                _currentLibrary?.HasOrganization == true ? "组织目录中尚无模板。请在管理员发布后刷新。" :
                "填写组织共享目录的完整路径，即可浏览团队模板。\n此处只读取模板，填写的内容仅保存在新文档中。");
            return;
        }
        if (_row is not null && Rows.Contains(_row)) return;
        var preferred = _preferred;
        await SelectAsync(preferred is not null && Rows.Any(row => row.Versions.Contains(preferred)) ? preferred : Rows[0].Latest);
    }

    private bool CanStep(int delta) => _row is not null && _selected is not null &&
        (uint)(Array.IndexOf(_row.Versions, _selected) + delta) < (uint)_row.Versions.Length;

    private void Step(int delta)
    {
        if (_row is null || _selected is null || !CanStep(delta)) return;
        var id = _row.Versions[Array.IndexOf(_row.Versions, _selected) + delta];
        _ = _owner.Run(() => SelectAsync(id));
    }

    private async Task SelectAsync(WorksTemplateId id)
    {
        if (!_owner.TemplatesCurrent || Rows.FirstOrDefault(r => r.Versions.Contains(id)) is not { } row ||
            (_selected == id && _template is not null)) return;
        Reset();
        using var request = _selection.Begin();
        if (request is null) return;
        _row = row;
        row.Current = true;
        _preferred = _selected = id;
        SetCover(null, "正在打开模板…");
        UpdateSelection();
        try
        {
            var template = await _currentLibrary!.OpenAsync(id, request.Token);
            if (!request.IsCurrent) return;
            _template = template;
            Fields = [.. template.Fields.Select(field => new TemplateInput(field, FieldChanged))];
            UpdateSelection();
            await PreviewAsync(debounce: false);
        }
        catch (OperationCanceledException) when (!request.IsCurrent) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!request.IsCurrent) return;
            SetCover(null, "无法打开此版本");
            SetMessage(error.Message);
        }
    }

    private void FieldChanged()
    {
        UpdateAction();
        _ = _owner.Run(() => PreviewAsync(debounce: true));
    }

    private Dictionary<string, string> Values() => Fields.Where(f => !string.IsNullOrWhiteSpace(f.Value))
        .ToDictionary(f => f.Name, f => f.Value, StringComparer.Ordinal);

    private async Task PreviewAsync(bool debounce)
    {
        if (_template is not { } template) return;
        using var request = _preview.Begin();
        if (request is null) return;
        if (Cover is null) SetCover(null, "正在生成封面…");
        try
        {
            if (debounce) await Task.Delay(320, request.Token);
            if (!request.IsCurrent) return;
            using var stream = new MemoryStream();
            await template.RenderCoverAsync(stream, Values(), request.Token);
            if (!request.IsCurrent) return;
            stream.Position = 0;
            var bitmap = new BitmapImage();
            try
            {
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0) throw new InvalidDataException();
            }
            catch { bitmap.Dispose(); throw; }
            SetCover(bitmap, "");
        }
        catch (OperationCanceledException) when (!request.IsCurrent) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (request.IsCurrent) SetCover(null, "封面暂不可用");
        }
    }

    private async Task CreateAsync()
    {
        if (!CanCreate || _template is not { } template) return;
        _creating = true;
        UpdateAction();
        var values = Values();
        using var request = _selection.Begin();
        if (request is null) return;
        try
        {
            var session = await Task.Run(() => template.CreateSession(values, request.Token), request.Token);
            if (request.IsCurrent) _owner.CreateFromTemplate(session);
        }
        catch (OperationCanceledException) when (!request.IsCurrent) { }
        finally
        {
            if (request.IsCurrent) { _creating = false; UpdateAction(); }
        }
    }

    private void SetCover(BitmapImage? bitmap, string message)
    {
        var old = _cover;
        _cover = bitmap;
        _previewMessage = message;
        Notify(nameof(Cover));
        Notify(nameof(CoverMessage));
        old?.Dispose();
    }

    private void SetMessage(string message)
    {
        _message = message;
        Notify(nameof(Message)); Notify(nameof(MessageVisibility)); Notify(nameof(EmptyVisibility));
    }

    private void UpdateAction()
    {
        Notify(nameof(CanEditFields)); Notify(nameof(CanCreate)); Notify(nameof(RequiredVisibility));
        Create.Requery();
    }

    private void UpdateSelection()
    {
        Notify(nameof(Title)); Notify(nameof(Format)); Notify(nameof(Version)); Notify(nameof(VersionNavigation));
        Notify(nameof(SelectionVisibility)); Notify(nameof(FormVisibility)); Notify(nameof(Fields)); Notify(nameof(FieldCaption));
        Notify(nameof(FontNames)); Notify(nameof(Assets));
        Older.Requery(); Newer.Requery(); UpdateAction();
    }

    private void Reset()
    {
        _selection.Cancel();
        _preview.Cancel();
        if (_row is not null) _row.Current = false;
        _row = null;
        _template = null;
        _selected = null;
        _creating = false;
        Fields = [];
        SetCover(null, "");
        SetMessage("");
        UpdateSelection();
    }

    internal void Leave()
    {
        if (!_loading && _all.Length == 0 && _selected is null) return;
        _list.Cancel();
        _loading = false;
        Reset();
        Rows = _all = [];
        Notify(nameof(Rows));
    }

    internal void RefreshAppearance()
    {
        foreach (var row in _all) row.RefreshAppearance();
    }

    public void Dispose()
    {
        Leave();
        _list.Dispose();
        _selection.Dispose();
        _preview.Dispose();
    }
}
