using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace FileSearch.App;

public partial class MainWindow
{
    private void ColumnMenuOpened(object sender,RoutedEventArgs e)
    {
        if(sender is not ContextMenu menu)return;
        var selected=FindColumnHeader(menu.PlacementTarget)?.Column;
        menu.Items.Clear();
        var current=new MenuItem{Header="自动调整此列宽度",IsEnabled=selected!=null};
        current.Click+=(_,_)=>{if(selected!=null)AutoSizeColumn(selected);};
        menu.Items.Add(current);
        var all=new MenuItem{Header="自动调整所有列宽",InputGestureText="Ctrl+Num +"};
        all.Click+=(_,_)=>AutoSizeColumns();menu.Items.Add(all);menu.Items.Add(new Separator());
        foreach(var column in Results.Columns.OrderBy(c=>c.DisplayIndex))
        {
            var item=new MenuItem{Header=column.Header?.ToString(),IsCheckable=true,
                IsChecked=column.Visibility==Visibility.Visible,IsEnabled=column!=Results.Columns[0]};
            if(!item.IsEnabled)item.ToolTip="名称列保持显示";
            item.Click+=(_,_)=>SetColumnVisible(column,item.IsChecked);
            menu.Items.Add(item);
        }
    }

    private void SetColumnVisible(DataGridColumn column,bool visible)
    {
        if(column==Results.Columns[0])return;
        column.Visibility=visible?Visibility.Visible:Visibility.Collapsed;
    }
    private static void AutoSizeColumn(DataGridColumn column)
    {
        // Reset an earlier auto measurement after manual sizing or a different result set.
        column.Width=new DataGridLength(column.ActualWidth);
        column.Width=DataGridLength.Auto;
    }
    private void AutoSizeColumns()
    {
        foreach(var column in Results.Columns.Where(c=>c.Visibility==Visibility.Visible))AutoSizeColumn(column);
    }
    internal static DataGridColumnHeader? FindColumnHeader(DependencyObject? element)
    {
        while(element!=null)
        {
            if(element is DataGridColumnHeader header)return header;
            element=element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        }
        return null;
    }
}
