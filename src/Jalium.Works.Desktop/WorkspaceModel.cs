using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.UI.Media.Imaging;
using Jalium.UI.Threading;
using Jalium.Works.Engine;
using Jalium.Works.Mail;
using Jalium.Works.Notes;
using Jalium.Works.Pdf;
using Jalium.Works.Output;
using Jalium.Works.Sdk.UI;
using Jalium.Works.Word;
using Microsoft.Win32;

namespace Jalium.Works.Desktop;

internal enum WorkspacePage { Home, Files, Templates, Settings, Editor, Notes, Mail, Calendar, Contacts, Tasks, RemoteFiles }

internal sealed partial class WorkspaceModel : Bindable, IDisposable
{
    private const int MaximumTabs = 24;
    private readonly WorksWindow _window;
    private readonly WorkspaceGroup _group;
    private WorkspaceStorage Storage => _group.Storage;
    private WorkspacePreferences Preferences { get => _group.Preferences; set => _group.Preferences = value; }
    private readonly LibraryControl _library = new();
    private readonly TemplateGallery _templates = new();
    private readonly PreferencesControl _preferences = new();
    private string? _tabMenu;
    private NotesWorkspace? _notes;
    private MailWorkspace? _mail;
    private CalendarWorkspace? _calendar;
    private ContactsWorkspace? _contacts;
    private TasksWorkspace? _tasks;
    private RemoteFilesWorkspace? _remoteFiles;
    internal static StringComparer PathComparer { get; } = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly HashSet<DocumentTab> _closingTabs = [];
    private readonly DispatcherTimer _recoveryTimer = new() { Interval = TimeSpan.FromSeconds(12) };
    private readonly CancellationTokenSource _lifetime = new();
    private WorkspacePage _page;
    private DocumentKind? _filter;
    private DocumentTab? _active;
    private string _search = "";
    private bool _pinnedOnly;
    private string _notification = "";
    private int _untitledSequence;
    private bool _initialized;
    private bool _closing;
    private bool _checkpointRunning;
    private PdfValidationOptions? _selectedPdfValidator;

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(WorkspaceModel))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FileRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TemplateRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PromptModel))]
    internal WorkspaceModel(WorksWindow window, WorkspaceGroup group)
    {
        _window = window;
        _group = group;
        var brandPath = Path.Combine(AppContext.BaseDirectory, "Assets", "folio.png");
        if (File.Exists(brandPath))
            Folio = new BitmapImage(new Uri(brandPath));

        HomeCommand = new(GoHome);
        FilesCommand = new(() => Navigate(WorkspacePage.Files));
        TemplatesCommand = new(() => Navigate(WorkspacePage.Templates));
        OpenLocalTemplateCommand = new(() => _ = Run(NewFromLocalTemplateAsync));
        TabMenuCommand = new(value =>
        {
            if (value is string menu && menu is "New" or "More") SetTabMenu(_tabMenu == menu ? null : menu);
        });
        DismissTabMenuCommand = new(() => DismissTabMenu());
        SettingsCommand = new(() => Navigate(WorkspacePage.Settings));
        NotesCommand = new(() => OpenPersonalWorkspace(WorkspacePage.Notes));
        MailCommand = new(() => OpenPersonalWorkspace(WorkspacePage.Mail));
        CalendarCommand = new(() => OpenPersonalWorkspace(WorkspacePage.Calendar));
        ContactsCommand = new(() => OpenPersonalWorkspace(WorkspacePage.Contacts));
        TasksCommand = new(() => OpenPersonalWorkspace(WorkspacePage.Tasks));
        RemoteFilesCommand = new(() => Navigate(WorkspacePage.RemoteFiles));
        OpenTaskCommand = new(parameter =>
        {
            if (parameter is Guid task) OpenTask(task);
            else if (parameter is TaskOccurrenceKey occurrence) OpenTask(occurrence.TaskId);
        });
        OpenTaskMailCommand = new(parameter =>
        {
            if (parameter is string message) OpenTaskMail(message);
        });
        OpenCalendarReminderCommand = new(parameter =>
        {
            if (parameter is CalendarOccurrenceKey key) OpenCalendarReminder(key);
        });
        FilterTextCommand = new(() => Navigate(WorkspacePage.Files, DocumentKind.Text));
        FilterSheetCommand = new(() => Navigate(WorkspacePage.Files, DocumentKind.Workbook));
        FilterDeckCommand = new(() => Navigate(WorkspacePage.Files, DocumentKind.Presentation));
        FilterPdfCommand = new(() => Navigate(WorkspacePage.Files, DocumentKind.Pdf));
        OpenCommand = new(() => { DismissTabMenu(); _ = Run(() => PickOpenAsync(false)); });
        OpenPdfCommand = new(() => _ = Run(() => PickOpenAsync(true)));
        NewTextCommand = new(() => NewDocument(DocumentKind.Text));
        NewSheetCommand = new(() => NewDocument(DocumentKind.Workbook));
        NewDeckCommand = new(() => NewDocument(DocumentKind.Presentation));
        RecentCommand = new(() => FilterPins(false));
        PinsCommand = new(() => FilterPins(true));
        DismissCommand = new(() => Inform(""));
        StorageCommand = new(() => _ = Run(() =>
        {
            Directory.CreateDirectory(Storage.Folder);
            Process.Start(new ProcessStartInfo(Storage.Folder) { UseShellExecute = true });
            return Task.CompletedTask;
        }));
        ToggleRecoveryCommand = new(() => _ = Run(async () =>
        {
            Preferences = Preferences with { RecoveryEnabled = !Preferences.RecoveryEnabled };
            await PersistAsync();
        }));
        DetachTabCommand = new(() =>
        {
            if (ActiveTab is { } tab) _ = Run(() => DetachTabAsync(tab, null));
        }, () => ActiveTab is { } tab && CanMoveTab(tab));
        ExitWorkspaceCommand = new(() => _ = Run(ExitWorkspaceAsync));
        Templates =
        [
            new("项目交付简报", "文字文档 · 交付与复盘", DocumentKind.Text, () => ApplyTemplate("项目交付简报", WorkspaceSamples.Brief)),
            new("会议纪要", "文字文档 · 议题与行动", DocumentKind.Text, () => ApplyTemplate("会议纪要", WorkspaceSamples.Meeting)),
            new("年度经营预算", "电子表格 · 含公式", DocumentKind.Workbook, () => ApplyTemplate("年度经营预算", WorkspaceSamples.Budget)),
            new("品牌方案评审", "演示文稿 · 3 张幻灯片", DocumentKind.Presentation, () => ApplyTemplate("品牌方案评审", WorkspaceSamples.Proposal))
        ];
        _recoveryTimer.Tick += (_, _) => _ = Run(CheckpointAsync);
        Tabs.CollectionChanged += (_, _) =>
        {
            for (int index = 0; index < Tabs.Count; index++) Tabs[index].IsLeading = index == 0;
            if (Tabs.Count == 0) DismissTabMenu();
        };
        _group.Register(this);
    }

    public ImageSource? Folio { get; }
    public ObservableCollection<DocumentTab> Tabs { get; } = [];
    public ObservableCollection<FileRow> Files { get; } = [];
    public IReadOnlyList<TemplateRow> Templates { get; }
    public WorksCommand HomeCommand { get; }
    public WorksCommand FilesCommand { get; }
    public WorksCommand TemplatesCommand { get; }
    public WorksCommand OpenLocalTemplateCommand { get; }
    public WorksCommand TabMenuCommand { get; }
    public WorksCommand DismissTabMenuCommand { get; }
    public WorksCommand ExitWorkspaceCommand { get; }
    public WorksCommand SettingsCommand { get; }
    public WorksCommand NotesCommand { get; }
    public WorksCommand MailCommand { get; }
    public WorksCommand CalendarCommand { get; }
    public WorksCommand ContactsCommand { get; }
    public WorksCommand TasksCommand { get; }
    public WorksCommand RemoteFilesCommand { get; }
    public WorksCommand OpenTaskCommand { get; }
    private WorksCommand OpenTaskMailCommand { get; }
    public WorksCommand OpenCalendarReminderCommand { get; }
    internal WorksWindow Window => _window;
    public string CalendarStoragePath => Path.Combine(Storage.Folder, "Mail");
    public string? ReminderStoragePath => ReferenceEquals(_group.Primary, this) ? CalendarStoragePath : null;
    public WorksCommand FilterTextCommand { get; }
    public WorksCommand FilterSheetCommand { get; }
    public WorksCommand FilterDeckCommand { get; }
    public WorksCommand FilterPdfCommand { get; }
    public WorksCommand OpenCommand { get; }
    public WorksCommand OpenPdfCommand { get; }
    public WorksCommand NewTextCommand { get; }
    public WorksCommand NewSheetCommand { get; }
    public WorksCommand NewDeckCommand { get; }
    public WorksCommand RecentCommand { get; }
    public WorksCommand PinsCommand { get; }
    public WorksCommand DismissCommand { get; }
    public WorksCommand ToggleRecoveryCommand { get; }
    public WorksCommand StorageCommand { get; }
    public WorksCommand DetachTabCommand { get; }
    private NotesWorkspace NotesPane => _notes ??= new NotesWorkspace { StoragePath = Path.Combine(Storage.Folder, "Notes", "notebooks.jnotes") };
    private MailWorkspace MailPane => _mail ??= new MailWorkspace { StoragePath = CalendarStoragePath, OpenTaskCommand = OpenTaskCommand };
    private CalendarWorkspace CalendarPane => _calendar ??= new CalendarWorkspace { StoragePath = CalendarStoragePath };
    private ContactsWorkspace ContactsPane => _contacts ??= new ContactsWorkspace { StoragePath = CalendarStoragePath };
    private TasksWorkspace TasksPane => _tasks ??= new TasksWorkspace { StoragePath = CalendarStoragePath, OpenMailCommand = OpenTaskMailCommand };
    private RemoteFilesWorkspace RemoteFilesPane => _remoteFiles ??= new(Storage.Folder, path => Run(() => OpenPathAsync(path)),
        OpenOfflineFileAsync, OpenOfflineEditingAsync, ApplyOfflineCatalog, ConfirmOfflineRemovalAsync, OpenSharedEditorAsync,
        OpenSharedPreviewAsync, OpenHistorySnapshotAsync, OpenConflictCopyAsync);

    private void OpenPersonalWorkspace(WorkspacePage page)
    {
        var host = _group.Primary ?? this;
        host.Navigate(page);
        if (!ReferenceEquals(host, this)) host.Window.Activate();
    }

    internal void UpdateReminderHost() => Notify(nameof(ReminderStoragePath));

    private void OpenCalendarReminder(CalendarOccurrenceKey key) => _ = Run(async () =>
    {
        Navigate(WorkspacePage.Calendar);
        if (!await CalendarPane.OpenOccurrenceAsync(key, _lifetime.Token)) Inform("此提醒对应的日程已移除。");
    });

    private void OpenTask(Guid id) => _ = Run(async () =>
    {
        Navigate(WorkspacePage.Tasks);
        if (!await TasksPane.OpenTaskAsync(id, _lifetime.Token)) Inform("此待办已移除。");
    });

    private void OpenTaskMail(string id) => _ = Run(async () =>
    {
        Navigate(WorkspacePage.Mail);
        if (!await MailPane.OpenMessageAsync(id, _lifetime.Token)) Inform("待办关联的邮件已移除。");
    });
    public DocumentTab? ActiveTab => _page == WorkspacePage.Editor ? _active : null;
    public object CurrentContent => _page switch
    {
        WorkspacePage.Editor => _active?.Frame ?? (object)_library,
        WorkspacePage.Templates => _templates,
        WorkspacePage.Settings => _preferences,
        WorkspacePage.Notes => NotesPane,
        WorkspacePage.Mail => MailPane,
        WorkspacePage.Calendar => CalendarPane,
        WorkspacePage.Contacts => ContactsPane,
        WorkspacePage.Tasks => TasksPane,
        WorkspacePage.RemoteFiles => RemoteFilesPane,
        _ => _library
    };
    private string CurrentWindowTitle => _page switch
    {
        WorkspacePage.Notes => "笔记",
        WorkspacePage.Mail => "邮件",
        WorkspacePage.Calendar => "日历",
        WorkspacePage.Contacts => "通讯录",
        WorkspacePage.Tasks => "待办",
        WorkspacePage.RemoteFiles => "文件空间",
        _ => ActiveTab?.ViewTitle ?? "Jalium Works"
    };
    internal bool InProductWorkspace => _page is WorkspacePage.Notes or WorkspacePage.Mail or WorkspacePage.Calendar or WorkspacePage.Contacts or WorkspacePage.Tasks or WorkspacePage.RemoteFiles;
    public Visibility LibraryVisibility => Visible(_page != WorkspacePage.Editor && !InProductWorkspace);
    public Visibility ProductNavigationVisibility => Visible(InProductWorkspace);
    public Visibility TabVisibility => Visible(Tabs.Count != 0 && !_window.IsReadingFullScreen);
    public Visibility TabMenuVisibility => Visible(_tabMenu is not null);
    public Visibility NewTabMenuVisibility => Visible(NewTabMenuOpen);
    public Visibility MoreTabMenuVisibility => Visible(MoreTabMenuOpen);
    public bool NewTabMenuOpen => _tabMenu == "New";
    public bool MoreTabMenuOpen => _tabMenu == "More";
    public Visibility WelcomeVisibility => Visible(_page == WorkspacePage.Home && _search.Length == 0);
    public Visibility CreateVisibility => WelcomeVisibility;
    public bool HomeCurrent => _page == WorkspacePage.Home;
    public bool FilesCurrent => _page == WorkspacePage.Files && _filter is null;
    public bool TemplatesCurrent => _page == WorkspacePage.Templates;
    public bool SettingsCurrent => _page == WorkspacePage.Settings;
    public bool NotesCurrent => _page == WorkspacePage.Notes;
    public bool MailCurrent => _page == WorkspacePage.Mail;
    public bool CalendarCurrent => _page == WorkspacePage.Calendar;
    public bool ContactsCurrent => _page == WorkspacePage.Contacts;
    public bool TasksCurrent => _page == WorkspacePage.Tasks;
    public bool RemoteFilesCurrent => _page == WorkspacePage.RemoteFiles;
    public bool TextCurrent => FilterCurrent(DocumentKind.Text);
    public bool SheetCurrent => FilterCurrent(DocumentKind.Workbook);
    public bool DeckCurrent => FilterCurrent(DocumentKind.Presentation);
    public bool PdfCurrent => FilterCurrent(DocumentKind.Pdf);
    public bool RecentCurrent => !_pinnedOnly;
    public bool PinsCurrent => _pinnedOnly;
    public string LibraryHeading => _search.Length != 0 ? "搜索结果" :
        _page == WorkspacePage.Home ? "工作区" : _filter is { } kind ? FileAppearance.KindLabel(kind) : "所有文件";
    public string FilesHeading => _pinnedOnly ? "已固定的文件" : "最近打开";
    public string EmptyTitle => _search.Length != 0 ? "没有匹配的文件" : _pinnedOnly ? "暂无固定文件" : "暂无文件";
    public string EmptyDetail => _search.Length != 0 ? "试试文档名称、扩展名或文件夹名称。" :
        _pinnedOnly ? "点击文件右侧的图钉将它固定在这里。" : "打开设备上的文件，或从模板创建。";
    public Visibility EmptyVisibility => Visible(Files.Count == 0);
    public string Notification => _notification;
    public Visibility NotificationVisibility => Visible(_notification.Length != 0);
    public string StorageFolder => Storage.Folder;
    public string RecoverySettingLabel => Preferences.RecoveryEnabled ? "开启 · 点击关闭" : "关闭 · 点击开启";
    public bool LightAppearance
    {
        get => Preferences.DisplayMode == WorksAppearanceMode.Light;
        set { if (value) ChooseAppearance(WorksAppearanceMode.Light); }
    }
    public bool DarkAppearance
    {
        get => Preferences.DisplayMode == WorksAppearanceMode.Dark;
        set { if (value) ChooseAppearance(WorksAppearanceMode.Dark); }
    }
    public bool HighContrastAppearance
    {
        get => Preferences.DisplayMode == WorksAppearanceMode.HighContrast;
        set { if (value) ChooseAppearance(WorksAppearanceMode.HighContrast); }
    }
    public bool ReduceMotion
    {
        get => Preferences.ReduceMotion;
        set
        {
            if (value == Preferences.ReduceMotion)
                return;
            Preferences = Preferences with { ReduceMotion = value };
            _ = Run(PersistAsync);
        }
    }

    public string SearchText
    {
        get => _search;
        set
        {
            if (!Set(ref _search, value ?? ""))
                return;
            if (_search.Length != 0 && _page is WorkspacePage.Templates or WorkspacePage.Settings)
                _page = WorkspacePage.Files;
            RefreshFiles();
            RefreshRoute();
        }
    }

    private bool FilterCurrent(DocumentKind kind) => _page == WorkspacePage.Files && _filter == kind;
    internal static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    internal async Task InitializeAsync()
    {
        if (_initialized)
            return;
        _group.Restoring = true;
        WorkspaceModel activeWindow;
        try { activeWindow = await InitializeWorkspaceAsync(); }
        finally { _group.Restoring = false; }

        _recoveryTimer.Start();
        foreach (var workspace in _group.Windows) workspace.DetachTabCommand.Requery();
        activeWindow._window.Activate();
        _group.WindowActivated(activeWindow);
        activeWindow.ActiveTab?.Editor.Activate();
        await Run(PersistAsync);
        if (Application.Current is WorksApplication application)
        {
            foreach (var file in application.InitialFiles)
                await Run(() => activeWindow.OpenPathAsync(file));
            if (application.InitialFiles is [var show]) activeWindow.StartInitialSlideShow(show);
        }
    }

    private async Task<WorkspaceModel> InitializeWorkspaceAsync()
    {
        try
        {
            var loaded = await Storage.LoadAsync();
            _group.LoadPreferences(Enum.IsDefined(loaded.DisplayMode) ? loaded : loaded with { DisplayMode = WorksAppearanceMode.Light });
        }
        catch (System.Text.Json.JsonException) { Inform("工作区设置无法读取。文件可从设备重新打开。"); }
        if (!Preferences.Initialized)
            await SeedAsync();
        InitializeWindow();

        var activeOnStartup = Preferences.ActiveDocument;
        var restoredRecovery = new HashSet<string>(PathComparer);
        if (Preferences.Layout is { Windows.Count: > 0 } layout)
        {
            var activeWindow = await RestoreWindowLayoutAsync(layout, restoredRecovery);
            int unplaced = await RestoreRecoveryAsync(Storage.RecoveryPaths().Where(path => !restoredRecovery.Contains(path))
                .Take(Math.Min(12, MaximumTabs - Tabs.Count)), activate: ActiveTab is null);
            ReportRecovered(restoredRecovery.Count(path => _group.Tabs.Any(tab => tab.Session.IsDirty &&
                PathComparer.Equals(tab.Document.RecoveryPath, path))) + unplaced);
            return activeWindow;
        }

        var recoveryPaths = Storage.RecoveryPaths().Take(12).ToArray();
        var openPaths = Preferences.OpenPaths?.Take(MaximumTabs).ToArray() ?? [];
        int savedSlots = MaximumTabs - recoveryPaths.Length;
        foreach (string path in openPaths.Take(savedSlots))
        {
            if (!File.Exists(path))
                continue;
            await Run(() => OpenPathAsync(path, activate: false, remember: false));
        }
        int recoveredCount = await RestoreRecoveryAsync(recoveryPaths, activate: true);
        foreach (string path in openPaths.Skip(savedSlots).Take(MaximumTabs - Tabs.Count))
        {
            if (!File.Exists(path)) continue;
            await Run(() => OpenPathAsync(path, activate: false, remember: false));
        }
        ReportRecovered(recoveredCount);
        return RestoreActiveDocument(activeOnStartup) ?? this;
    }

    private async Task<int> RestoreRecoveryAsync(IEnumerable<string> paths, bool activate)
    {
        int count = 0;
        foreach (var path in paths.ToArray())
        {
            await Run(async () =>
            {
                var document = await RecoverDocumentAsync(path);
                if (document.Views.Any()) return;
                AddSession(document, activate, recovery: true);
                if (document.Session.IsDirty) count++;
            });
        }
        return count;
    }

    private void ReportRecovered(int count)
    {
        if (count > 0) Inform($"已载入 {count} 份未保存的恢复副本。保存时可以选择新的文件位置。");
    }

    private WorkspaceModel? RestoreActiveDocument(WorkspaceDocumentKey? selection)
    {
        if (selection is null) return null;
        var tab = selection.RecoveryId is { } id
            ? _group.CompletedSaveRecoveries.GetValueOrDefault(Storage.FindRecoveryPath(id))?.Views.FirstOrDefault() ??
                _group.Tabs.FirstOrDefault(view => view.Session.Path is null && WorkspaceDocumentKey.ReadRecoveryId(view) == id)
            : null;
        if (tab is null && selection.Path is { } path) tab = FindOpenTab(path);
        if (tab is not null) tab.Workspace.SelectTab(tab);
        return tab?.Workspace;
    }

    private void InitializeWindow()
    {
        _initialized = true;
        ApplyAppearance();
        RefreshFiles();
        Notify(nameof(RecoverySettingLabel));
    }

    internal void InitializeDetachedWindow()
    {
        InitializeWindow();
        _recoveryTimer.Start();
    }

    private async Task SeedAsync()
    {
        async Task<RecentFile> Write(string name, DocumentFormat format, OfficeDocument doc, int order)
        {
            string file = Path.Combine(Storage.ExamplesFolder, name + DocumentStore.Extension(format));
            if (!File.Exists(file))
            {
                if (format == DocumentFormat.Pdf)
                    await DocumentOutput.ExportPdfAsync(new DocumentSnapshot(0, doc), name, file, false, _lifetime.Token);
                else
                    await DocumentStore.SaveAsync(DocumentSession.FromDocument(doc), file, cancellationToken: _lifetime.Token);
            }
            return new RecentFile(file, format == DocumentFormat.Pdf ? DocumentKind.Pdf : doc.Kind, DateTimeOffset.Now.AddMinutes(-order), false, true);
        }

        var items = await Task.WhenAll(
            Write("项目交付简报", DocumentFormat.Docx, WorkspaceSamples.Brief(), 0),
            Write("年度经营预算", DocumentFormat.Xlsx, WorkspaceSamples.Budget(), 1),
            Write("品牌方案评审", DocumentFormat.Pptx, WorkspaceSamples.Proposal(), 2),
            Write("发布审阅清单", DocumentFormat.Pdf, WorkspaceSamples.Checklist(), 3));
        Preferences = Preferences with { Initialized = true, Recents = [.. items] };
        await PersistAsync();
    }

    public void GoHome() => Navigate(WorkspacePage.Home);

    private void Navigate(WorkspacePage page, DocumentKind? filter = null)
    {
        _page = page;
        _filter = filter;
        _search = "";
        _pinnedOnly = false;
        Notify(nameof(SearchText));
        RefreshFiles();
        RefreshRoute();
    }

    private void RefreshRoute()
    {
        DismissTabMenu();
        foreach (var tab in Tabs) tab.IsCurrent = tab == ActiveTab;
        if (ActiveTab is null) _window.ExitReadingFullScreen();
        RefreshReadingView();
        foreach (var name in new[]
        {
            nameof(CurrentContent), nameof(LibraryVisibility), nameof(ProductNavigationVisibility),
            nameof(WelcomeVisibility), nameof(CreateVisibility), nameof(HomeCurrent),
            nameof(FilesCurrent), nameof(TemplatesCurrent), nameof(SettingsCurrent), nameof(TextCurrent),
            nameof(SheetCurrent), nameof(DeckCurrent), nameof(PdfCurrent), nameof(NotesCurrent), nameof(MailCurrent),
            nameof(CalendarCurrent), nameof(ContactsCurrent), nameof(TasksCurrent), nameof(RemoteFilesCurrent), nameof(LibraryHeading)
        }) Notify(name);
        RefreshWindowTitle();
        DetachTabCommand.Requery();
    }

    internal void RefreshReadingView()
    {
        var readingTab = _window.IsReadingFullScreen ? ActiveTab : null;
        foreach (var tab in Tabs) tab.SetReadingView(ReferenceEquals(tab, readingTab));
        Notify(nameof(TabVisibility));
    }

    internal bool DismissTabMenu()
    {
        if (_tabMenu is null) return false;
        SetTabMenu(null);
        return true;
    }

    private void SetTabMenu(string? menu)
    {
        if (!Set(ref _tabMenu, menu)) return;
        Notify(nameof(TabMenuVisibility)); Notify(nameof(NewTabMenuVisibility)); Notify(nameof(MoreTabMenuVisibility));
        Notify(nameof(NewTabMenuOpen)); Notify(nameof(MoreTabMenuOpen));
    }

    private void FilterPins(bool pinned)
    {
        _pinnedOnly = pinned;
        RefreshFiles();
    }

    private void RefreshFiles()
    {
        Files.Clear();
        foreach (var item in (Preferences.Recents ?? [])
            .Where(item => (!_pinnedOnly || item.Pinned) && (_filter is null || _filter == item.Kind)
                && (_search.Trim().Length == 0 || item.Path.Contains(_search.Trim(), StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(item => item.LastOpened))
        {
            Files.Add(new FileRow(item, () => _ = Run(() => OpenPathAsync(item.Path)), () => _ = Run(() => TogglePinAsync(item))));
        }
        foreach (var name in new[] { nameof(FilesHeading), nameof(EmptyVisibility), nameof(EmptyTitle), nameof(EmptyDetail), nameof(RecentCurrent), nameof(PinsCurrent) })
            Notify(name);
    }

    private async Task TogglePinAsync(RecentFile file)
    {
        var list = new List<RecentFile>(Preferences.Recents ?? []);
        int index = list.FindIndex(item => SamePath(item.Path, file.Path));
        if (index < 0)
            return;
        list[index] = list[index] with { Pinned = !list[index].Pinned };
        Preferences = Preferences with { Recents = list };
        await PersistAsync();
    }

    private void NewDocument(DocumentKind kind)
    {
        string title = $"未命名{FileAppearance.KindLabel(kind)} {++_untitledSequence}";
        AddSession(DocumentSession.Create(kind), title);
    }

    private void ApplyTemplate(string title, Func<OfficeDocument> create) => AddSession(DocumentSession.FromDocument(create()), title + " 副本");

    private async Task PickOpenAsync(bool pdfOnly)
    {
        var picker = new OpenFileDialog
        {
            Title = pdfOnly ? "打开 PDF" : "在 Jalium Works 中打开",
            Filter = pdfOnly ? "PDF 文档 (*.pdf)|*.pdf" :
                $"支持的文件|{WordFilePatterns};{WorkbookPackageFormat.OpenWorkbookPatterns};{PresentationPatterns};*.pdf;*.jwork;*.csv;*.tsv;*.jnotes;*.eml;*.ics;*.vcf|文字文档和模板|{WordFilePatterns}|工作簿与分隔文本|{WorkbookPackageFormat.OpenWorkbookPatterns};*.csv;*.tsv|演示文稿|{PresentationPatterns}|笔记 (*.jnotes)|*.jnotes|邮件 (*.eml)|*.eml|日历 (*.ics)|*.ics|联系人 (*.vcf)|*.vcf|任意文件 (*.*)|*.*",
            Multiselect = true
        };
        if (picker.ShowDialog(_window) != true)
            return;
        foreach (var file in picker.FileNames.Take(12))
            await Run(() => OpenPathAsync(file));
    }

    internal async Task OpenPathAsync(string path, bool activate = true, bool remember = true)
    {
        if (_group.Quitting || _group.Restoring && remember || _window.IsClosingWorkspace) return;
        path = Path.GetFullPath(path);
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".eml" or ".jnotes" or ".ics" or ".vcf" &&
            _group.Primary is { } personalHost && !ReferenceEquals(personalHost, this))
        {
            if (activate) personalHost.Window.Activate();
            await personalHost.OpenPathAsync(path, activate, remember);
            return;
        }
        if (extension == ".eml")
        {
            if (activate) Navigate(WorkspacePage.Mail);
            await MailPane.ImportFileAsync(path, _lifetime.Token);
            return;
        }
        if (extension == ".jnotes")
        {
            NotesPane.StoragePath = path;
            if (activate) Navigate(WorkspacePage.Notes);
            return;
        }
        if (extension == ".ics")
        {
            if (activate) Navigate(WorkspacePage.Calendar);
            await CalendarPane.ImportFileAsync(path, _lifetime.Token);
            return;
        }
        if (extension == ".vcf")
        {
            if (activate) Navigate(WorkspacePage.Contacts);
            await ContactsPane.ImportFileAsync(path, _lifetime.Token);
            return;
        }
        if (FindOpenTab(path) is { } open)
        {
            if (activate)
            {
                open.Workspace.SelectTab(open);
                open.Workspace.Window.Activate();
            }
            return;
        }
        if (!_group.PendingPaths.Add(path))
            return;
        try
        {
            if (await OpenOfficeSessionAsync(path, allowPrompt: activate) is not { } session) return;
            AddSession(session, Path.GetFileNameWithoutExtension(path), activate);
            if (remember)
            {
                Remember(path, session.Snapshot.Document.Kind);
                await PersistAsync();
            }
        }
        finally { _group.PendingPaths.Remove(path); }
    }

    private DocumentTab? FindOpenTab(string path)
    {
        var views = _group.Tabs.Where(tab => !tab.Workspace._closing &&
            tab.Session.Path is { } existing && SamePath(existing, path));
        return views.FirstOrDefault(tab => tab.Workspace == this) ?? views.FirstOrDefault();
    }

    internal async Task OpenWordFileLinkAsync(TextFileLinkTarget target)
    {
        await OpenPathAsync(target.Path);
        if (target.Bookmark is not { } name || FindOpenTab(target.Path) is not { } tab) return;
        if (tab.Editor is not WordEditor word || !word.NavigateToBookmark(name))
            tab.Workspace.Inform($"已打开目标文件，未找到书签 {name}。");
    }

    internal void OpenWordReviewVersions(WordReviewOpenEventArgs args)
    {
        args.Handled = true;
        if (_group.Quitting || _group.Restoring || args.Versions.IsEmpty) return;
        if (Tabs.Count + args.Versions.Length > MaximumTabs)
        {
            Inform("标签页空间不足。关闭其他标签后可重新打开这批审阅文档。");
            return;
        }
        int first = Tabs.Count;
        foreach (var version in args.Versions)
            AddSession(DocumentSession.FromDocument(version.Document with { Id = Guid.NewGuid() }), version.Name, activate: false);
        var result = Tabs[first];
        SelectTab(result);
        if (result.Editor is WordEditor word) word.ShowReviewPosition(args.Fragment, args.ShowRevisions);
    }

    internal void OpenWordMailing(WordMailingOpenEventArgs args)
    {
        args.Handled = true;
        if (_group.Quitting || _group.Restoring) return;
        if (Tabs.Count == MaximumTabs)
        {
            Inform("标签页空间不足。关闭一张文档标签后可重新生成。");
            return;
        }
        AddSession(DocumentSession.FromDocument(args.Document), args.Title);
        if (ActiveTab?.Editor is WordEditor word) word.ShowMailingPage();
    }

    private void AddSession(DocumentSession session, string title, bool activate = true) =>
        AddSession(new WorkspaceDocument(session, title, Storage.RecoveryPath(Guid.NewGuid())), activate);

    private void AddSession(WorkspaceDocument document, bool activate, bool recovery = false)
    {
        if (_group.Quitting || _group.Restoring && activate && !recovery) return;
        if (Tabs.Count >= MaximumTabs)
            throw new InvalidOperationException("当前最多打开 24 个标签。");
        var session = document.Session;
        var windows = session.Snapshot.Document is WorkbookDocument ? session.GetWorkbookWindows() : [];
        var primary = windows.FirstOrDefault(view => view.Visibility == WorkbookWindowVisibility.Visible) ?? windows.FirstOrDefault();
        var tab = new DocumentTab(this, document, primary?.Id);
        _group.ApplyEditorView(tab, recovery);
        Tabs.Add(tab);
        if (activate) SelectTab(tab);
        else Notify(nameof(TabVisibility));
        RestoreWorkbookWindows(document, windows, primary);
    }

    internal void SelectTab(DocumentTab tab)
    {
        if (!Tabs.Contains(tab))
            return;
        _active = tab;
        _page = WorkspacePage.Editor;
        RefreshRoute();
        tab.Editor.Activate();
        _window.RevealTab(tab);
    }

    internal void SaveActive(bool asCopy)
    {
        if (ActiveTab is { } active)
            _ = Run(() => SaveAsync(active, asCopy));
    }

    internal async Task<bool> SaveAsync(DocumentTab tab, bool saveAs = false, bool confirmExit = false, bool setPassword = false)
    {
        if (_group.IsChangingWindows && !confirmExit || tab.Busy || !Tabs.Contains(tab) || !tab.Document.TryCommitInput())
            return false;
        tab.Busy = true;
        try
        {
            string? password = null;
            if (tab.Document.OfflineStorage is { } offline)
            {
                if (setPassword) return false;
                if (saveAs) return await SaveEditingCopyAsync(tab, "保存离线编辑副本", offline.Status?.IsConflictCopy == true);
                await SaveOfflineEditorAsync(tab, offline, report: true);
                return !confirmExit || !tab.Session.IsDirty;
            }
            if (tab.Document.SharedStorage is { } shared)
            {
                if (setPassword) return false;
                if (saveAs) return await SaveEditingCopyAsync(tab, "保存共享编辑副本", shared.Draft.HasConflict);
                if (!shared.CanAct(tab.Session)) return !shared.HasChanges(tab.Session);
                if (!shared.IsConnected)
                {
                    if (confirmExit) return false;
                    await RemoteFilesPane.ReconnectAsync(shared, _window, _lifetime.Token);
                    tab.Document.RefreshStorageViews();
                    if (shared.IsConnected) Inform("已重新连接，草稿可以提交到文件空间。");
                    return false;
                }
                tab.Document.CaptureWorkbookBounds();
                var receipt = await shared.SaveAsync(tab.Session, tab.Document.RefreshStorageViews, _lifetime.Token);
                if (receipt is not null)
                    Inform(shared.HasChanges(tab.Session) ? "先前修订已提交，后续修改可继续提交。" : receipt.RebasedFromRevision is not null
                        ? $"已合并协作者的修改并提交修订 {receipt.Revision}。" : $"已提交共享修订 {receipt.Revision}。");
                return !confirmExit || !shared.HasChanges(tab.Session);
            }
            if (setPassword)
            {
                password = await RequestOfficePasswordAsync(tab.PasswordActionLabel, "保存后的文件需要此密码才能打开。", "", confirm: true);
                if (password is null) return false;
            }
            bool saved = await SaveDocumentAsync(tab, saveAs, password);
            if (saved) tab.Document.LocalSaveFailed = false;
            return saved;
        }
        catch (Exception error) when (tab.Document.SharedStorage is null && error is (IOException or UnauthorizedAccessException))
        {
            tab.Document.LocalSaveFailed = true;
            throw;
        }
        finally { tab.Busy = false; }
    }

    private async Task<bool> SaveDocumentAsync(DocumentTab tab, bool saveAs, string? password)
    {
        if (!tab.Document.TryCommitInput()) return false;
        tab.Document.CaptureWorkbookBounds();
        string? current = tab.Session.Path;
        var preflight = current is null ? null : DocumentStore.PreflightSave(tab.Session, current, password is not null);
        bool overwrite = false;
        bool appendedExtension = false;
        var doc = tab.Session.Snapshot.Document;
        if (saveAs || preflight is not { State: SavePreflightState.Ready or SavePreflightState.PreservesSource })
        {
            const string worksFilter = "Works 文件 (*.jwork)|*.jwork";
            bool upgradesWorks = password is null && preflight is
                { Format: DocumentFormat.Works, State: SavePreflightState.RequiresNewDestination };
            bool offerXlsb = preflight is { Format: DocumentFormat.Xlsb } &&
                (preflight.State is SavePreflightState.Ready or SavePreflightState.PreservesSource or SavePreflightState.RequiresConfirmation ||
                    preflight.State == SavePreflightState.ReadOnly &&
                    DocumentStore.PreflightSave(tab.Session, DocumentFormat.Xlsb, password is not null).State is
                        SavePreflightState.Ready or SavePreflightState.PreservesSource or SavePreflightState.RequiresConfirmation);
            (DocumentFormat Format, string Label)[]? destinations = upgradesWorks ? null : doc.Kind switch
            {
                DocumentKind.Text => WordDestinations,
                DocumentKind.Workbook when offerXlsb => [(DocumentFormat.Xlsb, "Excel 二进制工作簿"), .. WorkbookDestinations],
                DocumentKind.Workbook => WorkbookDestinations,
                DocumentKind.Presentation => PresentationDestinations,
                _ => null
            };
            var preferred = upgradesWorks ? DocumentFormat.Works : doc switch
            {
                TextDocument text => PreferredWordSaveFormat(tab.Session.SourceFormat, text),
                PresentationDocument deck => PreferredPresentationSaveFormat(tab.Session.SourceFormat, deck),
                WorkbookDocument when offerXlsb => DocumentFormat.Xlsb,
                WorkbookDocument workbook => PreferredWorkbookSaveFormat(tab.Session.SourceFormat, workbook),
                _ => DocumentStore.DefaultFormat(doc.Kind)
            };
            if (password is not null)
            {
                destinations = destinations?.Where(option => DocumentStore.SupportsPasswordProtection(option.Format)).ToArray()
                    ?? throw new NotSupportedException("当前文档需要使用 Office Open XML 格式设置打开密码。");
                if (!DocumentStore.SupportsPasswordProtection(preferred)) preferred = DocumentStore.DefaultFormat(doc.Kind);
            }
            // The Linux portal selection returns the path without the changed file-type filter.
            bool chooseFormat = OperatingSystem.IsLinux() && destinations is not null;
            if (chooseFormat)
            {
                string title = doc.Kind switch
                {
                    DocumentKind.Workbook => "保存工作簿",
                    DocumentKind.Presentation => "保存演示文稿",
                    _ => "保存文档"
                };
                if (await SelectOfficeSaveFormatAsync(destinations!, preferred, title) is not { } chosen) return false;
                preferred = chosen;
            }
            int filterIndex = 1;
            string filter = worksFilter;
            if (destinations is not null)
            {
                int selectedFilter = OfficeFilterIndex(destinations, preferred);
                filter = chooseFormat ? SaveFilter(destinations[selectedFilter - 1]) : string.Join('|', destinations.Select(SaveFilter));
                if (!chooseFormat) filterIndex = selectedFilter;
            }
            else if (!upgradesWorks)
            {
                filter = "PDF 文件 (*.pdf)|*.pdf";
            }
            var picker = new SaveFileDialog
            {
                Title = upgradesWorks ? "保存新版 JWORK 副本" : "保存 " + tab.Title,
                InitialDirectory = DialogDirectory(current),
                DefaultExt = DocumentStore.Extension(preferred),
                FilterIndex = filterIndex,
                AddExtension = !chooseFormat,
                Filter = filter
            };
            if (chooseFormat) picker.FileName = tab.Title + DocumentStore.Extension(preferred);
            if (picker.ShowDialog(_window) != true)
                return false;
            string selectedPath = picker.FileName;
            appendedExtension = chooseFormat && string.IsNullOrEmpty(Path.GetExtension(selectedPath));
            if (appendedExtension) selectedPath += DocumentStore.Extension(preferred);
            overwrite = !appendedExtension;
            if (!tab.Document.TryCommitInput()) return false;
            tab.Document.CaptureWorkbookBounds();
            preflight = DocumentStore.PreflightSave(tab.Session, selectedPath, password is not null);
        }

        if (preflight.State is SavePreflightState.ReadOnly or SavePreflightState.Unsupported or SavePreflightState.RequiresNewDestination)
        {
            Inform(preflight.Message ?? preflight.Notices.FirstOrDefault()?.Message ?? "请选择其他保存位置或格式。");
            return false;
        }

        string path = preflight.Destination ?? throw new InvalidOperationException("保存位置不可用。");
        if (_group.Tabs.Any(other => other.Session != tab.Session && other.Session.Path is { } otherPath && SamePath(otherPath, path)))
            throw new IOException("目标文件已经在另一个标签中打开。");
        if (!_group.PendingPaths.Add(path))
            throw new IOException("目标文件正在打开或保存。");
        try
        {
            // The file picker has not confirmed replacing a path changed by appending an extension.
            bool confirmReplacement = appendedExtension && !preflight.IsOriginal && File.Exists(path);
            bool confirmLoss = preflight.State == SavePreflightState.RequiresConfirmation;
            string fileName = Path.GetFileName(path);
            if (confirmLoss)
            {
                string title = preflight.IsOriginal ? "保存格式差异" : "保存兼容副本";
                string message = confirmReplacement
                    ? $"「{fileName}」已存在。请检查替换文件时会改变的内容。"
                    : $"请检查保存「{fileName}」时会改变的内容。";
                string action = confirmReplacement ? "替换并保存" : preflight.IsOriginal ? "保存" : "保存副本";
                var answer = await Prompt(title, message, action, null, "取消",
                    string.Join(Environment.NewLine, preflight.Notices.Select(item => "• " + item.Message).Distinct()),
                    defaultButton: confirmReplacement ? ContentDialogButton.Close : null);
                if (answer != ContentDialogResult.Primary) return false;
            }
            else if (confirmReplacement)
            {
                var answer = await Prompt("替换文件", $"「{fileName}」已存在。", "替换", null, "取消",
                    defaultButton: ContentDialogButton.Close);
                if (answer != ContentDialogResult.Primary) return false;
            }

            if (!tab.Document.TryCommitInput()) return false;
            tab.Document.CaptureWorkbookBounds();
            var options = new SaveOptions(confirmLoss, overwrite || confirmReplacement) { Preflight = preflight };
            bool recoveryUnavailable = false;
            if (password is not null)
                await SaveProtectedDocumentAsync(tab.Document, path, password, options);
            else
            {
                if (Preferences.RecoveryEnabled && tab.Session.IsDirty && !tab.Session.IsPasswordProtected)
                    options = options with { RecoveryPath = tab.Document.RecoveryPath };
                // A checkpoint already in progress must finish before this save prepares its journal.
                bool prepareRecovery = options.RecoveryPath is not null;
                if (prepareRecovery) await _group.RecoveryGate.WaitAsync(_lifetime.Token);
                try { await DocumentStore.SaveFileAsync(tab.Session, path, options, _lifetime.Token); }
                catch (SaveRecoveryException)
                {
                    recoveryUnavailable = true;
                    await DocumentStore.SaveFileAsync(tab.Session, path, options with { RecoveryPath = null }, _lifetime.Token);
                }
                finally { if (prepareRecovery) _group.RecoveryGate.Release(); }
            }
            tab.Document.Rename(Path.GetFileNameWithoutExtension(path));
            tab.Document.RecoveryRevision = -1;
            Remember(path, doc.Kind);
            bool workspaceRecordUnavailable = false;
            try
            {
                await PersistAsync();
                if (!_group.Quitting)
                {
                    await _group.RecoveryGate.WaitAsync(_lifetime.Token);
                    try { if (!tab.Session.IsDirty || tab.Session.IsPasswordProtected) File.Delete(tab.Document.RecoveryPath); }
                    finally { _group.RecoveryGate.Release(); }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { workspaceRecordUnavailable = true; }
            Inform(workspaceRecordUnavailable ? "文档已保存。工作区记录暂未更新。" :
                recoveryUnavailable ? "文档已保存。保存前的恢复副本暂不可用。" : "");
            return true;
        }
        catch (EditConflictException error)
        {
            Inform(error.Message);
            return false;
        }
        finally { _group.PendingPaths.Remove(path); }
    }

    internal async Task ExportAsync(DocumentTab tab)
    {
        if (tab.Busy)
            return;
        if (!tab.Editor.TryCommitPendingInput()) return;
        var notices = tab.Session.IsPasswordProtected ? tab.Session.Notices.Add(DocumentStore.PasswordProtectionLoss) : tab.Session.Notices;
        if (notices.Any(notice => notice.Impact == CompatibilityImpact.PotentialLoss))
        {
            var answer = await Prompt("导出当前可显示内容", "PDF 会使用当前编辑器的内容和版式。", "继续", null, "取消",
                string.Join(Environment.NewLine, notices.Select(n => "• " + n.Message).Distinct()));
            if (answer != ContentDialogResult.Primary)
                return;
        }
        const string formats = "PDF 文档 (*.pdf)|*.pdf|归档 PDF/A-2b (*.pdf)|*.pdf";
        var picker = new SaveFileDialog
        {
            Title = "导出 PDF", DefaultExt = ".pdf",
            Filter = tab.Kind == DocumentKind.Text ? formats + "|带标签 PDF/UA-1 (*.pdf)|*.pdf" : formats,
            InitialDirectory = DialogDirectory(tab.Session.Path)
        };
        if (picker.ShowDialog(_window) != true)
            return;
        var output = Path.GetFullPath(picker.FileName);
        if (_group.Tabs.Any(other => other.Session.Path is { } path && SamePath(path, output)))
            throw new IOException("导出位置不能覆盖正在打开的文档。");
        tab.Busy = true;
        try
        {
            var snapshot = tab.Session.Snapshot;
            var printSource = PrintSource(snapshot, tab.Session.Path, tab.Title);
            if (picker.FilterIndex == 3 && snapshot.Document.Kind == DocumentKind.Text)
            {
                var options = new PdfTaggedExportSettings { LanguageTag = System.Globalization.CultureInfo.CurrentUICulture.Name };
                var choice = await _window.ShowContentDialogAsync(new ContentDialog
                {
                    Title = "导出带标签 PDF", Content = options, PrimaryButtonText = "验证并导出",
                    CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary
                });
                if (choice != ContentDialogResult.Primary || await SelectPdfValidatorAsync() is not { } validator) return;
                Inform("正在生成标签并检查 PDF/UA-1…");
                var tagged = await DocumentOutput.ExportTaggedPdfAsync(snapshot, tab.Title, output, options.LanguageTag.Trim(),
                    validator, overwrite: true, cancellationToken: _lifetime.Token);
                Inform(tagged.Path is not null
                    ? $"已导出带标签的「{Path.GetFileName(output)}」，共 {tagged.PageCount} 页。"
                    : "带标签 PDF 验证失败，目标文件未写入。");
                await ShowPdfValidationAsync(tagged.Validation, output);
            }
            else if (picker.FilterIndex == 2)
            {
                if (await SelectPdfValidatorAsync() is not { } validator) return;
                Inform("正在生成并验证 PDF/A-2b…");
                var settings = FixedPageSettings.Capture() with { WorksheetSource = printSource };
                var archive = await DocumentOutput.ExportPdfArchiveAsync(snapshot, tab.Title, output, validator,
                    overwrite: true, settings, _lifetime.Token);
                Inform(archive.Path is not null
                    ? $"已导出归档「{Path.GetFileName(output)}」，共 {archive.PageCount} 页。"
                    : "归档验证失败，目标文件未写入。");
                await ShowPdfValidationAsync(archive.Validation, output);
            }
            else
            {
                var result = await DocumentOutput.ExportPdfAsync(snapshot, tab.Title, output, true,
                    tab.PresentationPages, _lifetime.Token, printSource);
                Inform($"已导出「{Path.GetFileName(output)}」，共 {result.PageCount} 页。");
            }
        }
        finally { tab.Busy = false; }
    }

    internal async Task ValidatePdfAsync(DocumentTab tab)
    {
        if (tab.Busy || tab.Session.Snapshot.Document is not PdfDocument pdf) return;
        tab.Busy = true;
        try
        {
            var choice = await Prompt("验证 PDF 合规性", "选择要验证的标准。PDF/A-2b 用于视觉归档，PDF/UA-1 用于检查文档标签和可访问性规则。",
                "PDF/A-2b", "PDF/UA-1", "取消");
            if (choice is not (ContentDialogResult.Primary or ContentDialogResult.Secondary) || await SelectPdfValidatorAsync() is not { } validator)
                return;
            var profile = choice == ContentDialogResult.Primary ? PdfValidationProfile.PdfA2b : PdfValidationProfile.PdfUa1;
            Inform("正在验证 PDF…");
            var report = await DocumentOutput.ValidatePdfAsync(pdf.Bytes, profile, validator, _lifetime.Token);
            Inform(report.IsCompliant ? "PDF 已通过所选标准的自动验证。" : "PDF 未通过所选标准的自动验证。");
            await ShowPdfValidationAsync(report, tab.Session.Path ?? tab.Title + ".pdf");
        }
        finally { tab.Busy = false; }
    }

    private async Task<PdfValidationOptions?> SelectPdfValidatorAsync()
    {
        if (PdfValidationOptions.FromEnvironment() is { } configured) return configured;
        if (_selectedPdfValidator is not null) return _selectedPdfValidator;
        var answer = await Prompt("设置本地验证器", "从已安装 veraPDF 的 bin 文件夹选择命令行 JAR。验证由系统上的 Java 在本机运行。",
            "选择 JAR", null, "取消");
        if (answer != ContentDialogResult.Primary) return null;
        var picker = new OpenFileDialog { Title = "选择本地 veraPDF CLI", Filter = "veraPDF 命令行 JAR (cli-*.jar)|cli-*.jar" };
        if (picker.ShowDialog(_window) != true) return null;
        return _selectedPdfValidator = new PdfValidationOptions(Path.GetFullPath(picker.FileName), Environment.GetEnvironmentVariable("JALIUM_WORKS_JAVA"));
    }

    private async Task ShowPdfValidationAsync(PdfValidationReport report, string file)
    {
        var answer = await _window.ShowContentDialogAsync(new ContentDialog
        {
            Title = "PDF 合规报告", Content = new PdfConformanceCard { Report = report, FileName = Path.GetFileName(file) },
            PrimaryButtonText = "保存报告", CloseButtonText = "关闭", DefaultButton = ContentDialogButton.Close
        });
        if (answer != ContentDialogResult.Primary) return;
        var picker = new SaveFileDialog
        {
            Title = "保存 PDF 验证报告", DefaultExt = ".json", Filter = "JSON 报告 (*.json)|*.json",
            InitialDirectory = DialogDirectory(file), FileName = Path.GetFileNameWithoutExtension(file) + ".validation.json"
        };
        if (picker.ShowDialog(_window) == true)
        {
            await report.SaveAsync(picker.FileName, overwrite: true, _lifetime.Token);
            Inform($"已保存验证报告「{Path.GetFileName(picker.FileName)}」。");
        }
    }

    internal async Task PreviewAsync(DocumentTab tab)
    {
        if (tab.Busy)
            return;
        if (!tab.Editor.TryCommitPendingInput()) return;
        tab.Busy = true;
        try
        {
            var snapshot = tab.Session.Snapshot;
            if (snapshot.Document is PresentationDocument)
            {
                await PreviewPresentationAsync(tab, snapshot);
                return;
            }
            if (snapshot.Document is TextDocument)
            {
                await PreviewWordAsync(tab, snapshot);
                return;
            }
            var sourcePath = tab.Session.Path;
            if (snapshot.Document is PdfDocument)
            {
                var sourcePreview = PrintPreviewWindow.ForSourcePdf(_window, tab.Title, snapshot, Inform,
                    (owner, page, access, token) => ExportPreviewPngAsync(sourcePath, owner,
                        cancellation => PdfSdk.PreflightSourcePagePngAsync(snapshot, new(page), access, cancellation),
                        (output, plan, cancellation) => PdfSdk.ExportSourcePagePngWithPreflightAsync(snapshot, output,
                            plan, overwrite: true, access, cancellation), token));
                sourcePreview.Show();
                return;
            }
            var calculationTime = DateTimeOffset.Now;
            string cultureName = CultureInfo.CurrentCulture.Name;
            var pages = tab.PresentationPages;
            var printSource = PrintSource(snapshot, sourcePath, tab.Title);
            var pdf = await DocumentOutput.RenderPdfAsync(snapshot, tab.Title, calculationTime, pages, _lifetime.Token, printSource);
            if (_closing || _lifetime.IsCancellationRequested || !Tabs.Contains(tab))
                return;
            var preview = PrintPreviewWindow.ForPdf(_window, tab.Title, pdf.Bytes, Inform,
                (owner, page, token) => ExportPreviewPngAsync(sourcePath, owner,
                    cancellation => DocumentOutput.PreflightPagePngAsync(snapshot, new(page, CalculationTime: calculationTime)
                    {
                        WorksheetSource = printSource,
                        CultureName = cultureName
                    }, pages, cancellation),
                    (output, plan, cancellation) => DocumentOutput.ExportPagePngWithPreflightAsync(snapshot, output,
                        plan, overwrite: true, pages, cancellation), token));
            preview.Show();
        }
        finally { tab.Busy = false; }
    }

    private async Task ExportPreviewPngAsync(string? sourcePath, Window owner,
        Func<CancellationToken, Task<PngPagePreflight>> preflight,
        Func<string, PngPagePreflight, CancellationToken, Task<PngPageReceipt>> write, CancellationToken previewToken)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, previewToken);
        var token = operation.Token;
        try
        {
            var plan = await preflight(token);
            token.ThrowIfCancellationRequested();
            var image = plan.Image;
            var picker = new SaveFileDialog
            {
                Title = $"导出第 {image.PageNumber} 页 · {image.PixelWidth:N0} × {image.PixelHeight:N0} 像素",
                DefaultExt = ".png", Filter = "PNG 图像 (*.png)|*.png", InitialDirectory = DialogDirectory(sourcePath)
            };
            if (picker.ShowDialog(owner) != true)
                return;
            token.ThrowIfCancellationRequested();
            var output = Path.GetFullPath(picker.FileName);
            if (!string.Equals(Path.GetExtension(output), ".png", StringComparison.OrdinalIgnoreCase) ||
                _group.Tabs.Any(other => other.Session.Path is { } path && SamePath(path, output)))
                throw new IOException("请选择单独的 .png 输出路径。");
            var result = await write(output, plan, token);
            token.ThrowIfCancellationRequested();
            Inform($"已导出「{Path.GetFileName(output)}」，{result.PixelWidth} × {result.PixelHeight} 像素。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private static WorksheetPrintSource? PrintSource(DocumentSnapshot snapshot, string? path, string title)
        => snapshot.Document is WorkbookDocument ? WorksheetPrintSource.FromPath(path ?? title) : null;

    internal async Task CloseTabAsync(DocumentTab tab)
    {
        DismissTabMenu();
        if (_group.IsChangingWindows || _window.IsClosingWorkspace || tab.Busy || !Tabs.Contains(tab) || !_closingTabs.Add(tab))
            return;
        DetachTabCommand.Requery();
        try
        {
            await _group.CloseGate.WaitAsync(_lifetime.Token);
            try
            {
                if (tab.Busy || !Tabs.Contains(tab)) return;
                bool lastView = !tab.Document.Views.Any(view => view != tab);
                if (!await ConfirmClose(tab, lastView)) return;
                await _group.RecoveryGate.WaitAsync(_lifetime.Token);
                try
                {
                    if (lastView && !SharedDraftCloseReady(tab)) return;
                    _group.CaptureFileView(tab);
                    if (!tab.Document.Views.Any(view => view != tab)) tab.Document.FinishRecoveryOnClose();
                    CloseWorkbookView(tab);
                    RemoveTab(tab);
                    tab.Dispose();
                }
                finally { _group.RecoveryGate.Release(); }
                await PersistAsync();
            }
            finally { _group.CloseGate.Release(); }
        }
        finally
        {
            _closingTabs.Remove(tab);
            DetachTabCommand.Requery();
        }
    }

    internal async Task<bool> CanCloseWindowAsync()
    {
        await _group.CloseGate.WaitAsync(_lifetime.Token);
        try { return await ConfirmWindowCloseAsync(); }
        finally { _group.CloseGate.Release(); }
    }

    private async Task<bool> ConfirmWindowCloseAsync()
    {
        if (_group.IsChangingWindows || _closingTabs.Count != 0 || Tabs.Any(tab => tab.Busy) || _group.PendingPaths.Count != 0)
        {
            Inform("文件操作正在进行，请在完成后关闭窗口。");
            return false;
        }
        var tabs = Tabs.ToArray();
        if (tabs.Any(tab => !tab.Editor.TryCommitPendingInput())) return false;
        var documents = tabs.DistinctBy(tab => tab.Document).ToArray();
        var confirmed = new Dictionary<DocumentSession, long>();
        foreach (var tab in documents)
        {
            bool lastView = !tab.Document.Views.Any(view => view.Workspace != this);
            long revision = tab.Session.Snapshot.Revision;
            if (!await ConfirmClose(tab, lastView))
                return false;
            if (lastView)
                confirmed.Add(tab.Session, tab.Session.IsDirty ? revision : tab.Session.Snapshot.Revision);
        }
        await FlushPersonalWorkspacesAsync();
        _closing = true;
        _recoveryTimer.Stop();
        try
        {
            await _group.RecoveryGate.WaitAsync(_lifetime.Token);
            try
            {
                if (!tabs.SequenceEqual(Tabs) || tabs.Any(tab => tab.Busy || tab.Editor.HasPendingInput) ||
                    confirmed.Any(entry => entry.Key.Snapshot.Revision != entry.Value))
                {
                    Inform("关闭确认期间有文件发生更改，请检查后再次关闭窗口。");
                    _closing = false;
                    _recoveryTimer.Start();
                    return false;
                }
                if (documents.Any(tab => !tab.Document.Views.Any() && !SharedDraftCloseReady(tab)))
                {
                    _closing = false;
                    _recoveryTimer.Start();
                    return false;
                }
                await _group.PersistAsync(closing: this);
                foreach (var tab in documents)
                    if (!tab.Document.Views.Any()) tab.Document.FinishRecoveryOnClose();
            }
            finally { _group.RecoveryGate.Release(); }
            foreach (var tab in tabs) CloseWorkbookView(tab);
            return true;
        }
        catch
        {
            _closing = false;
            foreach (var tab in Tabs) tab.Document.RecoveryRevision = -1;
            _recoveryTimer.Start();
            throw;
        }
    }

    private async Task<bool> ConfirmClose(DocumentTab tab, bool lastView, bool confirmExit = false)
    {
        if (!tab.Editor.TryCommitPendingInput()) return false;
        if (lastView && tab.Document.SharedReview is { HasDraft: true })
            return await Prompt("离开共享审阅", $"「{tab.Title}」还有待提交的批注。", null, "放弃草稿", "继续编辑") == ContentDialogResult.Secondary;
        if (lastView && tab.Document.SharedStorage is { } shared)
            return await ConfirmSharedDraftCloseAsync(tab, shared);
        if (!lastView || !tab.Session.IsDirty || tab.Session.IsReadOnly)
            return true;
        var answer = await Prompt("保存修改", $"「{tab.Title}」还有未保存的内容。", "保存", "放弃修改", "取消");
        return answer == ContentDialogResult.Secondary || answer == ContentDialogResult.Primary && await SaveAsync(tab, confirmExit: confirmExit);
    }

    internal Task ShowNoticesAsync(DocumentTab tab) => Prompt("格式与兼容性", "打开文件时检测到以下格式差异。", null, null, "关闭",
        string.Join(Environment.NewLine, tab.Session.Notices.Select(notice => $"• {notice.Message}（{notice.Location}）")));

    internal async Task OpenPdfLinkAsync(DocumentTab tab, Uri address)
    {
        if (!ReferenceEquals(ActiveTab, tab) || !TextNavigation.IsBrowserAddress(address)) return;
        var answer = await Prompt("打开外部链接", "此链接将交给系统浏览器或邮件应用。", "打开链接", null, "取消",
            address.AbsoluteUri, ContentDialogButton.Close);
        if (answer == ContentDialogResult.Primary && !_window.IsClosingWorkspace && ReferenceEquals(ActiveTab, tab))
            Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true });
    }

    private Task<ContentDialogResult> Prompt(string title, string message, string? primary, string? secondary, string close, string detail = "",
        ContentDialogButton? defaultButton = null)
        => _window.ShowContentDialogAsync(new ContentDialog
        {
            Title = title, Content = new PromptContent { DataContext = new PromptModel(message, detail) },
            PrimaryButtonText = primary ?? "", SecondaryButtonText = secondary ?? "", CloseButtonText = close,
            DefaultButton = defaultButton ?? (primary is null ? ContentDialogButton.Close : ContentDialogButton.Primary)
        });

    private async Task CheckpointAsync()
    {
        if (!_initialized || _closing || _checkpointRunning || _group.IsChangingWindows) return;
        _checkpointRunning = true;
        try
        {
            await Run(WriteRecoveryAsync);
            if (!_closing && !_lifetime.IsCancellationRequested) await _group.PersistAsync(onlyViewChanges: true);
        }
        finally { _checkpointRunning = false; }
    }

    private async Task WriteRecoveryAsync()
    {
        if (!_initialized || !Preferences.RecoveryEnabled || _closing || !await _group.RecoveryGate.WaitAsync(0))
            return;
        try
        {
            foreach (var tab in Tabs.ToArray())
                if (ReferenceEquals(tab.Workspace, this) && Tabs.Contains(tab) && CanCheckpoint(tab))
                    await WriteTabRecoveryAsync(tab);
        }
        finally { _group.RecoveryGate.Release(); }
    }

    private bool CanCheckpoint(DocumentTab tab) => _initialized && !_closing && !_lifetime.IsCancellationRequested &&
        Preferences.RecoveryEnabled && !tab.Busy && !tab.Session.IsReadOnly && !tab.Session.IsPasswordProtected;

    private async Task WriteTabRecoveryAsync(DocumentTab tab, bool reportFailure = false)
    {
        var document = tab.Document;
        if (document.OfflineStorage is { } offline)
        {
            await SaveOfflineEditorAsync(tab, offline, report: false, reportFailure: reportFailure);
            return;
        }
        if (document.SharedStorage is { } shared)
        {
            await CheckpointSharedDraftAsync(tab, shared, reportFailure);
            return;
        }
        if (!tab.Session.IsDirty) return;
        document.CaptureWorkbookBounds();
        var record = DocumentStore.CaptureRecovery(tab.Session, tab.Title);
        var position = WorkspaceEditorView.Capture(tab);
        var workbook = record.Document as WorkbookDocument;
        if (record.Revision != document.RecoveryRevision || !SameRecoveryView(workbook, document.RecoveryWorkbookView) ||
            !File.Exists(document.RecoveryPath))
        {
            await DocumentStore.WriteRecoveryAsync(document.RecoveryPath, record, _lifetime.Token);
            document.RecoveryRevision = record.Revision;
            document.RecoveryWorkbookView = workbook;
        }
        _group.CaptureRecoveryView(tab, position);
    }

    private static bool SameRecoveryView(WorkbookDocument? workbook, WorkbookDocument? previous) =>
        ReferenceEquals(workbook, previous) ||
        workbook is not null && previous is not null && ReferenceEquals(workbook.TabSelection, previous.TabSelection) &&
        workbook.PrimaryWindowId == previous.PrimaryWindowId && workbook.PrimaryWindowBounds == previous.PrimaryWindowBounds &&
        workbook.PrimaryWindowVisibility == previous.PrimaryWindowVisibility &&
        workbook.AdditionalWindows.SequenceEqual(previous.AdditionalWindows) &&
        workbook.Sheets.Select(sheet => (sheet.SplitView, sheet.Viewport))
            .SequenceEqual(previous.Sheets.Select(sheet => (sheet.SplitView, sheet.Viewport)));

    private void Remember(string path, DocumentKind kind)
    {
        var history = new List<RecentFile>(Preferences.Recents ?? []);
        var old = history.FirstOrDefault(item => SamePath(item.Path, path));
        history.RemoveAll(item => SamePath(item.Path, path));
        history.Insert(0, new RecentFile(path, kind, DateTimeOffset.Now, old?.Pinned ?? false, old?.Example ?? false));
        Preferences = Preferences with { Recents = history.Where(item => item.Pinned).Concat(history.Where(item => !item.Pinned).Take(35)).ToList() };
    }

    private Task PersistAsync() => _group.PersistAsync();

    internal void PreferencesChanged(WorkspacePreferences previous)
    {
        if (previous.DisplayMode != Preferences.DisplayMode || previous.ReduceMotion != Preferences.ReduceMotion)
            ApplyAppearance();
        else if (!ReferenceEquals(previous.Recents, Preferences.Recents))
            RefreshFiles();
        if (previous.RecoveryEnabled != Preferences.RecoveryEnabled)
            Notify(nameof(RecoverySettingLabel));
        if (previous.ProofingDictionary != Preferences.ProofingDictionary)
            foreach (var editor in Tabs.Select(tab => tab.Editor).OfType<Jalium.Works.Word.WordEditor>())
                BindProofingDictionary(editor);
    }

    internal void ApplyAppearance()
    {
        _window.ApplyAppearance(Preferences.DisplayMode, Preferences.ReduceMotion);
        foreach (var tab in Tabs)
            tab.RefreshAppearance();
        foreach (var template in Templates)
            template.RefreshAppearance();
        RefreshFiles();
        Notify(nameof(LightAppearance));
        Notify(nameof(DarkAppearance));
        Notify(nameof(HighContrastAppearance));
        Notify(nameof(ReduceMotion));
    }

    private void ChooseAppearance(WorksAppearanceMode mode)
    {
        if (mode == Preferences.DisplayMode)
            return;
        Preferences = Preferences with { DisplayMode = mode };
        _ = Run(PersistAsync);
    }

    internal void ShowAppearanceSettings()
    {
        Navigate(WorkspacePage.Settings);
        _ = _window.Dispatcher.BeginInvoke(_preferences.FocusAppearance);
    }

    private static bool SamePath(string left, string right) => PathComparer.Equals(left, right);
    private static string DialogDirectory(string? documentPath)
        => documentPath is not null && Path.GetDirectoryName(documentPath) is { } folder && Directory.Exists(folder) ? folder : "";
    public void Inform(string message)
    {
        _notification = message;
        Notify(nameof(Notification));
        Notify(nameof(NotificationVisibility));
    }

    internal void BindProofingDictionary(Jalium.Works.Word.WordEditor editor)
    {
        try { editor.ProofingDictionary = Preferences.ProofingDictionary; }
        catch (InvalidDataException) { Inform("本机校对词典无法读取。"); }
    }

    internal void AddPersonalProofingWord(object? sender, TextProofingTerm term)
    {
        if (sender is not Jalium.Works.Word.WordEditor word) return;
        Preferences = Preferences with { ProofingDictionary = word.ProofingDictionary };
        _ = Run(PersistAsync);
    }

    internal async Task Run(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) { Inform(error.Message); }
    }

    public void Dispose()
    {
        _recoveryTimer.Stop();
        _lifetime.Cancel();
        _group.Unregister(this);
        _notes?.Dispose();
        _mail?.Dispose();
        _calendar?.Dispose();
        _contacts?.Dispose();
        _tasks?.Dispose();
        _remoteFiles?.Dispose();
        foreach (var tab in Tabs)
            tab.Dispose();
        if (Folio is IDisposable bitmap)
            bitmap.Dispose();
    }

    private sealed record PromptModel(string Message, string Detail)
    {
        public Visibility DetailVisibility => Visible(Detail.Length != 0);
    }
}

internal sealed class FileRow(RecentFile file, Action open, Action pin)
{
    public string Title => Path.GetFileNameWithoutExtension(file.Path);
    public string FormatLabel => Path.GetExtension(file.Path).TrimStart('.').ToUpperInvariant();
    public string LocationLabel => file.Example ? "内置示例" : Path.GetFileName(Path.GetDirectoryName(file.Path)) ?? "此设备";
    public string TimeLabel => file.LastOpened.LocalDateTime.Date == DateTime.Today
        ? "今天 " + file.LastOpened.LocalDateTime.ToString("HH:mm") : file.LastOpened.LocalDateTime.ToString("yyyy-MM-dd");
    public bool IsPinned => file.Pinned;
    public string PinLabel => file.Pinned ? "取消固定 " + Title : "固定 " + Title;
    public string PinIcon => file.Pinned ? "\uE77A" : "\uE718";
    public string Icon => FileAppearance.Icon(file.Kind);
    public Brush Accent => FileAppearance.Brush(file.Kind, false);
    public Brush Tint => FileAppearance.Brush(file.Kind, true);
    public WorksCommand OpenCommand { get; } = new(open);
    public WorksCommand PinCommand { get; } = new(pin);
}

internal sealed class TemplateRow(string title, string detail, DocumentKind kind, Action create) : Bindable
{
    public string Title { get; } = title;
    public string Detail { get; } = detail;
    public string Icon => FileAppearance.Icon(kind);
    public Brush Accent => FileAppearance.Brush(kind, false);
    public Brush Tint => FileAppearance.Brush(kind, true);
    public WorksCommand UseCommand { get; } = new(create);
    internal void RefreshAppearance()
    {
        Notify(nameof(Accent));
        Notify(nameof(Tint));
    }
}

internal static class FileAppearance
{
    internal static string Icon(DocumentKind kind) => kind switch
    {
        DocumentKind.Text => "\uE8A5", DocumentKind.Workbook => "\uE80A", DocumentKind.Presentation => "\uE7F8", _ => "\uEA90"
    };

    internal static string KindLabel(DocumentKind kind) => kind switch
    {
        DocumentKind.Text => "文字文档", DocumentKind.Workbook => "电子表格", DocumentKind.Presentation => "演示文稿", _ => "PDF"
    };

    internal static SolidColorBrush Brush(DocumentKind kind, bool tint)
    {
        var name = kind switch { DocumentKind.Text => "Blue", DocumentKind.Workbook => "Green", DocumentKind.Presentation => "Orange", _ => "Red" };
        return Application.Current?.TryFindResource("Works." + name + (tint ? "Tint" : "")) as SolidColorBrush
            ?? new SolidColorBrush(Color.FromRgb(34, 99, 73));
    }
}
