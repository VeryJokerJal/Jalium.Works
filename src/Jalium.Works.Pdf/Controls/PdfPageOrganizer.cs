using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Microsoft.Win32;

namespace Jalium.Works.Pdf;

/// <summary>Edits a page layout plan and writes an independent PDF.</summary>
public sealed class PdfPageOrganizer : Control, IDisposable
{
    private readonly OrganizerState _state;
    private readonly Dictionary<int, (int Turns, PdfCrop? Crop)> _adjustments = [];
    private CancellationTokenSource? _operation;
    private PdfDocument? _source;
    private string? _sourcePath;
    private int _pageCount;
    private int _activePage;

    static PdfPageOrganizer() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PdfPageOrganizer), new FrameworkPropertyMetadata(typeof(PdfPageOrganizer)));

    private static readonly DependencyPropertyKey TemplateStatePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(TemplateState), typeof(object), typeof(PdfPageOrganizer), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = TemplateStatePropertyKey.DependencyProperty;
    public object TemplateState => _state;

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(OrganizerState))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SourcePlan))]
    public PdfPageOrganizer()
    {
        _state = new OrganizerState(this);
        SetValue(TemplateStatePropertyKey, _state);
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_OrganizerSurface") is FrameworkElement surface)
            surface.DataContext = _state;
    }

    internal event EventHandler? Dismissed;
    internal event EventHandler<string>? CopySaved;

    internal void SetSource(PdfDocument? source, string? path, int pageCount)
    {
        if (ReferenceEquals(_source, source) && _pageCount == pageCount)
            return;
        _operation?.Cancel();
        _source = source;
        _sourcePath = path;
        _pageCount = pageCount;
        _adjustments.Clear();
        _state.Sources.Clear();
        _state.MainRange = "";
        _state.SourceLabel = $"{pageCount} 页 · 当前文档";
        _state.Status = "";
        SetActivePage(1);
        _state.Requery();
    }

    internal void SetActivePage(int page)
    {
        _activePage = page;
        var current = _adjustments.GetValueOrDefault(page);
        _state.ActivePageLabel = current.Turns == 0 ? $"第 {page} 页" : $"第 {page} 页 · +{current.Turns * 90}°";
        _state.CropText = current.Crop is { } crop
            ? FormattableString.Invariant($"{crop.Left},{crop.Top},{crop.Right},{crop.Bottom}") : "";
    }

    private void Rotate()
    {
        var current = _adjustments.GetValueOrDefault(_activePage);
        _adjustments[_activePage] = ((current.Turns + 1) % 4, current.Crop);
        string pendingCrop = _state.CropText;
        SetActivePage(_activePage);
        _state.CropText = pendingCrop;
        InvalidateConfirmation();
        _state.Status = "旋转将在整理副本中生效。";
    }

    private PdfCrop? ParseCrop()
    {
        if (string.IsNullOrWhiteSpace(_state.CropText))
            return null;
        var parts = _state.CropText.Split([',', '，'], StringSplitOptions.TrimEntries);
        double[] values = new double[4];
        if (parts.Length != values.Length || parts.Where((part, index) =>
            !double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out values[index]) ||
            !double.IsFinite(values[index]) || values[index] < 0).Any())
            throw new ArgumentException("请输入左、上、右、下四个非负裁剪值，以逗号分隔。");
        return values.All(value => value == 0) ? null : new PdfCrop(values[0], values[1], values[2], values[3]);
    }

    private void ApplyCrop()
    {
        try
        {
            StoreCrop();
            _state.Status = _adjustments[_activePage].Crop is null ? "已清除当前页裁剪。" : "裁剪将在整理副本中生效。";
        }
        catch (ArgumentException error) { _state.Status = error.Message; }
    }

    private void StoreCrop()
    {
        var current = _adjustments.GetValueOrDefault(_activePage);
        var crop = ParseCrop();
        if (current.Crop != crop)
            InvalidateConfirmation();
        _adjustments[_activePage] = (current.Turns, crop);
    }

    private async Task AddSourceAsync()
    {
        if (Window.GetWindow(this) is not { } window || _source is not { } current || _operation is not null)
            return;
        var dialog = new OpenFileDialog { Title = "添加 PDF 页面", Filter = "PDF 文档 (*.pdf)|*.pdf" };
        if (dialog.ShowDialog(window) != true)
            return;
        string path = Path.GetFullPath(dialog.FileName);
        if (SamePath(path, _sourcePath) || _state.Sources.Any(row => SamePath(path, row.Path)))
        {
            _state.Status = "此文件已在整理列表中。";
            return;
        }
        using var operation = Begin();
        try
        {
            long available = PdfPageComposer.MaximumBytes - current.Bytes.Length - _state.Sources.Sum(row => (long)row.Document.Bytes.Length);
            if (available < 1 || new FileInfo(path).Length > available)
                throw new InvalidDataException("添加文件后会超出 96 MiB 的整理预算。");
            var session = await DocumentStore.OpenAsync(path, operation.Token);
            if (session.Snapshot.Document is not PdfDocument model)
                throw new InvalidDataException("所选文件不是有效的 PDF 文档。");
            int count = await PdfPageComposer.GetPageCountAsync(model, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            _state.Sources.Add(new SourcePlan(this, path, model, count));
            InvalidateConfirmation();
            _state.Status = "已添加 PDF。填写页码可选择加入的页面。";
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception error) { _state.Status = error.Message; }
        finally { End(); }
    }

    private async Task ExportAsync(bool allowLoss)
    {
        if (Window.GetWindow(this) is not { } window || _source is not { } source || _operation is not null)
            return;
        using var operation = Begin();
        try
        {
            StoreCrop();
            var extra = _state.Sources.ToArray();
            var pages = ImmutableArray.CreateBuilder<PdfPagePlacement>();
            foreach (int page in ParseRange(_state.MainRange, _pageCount))
            {
                var (turns, crop) = _adjustments.GetValueOrDefault(page);
                pages.Add(new(0, page, turns, crop));
            }
            for (int sourceIndex = 0; sourceIndex < extra.Length; sourceIndex++)
                pages.AddRange(ParseRange(extra[sourceIndex].PageRange, extra[sourceIndex].Count)
                    .Select(page => new PdfPagePlacement(sourceIndex + 1, page)));

            string title = (_sourcePath is { } location ? Path.GetFileNameWithoutExtension(location) : "PDF 文档") + " · 页面整理";
            _state.Status = "正在整理 PDF…";
            var result = await PdfPageComposer.ComposeAsync([source, .. extra.Select(row => row.Document)], pages.ToImmutable(), title,
                allowLoss, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            var dialog = new SaveFileDialog
            {
                Title = "保存整理副本", Filter = "PDF 文档 (*.pdf)|*.pdf", DefaultExt = ".pdf",
                InitialDirectory = DialogDirectory(_sourcePath)
            };
            if (dialog.ShowDialog(window) != true)
            {
                _state.Status = "已取消保存。";
                return;
            }
            string path = Path.GetFullPath(dialog.FileName);
            if (SamePath(path, _sourcePath) || extra.Any(row => SamePath(path, row.Path)))
            {
                _state.Status = "请选择与来源不同的文件名。";
                return;
            }
            await AtomicFile.WriteAsync(path, result.Document.Bytes.AsMemory(), overwrite: true, operation.Token);
            _state.Confirmation = false;
            _state.Status = $"已保存 {result.PageCount} 页 PDF。" + (result.Compatibility.Notices.Any(note => note.Code == "PDF-XMP")
                ? "已重新生成输出元数据。" : "");
            CopySaved?.Invoke(this, path);
        }
        catch (CompatibilityException review)
        {
            _state.Status = string.Join("\n", review.Preview.Notices.Select(note => note.Location + " · " + note.Message));
            _state.Confirmation = true;
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception error) { _state.Status = error.Message; }
        finally { End(); }
    }

    private static ImmutableArray<int> ParseRange(string value, int pageCount)
    {
        if (pageCount < 1)
            throw new InvalidDataException("输入 PDF 没有可整理的页面。");
        if (string.IsNullOrWhiteSpace(value))
        {
            if (pageCount > PdfPageComposer.MaximumPages)
                throw new ArgumentException($"请指定不超过 {PdfPageComposer.MaximumPages} 页的页码范围。");
            return Enumerable.Range(1, pageCount).ToImmutableArray();
        }
        var selected = ImmutableArray.CreateBuilder<int>();
        var seen = new HashSet<int>();
        foreach (var item in value.Split([',', '，'], StringSplitOptions.TrimEntries))
        {
            var parts = item.Split(['-', '–', '—'], StringSplitOptions.TrimEntries);
            int end = 0;
            if (parts.Length is < 1 or > 2 || !Page(parts[0], out int start) || (parts.Length == 2 && !Page(parts[1], out end)))
                throw new ArgumentException($"页码「{item}」无效。请输入 1 至 {pageCount} 之间的单页或范围。");
            if (parts.Length == 1) end = start;
            int step = start <= end ? 1 : -1;
            for (int page = start; ; page += step)
            {
                if (!seen.Add(page))
                    throw new ArgumentException($"第 {page} 页重复。请在每份 PDF 中只选择一次。");
                selected.Add(page);
                if (selected.Count > PdfPageComposer.MaximumPages)
                    throw new ArgumentException($"请指定不超过 {PdfPageComposer.MaximumPages} 页的页码范围。");
                if (page == end) break;
            }
        }
        return selected.ToImmutable();

        bool Page(string text, out int page) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out page) && page >= 1 && page <= pageCount;
    }

    private CancellationTokenSource Begin()
    {
        _operation = new CancellationTokenSource();
        _state.Requery();
        return _operation;
    }

    private void End()
    {
        _operation = null;
        _state.Requery();
    }

    private void InvalidateConfirmation()
    {
        if (!_state.Confirmation)
            return;
        _state.Confirmation = false;
        _state.Status = "";
    }

    private static bool SamePath(string path, string? other) => string.Equals(path, other, StringComparison.OrdinalIgnoreCase);

    private static string DialogDirectory(string? documentPath)
        => documentPath is not null && Path.GetDirectoryName(documentPath) is { } folder && Directory.Exists(folder) ? folder : "";

    public void Dispose() => _operation?.Cancel();

    private sealed class SourcePlan(PdfPageOrganizer owner, string path, PdfDocument document, int count) : Bindable
    {
        private string _range = "";
        internal string Path { get; } = path;
        internal PdfDocument Document { get; } = document;
        internal int Count { get; } = count;
        public string Name => System.IO.Path.GetFileName(Path);
        public string PageHint => $"留空加入全部 {Count} 页";
        public string PageRange { get => _range; set { if (Set(ref _range, value)) owner.InvalidateConfirmation(); } }
        public WorksCommand RemoveCommand { get; } = new(() =>
        {
            if (owner._operation is not null) return;
            var source = owner._state.Sources.FirstOrDefault(item => item.Path == path);
            if (source is not null) owner._state.Sources.Remove(source);
            owner.InvalidateConfirmation();
            owner._state.Requery();
        });
    }

    private sealed class OrganizerState : Bindable
    {
        private string _mainRange = "", _sourceLabel = "", _activePageLabel = "", _cropText = "", _status = "";
        private bool _confirmation;
        private readonly PdfPageOrganizer _owner;

        internal OrganizerState(PdfPageOrganizer owner)
        {
            _owner = owner;
            DismissCommand = new(() => owner.Dismissed?.Invoke(owner, EventArgs.Empty));
            RotateCommand = new(owner.Rotate, Enabled);
            CropCommand = new(owner.ApplyCrop, Enabled);
            AddCommand = new(() => _ = owner.AddSourceAsync(), () => Enabled() && Sources.Count < PdfPageComposer.MaximumSources - 1);
            ExportCommand = new(() => _ = owner.ExportAsync(false), Enabled);
            ConfirmCommand = new(() => _ = owner.ExportAsync(true), () => Enabled() && Confirmation);
        }

        private bool Enabled() => _owner._source is not null && _owner._operation is null;
        public ObservableCollection<SourcePlan> Sources { get; } = [];
        public WorksCommand DismissCommand { get; }
        public WorksCommand RotateCommand { get; }
        public WorksCommand CropCommand { get; }
        public WorksCommand AddCommand { get; }
        public WorksCommand ExportCommand { get; }
        public WorksCommand ConfirmCommand { get; }
        public string MainRange { get => _mainRange; set { if (Set(ref _mainRange, value)) _owner.InvalidateConfirmation(); } }
        public string SourceLabel { get => _sourceLabel; set => Set(ref _sourceLabel, value); }
        public string ActivePageLabel { get => _activePageLabel; set => Set(ref _activePageLabel, value); }
        public string CropText { get => _cropText; set { if (Set(ref _cropText, value)) _owner.InvalidateConfirmation(); } }
        public string Status { get => _status; set { if (Set(ref _status, value)) Notify(nameof(StatusVisibility)); } }
        public Visibility StatusVisibility => UiState.Visible(Status.Length > 0);
        public bool Confirmation
        {
            get => _confirmation;
            set { if (Set(ref _confirmation, value)) { Notify(nameof(ConfirmationVisibility)); ConfirmCommand.Requery(); } }
        }
        public Visibility ConfirmationVisibility => UiState.Visible(Confirmation);
        internal void Requery() { RotateCommand.Requery(); CropCommand.Requery(); AddCommand.Requery(); ExportCommand.Requery(); ConfirmCommand.Requery(); }
    }
}
