using System.Windows;

namespace FileSearch.App;

public partial class IndexSettingsWindow
{
    private async void ApplyAllClick(object sender,RoutedEventArgs e)=>await SaveAllAsync(false);
    private async void ConfirmClick(object sender,RoutedEventArgs e)=>await SaveAllAsync(true);
    private async Task<bool> SaveAllAsync(bool closeOnSuccess)
    {
        if(!ready||busy)return false;
        if(HasEditorChanges)
        {
            var choice=MessageBox.Show(this,"是否将正在编辑的规则保存到列表？\n\n是：保存草稿并应用。\n否：仅放弃编辑草稿，继续应用列表中的修改。\n取消：返回继续编辑。",
                "未保存的规则草稿",MessageBoxButton.YesNoCancel,MessageBoxImage.Question);
            if(!ResolveEditorDraft(choice))return false;
        }
        var saved=await RunAsync(SaveIndexRulesAsync);
        if(saved&&closeOnSuccess)Close();
        return saved;
    }
    private bool ResolveEditorDraft(MessageBoxResult choice)
    {
        if(choice==MessageBoxResult.Yes)return TrySaveEditorToList();
        if(choice!=MessageBoxResult.No)return false;
        ResetEditor();return true;
    }
}
