using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

[TemplatePart(Name = "PART_SharedFolderSurface", Type = typeof(FrameworkElement))]
internal sealed class SharedFolderPicker : Control
{
    private readonly State _state;
    private FrameworkElement? _surface;

    static SharedFolderPicker() => DefaultStyleKeyProperty.OverrideMetadata(typeof(SharedFolderPicker),
        new FrameworkPropertyMetadata(typeof(SharedFolderPicker)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(State))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FolderRow))]
    public SharedFolderPicker(RemoteSharedFolderSnapshot snapshot, Func<DocumentKind, string> glyph, Func<long, string> size)
        => _state = new(snapshot, glyph, size, () => SelectionChanged?.Invoke());

    internal Guid? SelectedFileId => _state.SelectedFileId;
    internal event Action? SelectionChanged;

    public override void OnApplyTemplate()
    {
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_SharedFolderSurface") as FrameworkElement;
        if (_surface is not null) _surface.DataContext = _state;
    }

    private sealed class State : Bindable
    {
        private readonly RemoteSharedFolderSnapshot _snapshot;
        private readonly Func<DocumentKind, string> _glyph;
        private readonly Func<long, string> _size;
        private readonly Action _selectionChanged;
        private readonly List<RemoteSharedSubfolder> _path = [];
        private FolderRow? _selected;

        internal State(RemoteSharedFolderSnapshot snapshot, Func<DocumentKind, string> glyph, Func<long, string> size, Action selectionChanged)
        {
            _snapshot = snapshot;
            _glyph = glyph;
            _size = size;
            _selectionChanged = selectionChanged;
            Up = new(() => { _path.RemoveAt(_path.Count - 1); Rebuild(); }, () => _path.Count != 0);
            Rebuild();
        }

        public string FolderPath => string.Join(" / ", _path.Select(folder => folder.Name).Prepend(_snapshot.Folder.Name));
        public string Permission
        {
            get
            {
                string access = _snapshot.Folder.Access switch
                {
                    RemoteLinkAccess.Edit => "可编辑", RemoteLinkAccess.Comment => "可查看和通过 SDK 评论", _ => "可查看"
                };
                return _snapshot.Folder.CanDownload ? access + " · 可下载文件" : access;
            }
        }
        public WorksCommand Up { get; }
        public FolderRow[] Rows { get; private set; } = [];
        public Visibility EmptyVisibility => UiState.Visible(Rows.Length == 0);
        internal Guid? SelectedFileId => _selected?.FileId;

        private void Rebuild()
        {
            Guid id = _path.Count == 0 ? _snapshot.Folder.FolderId : _path[^1].Id;
            Select(null);
            Rows = [
                .. _snapshot.Subfolders.Where(folder => folder.ParentId == id)
                    .Select(folder => new FolderRow(folder.Name, "文件夹", "\uE8B7", "打开文件夹 " + folder.Name,
                        null, new(() => { _path.Add(folder); Rebuild(); }))),
                .. _snapshot.Files.Where(file => file.FolderId == id).Select(CreateFileRow)
            ];
            Notify(nameof(FolderPath));
            Notify(nameof(Rows));
            Notify(nameof(EmptyVisibility));
            Up.Requery();
        }

        private FolderRow CreateFileRow(RemoteSharedFolderFile file)
        {
            FolderRow? row = null;
            row = new(file.Name, $"修订 {file.Revision} · {_size(file.Bytes)}", _glyph(file.Kind),
                "选择共享文件 " + file.Name, file.DocumentId, new(() => Select(row)));
            return row;
        }

        private void Select(FolderRow? row)
        {
            if (ReferenceEquals(_selected, row)) return;
            if (_selected is not null) _selected.IsCurrent = false;
            _selected = row;
            if (row is not null) row.IsCurrent = true;
            _selectionChanged();
        }
    }

    private sealed class FolderRow(string title, string detail, string icon, string accessibleName, Guid? fileId, WorksCommand open) : Bindable
    {
        private bool _current;
        public string Title { get; } = title;
        public string Detail { get; } = detail;
        public string Icon { get; } = icon;
        public string AccessibleName { get; } = accessibleName;
        public WorksCommand Open { get; } = open;
        public bool IsCurrent { get => _current; set => Set(ref _current, value); }
        internal Guid? FileId { get; } = fileId;
    }
}
