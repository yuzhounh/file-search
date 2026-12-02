using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace FileSearch.App;

public partial class MainWindow
{
    private ScrollContentPresenter? dragViewport;
    private ScrollViewer? dragScroll;
    private Point dragStart;
    private Vector dragStartOffset;
    private SelectionOutline? dragOutline;
    private AdornerLayer? dragLayer;

    private void InitializeResultDragSelection()
    {
        Results.PreviewMouseLeftButtonDown += StartResultDrag;
        Results.PreviewMouseMove += (_, _) => UpdateResultDrag();
        Results.PreviewMouseLeftButtonUp += (_, _) => ClearResultDrag();
        Results.LostMouseCapture += (_, _) => { if (!Results.IsMouseCaptured) ClearResultDrag(); };
        Results.Unloaded += (_, _) => ClearResultDrag();
        Deactivated += (_, _) => ClearResultDrag();
        Results.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) =>
        {
            if (dragOutline != null) UpdateResultDrag();
        }));
    }

    private void StartResultDrag(object sender, MouseButtonEventArgs e)
    {
        ClearResultDrag();
        if (closing || e.ClickCount != 1 || Keyboard.Modifiers != ModifierKeys.None ||
            ItemsControl.ContainerFromElement(Results, e.OriginalSource as DependencyObject) is not DataGridRow row)
            return;

        for (DependencyObject? element = row; element != null && element != Results; element = VisualTreeHelper.GetParent(element))
        {
            if (element is ScrollContentPresenter viewport) dragViewport = viewport;
            if (element is ScrollViewer viewer) { dragScroll = viewer; break; }
        }
        if (dragViewport == null) return;
        dragStart = e.GetPosition(dragViewport);
        dragStartOffset = ResultDragOffset();
    }

    private Vector ResultDragOffset() => dragScroll is { } scroll
        ? new Vector(scroll.HorizontalOffset, scroll.VerticalOffset) : default;

    private void UpdateResultDrag()
    {
        if (dragViewport is not { } viewport) return;
        // DataGrid owns the gesture and its auto-scroll. The outline never captures input.
        if (!Results.IsMouseCaptured || Mouse.LeftButton != MouseButtonState.Pressed) { ClearResultDrag(); return; }
        var cursor = Mouse.GetPosition(viewport);
        var origin = dragStart + dragStartOffset - ResultDragOffset();
        var motion = cursor - origin;
        if (dragOutline == null)
        {
            if (Math.Abs(motion.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(motion.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            dragLayer = AdornerLayer.GetAdornerLayer(viewport);
            if (dragLayer == null) return;
            dragOutline = new SelectionOutline(viewport) { IsHitTestVisible = false };
            dragLayer.Add(dragOutline);
        }
        dragOutline.DrawBetween(origin, cursor);
    }

    private void ClearResultDrag()
    {
        if (dragOutline != null) dragLayer?.Remove(dragOutline);
        dragOutline = null;
        dragLayer = null;
        dragViewport = null;
        dragScroll = null;
    }

    private sealed class SelectionOutline(ScrollContentPresenter viewport) : Adorner(viewport)
    {
        private readonly Pen stroke = new(SystemColors.HighlightBrush, 1);
        private Rect bounds;

        internal void DrawBetween(Point start, Point end)
        {
            bounds = new Rect(Math.Min(start.X, end.X), Math.Min(start.Y, end.Y),
                Math.Max(1, Math.Abs(end.X - start.X)), Math.Max(1, Math.Abs(end.Y - start.Y)));
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            drawingContext.PushClip(new RectangleGeometry(new Rect(AdornedElement.RenderSize)));
            drawingContext.PushOpacity(0.14);
            drawingContext.DrawRectangle(stroke.Brush, null, bounds);
            drawingContext.Pop();
            drawingContext.DrawRectangle(null, stroke, bounds);
            drawingContext.Pop();
        }
    }
}
