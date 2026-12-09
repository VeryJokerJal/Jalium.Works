using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Microsoft.Win32;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private void ToggleZoom()
    {
        if (_tools.ZoomNavigation.IsOpen)
            _tools.ZoomNavigation.Close();
        else if (TryCommitPendingInput() && _document is { } deck && CurrentSlide is { } slide)
        {
            _tools.CustomShows.Close();
            _tools.PageSize.Close();
            _tools.Search.Close(activate: false);
            _tools.Review.Close();
            _tools.Comments.Close();
            _tools.Animations.Close();
            _tools.Charts.Close();
            _tools.ReadingOrder.Close();
            _tools.Media.Close();
            _tools.RichText.Close();
            _tools.Equations.Close();
            _tools.Layout.Close();
            if (_tools.Transitions.IsOpen) _tools.Transitions.Toggle();
            _tools.ZoomNavigation.Open(deck, slide, SelectedObject);
        }
        _tools.NotifyInspectorMode();
    }

    private sealed class ZoomSectionChoice(Guid id, string caption, Action changed) : Bindable
    {
        private bool _checked = true;
        internal Guid Id { get; } = id;
        public string Caption { get; } = caption;
        public bool IsChecked
        {
            get => _checked;
            set { if (Set(ref _checked, value)) changed(); }
        }
    }

    private sealed class ZoomTools : Bindable
    {
        private readonly PowerPointEditor _owner;
        private readonly LatestUiRequest _requests = new();
        private (Guid Id, string Caption)[] _slides = [], _sectionTargets = [];
        private ZoomSectionChoice[] _sections = [];
        private ImmutableArray<SlideObject> _cards = [];
        private string[] _targetNames = [], _cardNames = [];
        private PresentationDocument? _deck;
        private Guid _slide;
        private Guid? _selected;
        private SlideObject? _editing;
        private int _mode, _target = -1, _card = -1;
        private bool _open, _busy, _return, _pageTransition, _showBackground = true;
        private string _duration = "600", _status = "";

        internal ZoomTools(PowerPointEditor owner)
        {
            _owner = owner;
            Toggle = new(owner.ToggleZoom, () => owner.Session is not null);
            Dismiss = new(() => { Close(); owner._tools.NotifyInspectorMode(); });
            New = new(() => LoadSelection(null), () => CanConfigure && _editing is not null);
            Apply = new(() => _ = ApplyAsync(), CanApply);
            RefreshCover = new(() => _ = ApplyAsync(refresh: true), () => _editing is not null && CanApply());
            ReplaceCover = new(ChooseCover, () => _editing is not null && CanApply());
        }

        internal bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(_open);
        public Visibility TargetVisibility => UiState.Visible(ModeIndex != 2);
        public Visibility SummaryVisibility => UiState.Visible(ModeIndex == 2);
        public Visibility EditingVisibility => UiState.Visible(_editing is not null);
        public Visibility CardVisibility => UiState.Visible(!_cards.IsEmpty);
        public Visibility StatusVisibility => UiState.Visible(_status.Length != 0);
        public Visibility DurationVisibility => UiState.Visible(!UsePageTransition);
        public bool CanConfigure => _owner.CanEdit && !_busy;
        public string ApplyLabel => _editing is not null ? "应用设置" : ModeIndex == 2 ? "插入缩放摘要" : "插入缩放";
        public string[] ModeNames => _editing is null ? ["幻灯片缩放", "节缩放", "缩放摘要"] : ["幻灯片缩放", "节缩放"];
        public string[] TargetNames => _targetNames;
        public ZoomSectionChoice[] Sections => _sections;
        public string[] CardNames => _cardNames;
        public WorksCommand Toggle { get; }
        public WorksCommand Dismiss { get; }
        public WorksCommand New { get; }
        public WorksCommand Apply { get; }
        public WorksCommand RefreshCover { get; }
        public WorksCommand ReplaceCover { get; }

        public int CardIndex
        {
            get => _card;
            set
            {
                if ((uint)value >= (uint)_cards.Length || !Set(ref _card, value)) return;
                LoadCard(_cards[value]);
            }
        }

        public int ModeIndex
        {
            get => _mode;
            set
            {
                if ((uint)value >= (uint)ModeNames.Length || !Set(ref _mode, value)) return;
                ReturnToParent = value == 1;
                ReadTargets(null);
                NotifyMode();
            }
        }

        public int TargetIndex
        {
            get => _target;
            set { if (value >= -1 && value < _targetNames.Length && Set(ref _target, value)) Requery(); }
        }

        public bool ReturnToParent { get => _return; set => Set(ref _return, value); }
        public bool ShowBackground { get => _showBackground; set => Set(ref _showBackground, value); }

        public bool UsePageTransition
        {
            get => _pageTransition;
            set
            {
                if (!Set(ref _pageTransition, value)) return;
                Notify(nameof(DurationVisibility));
                Requery();
            }
        }

        public string Duration
        {
            get => _duration;
            set { if (Set(ref _duration, value)) Requery(); }
        }

        public string Status
        {
            get => _status;
            private set { if (Set(ref _status, value)) Notify(nameof(StatusVisibility)); }
        }

        internal void Open(PresentationDocument deck, Slide slide, SlideObject? selected)
        {
            _open = true;
            Notify(nameof(Visibility));
            Refresh(deck, slide, selected);
        }

        internal void Close()
        {
            if (!_open) return;
            _requests.Cancel();
            _open = _busy = false;
            _deck = null;
            _slide = Guid.Empty;
            _selected = null;
            _editing = null;
            _cards = [];
            _sections = [];
            _slides = _sectionTargets = [];
            _targetNames = _cardNames = [];
            Status = "";
            Notify(nameof(Visibility));
            Requery();
        }

        internal void Refresh(PresentationDocument deck, Slide slide, SlideObject? selected)
        {
            if (!_open) return;
            bool newSlide = _slide != slide.Id;
            bool newSelection = newSlide || _selected != selected?.Id;
            Guid? targetId = (uint)TargetIndex < (uint)Targets.Length ? Targets[TargetIndex].Id : null;
            if (newSlide || !ReferenceEquals(_deck, deck))
            {
                _deck = deck;
                _slide = slide.Id;
                _slides = [.. deck.Slides.Select((item, index) => (item, index)).Where(entry => entry.item.Id != _slide)
                    .Select(entry => (entry.item.Id, $"{entry.index + 1} · {entry.item.Label}" + (entry.item.Hidden ? "（隐藏）" : "")))];
                var starts = PresentationZooms.SectionStarts(deck);
                _sectionTargets = [.. deck.Sections.Where(section => starts.ContainsKey(section.Id)).Select(section =>
                    (section.Id, section.Name.Length == 0 ? "未命名节" : section.Name))];
                var previous = _sections.ToDictionary(choice => choice.Id, choice => choice.IsChecked);
                _sections = [.. _sectionTargets.Select(target => new ZoomSectionChoice(target.Id, target.Caption, Requery)
                    { IsChecked = newSlide || previous.GetValueOrDefault(target.Id, true) })];
                Notify(nameof(Sections));
                ReadTargets(targetId);
            }

            if (newSelection)
            {
                _requests.Cancel();
                _busy = false;
                _selected = selected?.Id;
                LoadSelection(selected);
            }
            else if (_editing is { } edit)
            {
                if (SlideObjectTree.All(slide.Objects).FirstOrDefault(item => item.Id == edit.Id) is not { ClickAction.Zoom: not null } updated)
                    LoadSelection(null);
                else
                {
                    if (selected is { IsZoomSummary: true, Group: { } group } && _cards != group.Children)
                        LoadCards(group.Children, edit.Id);
                    if (edit.ClickAction != updated.ClickAction || edit.AssetId != updated.AssetId)
                        LoadCard(updated);
                }
            }
            Requery();
        }

        private void LoadSelection(SlideObject? selected)
        {
            LoadCards(selected is { IsZoomSummary: true, Group: { } group } ? group.Children : [], null);
            LoadCard(_card < 0 ? selected : _cards[_card]);
        }

        private void LoadCards(ImmutableArray<SlideObject> cards, Guid? current)
        {
            _cards = cards;
            int found = current is { } id ? DocumentValidation.FindIndex(cards, card => card.Id == id) : -1;
            _card = found >= 0 ? found : cards.IsEmpty ? -1 : 0;
            _cardNames = [.. cards.Select((card, i) => $"{i + 1} · {card.AlternateText}")];
            Notify(nameof(CardNames)); Notify(nameof(CardIndex)); Notify(nameof(CardVisibility));
        }

        private void LoadCard(SlideObject? item)
        {
            var zoom = item?.ClickAction?.Zoom;
            _editing = zoom is null ? null : item;
            _mode = zoom?.TargetKind == SlideZoomTargetKind.Section ? 1 : 0;
            ReturnToParent = zoom?.ReturnToParent ?? false;
            UsePageTransition = zoom is not null && zoom.TransitionMilliseconds is null;
            Duration = (zoom?.TransitionMilliseconds ?? 600).ToString(CultureInfo.InvariantCulture);
            ShowBackground = zoom?.ShowBackground ?? true;
            Status = "";
            ReadTargets(zoom?.TargetId);
            Notify(nameof(ModeNames)); Notify(nameof(ModeIndex)); NotifyMode();
        }

        private (Guid Id, string Caption)[] Targets => ModeIndex == 1 ? _sectionTargets : _slides;

        private void ReadTargets(Guid? keep)
        {
            var targets = Targets;
            _targetNames = [.. targets.Select(target => target.Caption)];
            int index = keep is { } id ? Array.FindIndex(targets, target => target.Id == id) : -1;
            _target = index >= 0 ? index : targets.Length > 0 ? 0 : -1;
            Notify(nameof(TargetNames)); Notify(nameof(TargetIndex));
            Requery();
        }

        private void NotifyMode()
        {
            Notify(nameof(TargetVisibility)); Notify(nameof(SummaryVisibility)); Notify(nameof(EditingVisibility)); Notify(nameof(ApplyLabel));
            Requery();
        }

        private bool TryDuration(out uint? duration)
        {
            duration = null;
            if (UsePageTransition) return true;
            if (!uint.TryParse(Duration, NumberStyles.None, CultureInfo.InvariantCulture, out uint value)) return false;
            duration = value;
            return true;
        }

        private bool CanApply() => _open && CanConfigure && TryDuration(out _) &&
            (ModeIndex == 2 ? _sections.Any(section => section.IsChecked) : TargetIndex >= 0);

        private void ChooseCover()
        {
            if (Window.GetWindow(_owner) is not { } window) return;
            var dialog = new OpenFileDialog { Title = "替换缩放封面", Filter = "图片（PNG、JPEG）|*.png;*.jpg;*.jpeg" };
            if (dialog.ShowDialog(window) == true) _ = ApplyAsync(path: dialog.FileName);
        }

        private async Task ApplyAsync(bool refresh = false, string? path = null)
        {
            if (!CanApply() || !_owner.TryCommitPendingInput() || _owner.Session is not { } session ||
                _owner.CurrentSlide is not { } slide || !TryDuration(out uint? duration) || !CanApply()) return;
            var snapshot = session.Snapshot;
            var objectId = _editing?.Id;
            bool summary = ModeIndex == 2, background = ShowBackground;
            var chosen = summary ? _sections.Where(section => section.IsChecked).Select(section => section.Id).ToImmutableArray() : [];
            var zoom = summary ? null : new SlideZoom(ModeIndex == 1 ? SlideZoomTargetKind.Section : SlideZoomTargetKind.Slide,
                Targets[TargetIndex].Id, ReturnToParent, duration, background);
            using var request = _requests.Begin();
            if (request is null) return;
            _busy = true;
            Status = "正在生成缩略图…";
            Requery();

            SetSlides? edit = null;
            string? error = null;
            try
            {
                var cover = path is null ? null : await RasterAsset.OpenAsync(path, request.Token).ConfigureAwait(false);
                edit = summary
                    ? await PowerPointSdk.PrepareSummaryZoomAsync(snapshot, slide.Id, chosen, null, duration, background, request.Token).ConfigureAwait(false)
                    : objectId is { } id
                        ? await PowerPointSdk.PrepareUpdateZoomAsync(snapshot, slide.Id, id, zoom!, refresh, cover, request.Token).ConfigureAwait(false)
                        : await PowerPointSdk.PrepareInsertZoomAsync(snapshot, slide.Id, zoom!, null, cover, request.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception failure) { error = failure.Message; }

            await UiState.PublishAsync(_owner.Dispatcher, request, () =>
            {
                _busy = false;
                Status = error ?? "";
                if (edit is not null && ReferenceEquals(_owner.Session, session) && _owner.CurrentSlide?.Id == slide.Id)
                {
                    try
                    {
                        var result = session.Execute(EditCommand.Create(snapshot, edit, "Desktop"));
                        if (result.Changed)
                        {
                            if (objectId is null)
                            {
                                int index = DocumentValidation.IndexOf(edit.Slides, item => item.Id == slide.Id);
                                _owner._picked = edit.Slides[index].Objects[^1].Id;
                                _owner.UpdateStage(refreshThumbnails: false);
                            }
                            Status = objectId is null ? "已插入缩放。" : "已保存缩放设置。";
                        }
                    }
                    catch (EditConflictException) { Status = "文稿已更改，请重新应用缩放设置。"; }
                    catch (Exception failure) { Status = failure.Message; }
                }
                Requery();
            }).ConfigureAwait(false);
        }

        internal void Requery()
        {
            Notify(nameof(CanConfigure));
            Toggle.Requery(); New.Requery(); Apply.Requery(); RefreshCover.Requery(); ReplaceCover.Requery();
        }
    }
}
