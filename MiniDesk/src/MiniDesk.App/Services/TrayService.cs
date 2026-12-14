using MiniDesk.Core.Localization;
using MiniDesk.Core.Sessions;
namespace MiniDesk.App.Services;
/// <summary>Tray icon reflecting the aggregate state of all open connections.</summary>
public sealed class TrayService : IDisposable
{
    readonly System.Windows.Forms.NotifyIcon icon=new();
    readonly System.Windows.Forms.ContextMenuStrip menu=new();
    readonly Dictionary<string,System.Drawing.Icon> brandIcons=[];
    readonly Func<SessionState> state;
    readonly Func<string> summary;
    readonly Func<bool> canConnectDefault,canDisconnectAll;
    readonly Action show,connectDefault,disconnectAll,settings,logs,exit;
    public TrayService(Func<SessionState> state,Func<string> summary,Func<bool> canConnectDefault,Func<bool> canDisconnectAll,Action show,Action connectDefault,Action disconnectAll,Action settings,Action logs,Action exit)
    {
        this.state=state;this.summary=summary;this.canConnectDefault=canConnectDefault;this.canDisconnectAll=canDisconnectAll;this.show=show;this.connectDefault=connectDefault;this.disconnectAll=disconnectAll;this.settings=settings;this.logs=logs;this.exit=exit;
        foreach(string name in new[]{"idle","connecting","connected","error"})
        {using var stream=System.Windows.Application.GetResourceStream(new Uri($"pack://application:,,,/MiniDesk.App;component/Assets/Icons/minidesk-tray-{name}.ico")).Stream;brandIcons[name]=new System.Drawing.Icon(stream,32,32);}
        icon.Icon=brandIcons["idle"];icon.Text="MiniDesk";icon.ContextMenuStrip=menu;icon.DoubleClick+=(_,_)=>show();menu.Opening+=(_,_)=>Rebuild();icon.Visible=true;
        Text.Current.LanguageChanged+=Rebuild;Rebuild();
    }
    void Rebuild()
    {
        foreach(System.Windows.Forms.ToolStripItem old in menu.Items.Cast<System.Windows.Forms.ToolStripItem>().ToArray())old.Dispose();menu.Items.Clear();
        var current=state();icon.Icon=brandIcons[current==SessionState.Connected?"connected":current==SessionState.Failed?"error":current is SessionState.Checking or SessionState.Initializing or SessionState.Connecting or SessionState.Disconnecting or SessionState.LoggingOff?"connecting":"idle"];
        string text=summary();icon.Text=("MiniDesk · "+text).Length>63?("MiniDesk · "+text)[..63]:"MiniDesk · "+text;
        var resources=System.Windows.Application.Current.Resources;
        System.Drawing.Color Color(string key){var c=((System.Windows.Media.SolidColorBrush)resources[key]).Color;return System.Drawing.Color.FromArgb(c.A,c.R,c.G,c.B);}
        menu.BackColor=Color("SurfaceBrush");menu.ForeColor=Color("TextBrush");menu.Renderer=new System.Windows.Forms.ToolStripProfessionalRenderer(new TrayColors(Color("SurfaceBrush"),Color("SecondarySurfaceBrush"),Color("BorderBrush")));
        void Add(string label,Action action,bool enabled=true){var item=new System.Windows.Forms.ToolStripMenuItem(label){Enabled=enabled};item.Click+=(_,_)=>action();menu.Items.Add(item);}
        Add("MiniDesk",show);Add(Text.F("TrayStatus",text),()=>{},false);menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        Add(Text.T("ShowWindow"),show);Add(Text.T("ConnectDefault"),connectDefault,canConnectDefault());Add(Text.T("DisconnectAll"),disconnectAll,canDisconnectAll());menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());Add(Text.T("Settings"),settings);Add(Text.T("OpenLogs"),logs);menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());Add(Text.T("Exit"),exit);
    }
    public void Update()=>Rebuild();
    public void Dispose(){Text.Current.LanguageChanged-=Rebuild;icon.Visible=false;icon.Dispose();menu.Dispose();foreach(var image in brandIcons.Values)image.Dispose();}
    sealed class TrayColors(System.Drawing.Color surface,System.Drawing.Color hover,System.Drawing.Color border) : System.Windows.Forms.ProfessionalColorTable
    {public override System.Drawing.Color ToolStripDropDownBackground=>surface;public override System.Drawing.Color ImageMarginGradientBegin=>surface;public override System.Drawing.Color ImageMarginGradientMiddle=>surface;public override System.Drawing.Color ImageMarginGradientEnd=>surface;public override System.Drawing.Color MenuItemSelected=>hover;public override System.Drawing.Color MenuItemBorder=>border;public override System.Drawing.Color MenuBorder=>border;}
}
