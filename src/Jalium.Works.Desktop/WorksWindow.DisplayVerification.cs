#if WORKS_VERIFY_DISPLAY_RECOVERY
using System.Diagnostics;
using System.Runtime.InteropServices;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Interop;
using Jalium.Works.Engine;
using Jalium.Works.Word;

namespace Jalium.Works.Desktop;

public partial class WorksWindow
{
    private int _pendingResets, _injectedResets;
    private RenderTarget? _lastInjectedTarget;

    [LibraryImport("jalium.native.core", EntryPoint = "jalium_render_target_debug_remove_device")]
    private static partial int RemoveTestDevice(nint target);

    protected override void OnRender(RenderTarget target)
    {
        base.OnRender(target);
        if (Volatile.Read(ref _pendingResets) <= 0 || target.Backend == RenderBackend.Software ||
            ReferenceEquals(_lastInjectedTarget, target)) return;
        _lastInjectedTarget = target;
        Interlocked.Decrement(ref _pendingResets);
        if (RemoveTestDevice(target.Handle) == 1) Interlocked.Increment(ref _injectedResets);
    }

    private async Task VerifyDisplayRecoveryAsync()
    {
        int exitCode = 1;
        try
        {
            string profile = Environment.GetEnvironmentVariable("JALIUM_WORKS_DATA")
                ?? throw new InvalidOperationException("Display verification needs a private profile.");
            bool software = Environment.GetEnvironmentVariable("JALIUM_WORKS_VERIFY_DISPLAY") == "software";
            await WaitFor(() => RenderTarget is { IsValid: true }, "initial render target");
            Console.WriteLine($"DISPLAY_START {CurrentRenderBackend} scale={DpiScale:0.00}");
            if (software != (CurrentRenderBackend == RenderBackend.Software))
                throw new InvalidOperationException("Unexpected initial rendering backend.");

            _model.NewTextCommand.Execute(null);
            await WaitFor(() => _model.ActiveTab?.Editor is WordEditor w && Body(w) is not null, "new text editor");
            var tab = _model.ActiveTab!;
            var editor = (WordEditor)tab.Editor;
            var body = Body(editor)!;
            body.Focus();
            const string line = "发布计划 · Draft 731";
            body.Selection.Text = line;
            if (!editor.TryCommitPendingInput()) throw new InvalidOperationException("Could not commit the test edit.");
            await WaitFor(() => Contains(line) && tab.Session.IsDirty, "committed text");
            body.Selection.Select(body.Document.ContentStart, body.Document.ContentEnd);
            await Task.Delay(340);
            long revision = tab.Session.Snapshot.Revision;
            CheckDocument();

            if (!software)
            {
                await Reset(1);
                CheckDocument();
                if (CurrentRenderBackend == RenderBackend.Software)
                    throw new InvalidOperationException("First incident unexpectedly forced software rendering.");
                if (OperatingSystem.IsLinux())
                {
                    await Reset(2);
                    CheckDocument();
                    if (CurrentRenderBackend != RenderBackend.Software)
                        throw new InvalidOperationException("Two consecutive device losses did not select software rendering.");
                }
            }

            body.Selection.Text = "校验通过";
            if (!editor.TryCommitPendingInput()) throw new InvalidOperationException("Could not edit the recovered document.");
            await WaitFor(() => Contains("校验通过"), "post-reset typing");
            if (!tab.Session.Undo() || !Contains(line) || !tab.Session.Redo() || !Contains("校验通过"))
                throw new InvalidOperationException("Undo or redo lost a revision after a display incident.");
            string output = Path.Combine(profile, "verified.docx");
            await DocumentStore.SaveFileAsync(tab.Session, output);
            await using var reopened = await WordSdk.OpenAsync(output);
            if (WordSdk.GetDocument(reopened).Paragraphs[0].Text != "校验通过")
                throw new InvalidOperationException("The post-reset DOCX did not reopen with the edit.");
            Console.WriteLine(software ? "WORKS_DISPLAY_SOFTWARE_OK" : "WORKS_DISPLAY_RECOVERY_OK");
            exitCode = 0;

            bool Contains(string text) => tab.Session.Snapshot.Document is TextDocument t && t.Paragraphs[0].Text == text;

            void CheckDocument()
            {
                if (!ReferenceEquals(_model.ActiveTab, tab) || !ReferenceEquals(Body(editor), body) ||
                    tab.Session.Snapshot.Revision != revision || !Contains(line) || !tab.Session.IsDirty ||
                    body.Selection.Text.Trim() != line || body.Document.GetText().Trim() != line)
                    throw new InvalidOperationException("The editor, selection or document changed during display recovery.");
            }

            async Task Reset(int count)
            {
                var first = RenderTarget!;
                int initial = Volatile.Read(ref _injectedResets);
                int generation = RenderContext.Current?.Generation ?? 0;
                Volatile.Write(ref _pendingResets, count);
                await WaitFor(() =>
                {
                    RequestFullInvalidation();
                    InvalidateWindow();
                    return Volatile.Read(ref _injectedResets) == initial + count && RenderTarget is { IsValid: true } current &&
                        !ReferenceEquals(current, first) && !ReferenceEquals(current, _lastInjectedTarget);
                }, "device replacement");
                await Task.Delay(1000);
                int next = RenderContext.Current?.Generation ?? 0;
                Console.WriteLine($"DISPLAY_RESET count={count} backend={first.Backend}->{CurrentRenderBackend} generation={generation}->{next}");
                if (next <= generation || first.IsValid) throw new InvalidOperationException("Old target or generation still live.");
            }
        }
        catch (Exception error) { Console.Error.WriteLine($"Display verification failed: {error}"); }
        Application.Current!.Shutdown(exitCode);

        static RichTextBox? Body(WordEditor word) => word.Template?.FindName("PART_Text", word) as RichTextBox;
        async Task WaitFor(Func<bool> condition, string stage)
        {
            var clock = Stopwatch.StartNew();
            while (!condition())
            {
                if (clock.Elapsed > TimeSpan.FromSeconds(15))
                    throw new TimeoutException($"{stage} backend={CurrentRenderBackend} injected={_injectedResets} pending={_pendingResets}");
                await Task.Delay(70);
            }
        }
    }
}
#endif
