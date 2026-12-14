using System.IO;
using System.Collections.ObjectModel;
using MiniDesk.App.Services;
using MiniDesk.Core;
using MiniDesk.Core.Connections;
using MiniDesk.Core.Localization;
using MiniDesk.Windows.Security;
namespace MiniDesk.App.ViewModels;

/// <summary>Connection CRUD. Edits happen on a draft copy and are validated + saved atomically; open sessions keep their own snapshot.</summary>
public sealed class ConnectionsViewModel : ObservableObject
{
    readonly ConnectionStore store;readonly FileLog log;readonly UserDialogs dialogs;
    readonly List<AsyncCommand> commands=[];
    ConnectionConfiguration configuration=new();
    ConnectionProfile? selected;ConnectionProfile draft=ConnectionStore.CreateSample();
    string status="";bool busy;
    public ConnectionsViewModel(ConnectionStore store,FileLog log,UserDialogs dialogs)
    {
        this.store=store;this.log=log;this.dialogs=dialogs;
        AsyncCommand Command(Func<Task> action,Func<bool>? allowed=null){var c=new AsyncCommand(()=>Guard(action),()=>!busy&&(allowed?.Invoke()??true));commands.Add(c);return c;}
        NewCommand=Command(NewAsync,()=>Connections.Count<ConnectionStore.MaxConnections);
        DuplicateCommand=Command(DuplicateAsync,()=>selected!=null&&Connections.Count<ConnectionStore.MaxConnections);
        DeleteCommand=Command(DeleteAsync,()=>selected!=null&&Connections.Count>1);
        DefaultCommand=Command(async()=>{if(selected==null)return;configuration.DefaultConnectionId=selected.Id;await PersistAsync();Raise(nameof(IsDefault));Raise(nameof(DefaultConnectionName));},()=>selected!=null);
        SaveCommand=Command(SaveAsync,()=>selected!=null);
        RevertCommand=Command(()=>{Select(selected);Status="";return Task.CompletedTask;},()=>selected!=null);
        SetPasswordCommand=Command(SetPasswordAsync,()=>selected!=null);
        ClearPasswordCommand=Command(()=>{Draft.CredentialMode=ConnectionStore.PromptCredentials;Draft.EncryptedPassword=null;RaiseDraft();Status=Text.T("PasswordClearedUnsaved");return Task.CompletedTask;},()=>Draft.HasSavedPassword);
        SetBridgeTokenCommand=Command(SetBridgeTokenAsync,()=>selected!=null);
        ClearBridgeTokenCommand=Command(()=>{Draft.EncryptedBridgeToken=null;RaiseDraft();Status=Text.T("BridgeTokenClearedUnsaved");return Task.CompletedTask;},()=>Draft.HasBridgeToken);
    }
    public AsyncCommand SetBridgeTokenCommand {get;}public AsyncCommand ClearBridgeTokenCommand {get;}
    public string BridgeTokenState=>Text.T(draft.HasBridgeToken?"BridgeTokenSaved":"BridgeTokenMissing");
    /// <summary>Stores the receiver's shared secret as DPAPI ciphertext (distinct purpose); the plaintext buffer is cleared.</summary>
    Task SetBridgeTokenAsync()
    {
        char[]? secret=dialogs.Password(Text.T("SetBridgeToken"),Text.F("BridgeTokenPrompt",draft.Name));
        if(secret==null)return Task.CompletedTask;
        try
        {
            if(!MiniDesk.Core.Input.RelativeMouseProtocol.IsValidToken(secret)){Status=Text.T("BridgeTokenInvalid");return Task.CompletedTask;}
            draft.EncryptedBridgeToken=CredentialVault.Protect(secret,CredentialVault.RelativeMouseTokenPurpose);
        }
        finally {Array.Clear(secret);}
        RaiseDraft();Status=Text.T("BridgeTokenStoredUnsaved");
        return Task.CompletedTask;
    }
    public ObservableCollection<ConnectionProfile> Connections {get;}=[];
    public string? LoadError=>store.LoadError;
    public ConnectionProfile? SelectedConnection
    {
        get=>selected;
        set
        {
            if(value==null||ReferenceEquals(value,selected))return;
            if(IsDirty&&!dialogs.Confirm(Text.T("DiscardConnectionChanges"))){Raise();return;}
            Select(value);
        }
    }
    /// <summary>Editable copy of the selected connection. Never shared with an open session.</summary>
    public ConnectionProfile Draft=>draft;
    public bool IsDirty=>selected!=null&&!draft.Equals(selected);
    public bool IsDefault=>selected?.Id==configuration.DefaultConnectionId;
    public string DefaultConnectionName=>Connections.FirstOrDefault(p=>p.Id==configuration.DefaultConnectionId)?.Name??"";
    public ConnectionProfile? DefaultConnection=>Connections.FirstOrDefault(p=>p.Id==configuration.DefaultConnectionId);
    public string Host
    {
        get=>draft.Host;
        set{draft.Host=(value??"").Trim();Raise();Raise(nameof(ShowLoopbackHint));}
    }
    public bool ShowLoopbackHint=>ConnectionStore.NeedsLoopbackHint(draft.Host);
    public bool HasSavedPassword=>draft.HasSavedPassword;
    public string PasswordState=>Text.T(draft.HasSavedPassword?"PasswordSaved":"PasswordPrompt");
    public string[] Groups=>Connections.Select(c=>c.Group).Where(g=>g.Length>0).Distinct(StringComparer.CurrentCultureIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
    public string Status {get=>status;private set=>Set(ref status,value);}
    public LocalizedValue[] ScaleModes {get;}=[new("Fit","ModeFit"),new("Actual","ModeActual"),new("Fill","ModeFill"),new("Dynamic","ModeDynamic")];
    public LocalizedValue[] AudioModes {get;}=[new("mute","AudioMute"),new("local","AudioLocal"),new("remote","AudioRemote")];
    public LocalizedValue[] KeyboardHookModes {get;}=[new(1,"KeyboardRemote"),new(2,"KeyboardFullscreen"),new(0,"KeyboardLocal")];
    public LocalizedValue[] AuthenticationLevels {get;}=[new(2,"AuthWarn"),new(1,"AuthRequire"),new(0,"AuthIgnore")];
    public AsyncCommand NewCommand {get;}public AsyncCommand DuplicateCommand {get;}public AsyncCommand DeleteCommand {get;}public AsyncCommand DefaultCommand {get;}
    public AsyncCommand SaveCommand {get;}public AsyncCommand RevertCommand {get;}public AsyncCommand SetPasswordCommand {get;}public AsyncCommand ClearPasswordCommand {get;}
    public event Action? ConnectionsChanged;
    public async Task LoadAsync(CancellationToken token)
    {
        configuration=await store.LoadAsync(token);
        Connections.Clear();foreach(var p in configuration.Connections)Connections.Add(p);
        Select(Connections.FirstOrDefault(p=>p.Id==configuration.DefaultConnectionId)??Connections[0]);
        if(store.LoadError!=null){Status=Text.F("ConnectionsLoadFailed",store.LoadError);log.Write("Warning","Connections",$"connections.json unreadable; defaults used; backup={(store.CorruptBackup!=null)}");}
        Raise(nameof(DefaultConnectionName));Raise(nameof(Groups));ConnectionsChanged?.Invoke();
    }
    public void Select(ConnectionProfile? profile)
    {
        if(profile==null)return;
        selected=profile;draft=ConnectionStore.Snapshot(profile);
        Raise(nameof(SelectedConnection));RaiseDraft();
    }
    void RaiseDraft()
    {
        foreach(string name in new[]{nameof(Draft),nameof(Host),nameof(ShowLoopbackHint),nameof(HasSavedPassword),nameof(PasswordState),nameof(BridgeTokenState),nameof(IsDirty),nameof(IsDefault)})Raise(name);
        foreach(var command in commands)command.Refresh();
    }
    async Task Guard(Func<Task> action)
    {
        if(busy)return;busy=true;Refresh();
        try{await action();}
        catch(Exception e){Status=Text.Error(e);log.Write("Error","Connections",e.Message,e.HResult);}
        finally{busy=false;Refresh();}
    }
    void Refresh(){foreach(var command in commands)command.Refresh();}
    async Task PersistAsync()
    {
        configuration.Connections=[..Connections];
        await store.SaveAsync(configuration);
        Status=Text.T("Saved");Raise(nameof(Groups));ConnectionsChanged?.Invoke();
    }
    async Task SaveAsync()
    {
        if(selected==null)return;
        var candidate=ConnectionStore.Snapshot(draft);
        try {ConnectionStore.ValidateProfile(candidate);}
        catch(InvalidDataException e){Status=Text.F("ConnectionInvalid",e.Message);return;}
        int index=Connections.IndexOf(selected);
        var previous=selected;
        Connections[index]=candidate;
        try {await PersistAsync();}
        catch {Connections[index]=previous;throw;}
        Select(candidate);
        if(ConnectionStore.NeedsLoopbackHint(candidate.Host))Status=Text.T("SavedWithLoopbackHint");
    }
    async Task NewAsync()
    {
        if(IsDirty&&!dialogs.Confirm(Text.T("DiscardConnectionChanges")))return;
        var profile=new ConnectionProfile{Name=Text.T("NewConnectionName"),Group=selected?.Group??""};
        Connections.Add(profile);
        try {await PersistAsync();} catch {Connections.Remove(profile);throw;}
        Select(profile);
    }
    async Task DuplicateAsync()
    {
        if(selected==null)return;
        var copy=ConnectionStore.Duplicate(selected,(selected.Name+Text.T("CopySuffix")) is var name&&name.Length>80?name[..80]:name);
        Connections.Add(copy);
        try {await PersistAsync();} catch {Connections.Remove(copy);throw;}
        Select(copy);Status=Text.T("DuplicateNoPassword");
    }
    async Task DeleteAsync()
    {
        if(selected==null||Connections.Count<=1||!dialogs.Confirm(Text.F("ConfirmDeleteConnection",selected.Name)))return;
        var removed=selected;int index=Connections.IndexOf(removed);
        Connections.Remove(removed);
        string oldDefault=configuration.DefaultConnectionId;
        if(configuration.DefaultConnectionId==removed.Id)configuration.DefaultConnectionId=Connections[0].Id;
        try {await PersistAsync();}
        catch {Connections.Insert(index,removed);configuration.DefaultConnectionId=oldDefault;throw;}
        Select(Connections[Math.Min(index,Connections.Count-1)]);Raise(nameof(DefaultConnectionName));
    }
    Task SetPasswordAsync()
    {
        char[]? secret=dialogs.Password(Text.T("SetPassword"),Text.F("PasswordPromptFor",draft.Username.Length>0?draft.Username:Text.T("UnnamedUser"),draft.Endpoint));
        if(secret==null)return Task.CompletedTask;
        try
        {
            if(secret.Length==0){Status=Text.T("PasswordEmpty");return Task.CompletedTask;}
            draft.EncryptedPassword=CredentialVault.Protect(secret,CredentialVault.RdpPasswordPurpose);
            draft.CredentialMode=ConnectionStore.SavedCredentials;
        }
        finally {Array.Clear(secret);}
        RaiseDraft();Status=Text.T("PasswordStoredUnsaved");
        return Task.CompletedTask;
    }
    /// <summary>Persists a detached window position for a connection without touching any other field.</summary>
    public async Task UpdatePlacementAsync(string id,DesktopWindowPlacement placement)
    {
        int index=Connections.ToList().FindIndex(c=>c.Id==id);
        if(index<0)return;
        var updated=Connections[index] with {Window=placement};
        bool wasSelected=ReferenceEquals(selected,Connections[index]);
        Connections[index]=updated;
        if(wasSelected){selected=updated;draft.Window=placement with {};}
        configuration.Connections=[..Connections];
        try {await store.SaveAsync(configuration);}
        catch(Exception e){log.Write("Warning","Connections",$"Window placement not saved: {e.Message}",e.HResult);}
    }
    public void OnLanguage(){foreach(var option in ScaleModes.Concat(AudioModes).Concat(KeyboardHookModes).Concat(AuthenticationLevels))option.Refresh();Raise(nameof(PasswordState));Raise(nameof(BridgeTokenState));}
}
