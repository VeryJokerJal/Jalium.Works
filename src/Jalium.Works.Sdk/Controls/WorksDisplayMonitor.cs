using Jalium.UI;
using Jalium.UI.Interop;
using Jalium.UI.Threading;

namespace Jalium.Works.Sdk.UI;

/// <summary>
/// Watches one Jalium window on its dispatcher. The framework owns native devices, drawing threads and
/// retained layers. An embedding application can checkpoint its own edit sessions from Changed.
/// </summary>
public sealed class WorksDisplayMonitor : IDisposable
{
    private readonly Window window;
    private readonly WorksDisplayRecovery recovery = new();
    private readonly DispatcherTimer sample = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private WeakReference<RenderTarget>? previous;
    private long generation;
    private long? reportedLoss;
    private long? movedAt;
    private bool active, disposed;

    public WorksDisplayBackend Backend => recovery.Backend;
    public double Scale => recovery.Scale;
    public event Action<WorksDisplayIncident>? Changed;

    public WorksDisplayMonitor(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        this.window = window;
        window.Shown += Shown;
        window.Closed += Closed;
        window.DpiChanged += DpiChanged;
        window.LocationChanged += Moved;
        window.StateChanged += StateChanged;
        sample.Tick += Tick;
        RenderContext.DeviceLost += DeviceLost;
        if (window.IsVisible && window.Handle != 0) Start();
    }

    private void Shown(object? sender, EventArgs args) => Start();
    private void Closed(object? sender, EventArgs args) => Dispose();
    private void Moved(object? sender, EventArgs args) => movedAt = Environment.TickCount64;
    private void Tick(object? sender, EventArgs args) => Observe();

    private void StateChanged(object? sender, EventArgs args)
    {
        if (!active || disposed) return;
        if (window.WindowState == WindowState.Minimized)
        {
            sample.Stop();
            recovery.Suspend();
        }
        else
        {
            sample.Start();
            Observe();
        }
    }

    private void Start()
    {
        if (active || disposed) return;
        active = true;
        StateChanged(null, EventArgs.Empty);
    }

    private void DpiChanged(object? sender, DpiChangedEventArgs args)
    {
        movedAt = null;
        Observe();
    }

    private void DeviceLost(object? sender, DeviceLostEventArgs args)
    {
        // This notification is process-wide. Attribute it only if this window's own target also changed.
        if (args.PreviousContext is not { } context || window.Dispatcher.HasShutdownStarted) return;
        var backend = Map(context.Backend);
        long stamp = Environment.TickCount64;
        _ = window.Dispatcher.BeginInvoke(() =>
        {
            if (disposed || !active || backend != Backend) return;
            reportedLoss = stamp;
            Observe();
        });
    }

    /// <summary>Ask for a fresh layout and paint without reopening a document or committing text input.</summary>
    public void Refresh() => Observe(refresh: true);

    private void Observe(bool refresh = false)
    {
        if (disposed || !active || window.WindowState == WindowState.Minimized ||
            !window.IsVisible || window.Handle == 0)
        {
            recovery.Suspend();
            return;
        }
        var target = window.RenderTarget;
        bool valid = target is { IsValid: true };
        long now = Environment.TickCount64;
        if (valid && (previous is null || !previous.TryGetTarget(out var old) || !ReferenceEquals(old, target)))
        {
            previous = new(target!);
            generation++;
        }
        var backend = valid ? Map(target!.Backend) : WorksDisplayBackend.Unavailable;
        bool deviceLost = reportedLoss is long at && now - at is >= 0 and <= 3000;
        var incident = recovery.Observe(valid ? generation : 0, backend, window.DpiScale,
            now, DateTimeOffset.UtcNow, deviceLost, refresh);

        // A move to a same-scale monitor need not produce DpiChanged. Repaint once after motion settles.
        bool settled = movedAt is long whenMoved && now - whenMoved >= 180;
        if (settled) movedAt = null;
        if (recovery.RetryRequested || valid && (settled || incident is { Change: not WorksDisplayChange.Started }))
        {
            if (valid && incident is not null) window.InvalidateMeasure();
            window.RequestFullInvalidation();
            window.InvalidateWindow();
        }
        if (incident is null) return;
        if (incident.DeviceLossReported) reportedLoss = null;
        Changed?.Invoke(incident);
    }

    private static WorksDisplayBackend Map(RenderBackend kind) => kind switch
    {
        RenderBackend.D3D12 => WorksDisplayBackend.Direct3D12,
        RenderBackend.Vulkan => WorksDisplayBackend.Vulkan,
        RenderBackend.Metal => WorksDisplayBackend.Metal,
        RenderBackend.Software => WorksDisplayBackend.Software,
        _ => WorksDisplayBackend.Other
    };

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        sample.Stop();
        sample.Tick -= Tick;
        RenderContext.DeviceLost -= DeviceLost;
        window.Shown -= Shown;
        window.Closed -= Closed;
        window.DpiChanged -= DpiChanged;
        window.LocationChanged -= Moved;
        window.StateChanged -= StateChanged;
        previous = null;
        Changed = null;
    }
}
