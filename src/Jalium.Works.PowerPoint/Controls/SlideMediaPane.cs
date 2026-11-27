using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

/// <summary>A replaceable inspector template for the selected slide media object.</summary>
public sealed class SlideMediaPane : Control
{
    private static readonly DependencyPropertyKey TemplateStateKey = DependencyProperty.RegisterReadOnly(
        nameof(TemplateState), typeof(object), typeof(SlideMediaPane), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = TemplateStateKey.DependencyProperty;
    public object? TemplateState => GetValue(TemplateStateProperty);

    private FrameworkElement? _surface;
    private SlideMediaPlayback? _preview;
    private SlideMedia? _media;
    private SlideMediaAsset? _asset;

    static SlideMediaPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(SlideMediaPane),
        new FrameworkPropertyMetadata(typeof(SlideMediaPane)));

    public override void OnApplyTemplate()
    {
        _preview?.Select(null, null);
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_MediaSurface") as FrameworkElement;
        if (_surface is not null) _surface.DataContext = TemplateState;
        _preview = GetTemplateChild("PART_MediaPreview") as SlideMediaPlayback;
        _preview?.Select(_media, _asset);
    }

    internal void SetTemplateState(object? state)
    {
        SetValue(TemplateStateKey, state);
        if (_surface is not null) _surface.DataContext = state;
        if (state is null) Select(null, null);
    }

    internal void Select(SlideMedia? media, SlideMediaAsset? asset)
    {
        _media = media;
        _asset = asset;
        _preview?.Select(media, asset);
    }
}

public partial class PowerPointEditor
{
    private SlideMediaPane? _mediaPane;

    private void ToggleMediaPane()
    {
        if (_tools.Media.IsOpen) _tools.Media.Close();
        else if (SelectedObject?.Media is not null && TryCommitInput()) OpenMediaPane();
    }

    private void OpenMediaPane()
    {
        if (_mediaPane is null) return;
        if (_tools.Transitions.IsOpen) _tools.Transitions.Toggle();
        _tools.Review.Close();
        _tools.Comments.Close();
        _tools.Animations.Close();
        _tools.Charts.Close();
        _tools.ReadingOrder.Close();
        _tools.RichText.Close();
        _tools.Layout.Close();
        _tools.Media.Open();
    }

    private async Task ChooseMediaAsync(bool link, bool replace)
    {
        if (!CanEdit || !TryCommitInput() || _document is not { } deck || CurrentSlide is not { } slide || Window.GetWindow(this) is not { } owner)
            return;
        var previous = replace ? SelectedObject : null;
        if (replace && previous?.Media is null) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = replace ? "选择替代媒体" : link ? "链接本机媒体" : "插入嵌入媒体",
            Filter = "支持的媒体|*.mp4;*.m4v;*.wav;*.mp3;*.m4a|MP4 视频|*.mp4;*.m4v|音频|*.wav;*.mp3;*.m4a"
        };
        if (dialog.ShowDialog(owner) != true) return;
        try
        {
            var asset = await SlideMediaAsset.OpenAsync(dialog.FileName);
            if (!CanEdit || !ReferenceEquals(_document, deck) || CurrentSlide?.Id != slide.Id || replace && _picked != previous?.Id)
            {
                Report?.Invoke("幻灯片在打开媒体期间发生变化，请重试。");
                return;
            }
            string? source = link ? SlideMediaAsset.LocalFileUri(dialog.FileName).AbsoluteUri : null;
            string name = Path.GetFileName(dialog.FileName);
            var media = previous?.Media is { } old ? old with { Kind = asset.Kind, Name = name, LinkedSource = source,
                EmbeddedAssetId = link ? null : asset.Id } : new(asset.Kind, name, link ? null : asset.Id, source);
            double width = Math.Min(deck.Width * .64, 430);
            double height = asset.Kind == SlideMediaKind.Audio ? Math.Min(deck.Height * .24, 84) : Math.Min(deck.Height * .64, width * 9 / 16);
            var item = previous is not null ? previous with { Media = media } : new SlideObject(Guid.NewGuid(), SlideObjectKind.Media,
                new((deck.Width - width) / 2, (deck.Height - height) / 2, width, height)) { Media = media };
            _picked = item.Id;
            if (SetMedia(item, asset: link ? null : asset)) OpenMediaPane();
            else _picked = previous?.Id;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or InvalidDataException or ArgumentException)
        {
            _tools.Media.Status = error.Message;
            Report?.Invoke(error.Message);
        }
    }

    private async Task SetMediaCoverAsync()
    {
        if (!CanEdit || SelectedObject is not { Media: not null } current || _document is not { } deck || Window.GetWindow(this) is not { } owner) return;
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "选择媒体封面", Filter = "PNG 或 JPEG 图片|*.png;*.jpg;*.jpeg" };
        if (dialog.ShowDialog(owner) != true) return;
        try
        {
            var asset = await RasterAsset.OpenAsync(dialog.FileName);
            if (CanEdit && ReferenceEquals(deck, _document) && SelectedObject?.Id == current.Id)
                SetMedia(current with { AssetId = asset.Id, Crop = null }, cover: asset);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or InvalidDataException)
        { _tools.Media.Status = error.Message; }
    }

    private bool SetMedia(SlideObject item, SlideMediaAsset? asset = null, RasterAsset? cover = null)
    {
        if (_document is not { } deck || CurrentSlide is not { } slide) return false;
        var previous = slide.Objects.FirstOrDefault(shape => shape.Id == item.Id);
        var changed = slide with { Objects = previous is null ? slide.Objects.Add(item) : slide.Objects.Replace(previous, item) };
        return Execute(new SetSlides(deck.Slides.SetItem(_index, changed), cover is null ? [] : [cover], asset is null ? [] : [asset]));
    }

    private sealed class MediaTools : Bindable
    {
        private readonly PowerPointEditor _owner;
        private Guid? _selected;
        private SlideMedia? _media;
        private string _name = "", _start = "", _end = "", _volume = "", _status = "";
        private bool _loop, _captions;

        internal MediaTools(PowerPointEditor owner)
        {
            _owner = owner;
            Dismiss = new(Close);
            Apply = new(ApplySettings, () => CanEdit);
            ChooseCover = new(() => _ = owner.SetMediaCoverAsync(), () => CanEdit);
            RemoveCover = new(() => { if (owner.SelectedObject is { } item) owner.SetMedia(item with { AssetId = null, Crop = null }); },
                () => CanEdit && owner.SelectedObject?.AssetId is not null);
            Embed = new(() => _ = owner.ChooseMediaAsync(link: false, replace: true), () => CanEdit);
            Relink = new(() => _ = owner.ChooseMediaAsync(link: true, replace: true), () => CanEdit);
            ToggleLoop = new(() => Loop = !Loop, () => CanEdit);
            ToggleCaptions = new(() => Captions = !Captions, () => CanEdit);
        }

        public bool IsOpen { get; private set; }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public string Kind => _media?.Kind == SlideMediaKind.Audio ? "音频" : "视频";
        public string Source => _media?.EmbeddedAssetId is not null ? "已嵌入 · 随文件保存"
            : _media?.LinkedSource is not null ? "链接媒体 · 播放时选择本机文件" : "来源不可用 · 可替换或重新链接";
        public string Name { get => _name; set => Set(ref _name, value); }
        public string TrimStart { get => _start; set => Set(ref _start, value); }
        public string TrimEnd { get => _end; set => Set(ref _end, value); }
        public string Volume { get => _volume; set => Set(ref _volume, value); }
        public string Status { get => _status; set => Set(ref _status, value); }
        public bool Loop { get => _loop; set => Set(ref _loop, value); }
        public bool Captions { get => _captions; set => Set(ref _captions, value); }
        public bool CanEdit => _owner.CanEdit && _media is not null;
        public bool IsReadOnly => !CanEdit;
        public WorksCommand Dismiss { get; }
        public WorksCommand Apply { get; }
        public WorksCommand ChooseCover { get; }
        public WorksCommand RemoveCover { get; }
        public WorksCommand Embed { get; }
        public WorksCommand Relink { get; }
        public WorksCommand ToggleLoop { get; }
        public WorksCommand ToggleCaptions { get; }

        internal void Open()
        {
            IsOpen = true;
            Notify(nameof(Visibility));
            _owner._tools.NotifyInspectorMode();
            Refresh();
        }

        internal void Close()
        {
            if (!IsOpen) return;
            IsOpen = false;
            _selected = null;
            _media = null;
            _owner._mediaPane?.Select(null, null);
            Notify(nameof(Visibility));
            _owner._tools.NotifyInspectorMode();
        }

        internal void Refresh()
        {
            if (!IsOpen) return;
            if (_owner.SelectedObject is not { Media: { } media } item) { Close(); return; }
            if (_selected != item.Id || _media != media)
            {
                _selected = item.Id;
                _media = media;
                Name = media.Name;
                TrimStart = (media.TrimStartMilliseconds / 1000).ToString("G", CultureInfo.CurrentCulture);
                TrimEnd = (media.TrimEndMilliseconds / 1000).ToString("G", CultureInfo.CurrentCulture);
                Volume = (media.Volume * 100).ToString("G", CultureInfo.CurrentCulture);
                Loop = media.Loop;
                Captions = media.ShowCaptions;
                Status = "";
                Notify(nameof(Kind)); Notify(nameof(Source));
            }
            SlideMediaAsset? asset = media.EmbeddedAssetId is { } id ? _owner._document?.MediaAssets.GetValueOrDefault(id) : null;
            _owner._mediaPane?.Select(media, asset);
            Notify(nameof(CanEdit)); Notify(nameof(IsReadOnly));
            Apply.Requery(); ChooseCover.Requery(); RemoveCover.Requery(); Embed.Requery(); Relink.Requery();
            ToggleLoop.Requery(); ToggleCaptions.Requery();
        }

        private void ApplySettings()
        {
            if (_owner.SelectedObject is not { Media: { } media } item) return;
            if (!Parse(TrimStart, 0, SlideMedia.MaximumTrimMilliseconds / 1000, out double start) ||
                !Parse(TrimEnd, 0, SlideMedia.MaximumTrimMilliseconds / 1000, out double end) || !Parse(Volume, 0, 100, out double volume) ||
                string.IsNullOrWhiteSpace(Name) || Name.Length > 255 || Name.Any(char.IsControl))
            {
                Status = "请输入有效名称、非负裁剪秒数和 0 到 100 之间的音量。";
                return;
            }
            if (_owner.SetMedia(item with { Media = media with { Name = Name.Trim(), TrimStartMilliseconds = start * 1000,
                TrimEndMilliseconds = end * 1000, Volume = volume / 100, Loop = Loop, ShowCaptions = Captions } }))
                Status = "播放设置已保存。";
        }

        private static bool Parse(string text, double minimum, double maximum, out double result) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out result) && result >= minimum && result <= maximum;
    }
}
