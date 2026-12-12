namespace Jalium.Works.Sdk;

/// <summary>Backend of a window's drawing target. The driver may itself run on a CPU.</summary>
public enum WorksDisplayBackend { Unavailable, Direct3D12, Vulkan, Metal, Software, Other }

public enum WorksDisplayChange
{
    Started, TargetRecreated, DeviceRecovered, SoftwareFallback, BackendChanged,
    Unavailable, Restored, ScaleChanged, ManualRefresh
}

/// <summary>Contains no window title, document name, native handle, driver string or document data.</summary>
public sealed record WorksDisplayIncident(DateTimeOffset Time, WorksDisplayChange Change, WorksDisplayBackend Before,
    WorksDisplayBackend After, double OldScale, double Scale, bool DeviceLossReported = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool NeedsCheckpoint => Change is WorksDisplayChange.TargetRecreated or WorksDisplayChange.DeviceRecovered
        or WorksDisplayChange.SoftwareFallback or WorksDisplayChange.BackendChanged or WorksDisplayChange.Unavailable;

    internal bool IsValid => Enum.IsDefined(Change) && Enum.IsDefined(Before) && Enum.IsDefined(After)
        && OldScale is > 0 and <= 32 && Scale is > 0 and <= 32;
}

/// <summary>Per-window state. Generation numbers are assigned to drawing targets, never to edit sessions.</summary>
internal sealed class WorksDisplayRecovery
{
    private long? missingSince;
    private long lastTarget;
    private WorksDisplayBackend lastBackend;
    private double lastScale = 1;
    private bool unavailable;
    private int retry;

    internal WorksDisplayBackend Backend => unavailable ? WorksDisplayBackend.Unavailable : lastBackend;
    internal double Scale => lastScale;
    internal bool RetryRequested { get; private set; }

    internal void Suspend()
    {
        missingSince = null;
        retry = 0;
        RetryRequested = false;
    }

    internal WorksDisplayIncident? Observe(long target, WorksDisplayBackend backend, double scale, long now,
        DateTimeOffset time, bool deviceLoss = false, bool refresh = false)
    {
        RetryRequested = false;
        if (target <= 0 || backend == WorksDisplayBackend.Unavailable)
        {
            // A user may explicitly request one more paint after automatic retries stop.
            // Do not restart the outage clock or emit a second outage notification.
            RetryRequested = refresh;
            if (unavailable) return null;
            long duration = now - (missingSince ??= now);
            // The UI framework owns the swap chain. Nudge it twice, never spin or dispose it from the host.
            if (duration >= 2500)
            {
                unavailable = true;
                return new(time, WorksDisplayChange.Unavailable, lastBackend, WorksDisplayBackend.Unavailable,
                    lastScale, lastScale, deviceLoss);
            }
            if (retry == 0 || (retry == 1 && duration >= 1000))
            {
                retry++;
                RetryRequested = true;
            }
            return null;
        }

        Suspend();
        if (!(scale is > 0 and <= 32)) scale = lastScale;
        bool replaced = lastTarget != 0 && lastTarget != target;
        WorksDisplayChange? change =
            lastBackend is not (WorksDisplayBackend.Unavailable or WorksDisplayBackend.Software)
                && backend == WorksDisplayBackend.Software ? WorksDisplayChange.SoftwareFallback :
            unavailable ? WorksDisplayChange.Restored :
            lastTarget == 0 ? WorksDisplayChange.Started :
            backend != lastBackend ? WorksDisplayChange.BackendChanged :
            replaced && deviceLoss ? WorksDisplayChange.DeviceRecovered :
            replaced ? WorksDisplayChange.TargetRecreated :
            Math.Abs(scale - lastScale) > 0.001 ? WorksDisplayChange.ScaleChanged :
            refresh ? WorksDisplayChange.ManualRefresh : null;
        if (change is null) return null;
        var incident = new WorksDisplayIncident(time, change.Value, lastBackend, backend, lastScale, scale,
            deviceLoss && (replaced || unavailable));
        (lastTarget, lastBackend, lastScale, unavailable) = (target, backend, scale, false);
        return incident;
    }
}
