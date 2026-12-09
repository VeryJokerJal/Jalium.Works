using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CustomShowTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CustomShowSlide))]
    private void ToggleCustomShows()
    {
        if (_tools.CustomShows.IsOpen) _tools.CustomShows.Close();
        else if (TryCommitInput() && _document is { } deck)
        {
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
            _tools.CustomShows.Open(deck, _index);
        }
        _tools.NotifyInspectorMode();
    }

    private sealed record CustomShowSlide(int Number, string Title, bool Hidden, int Order = 0)
    {
        public string Caption => $"{Number} · {Title}";
        public Visibility HiddenVisibility => UiState.Visible(Hidden);
    }

    private sealed class CustomShowTools : Bindable
    {
        private readonly PowerPointEditor _owner;
        private PresentationDocument? _deck;
        private Dictionary<Guid, CustomShowSlide> _slides = new();
        private ImmutableArray<CustomShowSlide> _entries = [];
        private string[] _showNames = [], _slideNames = [];
        private bool _open, _refreshing;
        private int _showIndex = -1, _entryIndex = -1, _sourceIndex = -1;
        private string _name = "", _message = "";

        internal CustomShowTools(PowerPointEditor owner)
        {
            _owner = owner;
            Toggle = new(owner.ToggleCustomShows, () => owner.Session is not null);
            Dismiss = new(() => { Close(); owner._tools.NotifyInspectorMode(); });
            New = new(Create, () => IsEditable && _deck is not null);
            Rename = new(RenameShow, () => IsEditable && Current is { } show && Name.Trim() != show.Name);
            Delete = new(DeleteShow, () => IsEditable && Current is not null);
            AddSlide = new(Append, () => IsEditable && Current is not null && SourceIndex >= 0);
            RemoveSlide = new(Remove, () => IsEditable && Current is { SlideIds.Length: > 1 } && EntryIndex >= 0);
            MoveUp = new(() => Move(-1), () => IsEditable && EntryIndex > 0);
            MoveDown = new(() => Move(1), () => IsEditable && EntryIndex >= 0 && EntryIndex + 1 < Entries.Length);
            SetDefault = new(ChangeDefault, () => IsEditable && Current is not null);
            Play = new(() => Start(presenter: false), CanPlay);
            Present = new(() => Start(presenter: true), CanPlay);
        }

        internal bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(_open);
        public Visibility DetailVisibility => UiState.Visible(Current is not null);
        public Visibility EmptyVisibility => UiState.Visible(Current is null);
        public Visibility MessageVisibility => UiState.Visible(Message.Length != 0);
        public bool IsEditable => _owner.CanEdit;
        public bool IsReadOnly => !IsEditable;
        public string[] ShowNames => _showNames;
        public string[] SlideNames => _slideNames;
        public ImmutableArray<CustomShowSlide> Entries => _entries;
        public string DefaultLabel => Current?.Id == _deck?.DefaultCustomShowId ? "默认改为全部" : "设为默认";
        public WorksCommand Toggle { get; }
        public WorksCommand Dismiss { get; }
        public WorksCommand New { get; }
        public WorksCommand Rename { get; }
        public WorksCommand Delete { get; }
        public WorksCommand AddSlide { get; }
        public WorksCommand RemoveSlide { get; }
        public WorksCommand MoveUp { get; }
        public WorksCommand MoveDown { get; }
        public WorksCommand SetDefault { get; }
        public WorksCommand Play { get; }
        public WorksCommand Present { get; }

        private PresentationCustomShow? Current => _deck is { } deck && (uint)_showIndex < (uint)deck.CustomShows.Length
            ? deck.CustomShows[_showIndex] : null;

        public int ShowIndex
        {
            get => _showIndex;
            set
            {
                if (_refreshing || value < -1 || value >= _showNames.Length || !Set(ref _showIndex, value)) return;
                Message = "";
                UpdateEntries(-1);
            }
        }
        public int EntryIndex
        {
            get => _entryIndex;
            set { if (!_refreshing && value >= -1 && value < _entries.Length && Set(ref _entryIndex, value)) Requery(); }
        }
        public int SourceIndex
        {
            get => _sourceIndex;
            set { if (!_refreshing && value >= -1 && value < _slideNames.Length && Set(ref _sourceIndex, value)) Requery(); }
        }
        public string Name
        {
            get => _name;
            set { if (Set(ref _name, value)) Rename.Requery(); }
        }
        public string Message
        {
            get => _message;
            private set { if (Set(ref _message, value)) Notify(nameof(MessageVisibility)); }
        }

        internal void Open(PresentationDocument deck, int activeSlide)
        {
            if (!Set(ref _open, true, nameof(IsOpen))) return;
            _deck = null;
            Refresh(deck);
            SourceIndex = activeSlide;
            Notify(nameof(Visibility));
        }

        internal void Close()
        {
            if (!Set(ref _open, false, nameof(IsOpen))) return;
            _deck = null;
            Message = "";
            Notify(nameof(Visibility));
        }

        internal void Refresh(PresentationDocument deck)
        {
            if (!_open || ReferenceEquals(deck, _deck)) return;
            var previous = _deck;
            Guid? selected = Current?.Id ?? deck.DefaultCustomShowId;
            int previousIndex = _showIndex;
            Guid? selectedSlide = previous is not null && (uint)_sourceIndex < (uint)previous.Slides.Length
                ? previous.Slides[_sourceIndex].Id : null;
            var oldShow = Current;
            string draft = Name;
            _deck = deck;
            _refreshing = true;
            try
            {
                if (previous?.Slides != deck.Slides)
                {
                    _slides = deck.Slides.Select((slide, index) => (slide.Id, Row: new CustomShowSlide(index + 1, slide.Label, slide.Hidden)))
                        .ToDictionary(item => item.Id, item => item.Row);
                    _slideNames = deck.Slides.Select(slide => _slides[slide.Id].Caption + (slide.Hidden ? "（隐藏）" : "")).ToArray();
                    int source = DocumentValidation.FindIndex(deck.Slides, slide => slide.Id == selectedSlide);
                    _sourceIndex = source >= 0 ? source : Math.Clamp(_owner._index, 0, deck.Slides.Length - 1);
                    Notify(nameof(SlideNames));
                    Notify(nameof(SourceIndex));
                }
                if (previous is null || previous.CustomShows != deck.CustomShows || previous.DefaultCustomShowId != deck.DefaultCustomShowId)
                {
                    _showNames = deck.CustomShows.Select(show => show.Name + (show.Id == deck.DefaultCustomShowId ? " · 默认" : "")).ToArray();
                    Notify(nameof(ShowNames));
                }
                _showIndex = IndexOf(deck.CustomShows, selected);
                if (_showIndex < 0 && !deck.CustomShows.IsEmpty) _showIndex = Math.Clamp(previousIndex, 0, deck.CustomShows.Length - 1);
                Notify(nameof(ShowIndex));
                UpdateEntries(_entryIndex);
                if (Current is { } current && oldShow is { } prior && current.Id == prior.Id && current.Name == prior.Name)
                    Name = draft;
            }
            finally { _refreshing = false; }
        }

        internal void Requery()
        {
            Notify(nameof(IsEditable)); Notify(nameof(IsReadOnly));
            foreach (var command in new[] { Toggle, New, Rename, Delete, AddSlide, RemoveSlide, MoveUp, MoveDown, SetDefault, Play, Present })
                command.Requery();
        }

        private void UpdateEntries(int selected)
        {
            var show = Current;
            _entries = show is null ? [] : [.. show.SlideIds.Select((id, index) => _slides[id] with { Order = index })];
            _entryIndex = _entries.IsEmpty ? -1 : Math.Clamp(selected, -1, _entries.Length - 1);
            Name = show?.Name ?? "";
            Notify(nameof(Entries)); Notify(nameof(EntryIndex));
            Notify(nameof(DetailVisibility)); Notify(nameof(EmptyVisibility)); Notify(nameof(DefaultLabel));
            Requery();
        }

        private void Create()
        {
            if (_deck is not { } deck || (uint)SourceIndex >= (uint)deck.Slides.Length) return;
            var names = deck.CustomShows.Select(show => show.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int suffix = 1;
            string name = "放映路线 1";
            while (names.Contains(name)) name = $"放映路线 {++suffix}";
            var show = new PresentationCustomShow(Guid.NewGuid(), name, [deck.Slides[SourceIndex].Id]);
            if (Apply(deck.CustomShows.Add(show), deck.DefaultCustomShowId) && _deck is { } current)
            {
                ShowIndex = IndexOf(current.CustomShows, show.Id);
                EntryIndex = 0;
            }
        }

        private void RenameShow()
        {
            if (Current is not { } show) return;
            string name = Name.Trim();
            if (!PresentationCustomShows.ValidName(name)) { Message = "请输入有效的路线名称。"; return; }
            Replace(show with { Name = name }, EntryIndex);
        }

        private void DeleteShow()
        {
            if (_deck is not { } deck || Current is not { } show) return;
            Apply(deck.CustomShows.RemoveAt(_showIndex), deck.DefaultCustomShowId == show.Id ? null : deck.DefaultCustomShowId);
        }

        private void Append()
        {
            if (_deck is { } deck && Current is { } show && (uint)SourceIndex < (uint)deck.Slides.Length)
                Replace(show with { SlideIds = show.SlideIds.Add(deck.Slides[SourceIndex].Id) }, show.SlideIds.Length);
        }

        private void Remove()
        {
            if (Current is { SlideIds.Length: > 1 } show && (uint)EntryIndex < (uint)show.SlideIds.Length)
                Replace(show with { SlideIds = show.SlideIds.RemoveAt(EntryIndex) }, Math.Min(EntryIndex, show.SlideIds.Length - 2));
        }

        private void Move(int delta)
        {
            if (Current is not { } show || (uint)EntryIndex >= (uint)show.SlideIds.Length ||
                (uint)(EntryIndex + delta) >= (uint)show.SlideIds.Length) return;
            int destination = EntryIndex + delta;
            Replace(show with { SlideIds = show.SlideIds.RemoveAt(EntryIndex).Insert(destination, show.SlideIds[EntryIndex]) }, destination);
        }

        private void ChangeDefault()
        {
            if (_deck is { } deck && Current is { } show)
                Apply(deck.CustomShows, deck.DefaultCustomShowId == show.Id ? null : show.Id);
        }

        private bool CanPlay() => Current is not null && Entries.Any(entry => !entry.Hidden);

        private void Start(bool presenter)
        {
            if (Current is { } show) _owner.StartCustomSlideShow(show.Id, presenter);
        }

        private void Replace(PresentationCustomShow show, int entry)
        {
            if (_deck is { } deck && Apply(deck.CustomShows.SetItem(_showIndex, show), deck.DefaultCustomShowId))
                EntryIndex = entry;
        }

        private bool Apply(ImmutableArray<PresentationCustomShow> shows, Guid? defaultId)
        {
            if (_deck is not { } deck || _owner.Session is not { IsReadOnly: false } session) return false;
            var snapshot = session.Snapshot;
            if (!ReferenceEquals(snapshot.Document, deck))
            {
                if (snapshot.Document is PresentationDocument current) Refresh(current);
                Message = "文稿已有变更，请重新选择路线。";
                return false;
            }
            try
            {
                session.Execute(EditCommand.Create(snapshot, new SetPresentationCustomShows(shows, defaultId), "Desktop"));
                if (session.Snapshot.Document is PresentationDocument updated) Refresh(updated);
                Message = "";
                return true;
            }
            catch (Exception error) when (error is InvalidDataException or EditConflictException)
            {
                Message = error.Message;
                return false;
            }
        }

        private static int IndexOf(ImmutableArray<PresentationCustomShow> shows, Guid? selected) =>
            DocumentValidation.FindIndex(shows, show => show.Id == selected);
    }
}
