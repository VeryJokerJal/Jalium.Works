using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed partial class SharedReviewWorkspace
{
    private bool _mentionPicker;
    public MentionChoice[] MentionChoices { get; private set; } = [];
    public WorksCommand ToggleMentions { get; }
    public Visibility MentionActionVisibility => UiState.Visible(_page.CanMention);
    public Visibility MentionPickerVisibility => UiState.Visible(_page.CanMention && _mentionPicker);
    public Visibility EmptyMentionsVisibility => UiState.Visible(MentionChoices.Length == 0);
    public string MentionLabel => SelectedMentionCount == 0 ? "提及" : $"提及（{SelectedMentionCount}）";

    private int SelectedMentionCount => MentionChoices.Count(choice => choice.Selected);
    private ImmutableArray<Guid> SelectedMentions()
    {
        var subjects = MentionChoices.Where(choice => choice.Selected).Select(choice => choice.SubjectId).ToImmutableArray();
        return subjects.IsEmpty ? default : subjects;
    }

    private async Task ToggleMentionsAsync(CancellationToken token)
    {
        if (_mentionPicker)
        {
            _mentionPicker = false;
            Notify(nameof(MentionPickerVisibility));
            return;
        }

        await RefreshMentionChoicesAsync(token);
        if (_disposed) return;
        _mentionPicker = true;
        Notify(nameof(MentionPickerVisibility));
    }

    private async Task RefreshMentionChoicesAsync(CancellationToken token)
    {
        var available = await UseSessionAsync((session, ct) => session.ListReviewRecipientsAsync(ct), token);
        if (_disposed) return;
        var selected = SelectedMentions();
        MentionChoices = [.. available.Recipients.Select(person => new MentionChoice(person, selected.AsSpan().Contains(person.SubjectId), OnMentionsChanged))];
        Notify(nameof(MentionChoices));
        Notify(nameof(EmptyMentionsVisibility));
        OnMentionsChanged();
    }

    private void OnMentionsChanged()
    {
        Notify(nameof(MentionLabel));
        bool hasSpace = SelectedMentionCount < RemoteReviewPost.MaximumMentionedSubjects;
        foreach (var choice in MentionChoices)
            choice.Enabled = !_busy && _pending is null && (choice.Selected || hasSpace);
    }

    private void ClearMentions()
    {
        _mentionPicker = false;
        MentionChoices = [];
        Notify(nameof(MentionChoices));
        Notify(nameof(EmptyMentionsVisibility));
        Notify(nameof(MentionPickerVisibility));
        Notify(nameof(MentionLabel));
    }

    internal sealed class MentionChoice(RemoteReviewRecipient recipient, bool selected, Action changed) : Bindable
    {
        private bool _selected = selected, _enabled = true;
        internal Guid SubjectId => recipient.SubjectId;
        public string Name => recipient.Name;
        public bool Selected { get => _selected; set { if (Set(ref _selected, value)) changed(); } }
        public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    }
}
