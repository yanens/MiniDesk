using System.Runtime.InteropServices;
namespace MiniDesk.Windows.Rdp;
internal static class RdpComSupport
{
    internal static readonly Guid Client9=new("28904001-04B6-436C-A55B-0AF1A0883DC9");
    internal static bool HasInterface(object control,Guid iid)
    {
        nint unknown=Marshal.GetIUnknownForObject(control),result=0;
        try {return Marshal.QueryInterface(unknown,in iid,out result)>=0;}
        finally {if(result!=0)Marshal.Release(result);Marshal.Release(unknown);}
    }
}
internal sealed class RdpOperationException : Exception
{
    internal RdpOperationException(string step,Exception cause)
        : base($"RDP {step} 失败: {cause.Message} (HRESULT=0x{cause.HResult:X8})",cause) { HResult=cause.HResult; }
}
[ComImport, Guid("302D8188-0052-4807-806A-362B628F9AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMsRdpExtendedSettings
{
    void Put([MarshalAs(UnmanagedType.BStr)] string name, [In, MarshalAs(UnmanagedType.Struct)] ref object value);
    [return: MarshalAs(UnmanagedType.Struct)] object Get([MarshalAs(UnmanagedType.BStr)] string name);
}
