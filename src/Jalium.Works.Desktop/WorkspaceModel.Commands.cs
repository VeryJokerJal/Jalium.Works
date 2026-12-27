using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.PowerPoint;
using Jalium.Works.Word;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    public CommandPaletteModel CommandSearch { get; }
    internal IReadOnlyDictionary<string, string>? Shortcuts => Preferences.CommandShortcuts;
    internal bool CanRunCommands => _initialized && !_closing && !_window.IsClosingWorkspace &&
        !_group.IsChangingWindows && !_lifetime.IsCancellationRequested && _window.WorkspaceView.IsEnabled;

    internal async Task ChangeShortcutAsync(string id, string chord)
    {
        if (!CanRunCommands || Storage.SavingShortcuts)
            throw new InvalidOperationException("请等当前操作完成后再试。");
        var old = Preferences.CommandShortcuts;
        var updated = WorkspaceShortcuts.Change(old, id, chord);
        Storage.SavingShortcuts = true;
        try
        {
            Preferences = Preferences with { CommandShortcuts = updated };
            await PersistAsync();
        }
        catch
        {
            if (ReferenceEquals(Preferences.CommandShortcuts, updated))
                Preferences = Preferences with { CommandShortcuts = old };
            throw;
        }
        finally { Storage.SavingShortcuts = false; }
    }

    internal IEnumerable<WorkspaceAction> Actions()
    {
        static WorkspaceAction Action(string id, string title, string group, string icon,
            string keywords, WorksCommand command, string shortcut = "") =>
            new(id, title, group, icon, keywords, () => command.CanExecute(null), () => command.Execute(null), shortcut);

        if (ActiveTab is { } tab)
        {
            yield return Action("file.source", "文件信息", "文件", "\uE946", "来源 格式 只读 file source information", tab.FileSourceCommand);
            yield return Action("file.save", tab.SaveLabel, "文件", "\uE74E", "保存 save", tab.SaveCommand, "Ctrl+S");
            if (CanPublishTemplate(tab))
                yield return Action("file.save-template", "存为个人模板", "文件", "\uE8A9", "模板 版本 save template", SaveTemplateCommand);
            yield return Action("edit.find", "查找", "编辑", "\uE721", "搜索 find search", tab.FindCommand, "Ctrl+F");
            if (tab.Kind != DocumentKind.Pdf)
                yield return Action("edit.text-width", "全角英数转半角", "编辑", "\uE8AB", "全角 半角 字母 数字 扩展 规范化 text width normalize", tab.NormalizeTextWidth);
            if (tab.ExportVisibility == Visibility.Visible)
                yield return Action("file.export-pdf", "导出 PDF", "文件", "\uEA90", "输出 export pdf", tab.ExportCommand);
            foreach (var item in tab.Editor.GetEditorCommands())
            {
                var shortcut = item.Id switch
                {
                    "word.bold" => "Ctrl+B",
                    "word.italic" => "Ctrl+I",
                    "word.underline" => "Ctrl+U",
                    "excel.calculate-sheet" => "Shift+F9",
                    _ => ""
                };
                var product = tab.Kind switch
                {
                    DocumentKind.Text => "Word",
                    DocumentKind.Workbook => "Excel",
                    DocumentKind.Presentation => "PowerPoint",
                    _ => "PDF"
                };
                yield return new(item.Id, item.Label, product, CommandIcon(item.Id, tab.Icon), item.Keywords,
                    () => !tab.Busy && item.CanExecute, () => item.TryExecute(), shortcut);
            }

            Action? replace = tab.Editor switch
            {
                WordEditor word => word.FindAndReplace,
                ExcelEditor sheet => sheet.FindAndReplace,
                PowerPointEditor slides => slides.FindAndReplace,
                _ => null
            };
            if (replace is not null)
                yield return new("edit.replace", "查找与替换", "编辑", "\uE8AB", "find replace",
                    () => !tab.Busy && !tab.Session.IsReadOnly, replace, "Ctrl+H");
            yield return Action("edit.undo", "撤销", "编辑", "\uE7A7", "undo", tab.UndoCommand, "Ctrl+Z");
            yield return Action("edit.redo", "重做", "编辑", "\uE7A6", "redo", tab.RedoCommand, "Ctrl+Y");
            yield return Action("file.save-as", "另存为", "文件", "\uE792", "副本 save as", tab.SaveAsCommand, "Ctrl+Shift+S");
            yield return Action("file.preview", "打印预览", "文件", "\uE749", "print preview", tab.PreviewCommand, "Ctrl+P");
            if (tab.NoticeVisibility == Visibility.Visible)
                yield return Action("file.notices", "兼容性提示", "文件", "\uE946", "警告 notices compatibility", tab.NoticesCommand);
            yield return Action("view.fullscreen", _window.IsReadingFullScreen ? "退出全屏" : "全屏阅读",
                "视图", "\uE740", "fullscreen reading", tab.ReadingFullScreenCommand, "F11");
            yield return Action("view.zoom-in", "放大", "视图", "\uE8A3", "缩放 zoom in", tab.ZoomInCommand);
            yield return Action("view.zoom-out", "缩小", "视图", "\uE71F", "缩放 zoom out", tab.ZoomOutCommand);
            yield return Action("view.zoom-reset", "恢复 100% 缩放", "视图", "\uE71E", "原始比例 zoom reset", tab.ZoomResetCommand);
            if (tab.Kind == DocumentKind.Workbook)
                yield return Action("excel.new-window", "新建工作簿窗口", "Excel", "\uE8A7", "多视图 new window", tab.NewWorkbookWindowCommand);
            yield return MoveTab(-1, "tab.move-left", "向左移动标签", "\uE76B", "前移 move tab left");
            yield return MoveTab(1, "tab.move-right", "向右移动标签", "\uE76C", "后移 move tab right");
            yield return Action("tab.detach", "将当前标签移到新窗口", "窗口", "\uE8A7", "分离 独立窗口 detach tab", DetachTabCommand);
            yield return Action("tab.close", "关闭当前标签", "窗口", "\uE8BB", "close tab", tab.CloseCommand, "Ctrl+W");

            WorkspaceAction MoveTab(int delta, string id, string title, string icon, string keywords) =>
                new(id, title, "窗口", icon, keywords,
                    () => CanMoveTab(tab) && (uint)(Tabs.IndexOf(tab) + delta) < (uint)Tabs.Count,
                    () => _ = Run(() => ReorderTabAsync(tab, Tabs.IndexOf(tab) + delta)));
        }

        yield return Action("file.open", "打开文件", "文件", "\uE838", "open file", OpenCommand, "Ctrl+O");
        yield return Action("file.open.local", "浏览本机文件", "文件", "\uE838", "本机 browse local file", BrowseLocalCommand);
        yield return Action("file.open.link", "打开共享链接", "文件", "\uE71B", "链接 share open link", OpenShareLinkCommand);
        yield return Action("new.word", "新建文字文档", "新建", "\uE8A5", "new word docx", NewTextCommand, "Ctrl+N");
        yield return Action("new.excel", "新建电子表格", "新建", "\uE80A", "工作簿 new excel xlsx", NewSheetCommand);
        yield return Action("new.powerpoint", "新建演示文稿", "新建", "\uE7F8", "幻灯片 new powerpoint pptx", NewDeckCommand);
        yield return Action("workspace.templates", "从模板新建", "工作区", "\uE8A9", "templates", TemplatesCommand);
        yield return Action("workspace.help", "帮助与兼容性", "工作区", "\uE946", "离线帮助 快捷键 help compatibility", HelpCommand, "F1");
        yield return Action("workspace.home", "返回主页", "工作区", "\uE80F", "工作区 home", HomeCommand);
        yield return Action("workspace.settings", "设置与外观", "工作区", "\uE713", "主题 配色 settings appearance", SettingsCommand);
        yield return Action("workspace.display", "显示设备与恢复", "工作区", "\uE7F4", "显卡 软件绘制 DPI GPU rendering", DisplaySettingsCommand);
        yield return Action("workspace.refreshDisplay", "重新绘制当前窗口", "工作区", "\uE72C", "刷新 显示 重绘 repaint", RefreshDisplayCommand);
        yield return Action("workspace.files", "所有文件", "工作区", "\uE8B7", "最近 files", FilesCommand);
        yield return Action("workspace.notes", "打开笔记", "工作区", "\uE70B", "notes", NotesCommand);
        yield return Action("workspace.mail", "打开邮件", "工作区", "\uE715", "mail", MailCommand);
        yield return Action("workspace.calendar", "打开日历", "工作区", "\uE787", "calendar", CalendarCommand);
        yield return Action("workspace.tasks", "打开待办", "工作区", "\uE9D5", "tasks", TasksCommand);
        yield return Action("workspace.project", "打开项目计划", "工作区", "\uE9D2", "project gantt 甘特图 排程", ProjectCommand);
        yield return Action("workspace.visio", "打开图示", "工作区", "\uE8CE", "visio diagram 流程图 组织图 泳道 模具 连接线", VisioCommand);
        yield return Action("workspace.publisher", "打开出版物", "工作区", "\uE8A5", "publisher 出版 印前 宣传页 册子 名片 标签 信封 批量合并", PublisherCommand);
        yield return Action("workspace.project.board", "打开任务看板", "工作区", "\uE9D5", "project board planner 计划 看板 冲刺", ProjectBoardCommand);
        yield return Action("workspace.contacts", "打开联系人", "工作区", "\uE716", "contacts", ContactsCommand);
        yield return Action("workspace.remote", "打开文件空间", "工作区", "\uE753", "共享云端 remote files", RemoteFilesCommand);

        foreach (var other in Tabs)
        {
            if (ReferenceEquals(other, ActiveTab)) continue;
            yield return new("tab.switch", other.ViewTitle, "切换标签", other.Icon, "切换标签 switch tab " + other.KindLabel,
                () => Tabs.Contains(other) && !_closingTabs.Contains(other), () => other.SelectCommand.Execute(null), CanAssign: false);
        }
    }

    private static string CommandIcon(string id, string fallback) => id switch
    {
        "word.bold" or "excel.bold" => "\uE8DD",
        "word.italic" => "\uE8DB",
        "word.underline" => "\uE8DC",
        "word.page-view" or "pdf.fit-page" => "\uE7C3",
        "word.outline" or "word.insert-contents" or "pdf.navigation" => "\uE8FD",
        "word.comments" or "powerpoint.comments" or "pdf.annotations" => "\uE90A",
        "word.revisions" => "\uE81C",
        "word.styles" or "word.heading" or "word.subheading" or "word.body" => "\uE8D2",
        "word.left" => "\uE8E2",
        "word.center" => "\uE8E3",
        "word.right" => "\uE8E4",
        "word.proofing" => "\uE82D",
        "word.insert-table" or "excel.freeze-selection" => "\uE16F",
        "word.update-fields" or "excel.calculate-sheet" or "excel.calculate-book" => "\uE72C",
        "excel.new-sheet" or "powerpoint.new-slide" => "\uE710",
        "excel.freeze-row" => "\uE159",
        "excel.freeze-column" => "\uE15A",
        "excel.unfreeze" => "\uE711",
        "excel.fill" => "\uE7E6",
        "excel.date" => "\uE787",
        "powerpoint.duplicate-slide" => "\uE8C8",
        "powerpoint.play" => "\uE768",
        "powerpoint.window" => "\uE7F4",
        "powerpoint.earlier" => "\uE74A",
        "powerpoint.later" => "\uE74B",
        "powerpoint.image" => "\uEB9F",
        "pdf.previous" => "\uE76B",
        "pdf.next" => "\uE76C",
        _ => fallback
    };
}
