using System.IO;
using System.Collections.ObjectModel;
using MiniDesk.App.Services;
using MiniDesk.Core;
using MiniDesk.Core.Connections;
using MiniDesk.Core.Localization;
using MiniDesk.Windows.Security;
namespace MiniDesk.App.ViewModels;

/// <summary>Connection CRUD. The editor window edits a draft copy (BeginEdit / BeginNew) that is validated and saved atomically
/// (SaveDraftAsync); the top-bar strip duplicates, deletes or sets the default per profile. Open sessions keep their own snapshot.</summary>
public sealed class ConnectionsViewModel : ObservableObject
{
    readonly ConnectionStore store;readonly FileLog log;readonly UserDialogs dialogs;
    readonly List<AsyncCommand> commands=[];
    ConnectionConfiguration configuration=new();
    ConnectionProfile? selected;ConnectionProfile draft=ConnectionStore.CreateSample();
    string status="";bool busy,isNew;
    public ConnectionsViewModel(ConnectionStore store,FileLog log,UserDialogs dialogs)
    {
        this.store=store;this.log=log;this.dialogs=dialogs;
        AsyncCommand Command(Func<Task> action,Func<bool>? allowed=null){var c=new AsyncCommand(()=>Guard(action),()=>!busy&&(allowed?.Invoke()??true));commands.Add(c);return c;}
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
    /// <summary>The profile the editor draft came from (a not-yet-saved profile in create mode).</summary>
    public ConnectionProfile? SelectedConnection=>selected;
    /// <summary>True while the editor creates a connection that is not in connections.json yet.</summary>
    public bool IsNew=>isNew;
    public bool CanAdd=>Connections.Count<ConnectionStore.MaxConnections;
    /// <summary>Editable copy of the selected connection. Never shared with an open session.</summary>
    public ConnectionProfile Draft=>draft;
    public bool IsDirty=>selected!=null&&(isNew||!draft.Equals(selected));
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
    public AsyncCommand SetPasswordCommand {get;}public AsyncCommand ClearPasswordCommand {get;}
    public event Action? ConnectionsChanged;
    public async Task LoadAsync(CancellationToken token)
    {
        configuration=await store.LoadAsync(token);
        Connections.Clear();foreach(var p in configuration.Connections)Connections.Add(p);
        Select(Connections.FirstOrDefault(p=>p.Id==configuration.DefaultConnectionId)??Connections[0]);
        if(store.LoadError!=null){Status=Text.F("ConnectionsLoadFailed",store.LoadError);log.Write("Warning","Connections",$"connections.json unreadable; defaults used; backup={(store.CorruptBackup!=null)}");}
        Raise(nameof(DefaultConnectionName));Raise(nameof(Groups));ConnectionsChanged?.Invoke();
    }
    void Select(ConnectionProfile? profile)
    {
        if(profile==null)return;
        selected=profile;draft=ConnectionStore.Snapshot(profile);
        Raise(nameof(SelectedConnection));RaiseDraft();
    }
    /// <summary>Editor: starts editing a copy of the saved profile with this id.</summary>
    public void BeginEdit(ConnectionProfile profile)
    {
        isNew=false;Status="";
        Select(Connections.FirstOrDefault(c=>c.Id==profile.Id)??profile);Raise(nameof(IsNew));
    }
    /// <summary>Editor: starts a new, unsaved connection. False when the connection limit is reached.</summary>
    public bool BeginNew()
    {
        if(!CanAdd){Status=Text.T("ConnectionLimitReached");return false;}
        isNew=true;Status="";
        Select(new ConnectionProfile{Name=Text.T("NewConnectionName"),Group=DefaultConnection?.Group??""});Raise(nameof(IsNew));
        return true;
    }
    /// <summary>Editor Save: validates and persists the draft. True only when it was saved (the editor then closes).</summary>
    public async Task<bool> SaveDraftAsync()
    {
        if(busy)return false;busy=true;Refresh();
        try {return await SaveAsync();}
        catch(Exception e){Status=Text.Error(e);log.Write("Error","Connections",e.Message,e.HResult);return false;}
        finally{busy=false;Refresh();}
    }
    /// <summary>Editor Cancel/Esc/X: true when the draft may be dropped (unchanged, or the user agreed to discard it).</summary>
    public bool ConfirmDiscard()=>!IsDirty||dialogs.Confirm(Text.T("DiscardConnectionChanges"));
    public Task<ConnectionProfile?> DuplicateAsync(ConnectionProfile profile)=>Run(()=>DuplicateCoreAsync(profile));
    public Task<ConnectionProfile?> DeleteAsync(ConnectionProfile profile)=>Run(()=>DeleteCoreAsync(profile));
    public Task<ConnectionProfile?> SetDefaultAsync(ConnectionProfile profile)=>Run(async()=>
    {
        var saved=Connections.FirstOrDefault(c=>c.Id==profile.Id);if(saved==null)return null;
        string old=configuration.DefaultConnectionId;configuration.DefaultConnectionId=saved.Id;
        try {await PersistAsync();} catch {configuration.DefaultConnectionId=old;throw;}
        Raise(nameof(IsDefault));Raise(nameof(DefaultConnectionName));
        return saved;
    });
    async Task<ConnectionProfile?> Run(Func<Task<ConnectionProfile?>> action)
    {
        if(busy)return null;busy=true;Refresh();
        try {return await action();}
        catch(Exception e){Status=Text.Error(e);log.Write("Error","Connections",e.Message,e.HResult);return null;}
        finally{busy=false;Refresh();}
    }
    void RaiseDraft()
    {
        foreach(string name in new[]{nameof(Draft),nameof(Host),nameof(ShowLoopbackHint),nameof(HasSavedPassword),nameof(PasswordState),nameof(BridgeTokenState),nameof(IsDirty),nameof(IsDefault),nameof(CanAdd)})Raise(name);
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
        Status=Text.T("Saved");Raise(nameof(Groups));Raise(nameof(CanAdd));ConnectionsChanged?.Invoke();
    }
    async Task<bool> SaveAsync()
    {
        if(selected==null)return false;
        var candidate=ConnectionStore.Snapshot(draft);
        try {ConnectionStore.ValidateProfile(candidate);}
        catch(InvalidDataException e){Status=Text.F("ConnectionInvalid",e.Message);return false;}
        if(isNew)
        {
            if(!CanAdd){Status=Text.T("ConnectionLimitReached");return false;}
            Connections.Add(candidate);
            try {await PersistAsync();} catch {Connections.Remove(candidate);throw;}
            isNew=false;Raise(nameof(IsNew));
        }
        else
        {
            int index=Connections.ToList().FindIndex(c=>c.Id==selected.Id);
            if(index<0){Status=Text.T("ConnectionMissing");return false;}
            var previous=Connections[index];
            Connections[index]=candidate;
            try {await PersistAsync();}
            catch {Connections[index]=previous;throw;}
        }
        Select(candidate);
        if(ConnectionStore.NeedsLoopbackHint(candidate.Host))Status=Text.T("SavedWithLoopbackHint");
        return true;
    }
    async Task<ConnectionProfile?> DuplicateCoreAsync(ConnectionProfile profile)
    {
        var source=Connections.FirstOrDefault(c=>c.Id==profile.Id);
        if(source==null||!CanAdd)return null;
        var copy=ConnectionStore.Duplicate(source,(source.Name+Text.T("CopySuffix")) is var name&&name.Length>80?name[..80]:name);
        Connections.Add(copy);
        try {await PersistAsync();} catch {Connections.Remove(copy);throw;}
        Status=Text.T("DuplicateNoPassword");
        return copy;
    }
    async Task<ConnectionProfile?> DeleteCoreAsync(ConnectionProfile profile)
    {
        var removed=Connections.FirstOrDefault(c=>c.Id==profile.Id);
        if(removed==null||Connections.Count<=1||!dialogs.Confirm(Text.F("ConfirmDeleteConnection",removed.Name)))return null;
        int index=Connections.IndexOf(removed);
        Connections.Remove(removed);
        string oldDefault=configuration.DefaultConnectionId;
        if(configuration.DefaultConnectionId==removed.Id)configuration.DefaultConnectionId=Connections[0].Id;
        try {await PersistAsync();}
        catch {Connections.Insert(index,removed);configuration.DefaultConnectionId=oldDefault;throw;}
        if(ReferenceEquals(selected,removed))Select(DefaultConnection??Connections[0]);
        Raise(nameof(DefaultConnectionName));
        return removed;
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
