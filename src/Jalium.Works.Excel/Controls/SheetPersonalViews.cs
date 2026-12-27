using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed partial class FilterTools
    {
        // Profiles live on one editor. They never participate in a workbook save, undo or presence pulse.
        private readonly List<ExcelPersonalView> _profiles = [];
        private readonly Dictionary<Guid, Guid> _activeViews = [];
        private ExcelPersonalView[] _choices = [];
        private Guid _viewSheet;
        private string[] _viewNames = ["工作簿视图"];
        private bool _managing, _confirmDelete, _updatingChoices;
        private string _renameText = "", _viewFault = "";
        private double _paneWidth = 356;
        private bool _compact;
        private (WorkbookDocument Book, ExcelPersonalView View, Worksheet Sheet, WorksheetRowVisibility Rows)? _prepared;

        internal Worksheet? ProjectedSheet { get; private set; }
        internal WorksheetRowVisibility? ProjectedRows { get; private set; }
        private ExcelPersonalView? Profile => _activeViews.TryGetValue(_viewSheet, out var id)
            ? _choices.FirstOrDefault(item => item.Id == id) : null;
        public bool IsPersonal => Profile is not null;
        public Visibility ProfileVisibility => UiState.Visible(IsPersonal);
        public Visibility ManagementVisibility => UiState.Visible(IsPersonal && _managing);
        public string DeleteTitle => _confirmDelete ? "确认删除" : "删除";
        public string[] ViewNames => _viewNames;
        public string ViewName
        {
            get => _renameText;
            set
            {
                if (Set(ref _renameText, value ?? "")) ConfirmDelete(false);
            }
        }
        public string ViewHelp => _viewFault.Length != 0 ? _viewFault : IsPersonal
            ? _owner.CanEdit ? "筛选仅在本窗口生效，数据编辑仍会写入工作簿。" : "工作簿只读，筛选仅在本窗口生效。"
            : _owner.CanEdit ? "筛选将写入工作簿。新建个人视图可独立筛选。" : "只读工作簿可新建个人视图，独立查看筛选结果。";
        public string ProfileTip => _viewFault.Length != 0 ? _viewFault : $"个人视图 · {Profile?.Name}，打开筛选管理";
        public string ApplyLabel => IsPersonal ? "仅在此视图筛选" : "应用到工作簿";
        public double PaneWidth => _paneWidth;
        public WorksCommand NewView { get; }
        public WorksCommand ManageView { get; }
        public WorksCommand RenameView { get; }
        public WorksCommand DeleteView { get; }
        public WorksCommand ExitView { get; }

        public int ViewIndex
        {
            get => Profile is { } profile ? Array.IndexOf(_choices, profile) + 1 : 0;
            set
            {
                if (_updatingChoices || value < 0 || value > _choices.Length || value == ViewIndex) return;
                if (!_owner.TryCommitPendingInput()) { Notify(nameof(ViewIndex)); return; }
                ChangeProfile(value == 0 ? null : _choices[value - 1]);
            }
        }

        public Visibility RibbonThemeVisibility => UiState.Visible(_compact);
        public Visibility FooterThemeVisibility => UiState.Visible(!_compact);
        internal void MeasureWidth(double width)
        {
            Set(ref _paneWidth, Math.Clamp(width * .96, 0, 356), nameof(PaneWidth));
            if (_compact == (width < 510)) return;
            _compact = width < 510;
            Notify(nameof(RibbonThemeVisibility));
            Notify(nameof(FooterThemeVisibility));
        }

        internal void ResetProfiles()
        {
            _prepared = null;
            _profiles.Clear();
            _activeViews.Clear();
            _choices = [];
            _viewSheet = Guid.Empty;
            _viewFault = "";
            ProjectedSheet = null;
            ProjectedRows = null;
            RefreshProfiles();
        }

        internal void Project(Worksheet? sheet)
        {
            ProjectedRows = null;
            ProjectedSheet = null;
            var id = sheet?.Id ?? Guid.Empty;
            bool switched = id != _viewSheet;
            if (switched)
            {
                _viewSheet = id;
                _managing = false;
                RefreshProfiles();
            }
            var fault = _viewFault;
            _viewFault = "";
            if (sheet is not null && Profile is { } view && _owner._workbook is { } book)
            {
                try
                {
                    if (_prepared is { } prepared && ReferenceEquals(book, prepared.Book) && ReferenceEquals(view, prepared.View))
                        (ProjectedSheet, ProjectedRows) = (prepared.Sheet, prepared.Rows);
                    else (ProjectedSheet, ProjectedRows) = view.Project(book);
                }
                catch (Exception error) when (error is InvalidDataException or InvalidOperationException or ArgumentException)
                {
                    _viewFault = "个人视图已暂停，正在显示工作簿。 " + error.Message;
                }
            }
            _prepared = null;
            if (switched || fault != _viewFault) RefreshProfileLabels();
        }

        private void RefreshProfiles()
        {
            _updatingChoices = true;
            try
            {
                _choices = [.. _profiles.Where(view => view.SheetId == _viewSheet)];
                _viewNames = ["工作簿视图", .. _choices.Select(view => view.Name)];
                Notify(nameof(ViewNames));
                Notify(nameof(ViewIndex));
            }
            finally { _updatingChoices = false; }
            RefreshProfileLabels();
        }

        private void RefreshProfileLabels()
        {
            Notify(nameof(IsPersonal));
            Notify(nameof(ProfileVisibility));
            Notify(nameof(ViewHelp));
            Notify(nameof(ProfileTip));
            Notify(nameof(ManagementVisibility));
            Notify(nameof(ApplyLabel));
            Notify(nameof(CanWrite));
            NewView.Requery();
            ManageView.Requery();
            ExitView.Requery();
            RenameView.Requery();
            DeleteView.Requery();
        }

        private void ChangeProfile(ExcelPersonalView? profile)
        {
            if (profile is null) _activeViews.Remove(_viewSheet);
            else _activeViews[_viewSheet] = profile.Id;
            _managing = false;
            ConfirmDelete(false);
            Status = "";
            RefreshProfiles();
            _owner.BindGrid(false);
            Refresh(forceScope: true);
            _owner.RefreshViewNotice();
            (_owner.GetTemplateChild("PART_FilterScroll") as ScrollViewer)?.ScrollToVerticalOffset(0);
        }

        private void CreateProfile()
        {
            if (!_owner.TryCommitPendingInput() || _owner.ActiveSheet is not { } sheet || _owner._workbook is not { } book) return;
            int number = 1;
            while (_choices.Any(item => item.Name == $"个人视图 {number}")) number++;
            var profile = new ExcelPersonalView(book, ProjectedSheet ?? sheet, $"个人视图 {number}");
            _profiles.Add(profile);
            ChangeProfile(profile);
            EditProfile();
        }

        private void EditProfile()
        {
            _managing = !_managing;
            ConfirmDelete(false);
            ViewName = Profile?.Name ?? "";
            Notify(nameof(ManagementVisibility));
            if (_managing && _owner.GetTemplateChild("PART_PersonalViewName") is TextBox input)
            {
                (_owner.GetTemplateChild("PART_FilterScroll") as ScrollViewer)?.ScrollToVerticalOffset(0);
                input.Focus();
                input.SelectAll();
            }
            else FocusPicker();
        }

        private void FocusPicker() => (_owner.GetTemplateChild("PART_FilterView") as Control)?.Focus();

        private void RenameProfile()
        {
            if (Profile is not { } current) return;
            try
            {
                var renamed = current.Rename(ViewName);
                if (string.Equals(renamed.Name, _viewNames[0], StringComparison.OrdinalIgnoreCase) ||
                    _choices.Any(item => item.Id != current.Id && item.Name.Equals(renamed.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    Status = "视图名称已使用，请选择其他名称。";
                    return;
                }
                _profiles[_profiles.IndexOf(current)] = renamed;
                _managing = false;
                Status = "";
                RefreshProfiles();
                FocusPicker();
            }
            catch (ArgumentException) { Status = "名称需要 1 至 48 个可见字符。"; }
        }

        private void ConfirmDelete(bool confirmed)
        {
            if (!Set(ref _confirmDelete, confirmed, nameof(DeleteTitle))) return;
            Status = confirmed ? "再次点击确认删除当前窗口的个人视图。" : "";
        }

        private void DeleteProfile()
        {
            if (Profile is not { } profile) return;
            if (!_confirmDelete) { ConfirmDelete(true); return; }
            if (!_owner.TryCommitPendingInput()) return;
            _profiles.Remove(profile);
            ChangeProfile(null);
            FocusPicker();
        }

        private void ApplyPersonal(WorksheetFilter? filter)
        {
            if (_viewFault.Length != 0 || Profile is not { } current || _owner._workbook is not { } book) return;
            try
            {
                var updated = current.WithFilter(book, _tableId, filter);
                // Do not lose the last working profile if the new criteria exceed the evaluation budget.
                var rendered = updated.Project(book);
                _prepared = (book, updated, rendered.Sheet, rendered.Rows);
                _profiles[_profiles.IndexOf(current)] = updated;
                _choices[Array.IndexOf(_choices, current)] = updated;
                _managing = false;
                ConfirmDelete(false);
                RefreshProfileLabels();
                _owner.BindGrid(false);
                Refresh();
                Status = "";
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException)
            { Status = error.Message; }
        }

        internal void Dismiss()
        {
            if (_confirmDelete) { ConfirmDelete(false); return; }
            if (_managing) { EditProfile(); return; }
            Close();
            _owner.FocusCurrentSheet();
        }
    }
}
