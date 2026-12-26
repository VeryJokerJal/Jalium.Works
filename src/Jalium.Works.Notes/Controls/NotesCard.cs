using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Automation;
using Jalium.UI.Automation.Peers;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Notes;

[TemplatePart(Name = "PART_NoteMove", Type = typeof(Thumb))]
public sealed partial class NotesCard : Control
{
    private Thumb? _handle;
    static NotesCard() => DefaultStyleKeyProperty.OverrideMetadata(typeof(NotesCard), new FrameworkPropertyMetadata(typeof(NotesCard)));

    protected override AutomationPeer OnCreateAutomationPeer() => new CardPeer(this);

    public override void OnApplyTemplate()
    {
        if (_handle is not null)
        {
            _handle.DragStarted -= Start;
            _handle.DragDelta -= Move;
            _handle.DragCompleted -= Finish;
        }
        base.OnApplyTemplate();
        _handle = GetTemplateChild("PART_NoteMove") as Thumb;
        if (_handle is not null)
        {
            _handle.DragStarted += Start;
            _handle.DragDelta += Move;
            _handle.DragCompleted += Finish;
        }
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseDown(e);
        (DataContext as INotesCardInput)?.Select();
    }

    private void Start(object? sender, DragStartedEventArgs e) => (DataContext as INotesCardInput)?.BeginDrag();
    private void Move(object? sender, DragDeltaEventArgs e) => (DataContext as INotesCardInput)?.Drag(e.HorizontalChange, e.VerticalChange);
    private void Finish(object? sender, DragCompletedEventArgs e) => (DataContext as INotesCardInput)?.EndDrag(e.Canceled);

    private sealed class CardPeer(NotesCard owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
    }
}

internal interface INotesCardInput
{
    void Select();
    void BeginDrag();
    void Drag(double x, double y);
    void EndDrag(bool canceled);
}

public sealed partial class NotesWorkspace
{
    private sealed partial class CardState : Bindable, INotesCardInput, IDisposable
    {
        private readonly WorkspaceState _workspace;
        private readonly NotesAsset? _attachment;
        private BitmapImage? _image;
        private NotesBounds? _drag;
        private string _draft;
        private bool _selected;

        internal CardState(WorkspaceState workspace, NotesSnapshot snapshot, NotesObject model)
        {
            _workspace = workspace;
            Model = model;
            _draft = EncodeText(model);
            ResizeTable = new(action => ChangeTable(action as string ?? ""));
            SetTable();
            if (model.Content is NotesAttachment link) _attachment = snapshot.Assets.First(asset => asset.Id == link.AssetId);
            ReadVoice();
            OpenVoice = new(() => _workspace.OpenVoicePanel(Model.Id), () => HasAudio);
            _image = DecodePreview(snapshot, model);
            CopyObjectLink = new(() =>
            {
                if (_workspace.Session?.Snapshot is { } current)
                {
                    Clipboard.SetText(NotesSdk.CreateLink(current, new(Model.PageId, Model.Id)));
                    _workspace.Status = "已复制对象链接";
                }
            });
            FollowLink = new(() =>
            {
                if (_workspace.Session?.Snapshot is { } current && LinkTarget is { } link &&
                    NotesSdk.ResolveTarget(current, link) is { } target && _workspace.CommitPending())
                    _workspace.NavigateTo(target);
            }, () => LinkTarget is not null);
            Export = new(() => _ = _workspace.ExportAssetAsync(_attachment!), () => _attachment is not null);
        }

        internal NotesObject Model { get; private set; }
        private NotesBounds Display => _drag ?? Model.Bounds;
        public double Left => Display.X * _workspace.Zoom;
        public double Top => Display.Y * _workspace.Zoom;
        public double Width => Display.Width * _workspace.Zoom;
        public double Height => Display.Height * _workspace.Zoom;
        public double ContentWidth => Display.Width;
        public double ContentHeight => Display.Height;
        public ScaleTransform? CardScale => _workspace.Zoom == 1 ? null : new(_workspace.Zoom, _workspace.Zoom);
        public Visibility Writable => UiState.Visible(Model.Content is NotesText);
        public Visibility PreviewVisibility => UiState.Visible(_image is not null);
        public Visibility LinkVisibility => UiState.Visible(LinkTarget is not null);
        public Visibility ExportVisibility => UiState.Visible(_attachment is not null);
        public Visibility CaptionVisibility => UiState.Visible(Caption.Length != 0);
        public BitmapImage? Image => _image;
        public string Label => HasAudio ? "录音" : Model.Content switch
        {
            NotesTable => "表格", NotesImage => "图片", NotesAttachment => "附件", _ => "文字"
        };
        public string Glyph => HasAudio ? "\uE720" : Model.Content switch
        {
            NotesTable => "\uE80A", NotesImage => "\uEB9F", NotesAttachment => "\uE723", _ => "\uE8D2"
        };
        public string Caption => Model.Content is NotesAttachment { Caption.Length: > 0 } file && (HasAudio || file.PreviewAssetId.HasValue)
            ? file.Caption : _attachment?.FileName ?? (Model.Content as NotesImage)?.Caption ?? "";
        public string Hint => "输入笔记";
        public WorksCommand CopyObjectLink { get; }
        public WorksCommand FollowLink { get; }
        public WorksCommand Export { get; }
        private NotesTarget? LinkTarget => Model.Content is NotesText text ? text.Blocks.FirstOrDefault(block => block.Target is not null)?.Target : null;
        public bool IsSelected
        {
            get => _selected;
            set { if (Set(ref _selected, value)) Notify(nameof(AccessoryVisibility)); }
        }
        public Visibility AccessoryVisibility => UiState.Visible(IsSelected && Model.Content is not NotesTable);
        public string Draft { get => _draft; set { if (Set(ref _draft, value ?? "")) _workspace.DraftChanged(); } }

        internal NotesEdit? MakeEdit(NotesSnapshot snapshot)
        {
            if (Model.Content is NotesTable table) return EditCells(table);
            if (Model.Content is not NotesText text || Draft == EncodeText(Model)) return null;
            NotesContent next = new NotesText(ParseBlocks(Draft, snapshot, text.Blocks));
            return new SetNotesObject(Model with { Content = next });
        }

        internal void Update(NotesObject next)
        {
            if (Model == next) return;
            var before = Model;
            Model = next;
            if (HasAudio && before.SourceText != next.SourceText) Notify(nameof(VoiceSummary));
            if (before.Content != next.Content)
            {
                Set(ref _draft, EncodeText(next), nameof(Draft));
                SetTable();
                FollowLink.Requery();
                Notify(nameof(LinkVisibility));
            }
            NotifyPosition();
        }

        internal void NotifyPosition()
        {
            NotifyOffset();
            Notify(nameof(ContentWidth)); Notify(nameof(ContentHeight)); Notify(nameof(CardScale));
            if (Cells.Length == 0) return;
            Notify(nameof(TableWidth)); Notify(nameof(TableHeight));
        }

        private void NotifyOffset()
        {
            Notify(nameof(Left));
            Notify(nameof(Top));
        }

        void INotesCardInput.Select() => _workspace.SetSelection(this);

        void INotesCardInput.BeginDrag()
        {
            _workspace.SetSelection(this);
            _drag = Model.Bounds;
        }

        void INotesCardInput.Drag(double x, double y)
        {
            if (_drag is not { } bounds) return;
            _drag = bounds with
            {
                X = Math.Clamp(bounds.X + x / _workspace.Zoom, 0, NotesValidation.CoordinateLimit - bounds.Width),
                Y = Math.Clamp(bounds.Y + y / _workspace.Zoom, 0, NotesValidation.CoordinateLimit - bounds.Height)
            };
            NotifyOffset();
            _workspace.NotifyExtent();
        }

        void INotesCardInput.EndDrag(bool canceled)
        {
            if (_drag is not { } drag) return;
            _drag = null;
            if (!canceled && drag != Model.Bounds) _workspace.MoveCard(this, drag.X, drag.Y);
            NotifyOffset();
            _workspace.NotifyExtent();
        }

        public void Dispose()
        {
            _image?.Dispose();
            _image = null;
        }

        private static string EncodeText(NotesObject item)
        {
            if (item.Content is not NotesText text) return "";
            return string.Join("\n", text.Blocks.Select(block =>
            {
                string body = block.Target is not null || block.Url is not null ? $"[{block.Text}]" : block.Text;
                return block.Kind switch
                {
                    NotesBlockKind.Heading => "# " + body, NotesBlockKind.Bullet => "- " + body,
                    NotesBlockKind.Numbered => "1. " + body, NotesBlockKind.Task => (block.Checked ? "- [x] " : "- [ ] ") + body,
                    NotesBlockKind.Code => "```\n" + body + "\n```", _ => body
                };
            }));
        }

        private static ImmutableArray<NotesBlock> ParseBlocks(string text, NotesSnapshot snapshot, ImmutableArray<NotesBlock> previous)
        {
            var output = ImmutableArray.CreateBuilder<NotesBlock>();
            string[] lines = text.ReplaceLineEndings("\n").Split('\n');
            for (int index = 0; index < lines.Length; index++)
            {
                string line = lines[index];
                if (line == "```")
                {
                    int close = Array.IndexOf(lines, "```", index + 1);
                    if (close >= 0)
                    {
                        output.Add(new(string.Join("\n", lines[(index + 1)..close]), NotesBlockKind.Code));
                        index = close;
                        continue;
                    }
                }
                var (kind, skip, check) = line switch
                {
                    _ when line.StartsWith("# ", StringComparison.Ordinal) => (NotesBlockKind.Heading, 2, false),
                    _ when line.StartsWith("- [x] ", StringComparison.OrdinalIgnoreCase) => (NotesBlockKind.Task, 6, true),
                    _ when line.StartsWith("- [ ] ", StringComparison.Ordinal) => (NotesBlockKind.Task, 6, false),
                    _ when line.StartsWith("- ", StringComparison.Ordinal) => (NotesBlockKind.Bullet, 2, false),
                    _ when line.StartsWith("1. ", StringComparison.Ordinal) => (NotesBlockKind.Numbered, 3, false),
                    _ => (NotesBlockKind.Paragraph, 0, false)
                };
                line = line[skip..];
                int split = line.StartsWith('[') && line.EndsWith(')') ? line.LastIndexOf("](", StringComparison.Ordinal) : -1;
                if (split > 1)
                {
                    string link = line[(split + 2)..^1];
                    if (NotesSdk.ResolveLink(snapshot, link) is { } target)
                    { output.Add(new(line[1..split], kind, check, target)); continue; }
                    if (Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" or "mailto")
                    { output.Add(new(line[1..split], kind, check, Url: link)); continue; }
                }
                if (line.Length > 2 && line.StartsWith('[') && line.EndsWith(']') &&
                    previous.FirstOrDefault(item => (item.Target is not null || item.Url is not null) &&
                        line.AsSpan(1, line.Length - 2).SequenceEqual(item.Text)) is { } linked)
                    output.Add(linked with { Kind = kind, Checked = check });
                else output.Add(new(line, kind, check));
            }
            return output.ToImmutable();
        }

        private static BitmapImage? DecodePreview(NotesSnapshot snapshot, NotesObject item)
        {
            try
            {
                Guid? id = (item.Content as NotesImage)?.AssetId ?? (item.Content as NotesAttachment)?.PreviewAssetId;
                if (id is { } asset) return Decode(snapshot.Assets.First(value => value.Id == asset).Bytes.ToArray());
            }
            catch (Exception error) when (error is ArgumentException or IOException or InvalidOperationException or NotSupportedException) { }
            return null;

            static BitmapImage Decode(byte[] bytes)
            {
                using var stream = new MemoryStream(bytes, writable: false);
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = stream;
                image.EndInit();
                return image;
            }
        }
    }
}
