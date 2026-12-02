using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;

namespace FileSearch.App
{
    public static class DataGridHeaderLine
    {
        public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
            "IsEnabled", typeof(bool), typeof(DataGridHeaderLine), new PropertyMetadata(false, EnabledChanged));

        public static bool GetIsEnabled(DependencyObject target) => (bool)target.GetValue(IsEnabledProperty);
        public static void SetIsEnabled(DependencyObject target, bool value) => target.SetValue(IsEnabledProperty, value);

        private static void EnabledChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
        {
            var grid = target as DataGrid;
            if (grid == null) return;
            grid.Loaded -= GridLoaded;
            if ((bool)e.NewValue) grid.Loaded += GridLoaded;
        }

        private static void GridLoaded(object sender, RoutedEventArgs e)
        {
            var grid = sender as DataGrid;
            if (grid == null || !GetIsEnabled(grid)) return;
            var headers = FindHeaders(grid);
            if (headers == null) return;
            var layout = VisualTreeHelper.GetParent(headers) as Grid;
            if (layout == null || layout.Children.OfType<Border>().Any(b => Equals(b.Tag, typeof(DataGridHeaderLine)))) return;

            // Draw inside the header row, including the column reserved for the vertical scrollbar.
            var line = new Border
            {
                Tag = typeof(DataGridHeaderLine),
                Height = 1,
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = new SolidColorBrush(Color.FromRgb(238, 238, 238)),
                IsHitTestVisible = false,
                SnapsToDevicePixels = true
            };
            line.SetBinding(UIElement.VisibilityProperty, new Binding("Visibility") { Source = headers });
            Grid.SetRow(line, Grid.GetRow(headers));
            Grid.SetColumnSpan(line, layout.ColumnDefinitions.Count);
            Panel.SetZIndex(line, 1);
            layout.Children.Add(line);
        }

        private static DataGridColumnHeadersPresenter? FindHeaders(DependencyObject parent)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                var headers = child as DataGridColumnHeadersPresenter ?? FindHeaders(child);
                if (headers != null) return headers;
            }
            return null;
        }
    }
}
