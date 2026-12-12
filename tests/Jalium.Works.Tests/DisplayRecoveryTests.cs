using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class DisplayRecoveryTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private const WorksDisplayBackend Vk = WorksDisplayBackend.Vulkan;
    private const WorksDisplayBackend Sw = WorksDisplayBackend.Software;
    private const WorksDisplayBackend None = WorksDisplayBackend.Unavailable;

    [Fact]
    public void Replacement_is_reported_once_and_a_global_loss_is_not_attributed_to_other_windows()
    {
        WorksDisplayRecovery a = new(), b = new();
        Assert.Equal(WorksDisplayChange.Started, a.Observe(1, Vk, 1, 0, Now)!.Change);
        Assert.Equal(WorksDisplayChange.Started, b.Observe(1, Vk, 1, 0, Now)!.Change);
        var reset = Assert.IsType<WorksDisplayIncident>(a.Observe(2, Vk, 1, 100, Now, deviceLoss: true));
        Assert.Equal(WorksDisplayChange.DeviceRecovered, reset.Change);
        Assert.True(reset.DeviceLossReported);
        Assert.True(reset.NeedsCheckpoint);
        Assert.Null(a.Observe(2, Vk, 1, 200, Now, deviceLoss: true));
        Assert.Null(b.Observe(1, Vk, 1, 100, Now, deviceLoss: true));
        var fallback = a.Observe(4, Sw, 1, 500, Now)!;
        Assert.Equal(WorksDisplayChange.SoftwareFallback, fallback.Change);
        Assert.True(fallback.NeedsCheckpoint);
        Assert.Equal((Vk, Sw), (fallback.Before, fallback.After));
        Assert.Equal(Vk, b.Backend);
        Assert.False(fallback.DeviceLossReported);
        Assert.Equal(WorksDisplayChange.TargetRecreated, b.Observe(2, Vk, 1, 500, Now)!.Change);
        Assert.Equal(WorksDisplayChange.BackendChanged, a.Observe(5, Vk, 1, 1200, Now)!.Change);
    }

    [Fact]
    public void Scale_changes_and_explicit_paints_do_not_create_document_checkpoints()
    {
        WorksDisplayRecovery monitor = new();
        monitor.Observe(1, Vk, 1, 0, Now);
        var change = monitor.Observe(1, Vk, 2, 5, Now)!;
        Assert.Equal(WorksDisplayChange.ScaleChanged, change.Change);
        Assert.Equal((1d, 2d), (change.OldScale, change.Scale));
        Assert.False(change.NeedsCheckpoint);
        Assert.Null(monitor.Observe(1, Vk, double.NaN, 15, Now));
        Assert.Null(monitor.Observe(1, Vk, 2.00001, 16, Now));
        Assert.Equal(2, monitor.Scale);
        var manual = monitor.Observe(1, Vk, 2, 18, Now, refresh: true)!;
        Assert.Equal(WorksDisplayChange.ManualRefresh, manual.Change);
        Assert.False(manual.NeedsCheckpoint);
        Assert.Equal(1, monitor.Observe(1, Vk, 1, 20, Now)!.Scale);
    }

    [Fact]
    public void Transient_resize_and_minimize_do_not_arm_fallback_and_prolonged_failure_has_two_retries()
    {
        WorksDisplayRecovery state = new();
        state.Observe(9, Vk, 1, 0, Now);
        Assert.Null(state.Observe(0, None, 1, 200, Now));
        Assert.True(state.RetryRequested);
        Assert.Null(state.Observe(9, Vk, 1, 250, Now));
        Assert.False(state.RetryRequested);
        Assert.Null(state.Observe(0, None, 1, 500, Now));
        state.Suspend();
        int retries = 0;
        var events = new List<WorksDisplayIncident>();
        for (long at = 60_000; at < 90_000; at += 250)
        {
            if (state.Observe(0, None, 1, at, Now) is { } e) events.Add(e);
            if (state.RetryRequested) retries++;
        }
        Assert.Equal(2, retries);
        Assert.Equal(WorksDisplayChange.Unavailable, Assert.Single(events).Change);
        Assert.Equal(None, state.Backend);
        Assert.Null(state.Observe(0, None, 1, 89_800, Now, refresh: true));
        Assert.True(state.RetryRequested);
        Assert.Null(state.Observe(0, None, 1, 89_900, Now));
        Assert.False(state.RetryRequested);
        Assert.Equal(WorksDisplayChange.Restored, state.Observe(10, Vk, 1, 90_000, Now)!.Change);
        Assert.Equal(Vk, state.Backend);
    }

    [Fact]
    public void One_shot_software_recovery_respects_explicit_configuration_and_requires_a_valid_software_start()
    {
        WorksDisplayProfile defaults = new();
        var outage = new WorksDisplayIncident(Now, WorksDisplayChange.Unavailable, Vk, None, 1, 1);
        var profile = defaults.Record(outage, DisplayLaunch.Automatic);
        Assert.Equal(DisplayLaunch.SoftwareOnce, profile.ChooseLaunch("auto"));
        Assert.Equal(DisplayLaunch.Environment, profile.ChooseLaunch("vulkan"));
        var started = new WorksDisplayIncident(Now, WorksDisplayChange.Started, None, Sw, 1, 1);
        Assert.Same(profile, profile.Record(started, DisplayLaunch.Environment));
        Assert.Same(profile, profile.Record(started with { After = Vk }, DisplayLaunch.SoftwareOnce));
        var consumed = profile.Record(started, DisplayLaunch.SoftwareOnce);
        Assert.Equal(DisplayLaunch.Automatic, consumed.ChooseLaunch(null));
        var late = profile.Record(outage, DisplayLaunch.SoftwareOnce);
        Assert.True(late.SoftwareOnce);
        late = late.Record(started with { Change = WorksDisplayChange.Restored }, DisplayLaunch.SoftwareOnce);
        Assert.False(late.SoftwareOnce);
        Assert.Equal(WorksDisplayChange.Restored, late.History[0].Change);
        Assert.False(defaults.Record(outage with { Before = Sw }, DisplayLaunch.Automatic).SoftwareOnce);
        Assert.False(defaults.Record(outage, DisplayLaunch.Environment).SoftwareOnce);
        var manual = profile.WithSoftware(true);
        Assert.Equal(DisplayLaunch.PreferSoftware, manual.ChooseLaunch("default"));
        Assert.False(manual.SoftwareOnce);
        Assert.Equal(DisplayLaunch.Automatic, manual.WithSoftware(false).ChooseLaunch(null));
        Assert.Equal(DisplayLaunch.Automatic, profile.WithSoftware(false).ChooseLaunch(" "));
    }

    [Fact]
    public async Task Display_preferences_are_bounded_atomic_and_readable_without_document_metadata()
    {
        string path = Path.Combine(Path.GetTempPath(), $"works-display-{Guid.NewGuid():N}.json");
        try
        {
            var profile = WorksDisplayProfile.Read(path).WithSoftware(true);
            for (int i = 0; i < 100; i++)
                profile = profile.Record(new(Now.AddSeconds(i), WorksDisplayChange.DeviceRecovered, Vk, Vk, 1, 2, true),
                    DisplayLaunch.Automatic);
            await profile.WriteAsync(path);
            var saved = WorksDisplayProfile.Read(path);
            Assert.True(saved.PreferSoftware);
            Assert.Equal(12, saved.History.Length);
            Assert.Equal(Now.AddSeconds(99), saved.History[0].Time);
            Assert.Equal(Now.AddSeconds(88), saved.History[^1].Time);
            Assert.True(saved.History[^1].DeviceLossReported);
            Assert.InRange(new FileInfo(path).Length, 1L, WorksDisplayProfile.MaxBytes);
            Assert.DoesNotContain("document", await File.ReadAllTextAsync(path), StringComparison.OrdinalIgnoreCase);
            await (saved with { History = [] }).WriteAsync(path);
            Assert.Empty(WorksDisplayProfile.Read(path).History);
            Assert.True(WorksDisplayProfile.Read(path).PreferSoftware);
            await File.WriteAllTextAsync(path, """{"preferSoftware":true,"history":[null,{"scale":1}]}""");
            Assert.Empty(WorksDisplayProfile.Read(path).History);
            await File.WriteAllTextAsync(path, "{");
            Assert.Equal(DisplayLaunch.Automatic, WorksDisplayProfile.Read(path).ChooseLaunch(null));
            await File.WriteAllTextAsync(path, """{"preferSoftware":true}""" + new string(' ', WorksDisplayProfile.MaxBytes));
            Assert.False(WorksDisplayProfile.Read(path).PreferSoftware);
        }
        finally { File.Delete(path); }
    }
}
