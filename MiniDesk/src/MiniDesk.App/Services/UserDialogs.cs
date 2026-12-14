using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using TextBox=System.Windows.Controls.TextBox;
using Button=System.Windows.Controls.Button;
using L=MiniDesk.Core.Localization.Text;
namespace MiniDesk.App.Services;
public sealed class UserDialogs
{
    public void ShowDetails(string message)
    {
        var panel=new DockPanel{Margin=new(16)};
        var close=new Button{Content=L.T("OK"),IsDefault=true,IsCancel=true,HorizontalAlignment=HorizontalAlignment.Right,Margin=new(0,12,0,0)};
        DockPanel.SetDock(close,Dock.Bottom);panel.Children.Add(close);
        panel.Children.Add(new TextBox{Text=message,IsReadOnly=true,TextWrapping=TextWrapping.Wrap,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        var window=new Window{Title=L.T("ViewDetails"),Owner=System.Windows.Application.Current.MainWindow,Icon=System.Windows.Application.Current.MainWindow.Icon,Content=panel,Width=600,Height=320,MinWidth=360,MinHeight=220,WindowStartupLocation=WindowStartupLocation.CenterOwner,FontFamily=new System.Windows.Media.FontFamily("Segoe UI")};
        window.SetResourceReference(Window.BackgroundProperty,"AppBackground");close.Click+=(_,_)=>window.Close();window.ShowDialog();
    }
    public void Error(string message)=>System.Windows.MessageBox.Show(System.Windows.Application.Current.MainWindow,message,"MiniDesk",MessageBoxButton.OK,MessageBoxImage.Error);
    public bool Confirm(string message)=>System.Windows.MessageBox.Show(System.Windows.Application.Current.MainWindow,message,"MiniDesk",MessageBoxButton.YesNo,MessageBoxImage.Warning)==MessageBoxResult.Yes;
    /// <summary>Reads a password into a char[] (caller clears it). The unmanaged copy is zeroed; no managed string is created.</summary>
    public char[]? Password(string title,string prompt)
    {
        var field=new PasswordBox{Margin=new(16,8,16,16),MinWidth=310,MinHeight=34,Padding=new(8,6,8,6)};
        var panel=new StackPanel();
        panel.Children.Add(new TextBlock{Text=prompt,Margin=new(16,16,16,0),TextWrapping=TextWrapping.Wrap,MaxWidth=420});
        panel.Children.Add(field);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new(16,0,8,16)};
        var ok=new Button{Content=L.T("OK"),IsDefault=true,MinWidth=80};var cancel=new Button{Content=L.T("Cancel"),IsCancel=true,MinWidth=80};
        buttons.Children.Add(ok);buttons.Children.Add(cancel);panel.Children.Add(buttons);
        var window=new Window{Title=title,Owner=System.Windows.Application.Current.MainWindow,Icon=System.Windows.Application.Current.MainWindow?.Icon,Content=panel,SizeToContent=SizeToContent.WidthAndHeight,WindowStartupLocation=WindowStartupLocation.CenterOwner,ResizeMode=ResizeMode.NoResize,FontFamily=new System.Windows.Media.FontFamily("Segoe UI")};
        window.SetResourceReference(Window.BackgroundProperty,"AppBackground");
        ok.Click+=(_,_)=>window.DialogResult=true;window.Loaded+=(_,_)=>field.Focus();
        try
        {
            if(window.ShowDialog()!=true)return null;
            using var secure=field.SecurePassword;
            var result=new char[secure.Length];
            nint buffer=Marshal.SecureStringToGlobalAllocUnicode(secure);
            try {Marshal.Copy(buffer,result,0,result.Length);}
            finally {Marshal.ZeroFreeGlobalAllocUnicode(buffer);}
            return result;
        }
        finally {field.Clear();}
    }
    /// <summary>Folder picker; returns null when cancelled. Starts in <paramref name="initial"/> when it exists.</summary>
    public string? BrowseFolder(string title,string? initial)
    {
        var dialog=new Microsoft.Win32.OpenFolderDialog{Title=title,Multiselect=false};
        if(!string.IsNullOrWhiteSpace(initial)&&System.IO.Directory.Exists(initial))dialog.InitialDirectory=initial;
        return dialog.ShowDialog(System.Windows.Application.Current.MainWindow)==true?dialog.FolderName:null;
    }
    /// <summary>File picker (existing files only); returns null when cancelled.</summary>
    public string? BrowseFile(string title,string filter,string? initialFolder)
    {
        var dialog=new Microsoft.Win32.OpenFileDialog{Title=title,Filter=filter,CheckFileExists=true,Multiselect=false};
        if(!string.IsNullOrWhiteSpace(initialFolder)&&System.IO.Directory.Exists(initialFolder))dialog.InitialDirectory=initialFolder;
        return dialog.ShowDialog(System.Windows.Application.Current.MainWindow)==true?dialog.FileName:null;
    }
    public string? Text(string title,string value)
    {
        var field=new TextBox {Text=value,Margin=new(16),MinWidth=310};
        var panel=new StackPanel(); panel.Children.Add(field);
        var button=new Button {Content=L.T("OK"),Margin=new(16,0,16,16),Padding=new(10,5,10,5),IsDefault=true}; panel.Children.Add(button);
        var window=new Window {Title=title,Owner=System.Windows.Application.Current.MainWindow,Icon=System.Windows.Application.Current.MainWindow.Icon,Content=panel,SizeToContent=SizeToContent.WidthAndHeight,WindowStartupLocation=WindowStartupLocation.CenterOwner,ResizeMode=ResizeMode.NoResize};
        window.SetResourceReference(Window.BackgroundProperty,"AppBackground");
        button.Click+=(_,_)=>window.DialogResult=true; window.Loaded+=(_,_)=> {field.Focus();field.SelectAll();};
        return window.ShowDialog()==true ? field.Text : null;
    }
}
