using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Threading;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Pdf;

internal sealed class PrintPreviewWindow : Window
{
    private readonly PreviewActions _actions;
    internal void SetOutputDetails(string? details) => _actions.OutputDetails = details;
    internal void SetOutputAvailable(bool available) => _actions.SetOutputAvailable(available);
    internal void SetLayoutPlanning(bool pending) => _actions.SetLayoutPlanning(pending);

    internal static PrintPreviewWindow ForSourcePdf(Window owner, string title, DocumentSnapshot source,
        Action<string> notify, Func<Window, int, PdfReadAccess?, CancellationToken, Task> savePng)
    {
        var reader = new PdfReader
        {
            IsPageOrganizationEnabled = false,
            IsPrintPreview = true,
            Report = notify,
            PreviewSourceRevision = source.Revision,
            Session = DocumentSession.FromDocument(source.Document)
        };
        return new(owner, title, reader, () => reader.CurrentPageNumber, (_, _, token) => reader.PrintAsync(title, token),
            notify, async (window, page, token) =>
            {
                var access = reader.PageRasterAuthorization;
                using var output = CancellationTokenSource.CreateLinkedTokenSource(token);
                reader.PageRasterAuthorizationRevoked += output.Cancel;
                try { await savePng(window, page, access, output.Token); }
                finally { reader.PageRasterAuthorizationRevoked -= output.Cancel; }
            });
    }

    internal static PrintPreviewWindow ForPresentation(Window owner, string title, PresentationPrintJob job, Action<string> notify,
        Func<Window, int, CancellationToken, Task> print, Func<Window, int, CancellationToken, Task> savePng,
        Func<Window, CancellationToken, Task> savePdf, string details)
    {
        var reader = new PdfReader { IsPageOrganizationEnabled = false, IsPrintPreview = true, Report = notify };
        reader.SetResourceReference(StyleProperty, "Works.PdfPrintPage");
        ShowPreparedPages(reader, job.PageCount, _ => (job.Paper.Width, job.Paper.Height), job.RenderPrintPageAsync);
        return new(owner, title, reader, () => reader.CurrentPageNumber, print, notify, savePng, savePdf, details);
    }

    internal static void ShowPreparedPages(PdfReader reader, int pageCount, Func<int, (double Width, double Height)> paperSize,
        Func<int, int, int, CancellationToken, Task<DecodedRaster>> render, Action<int>? pageChanged = null)
    {
        reader.ShowPrintedPages(pageCount, async (page, zoom, token) =>
        {
            var paper = paperSize(page);
            double scale = Math.Min(96d / 72, 840 / Math.Max(paper.Width, paper.Height)) * zoom;
            var size = new Size(paper.Width * scale, paper.Height * scale);
            int width = Math.Clamp((int)Math.Ceiling(size.Width * 1.5), 1, 2_800);
            int height = Math.Clamp((int)Math.Ceiling(size.Height * 1.5), 1, 2_800);
            var raster = await render(page + 1, width, height, token).ConfigureAwait(false);
            return new(size, new DecodedImage(raster.Pixels, raster.Width, raster.Height, raster.Width * 4, NativePixelFormat.Rgba8));
        }, pageChanged);
    }

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PreviewActions))]
    internal PrintPreviewWindow(Window owner, string title, FrameworkElement pageView, Func<int> currentPage,
        Func<Window, int, CancellationToken, Task> print, Action<string> notify,
        Func<Window, int, CancellationToken, Task>? savePng = null,
        Func<Window, CancellationToken, Task>? savePdf = null, string? outputDetails = null, FrameworkElement? layoutSettings = null,
        bool layoutSettingsOpen = false)
    {
        Owner = owner;
        Title = title + " · 打印预览";
        TitleBarStyle = WindowTitleBarStyle.Native;
        Width = 950;
        Height = 830;
        MinWidth = 640;
        MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _actions = new PreviewActions(title, outputDetails, layoutSettings is not null, layoutSettingsOpen,
            pageView.Dispatcher, currentPage, Close, notify,
            (page, token) => print(this, page, token),
            savePng is null ? null : (page, token) => savePng(this, page, token),
            savePdf is null ? null : (_, token) => savePdf(this, token));
        Content = new PrintPreviewControl { Content = pageView, LayoutSettings = layoutSettings, DataContext = _actions };
        if (savePng is not null)
        {
            PreviewKeyDown += (_, e) =>
            {
                if (e.Handled || e.Key != Key.E || e.KeyboardModifiers != (ModifierKeys.Control | ModifierKeys.Shift) ||
                    !_actions.SavePngCommand.CanExecute(null)) return;
                _actions.SavePngCommand.Execute(null);
                e.Handled = true;
            };
        }
        Closed += (_, _) =>
        {
            _actions.Dispose();
            if (pageView is IDisposable disposable) disposable.Dispose();
        };
    }

    private sealed class PreviewActions : Bindable, IDisposable
    {
        private readonly Dispatcher _dispatcher;
        private readonly Func<int> _currentPage;
        private readonly Action<string> _notify;
        private readonly LatestUiRequest _output = new();
        private bool _busy, _printing;
        private bool _closed, _layoutOpen, _layoutPlanning;
        private bool _outputAvailable = true;
        private string _outputMessage = "";
        private string? _outputDetails;

        public PreviewActions(string title, string? outputDetails, bool hasLayoutSettings, bool layoutSettingsOpen,
            Dispatcher dispatcher, Func<int> currentPage,
            Action close, Action<string> notify, Func<int, CancellationToken, Task> print,
            Func<int, CancellationToken, Task>? savePng, Func<int, CancellationToken, Task>? savePdf)
        {
            _dispatcher = dispatcher;
            _currentPage = currentPage;
            _notify = notify;
            Title = title;
            _outputDetails = outputDetails;
            _layoutOpen = hasLayoutSettings && layoutSettingsOpen;
            LayoutActionVisibility = UiState.Visible(hasLayoutSettings);
            ToggleLayoutCommand = new(ToggleLayout, () => hasLayoutSettings && CanChangeLayout);
            PrintCommand = new(() => BeginOutput(print, printing: true), () => CanBeginOutput);
            CloseCommand = new(close);
            SavePngVisibility = savePng is null ? Visibility.Collapsed : Visibility.Visible;
            SavePdfVisibility = savePdf is null ? Visibility.Collapsed : Visibility.Visible;
            SavePngCommand = new(() => BeginOutput(savePng), () => CanBeginOutput && savePng is not null);
            SavePdfCommand = new(() => BeginOutput(savePdf), () => CanBeginOutput && savePdf is not null);
        }

        private void BeginOutput(Func<int, CancellationToken, Task>? output, bool printing = false)
        {
            if (!CanBeginOutput || output is null) return;
            int page = _currentPage();
            OutputMessage = "";
            _busy = true;
            Set(ref _printing, printing, nameof(PrintLabel));
            RefreshCommands();
            _dispatcher.BeginInvoke(() => _ = RunOutputAsync(output, page));
        }

        private async Task RunOutputAsync(Func<int, CancellationToken, Task> output, int page)
        {
            using var request = _output.Begin();
            if (request is null) return;
            try { await output(page, request.Token); }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (request.IsCurrent)
                {
                    OutputMessage = error.Message;
                    _notify(error.Message);
                }
            }
            finally
            {
                _busy = false;
                Set(ref _printing, false, nameof(PrintLabel));
                if (!_closed) RefreshCommands();
            }
        }

        public void SetOutputAvailable(bool available)
        {
            if (_closed || _outputAvailable == available) return;
            _outputAvailable = available;
            RefreshCommands();
        }

        public void SetLayoutPlanning(bool pending)
        {
            if (_closed || pending == _layoutPlanning) return;
            _layoutPlanning = pending;
            RefreshCommands();
        }

        private void ToggleLayout()
        {
            _layoutOpen = !_layoutOpen;
            Notify(nameof(LayoutSettingsVisibility));
            Notify(nameof(LayoutSettingsOpen));
        }

        private void RefreshCommands()
        {
            Notify(nameof(CanChangeLayout));
            ToggleLayoutCommand.Requery();
            PrintCommand.Requery();
            SavePngCommand.Requery();
            SavePdfCommand.Requery();
        }

        public void Dispose()
        {
            _closed = true;
            _output.Dispose();
        }

        public string Title { get; }
        public string? OutputDetails
        {
            get => _outputDetails;
            set { if (Set(ref _outputDetails, value)) Notify(nameof(OutputDetailsVisibility)); }
        }
        public Visibility OutputDetailsVisibility => UiState.Visible(OutputDetails is not null);
        public Visibility LayoutActionVisibility { get; }
        public Visibility LayoutSettingsVisibility => UiState.Visible(_layoutOpen);
        public bool LayoutSettingsOpen => _layoutOpen;
        public bool CanChangeLayout => !_busy && !_closed && !_layoutPlanning;
        private bool CanBeginOutput => _outputAvailable && CanChangeLayout;
        public WorksCommand ToggleLayoutCommand { get; }
        public Visibility SavePngVisibility { get; }
        public Visibility SavePdfVisibility { get; }
        public string PrintLabel => _printing ? "正在打印…" : "打印";
        public Visibility OutputMessageVisibility => UiState.Visible(OutputMessage.Length != 0);
        public string OutputMessage
        {
            get => _outputMessage;
            private set { if (Set(ref _outputMessage, value)) Notify(nameof(OutputMessageVisibility)); }
        }
        public WorksCommand PrintCommand { get; }
        public WorksCommand CloseCommand { get; }
        public WorksCommand SavePngCommand { get; }
        public WorksCommand SavePdfCommand { get; }
    }
}
