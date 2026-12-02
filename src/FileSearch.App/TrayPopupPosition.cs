using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace FileSearch.App;

// Positions the visible surface in physical screen pixels, independently of its shadow margin.
internal static class TrayPopupPosition
{
    private static readonly ConditionalWeakTable<ContextMenu, Tracker> Active = new();

    internal static Point Capture()
    {
        if (GetPhysicalCursorPos(out var point)) return new Point(point.X, point.Y);
        var fallback = Forms.Cursor.Position;
        return new Point(fallback.X, fallback.Y);
    }

    internal static void Show(ContextMenu menu, Point anchor)
    {
        if (menu.IsOpen) return;
        if (Active.TryGetValue(menu, out var old)) old.Dispose();
        var tracker = new Tracker(menu, anchor);
        Active.Add(menu, tracker);
        menu.Placement = PlacementMode.MousePoint;
        menu.HorizontalOffset = menu.VerticalOffset = 0;
        menu.Opened += tracker.Opened;
        menu.Closed += tracker.Closed;
        menu.SizeChanged += tracker.SizeChanged;
        menu.IsOpen = true;
    }

    // All arguments and results are physical pixels; supports negative monitor origins.
    internal static Rect Calculate(Point anchor, Size size, Rect work, double gap)
    {
        double width = Math.Min(size.Width, work.Width), height = Math.Min(size.Height, work.Height);
        double Clamp(double value, double min, double max) => Math.Max(min, Math.Min(value, max));
        double x, y;
        if (anchor.X < work.Left || anchor.X >= work.Right)
        {
            x = anchor.X < work.Left ? work.Left + gap : work.Right - width - gap;
            y = anchor.Y;
        }
        else
        {
            x = anchor.X + width <= work.Right ? anchor.X : anchor.X - width;
            // Prefer above a bottom taskbar / lower-screen anchor; flip below when space requires it.
            double referenceY = Clamp(anchor.Y, work.Top, work.Bottom);
            y = referenceY - gap - height;
            if (anchor.Y <= work.Top || (y < work.Top && referenceY + gap + height <= work.Bottom))
                y = referenceY + gap;
        }
        return new Rect(Clamp(x, work.Left, work.Right - width), Clamp(y, work.Top, work.Bottom - height), width, height);
    }

    private sealed class Tracker : IDisposable
    {
        private readonly ContextMenu menu;
        private readonly Point anchor;
        private HwndSource? source;
        private bool pending, moving, disposed;

        internal Tracker(ContextMenu menu, Point anchor) { this.menu = menu; this.anchor = anchor; }
        internal void Opened(object sender, RoutedEventArgs e)
        {
            source = PresentationSource.FromVisual(menu) as HwndSource;
            source?.AddHook(Hook);
            Reposition();
            Schedule();
        }
        internal void Closed(object sender, RoutedEventArgs e) => Dispose();
        internal void SizeChanged(object sender, SizeChangedEventArgs e) => Schedule();
        private IntPtr Hook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (!moving && (message == 0x0047 || message == 0x02E0)) Schedule(); // position or DPI changed
            return IntPtr.Zero;
        }
        private void Schedule()
        {
            if (pending || disposed || !menu.IsOpen) return;
            pending = true;
            menu.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                pending = false;
                if (!disposed && menu.IsOpen) Reposition();
            }));
        }
        private void Reposition()
        {
            if (source == null || source.IsDisposed || disposed || !menu.IsOpen) return;
            var area = Forms.Screen.FromPoint(new System.Drawing.Point((int)anchor.X, (int)anchor.Y)).WorkingArea;
            var work = new Rect(area.X, area.Y, area.Width, area.Height);
            var dpi = VisualTreeHelper.GetDpi(menu);
            double maxHeight = work.Height / dpi.DpiScaleY, maxWidth = work.Width / dpi.DpiScaleX;
            if (Math.Abs(menu.MaxHeight - maxHeight) > .5 || double.IsInfinity(menu.MaxHeight)) menu.MaxHeight = maxHeight;
            if (Math.Abs(menu.MaxWidth - maxWidth) > .5 || double.IsInfinity(menu.MaxWidth)) menu.MaxWidth = maxWidth;
            menu.UpdateLayout();
            var surface = FindSurface(menu);
            if (surface == null || surface.ActualWidth <= 0 || surface.ActualHeight <= 0) return;
            Point first = surface.PointToScreen(new Point());
            Point last = surface.PointToScreen(new Point(surface.ActualWidth, surface.ActualHeight));
            Rect desired = Calculate(anchor, new Size(last.X - first.X, last.Y - first.Y), work, 6 * dpi.DpiScaleY);
            if (!GetWindowRect(source.Handle, out var window)) return;
            int x = window.Left + (int)Math.Round(desired.Left - first.X);
            int y = window.Top + (int)Math.Round(desired.Top - first.Y);
            if (x == window.Left && y == window.Top) return;
            moving = true;
            try { SetWindowPos(source.Handle, IntPtr.Zero, x, y, 0, 0, 0x0015); } // no resize/Z-order/activation
            finally { moving = false; }
        }
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            menu.Opened -= Opened;
            menu.Closed -= Closed;
            menu.SizeChanged -= SizeChanged;
            if (source != null && !source.IsDisposed) source.RemoveHook(Hook);
            Active.Remove(menu);
        }
    }

    private static Border? FindSurface(DependencyObject root)
    {
        if (root is Border border && border.CornerRadius.TopLeft == 12 && border.Margin.Top == 20) return border;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var found = FindSurface(VisualTreeHelper.GetChild(root, i));
            if (found != null) return found;
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetPhysicalCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
