using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Mail;

public sealed partial class CalendarWorkspace
{
    private sealed class PlannerDay(DayOfWeek day, string text, Action change) : Bindable
    {
        private string _hours = text;
        internal DayOfWeek Day { get; } = day;
        public string Label => "周" + "日一二三四五六"[(int)Day];
        public string AccessibleName => Label + "工作时段，留空为休息";
        public string Hours { get => _hours; set { if (Set(ref _hours, value ?? "")) change(); } }
    }

    private sealed partial class PlannerState
    {
        private int _profileIndex, _policyIndex;
        private bool _profileDirty;
        private string _name = "", _address = "", _zone = "", _capacity = "";
        private bool NewProfile => _profileIndex == _snapshot.Calendars.Length;
        private CalendarDefinition? EditingProfile => NewProfile ? null : _snapshot.Calendars[_profileIndex];
        private bool ProfileDirty => _profileDirty;
        public string[] ProfileNames => [.. _snapshot.Calendars.Select(c => c.Name), "添加新日历…"];
        public string[] PolicyNames { get; } = ["人员", "会议室 · 自动接受", "会议室 · 需确认", "会议室 · 不开放"];
        public PlannerDay[] Periods { get; private set; } = [];
        public bool CanChooseProfile => !_profileDirty;
        public bool CanChangeType => EditingProfile?.Id != CalendarSdk.LocalCalendarId;
        public Visibility NewVisibility => UiState.Visible(NewProfile);
        public Visibility ImportVisibility => UiState.Visible(!NewProfile);
        public Visibility CapacityVisibility => UiState.Visible(PolicyIndex != 0);
        public Visibility UnsavedVisibility => UiState.Visible(_profileDirty);
        public string SaveProfileLabel => NewProfile ? "添加并保存" : "保存设置";
        public double ProfileWidth => Math.Clamp(_width - 56, 200, 758);
        public double ProfileEntryWidth => ProfileWidth < 505 ? ProfileWidth : Math.Floor((ProfileWidth - 16) / 2);

        public int ProfileIndex
        {
            get => _profileIndex;
            set
            {
                if (_loading || !_open || value < 0 || value > _snapshot.Calendars.Length || value == _profileIndex) return;
                if (_profileDirty) { Notify(nameof(ProfileIndex)); return; }
                LoadProfile(value);
            }
        }

        public int PolicyIndex
        {
            get => _policyIndex;
            set
            {
                if (_loading || value is < 0 or > 3 || !CanChangeType && value != 0 || !Set(ref _policyIndex, value)) return;
                if (value != 0 && _capacity.Length == 0) Capacity = "8";
                Notify(nameof(CapacityVisibility));
                MarkProfile();
            }
        }

        public string ProfileName { get => _name; set { if (!_loading && Set(ref _name, value ?? "")) MarkProfile(); } }
        public string ProfileAddress { get => _address; set { if (!_loading && Set(ref _address, value ?? "")) MarkProfile(); } }
        public string ProfileZone { get => _zone; set { if (!_loading && Set(ref _zone, value ?? "")) MarkProfile(); } }
        public string Capacity { get => _capacity; set { if (!_loading && Set(ref _capacity, value ?? "")) MarkProfile(); } }

        private void MarkProfile()
        {
            if (_loading || !_open) return;
            _profileDirty = true;
            Notify(nameof(CanChooseProfile)); Notify(nameof(UnsavedVisibility));
            Import.Requery(); AddProfile.Requery(); Reload.Requery();
        }

        private void LoadProfile(int index)
        {
            _loading = true;
            try
            {
                _profileIndex = Math.Clamp(index, 0, _snapshot.Calendars.Length);
                var calendar = EditingProfile;
                var profile = calendar?.Availability;
                _name = calendar?.Name ?? "";
                _address = profile?.Address ?? "";
                _zone = profile?.TimeZone ?? _owner.ViewerTimeZone;
                _policyIndex = (int)(profile?.Policy ?? CalendarBookingPolicy.Person);
                _capacity = profile is { Capacity: > 0 } ? profile.Capacity.ToString(Format) : "";
                _profileDirty = false;
                SetPeriods(profile?.Hours ?? CalendarWorkingPeriod.Weekdays());
                foreach (var field in new[] { nameof(ProfileNames), nameof(ProfileIndex), nameof(CanChooseProfile), nameof(CanChangeType),
                    nameof(NewVisibility), nameof(ImportVisibility), nameof(PolicyIndex), nameof(CapacityVisibility), nameof(Capacity),
                    nameof(ProfileName), nameof(ProfileAddress), nameof(ProfileZone), nameof(UnsavedVisibility), nameof(SaveProfileLabel) })
                    Notify(field);
                Import.Requery(); AddProfile.Requery(); Reload.Requery();
            }
            finally { _loading = false; }
        }

        private void SetPeriods(ImmutableArray<CalendarWorkingPeriod> hours)
        {
            static string Clock(int minute) => $"{minute / 60:00}:{minute % 60:00}";
            Periods = Enumerable.Range(1, 7).Select(i => (DayOfWeek)(i % 7)).Select(day =>
                new PlannerDay(day, string.Join(", ", hours.Where(h => h.Day == day).OrderBy(h => h.StartMinute)
                    .Select(h => Clock(h.StartMinute) + "-" + Clock(h.EndMinute))), MarkProfile)).ToArray();
            Notify(nameof(Periods));
            MarkProfile();
        }

        private static int Minute(string text, bool ending)
        {
            if (ending && text.Trim() == "24:00") return 1440;
            if (TimeOnly.TryParseExact(text.Trim(), ["HH:mm", "H:mm"], Format, DateTimeStyles.None, out var time))
                return time.Hour * 60 + time.Minute;
            throw new InvalidDataException("请输入有效的时分，例如 09:00。");
        }

        private ImmutableArray<CalendarWorkingPeriod> ReadPeriods()
        {
            var periods = ImmutableArray.CreateBuilder<CalendarWorkingPeriod>();
            foreach (var day in Periods)
            {
                if (string.IsNullOrWhiteSpace(day.Hours)) continue;
                foreach (var piece in day.Hours.Split([',', '，', '、'], StringSplitOptions.TrimEntries))
                {
                    var times = piece.Split(['-', '–', '—', '~', '至'], StringSplitOptions.TrimEntries);
                    if (times.Length != 2) throw new InvalidDataException($"{day.Label}的时段格式不正确，例如 09:00-12:00, 13:00-18:00。");
                    periods.Add(new(day.Day, Minute(times[0], false), Minute(times[1], true)));
                }
            }
            return periods.ToImmutable();
        }

        private Task SwitchProfileAsync(bool open)
        {
            if (_profileDirty) { _message = "请保存设置，或点「放弃修改」后再切换。"; return Task.CompletedTask; }
            _profile = open;
            if (open) LoadProfile(_profileIndex);
            _owner.FocusCalendar(open ? "ProfileAddress" : "MeetingTitle");
            return Task.CompletedTask;
        }

        private Task EditProfileAsync(int index)
        {
            _profile = true;
            LoadProfile(index);
            _owner.FocusCalendar(NewProfile ? "ProfileName" : "ProfileAddress");
            return Task.CompletedTask;
        }

        private async Task SaveProfileAsync()
        {
            int capacity = 0;
            if (_policyIndex != 0 && !int.TryParse(_capacity, NumberStyles.None, Format, out capacity))
                throw new InvalidDataException("请输入会议室座位数。");
            var profile = new CalendarAvailability(_address.Trim(), _zone.Trim(), ReadPeriods(), (CalendarBookingPolicy)_policyIndex, capacity);
            var selected = EditingProfile;
            var saved = selected is null
                ? await Session.CreateAvailabilityCalendarAsync(_name.Trim(), profile, _policyIndex == 0 ? "#5269A7" : "#AF662F", Token)
                : await Session.SetAvailabilityAsync(selected.Id, profile, _snapshot.Revision, Token);
            _snapshot = await Session.SnapshotAsync(Token);
            LoadChoices();
            LoadProfile(Array.FindIndex(_snapshot.Calendars.ToArray(), c => c.Id == saved.Id));
            InvalidateCandidates();
            _message = $"已保存「{saved.Name}」的本地排期设置。";
            _owner.FocusCalendar("ProfileList");
        }

        private async Task ImportAsync()
        {
            if (EditingProfile is not { } calendar || Window.GetWindow(_owner) is not { } window) return;
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = $"将日程导入「{calendar.Name}」", Filter = "iCalendar 日历|*.ics" };
            if (dialog.ShowDialog(window) != true) return;
            await using var input = new FileStream(dialog.FileName, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, true);
            var result = await Session.ImportIcsAsync(input, calendar.Id, calendar.Availability?.TimeZone ?? _owner.ViewerTimeZone, Token);
            await ReloadAsync();
            _message = $"「{calendar.Name}」已导入 {result.SeriesIds.Length} 项日程，忽略 {result.Ignored} 项。" + string.Join(" ", result.Notices);
        }
    }
}
