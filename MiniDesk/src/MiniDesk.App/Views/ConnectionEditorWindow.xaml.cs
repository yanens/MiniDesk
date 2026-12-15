using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MiniDesk.App.Services;
using MiniDesk.App.ViewModels;
using MiniDesk.Core.Localization;
namespace MiniDesk.App.Views;

/// <summary>
/// Owned, modal connection editor (DataContext = ConnectionsViewModel after BeginEdit/BeginNew). Save validates and persists;
/// the window closes only after a valid save. Cancel / Esc / X drop the draft (asking first when it was changed).
/// </summary>
public partial class ConnectionEditorWindow : Window
{
    bool saved,modal;
    public ConnectionEditorWindow()
    {
        InitializeComponent();
        SourceInitialized+=(_,_)=>AppearanceService.ApplyTitleBar(this);
        DataContextChanged+=(_,_)=>UpdateTitle();
        Text.Current.LanguageChanged+=UpdateTitle;Closed+=(_,_)=>Text.Current.LanguageChanged-=UpdateTitle;
        PreviewKeyDown+=(_,e)=>{if(e.Key==Key.Escape&&!DialogKeys.IsDropDownOpen(this)){e.Handled=true;Close();}};
        Loaded+=(_,_)=>{NameBox.Focus();NameBox.SelectAll();};
        Closing+=(_,e)=>{if(!saved&&DataContext is ConnectionsViewModel model&&!model.ConfirmDiscard())e.Cancel=true;};
    }
    void UpdateTitle()=>Title=Text.T(DataContext is ConnectionsViewModel {IsNew:true}?"NewConnection":"EditConnection")+" · MiniDesk";
    async void Save_Click(object sender,RoutedEventArgs e)
    {
        if(DataContext is not ConnectionsViewModel model)return;
        // Commit the focused field first (bindings update on LostFocus).
        if(Keyboard.FocusedElement is TextBox box)box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        SaveButton.IsEnabled=false;
        try
        {
            if(!await model.SaveDraftAsync())return;
            saved=true;
            if(modal)DialogResult=true;else Close();
        }
        finally {SaveButton.IsEnabled=true;}
    }
    /// <summary>Modal display; DialogResult is true after a valid save.</summary>
    public new bool? ShowDialog(){modal=true;return base.ShowDialog();}
    void Cancel_Click(object sender,RoutedEventArgs e)=>Close();
}

/// <summary>Esc handling shared by the owned dialogs: an open ComboBox dropdown gets the key first.</summary>
static class DialogKeys
{
    public static bool IsDropDownOpen(DependencyObject root)
    {
        foreach(object child in LogicalTreeHelper.GetChildren(root))
        {
            if(child is ComboBox {IsDropDownOpen:true})return true;
            if(child is DependencyObject node&&IsDropDownOpen(node))return true;
        }
        return false;
    }
}
