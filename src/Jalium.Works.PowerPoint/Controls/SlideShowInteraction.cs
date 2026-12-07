using Jalium.UI;
using Jalium.UI.Media;

namespace Jalium.Works.PowerPoint;

internal enum SlideShowPointer { Arrow, Laser, Pen, Eraser }
internal enum SlideShowScreen { Slide, Black, White }

internal sealed class SlideShowInteraction : Bindable
{
    private static readonly Brush Black = UiState.Brush("#000000");
    private static readonly Brush White = UiState.Brush("#FFFFFF");

    internal SlideShowInteraction()
    {
        Arrow = new(() => SelectPointer(SlideShowPointer.Arrow));
        Laser = new(() => SelectPointer(SlideShowPointer.Laser));
        Pen = new(() => SelectPointer(SlideShowPointer.Pen));
        Eraser = new(() => SelectPointer(SlideShowPointer.Eraser));
        BlackScreen = new(() => ToggleScreen(SlideShowScreen.Black));
        WhiteScreen = new(() => ToggleScreen(SlideShowScreen.White));
        UndoStroke = new(() => { if (Ink.RemoveLast()) RefreshInk(); }, HasInk);
        ClearInk = new(() => { if (Ink.Clear()) RefreshInk(); }, HasInk);
    }

    internal SlideShowInk Ink { get; } = new();
    internal SlideShowInkPoint? LaserPoint { get; private set; }
    internal SlideShowPointer Pointer { get; private set; }
    internal SlideShowScreen Screen { get; private set; }
    internal event EventHandler? MarksChanged;
    internal event Action<SlideShowScreen, SlideShowScreen>? ScreenChanged;

    public WorksCommand Arrow { get; }
    public WorksCommand Laser { get; }
    public WorksCommand Pen { get; }
    public WorksCommand Eraser { get; }
    public WorksCommand BlackScreen { get; }
    public WorksCommand WhiteScreen { get; }
    public WorksCommand UndoStroke { get; }
    public WorksCommand ClearInk { get; }
    public bool ArrowActive => Pointer == SlideShowPointer.Arrow;
    public bool LaserActive => Pointer == SlideShowPointer.Laser;
    public bool PenActive => Pointer == SlideShowPointer.Pen;
    public bool EraserActive => Pointer == SlideShowPointer.Eraser;
    public bool BlackActive => Screen == SlideShowScreen.Black;
    public bool WhiteActive => Screen == SlideShowScreen.White;
    public Brush BlankBrush => WhiteActive ? White : Black;
    public Visibility BlankVisibility => UiState.Visible(Screen != SlideShowScreen.Slide);
    public Visibility SceneVisibility => UiState.Visible(Screen == SlideShowScreen.Slide);

    internal void Visit(Guid slide)
    {
        if (Ink.Slide == slide) return;
        Ink.Visit(slide);
        LaserPoint = null;
        RefreshInk();
    }

    internal void SelectPointer(SlideShowPointer pointer)
    {
        if (Pointer == pointer) return;
        Pointer = pointer;
        Ink.Finish();
        LaserPoint = null;
        Notify(nameof(ArrowActive)); Notify(nameof(LaserActive)); Notify(nameof(PenActive)); Notify(nameof(EraserActive));
        RefreshInk();
    }

    internal void ToggleScreen(SlideShowScreen screen) => SetScreen(Screen == screen ? SlideShowScreen.Slide : screen);

    internal bool Resume()
    {
        if (Screen == SlideShowScreen.Slide) return false;
        SetScreen(SlideShowScreen.Slide);
        return true;
    }

    private void SetScreen(SlideShowScreen screen)
    {
        var previous = Screen;
        Screen = screen;
        Ink.Finish();
        LaserPoint = null;
        Notify(nameof(BlankVisibility)); Notify(nameof(SceneVisibility)); Notify(nameof(BlankBrush));
        Notify(nameof(BlackActive)); Notify(nameof(WhiteActive));
        RefreshInk();
        ScreenChanged?.Invoke(previous, screen);
    }

    internal void MoveLaser(SlideShowInkPoint? point)
    {
        if (LaserPoint == point) return;
        LaserPoint = point;
        Redraw();
    }

    internal void RefreshInk()
    {
        UndoStroke.Requery();
        ClearInk.Requery();
        Redraw();
    }

    internal void Redraw() => MarksChanged?.Invoke(this, EventArgs.Empty);

    private bool HasInk() => Ink.Strokes.Count != 0 || Ink.Draft.Count != 0;
}
