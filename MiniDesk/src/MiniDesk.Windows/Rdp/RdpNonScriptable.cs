using System.Runtime.InteropServices;
namespace MiniDesk.Windows.Rdp;

/// <summary>
/// Direct vtable calls into the IUnknown-only (non-scriptable) RDP interfaces. Slot numbers were read from the
/// mstscax.dll type library (oVft / pointer size) and are verified by RdpSettingsTests against the real control.
/// Calling the slot directly lets the password travel char[] -> BSTR -> ZeroFreeBSTR without a managed string.
/// </summary>
internal static unsafe class RdpNonScriptable
{
    internal static readonly Guid TscNonScriptable=new("C1E6743A-41C1-4A74-832A-0DD06C1C7A0E");
    internal static readonly Guid ClientNonScriptable=new("2F079C4C-87B2-4AFD-97AB-20CDB43038AE");
    internal static readonly Guid ClientNonScriptable3=new("B3378D90-0728-45C7-8ED7-B6159FB92219");
    internal static readonly Guid ClientNonScriptable5=new("4F6996D5-D7B1-412C-B0FF-063718566907");
    const int ClearTextPasswordPut=3;          // IMsTscNonScriptable
    // IMsRdpClientNonScriptable : IMsTscNonScriptable (slots 3..12). Read from C:\Windows\System32\mstscax.dll:
    // slot 13 NotifyRedirectDeviceChange(wParam,lParam), slot 14 SendKeys(numKeys,pbArrayKeyUp,plKeyData).
    const int SendKeysSlot=14;
    internal const int MaxSendKeys=20;
    const int PromptForCredentialsPut=19;      // IMsRdpClientNonScriptable3
    const int PromptForCredentialsGet=20;
    const int AllowPromptingPut=63;            // IMsRdpClientNonScriptable5
    const int AllowPromptingGet=64;
    [DllImport("oleaut32.dll",ExactSpelling=true)]
    static extern nint SysAllocStringLen(char* text,uint length);
    internal static void SetClearTextPassword(object control,ReadOnlySpan<char> password)
    {
        nint bstr;
        fixed(char* text=password)bstr=SysAllocStringLen(text,(uint)password.Length);
        if(bstr==0)throw new OutOfMemoryException("SysAllocStringLen");
        try {Invoke(control,TscNonScriptable,iface=>((delegate* unmanaged[Stdcall]<nint,nint,int>)Slot(iface,ClearTextPasswordPut))(iface,bstr));}
        finally {Marshal.ZeroFreeBSTR(bstr);}
    }
    internal static void SetPromptForCredentials(object control,bool value)
        =>Invoke(control,ClientNonScriptable3,iface=>((delegate* unmanaged[Stdcall]<nint,short,int>)Slot(iface,PromptForCredentialsPut))(iface,value?(short)-1:(short)0));
    internal static bool GetPromptForCredentials(object control)=>GetBool(control,ClientNonScriptable3,PromptForCredentialsGet);
    internal static void SetAllowPromptingForCredentials(object control,bool value)
        =>Invoke(control,ClientNonScriptable5,iface=>((delegate* unmanaged[Stdcall]<nint,short,int>)Slot(iface,AllowPromptingPut))(iface,value?(short)-1:(short)0));
    internal static bool GetAllowPromptingForCredentials(object control)=>GetBool(control,ClientNonScriptable5,AllowPromptingGet);
    /// <summary>
    /// IMsRdpClientNonScriptable::SendKeys on the base interface (Microsoft reports the versioned NonScriptable8
    /// entry point is unreliable on Windows 11). keyUp → VARIANT_BOOL (-1 up, 0 down); keyData entries are
    /// WM_KEYDOWN-style lParams (see RemoteKeySequence). The control delivers them as one atomic sequence.
    /// </summary>
    internal static void SendKeys(object control,ReadOnlySpan<bool> keyUp,ReadOnlySpan<int> keyData)
    {
        if(keyUp.Length!=keyData.Length)throw new ArgumentException("keyUp and keyData lengths differ.");
        if(keyUp.Length is < 1 or > MaxSendKeys)throw new ArgumentOutOfRangeException(nameof(keyUp),"SendKeys accepts 1..20 keys.");
        short[] up=new short[keyUp.Length];
        for(int i=0;i<up.Length;i++)up[i]=keyUp[i]?(short)-1:(short)0;
        SendKeysUnchecked(control,up,keyData.ToArray());
    }
    /// <summary>No local validation: tests use it to prove the slot is bound by provoking the control's own E_INVALIDARG.</summary>
    internal static void SendKeysUnchecked(object control,short[] keyUp,int[] keyData)
        =>Invoke(control,ClientNonScriptable,iface=>
        {
            fixed(short* up=keyUp)fixed(int* data=keyData)
                return ((delegate* unmanaged[Stdcall]<nint,int,short*,int*,int>)Slot(iface,SendKeysSlot))(iface,keyData.Length,up,data);
        });
    static bool GetBool(object control,Guid iid,int slot)
    {
        short value=0;
        Invoke(control,iid,iface=>{short result;int hr=((delegate* unmanaged[Stdcall]<nint,short*,int>)Slot(iface,slot))(iface,&result);value=result;return hr;});
        return value!=0;
    }
    static nint Slot(nint iface,int slot)=>(*(nint**)iface)[slot];
    static void Invoke(object control,Guid iid,Func<nint,int> call)
    {
        nint unknown=Marshal.GetIUnknownForObject(control),iface=0;
        try
        {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown,in iid,out iface));
            Marshal.ThrowExceptionForHR(call(iface));
        }
        finally {if(iface!=0)Marshal.Release(iface);Marshal.Release(unknown);}
    }
}
