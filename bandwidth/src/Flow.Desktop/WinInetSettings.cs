using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Flow.Desktop;

internal sealed record ProxySnapshot(int Flags, string Server, string Bypass, string Pac);
internal interface IProxySettings
{
    ProxySnapshot Read();
    void Write(int flags, string server);
}

internal sealed class WinInetSettings : IProxySettings
{
    [StructLayout(LayoutKind.Sequential)] struct Option { public uint Key; public nint Value; }
    [StructLayout(LayoutKind.Sequential)] struct List { public int Size; public nint Connection; public uint Count, Error; public nint Items; }
    [DllImport("wininet.dll", EntryPoint="InternetQueryOptionW", SetLastError=true)]
    static extern bool Query(nint internet, int option, ref List list, ref int size);
    [DllImport("wininet.dll", EntryPoint="InternetSetOptionW", SetLastError=true)]
    static extern bool Set(nint internet, int option, ref List list, int size);
    [DllImport("wininet.dll", EntryPoint="InternetSetOptionW", SetLastError=true)]
    static extern bool Notify(nint internet, int option, nint data, int size);
    [DllImport("kernel32.dll")] static extern nint GlobalFree(nint buffer);

    static List Options(params Option[] options)
    {
        if (IntPtr.Size != 8) throw new PlatformNotSupportedException("此功能需要 64 位 Windows。");
        int stride = Marshal.SizeOf<Option>();
        var list = new List { Size=Marshal.SizeOf<List>(), Count=(uint)options.Length, Items=Marshal.AllocHGlobal(stride * options.Length) };
        for (int i=0; i<options.Length; i++) Marshal.StructureToPtr(options[i], list.Items + i*stride, false);
        return list;
    }
    static nint Value(List list, int index) => Marshal.PtrToStructure<Option>(list.Items + index*Marshal.SizeOf<Option>()).Value;
    public ProxySnapshot Read()
    {
        // Microsoft recommends querying FLAGS_UI and restoring with FLAGS.
        var list=Options(new Option{Key=10},new Option{Key=2},new Option{Key=3},new Option{Key=4});
        try
        {
            int size=list.Size;
            if (!Query(0,75,ref list,ref size)) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取 Windows 用户代理设置。");
            string Text(int i) => Marshal.PtrToStringUni(Value(list,i)) ?? "";
            return new((int)Value(list,0),Text(1),Text(2),Text(3));
        }
        finally
        {
            for(int i=1;i<4;i++) { var ptr=Value(list,i); if(ptr!=0) GlobalFree(ptr); }
            Marshal.FreeHGlobal(list.Items);
        }
    }
    public void Write(int flags,string server)
    {
        nint text=Marshal.StringToHGlobalUni(server);
        var list=Options(new Option{Key=1,Value=flags},new Option{Key=2,Value=text});
        try
        {
            if (!Set(0,75,ref list,list.Size)) throw new Win32Exception(Marshal.GetLastWin32Error(),"Windows 未接受用户代理设置。");
            if (!Notify(0,39,0,0) || !Notify(0,37,0,0))
                throw new Win32Exception(Marshal.GetLastWin32Error(),"代理已写入，但 Windows 未确认刷新。");
        }
        finally { Marshal.FreeHGlobal(text); Marshal.FreeHGlobal(list.Items); }
    }
}
