using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    internal string PersonalTemplatesFolder => Path.Combine(Storage.Folder, "Templates");

    internal string? OrganizationTemplateFolder => Preferences.OrganizationTemplateFolder;

    internal async Task SetTemplateFolderAsync(string? folder)
    {
        if (_group.IsChangingWindows || _closing) return;
        var previous = Preferences.OrganizationTemplateFolder;
        try
        {
            Preferences = Preferences with { OrganizationTemplateFolder = folder };
            await PersistAsync();
        }
        catch
        {
            if (Preferences.OrganizationTemplateFolder == folder)
                Preferences = Preferences with { OrganizationTemplateFolder = previous };
            throw;
        }
    }

    private async Task ShowTemplatesAsync()
    {
        if (ActiveTab is { } tab && !tab.Document.TryCommitInput()) return;
        Navigate(WorkspacePage.Templates);
        await Gallery.RefreshAsync();
    }

    internal void CreateFromTemplate(DocumentSession session)
    {
        if (!TemplatesCurrent || _closing || _window.IsClosingWorkspace || _group.IsChangingWindows) return;
        AddSession(session, session.DisplayName ?? "模板副本");
    }

    private bool CanPublishTemplate(DocumentTab? tab) => tab is
    {
        Busy: false, Kind: not DocumentKind.Pdf, Session: { IsReadOnly: false, IsPasswordProtected: false },
        Document: { SharedStorage: null, OfflineStorage: null, SharedPreview: null }
    } && !_closing && !_group.IsChangingWindows && !_closingTabs.Contains(tab);

    internal async Task SaveTemplateAsync(Func<ContentDialog, Task<ContentDialogResult>> show)
    {
        DismissTabMenu();
        if (ActiveTab is not { } tab || !CanPublishTemplate(tab) || !tab.Document.TryCommitInput()) return;
        long revision = tab.Session.Snapshot.Revision;
        tab.Busy = true;
        try
        {
            var library = Gallery.Library;
            var items = await library.ListAsync(WorksTemplateScope.Personal, _lifetime.Token);
            if (ActiveTab != tab || _closing || _window.IsClosingWorkspace) return;
            var form = new SaveTemplateModel(tab.Title, tab.Kind, items);
            var prompt = new ContentDialog
            {
                Title = "存为个人模板", Content = new TemplateSavePrompt { DataContext = form },
                PrimaryButtonText = "保存模板", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary,
                IsPrimaryButtonEnabled = form.Valid
            };
            form.PropertyChanged += (_, _) => prompt.IsPrimaryButtonEnabled = form.Valid;
            prompt.PrimaryButtonClick += (_, e) => e.Cancel = !form.Valid;
            if (await show(prompt) != ContentDialogResult.Primary || !form.Valid ||
                ActiveTab != tab || _closing || _window.IsClosingWorkspace) return;
            if (tab.Session.Snapshot.Revision != revision) throw new EditConflictException("文档已变化，请重新保存模板。");
            var id = await library.PublishAsync(tab.Session, form.Title.Trim(), form.Version, _lifetime.Token);
            Gallery.Remember(id);
            Inform($"已保存个人模板「{id.Title}」第 {id.Version} 版。可从模板库新建副本。");
        }
        finally { tab.Busy = false; }
    }
}

public sealed class TemplateSavePrompt : Control
{
    static TemplateSavePrompt() => DefaultStyleKeyProperty.OverrideMetadata(typeof(TemplateSavePrompt),
        new FrameworkPropertyMetadata(typeof(TemplateSavePrompt)));
}

internal sealed class SaveTemplateModel : Bindable
{
    private readonly ImmutableArray<WorksTemplateId> _items;
    private readonly DocumentKind _kind;
    private string _title;

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SaveTemplateModel))]
    internal SaveTemplateModel(string title, DocumentKind kind, ImmutableArray<WorksTemplateId> items)
    {
        _title = title;
        _items = items;
        _kind = kind;
    }

    public string Title
    {
        get => _title;
        set
        {
            if (Set(ref _title, value ?? "")) Notify(nameof(VersionHint));
        }
    }

    private int Latest => _items.FirstOrDefault(id => id.Kind == _kind && id.Title == _title.Trim())?.Version ?? 0;
    internal int Version => checked(Latest + 1);
    internal bool Valid => WorksTemplateLibrary.ValidTitle(_title.Trim()) && Latest < int.MaxValue;
    public string VersionHint => !Valid ? "请输入有效的新名称，最多 80 个字符。" :
        Latest == 0 ? "第 1 版 · 保存在此设备上" : $"第 {Version} 版 · 早期版本仍可使用";
    public string FieldHint => "在文档中输入 {{客户}} 设置必填字段，或用 {{客户|北岸}} 指定默认值。";
}
