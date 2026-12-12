using Jalium.UI;
using Jalium.UI.Input;
using Jalium.Works.Output;

namespace Jalium.Works.Word;

public sealed partial class WordPageView
{
    private void ReleasePreview()
    {
        // A print preview can share its source with the editor and the print job.
        if (_printJob is null) _pages?.ClearCache();
        _pages = null;
        _tools.Cache.Refresh();
    }

    private bool HandleCacheKey(KeyEventArgs args)
    {
        if (!_tools.Cache.IsOpen)
            return args.Key is Key.Enter or Key.Space &&
                GetTemplateChild("PART_PreviewCacheToggle") is FrameworkElement { IsKeyboardFocusWithin: true };
        if (args.Key == Key.Escape && !HasInputComposition)
        {
            _tools.Cache.Close();
            args.Handled = true;
            return true;
        }
        return GetTemplateChild("PART_PreviewCachePanel") is FrameworkElement { IsKeyboardFocusWithin: true };
    }

    private sealed class CacheTools : Bindable
    {
        private readonly WordPageView _owner;
        private bool _open, _saving;
        private long _bytes;
        private CacheMetric[] _metrics = [];
        private string _status = "";

        internal CacheTools(WordPageView owner)
        {
            _owner = owner;
            Toggle = new(() =>
            {
                if (_open) { Close(); return; }
                IsOpen = true;
                Refresh();
                (_owner.GetTemplateChild("PART_PreviewCacheClose") as WorkButton)?.Focus();
            }, () => Available);
            Dismiss = new(() => Close());
            Standard = new(() => Select(false), () => Available);
            SaveMemory = new(() => Select(true), () => Available);
            Clear = new(() =>
            {
                _owner._pages?.ClearCache();
                Refresh();
                Status = "已清空预览缓存，当前页面和选区保持不变。";
            }, () => Available && _bytes > 0);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Dismiss { get; }
        public WorksCommand Standard { get; }
        public WorksCommand SaveMemory { get; }
        public WorksCommand Clear { get; }
        public bool Saving => _saving;
        public bool Normal => !_saving;
        private bool Available => _owner._pages is not null && _owner._printJob is null;
        public Visibility ButtonVisibility => UiState.Visible(_owner._printJob is null);
        public Visibility PanelVisibility => UiState.Visible(IsOpen && Available);
        public bool IsOpen
        {
            get => _open;
            private set { if (Set(ref _open, value)) Notify(nameof(PanelVisibility)); }
        }
        public string Total => Size(_bytes);
        public string Status { get => _status; private set => Set(ref _status, value); }
        public CacheMetric[] Metrics { get => _metrics; private set => Set(ref _metrics, value); }

        internal void Close(bool restoreFocus = true)
        {
            if (!IsOpen) return;
            IsOpen = false;
            if (restoreFocus) (_owner.GetTemplateChild("PART_PreviewCacheToggle") as WorkButton)?.Focus();
        }

        private void Select(bool save)
        {
            if (_saving == save || !Available) return;
            _saving = save;
            Notify(nameof(Saving));
            Notify(nameof(Normal));
            _owner._pages!.ConfigureCache(save ? WordPreviewCacheOptions.MemorySaver : WordPreviewCacheOptions.Default);
            Refresh();
        }

        internal void Refresh()
        {
            Notify(nameof(ButtonVisibility));
            Notify(nameof(PanelVisibility));
            Toggle.Requery();
            if (!IsOpen || !Available) return;
            var data = _owner._pages!.GetCacheStatistics();
            _bytes = data.EstimatedRetainedBytes;
            Notify(nameof(Total));
            Metrics = [new("页面布局", data.Pages), new("预览位图", data.Textures), new("字形", data.Glyphs)];
            Status = _saving ? "只保留最近一页的布局，翻页时重新绘制位图。" : "保留近期页面，加快回看和缩放。";
            Clear.Requery();
            Standard.Requery();
            SaveMemory.Requery();
        }

        internal static string Size(long bytes) => bytes switch
        {
            0 => "0 B",
            < 1024 => $"{bytes:N0} B",
            < 1048576 => $"{bytes / 1024d:0.#} KiB",
            _ => $"{bytes / 1048576d:0.##} MiB"
        };
    }

    private sealed class CacheMetric(string label, RenderCacheStatistics data)
    {
        public string Label => label;
        public string Amount => data.Budget.Enabled
            ? $"{CacheTools.Size(data.EstimatedRetainedBytes)} / {CacheTools.Size(data.Budget.MaximumBytes)}" : "不保留";
        public double BarWidth => !data.Budget.Enabled || data.EstimatedRetainedBytes == 0 ? 0 :
            Math.Clamp(294d * data.EstimatedRetainedBytes / data.Budget.MaximumBytes, 2, 294);
        public string Details
        {
            get
            {
                if (!data.Budget.Enabled) return "使用后释放";
                string hits = data.Hits + data.Misses == 0 ? "尚未访问" : $"命中 {data.HitRate:P0}";
                return $"{data.RetainedEntries:N0} / {data.Budget.MaximumEntries:N0} 项   ·   {hits}   ·   逐出 {data.Evictions:N0} 项";
            }
        }
        public string Reasons => $"数量上限 {data.EntryLimitEvictions:N0} 项，容量上限 {data.ByteLimitEvictions:N0} 项，" +
            $"超大跳过 {data.OversizedEntries:N0} 项，主动清理 {data.ClearedEntries:N0} 项";
        public string AccessibleValue => $"{Label}，{Amount}，{Details}，{Reasons}";
    }
}
