// Raw DDC/CI transfers through the graphics driver: AMD (atiadlxx.dll) and NVIDIA (nvapi64.dll).
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

// One connected display. Dispose of the driver, not the link.
public interface ILink
{
    string Driver { get; }
    void Send(byte[] msg);      // whole packet, starting with the monitor's address 6E
    byte[] Read(int n);
}

public static class Edid
{
    // manufacturer GBT, product 0x4800
    public static bool IsFO48U(byte[] e) { return e.Length >= 12 && e[8] == 0x1C && e[9] == 0x54 && e[10] == 0x00 && e[11] == 0x48; }
}

public class Amd : IDisposable
{
    const string Dll = "atiadlxx.dll";
    delegate IntPtr MallocCb(int size);
    [DllImport(Dll)] static extern int ADL_Main_Control_Create(MallocCb cb, int connectedOnly);
    [DllImport(Dll)] static extern int ADL_Main_Control_Destroy();
    [DllImport(Dll)] static extern int ADL_Adapter_NumberOfAdapters_Get(out int n);
    [DllImport(Dll)] static extern int ADL_Display_DisplayInfo_Get(int adapter, out int n, out IntPtr info, int force);
    [DllImport(Dll)] static extern int ADL_Display_EdidData_Get(int adapter, int display, IntPtr edid);
    [DllImport(Dll)] static extern int ADL_Display_DDCBlockAccess_Get(int adapter, int display, int option, int cmd, int sendLen, byte[] send, ref int recvLen, byte[] recv);
    const int InfoSize = 552, EdidSize = 288;      // ADLDisplayInfo, ADLDisplayEDIDData
    static readonly MallocCb Malloc = Marshal.AllocHGlobal;

    class Link : ILink
    {
        public int A, D;
        public string Driver { get { return "AMD"; } }
        public void Send(byte[] msg)
        {
            int zero = 0, rc = ADL_Display_DDCBlockAccess_Get(A, D, 0, 0, msg.Length, msg, ref zero, null);
            if (rc != 0) throw new DdcException("the AMD driver could not send the command (error " + rc + ")");
        }
        public byte[] Read(int n)
        {
            var r = new byte[n]; int rc = ADL_Display_DDCBlockAccess_Get(A, D, 0, 0, 1, new byte[] { 0x6F }, ref n, r);
            if (rc != 0) throw new DdcException("the AMD driver could not read a reply (error " + rc + ")");
            return r;
        }
    }

    // null when there is no AMD driver
    public static Amd Open()
    {
        try { return ADL_Main_Control_Create(Malloc, 1) == 0 ? new Amd() : null; } catch (DllNotFoundException) { return null; }
    }
    public List<ILink> Find()
    {
        int adapters; ADL_Adapter_NumberOfAdapters_Get(out adapters);
        var seen = new HashSet<string>(); var found = new List<ILink>();
        for (int a = 0; a < adapters; a++)
        {
            int n; IntPtr info;
            if (ADL_Display_DisplayInfo_Get(a, out n, out info, 0) != 0 || info == IntPtr.Zero) continue;
            for (int i = 0; i < n; i++)
            {
                int logical = Marshal.ReadInt32(info, i * InfoSize), owner = Marshal.ReadInt32(info, i * InfoSize + 8);
                int flags = Marshal.ReadInt32(info, i * InfoSize + InfoSize - 4);
                if (owner != a || (flags & 1) == 0 || !Edid.IsFO48U(ReadEdid(a, logical))) continue;   // connected FO48U only
                if (seen.Add(a + "/" + logical)) found.Add(new Link { A = a, D = logical });
            }
            Marshal.FreeHGlobal(info);
        }
        return found;
    }
    static byte[] ReadEdid(int a, int d)
    {
        IntPtr p = Marshal.AllocHGlobal(EdidSize);
        try
        {
            for (int i = 0; i < EdidSize; i += 4) Marshal.WriteInt32(p, i, 0);
            Marshal.WriteInt32(p, 0, EdidSize);
            var e = new byte[128]; if (ADL_Display_EdidData_Get(a, d, p) != 0) return new byte[0];
            Marshal.Copy(IntPtr.Add(p, 16), e, 0, e.Length); return e;
        }
        finally { Marshal.FreeHGlobal(p); }
    }
    public void Dispose() { ADL_Main_Control_Destroy(); }
}

// Function numbers and structures are from NVIDIA's published headers (github.com/NVIDIA/nvapi).
public class Nvidia : IDisposable
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvapi64.dll", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr nvapi_QueryInterface(uint id);
    public static Func<uint, IntPtr> Lookup = nvapi_QueryInterface;      // the test puts a simulated driver here

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct I2c   // NV_I2C_INFO_V3
    {
        public uint Version, DisplayMask; public byte IsDdc, Address; public IntPtr Reg; public uint RegSize;
        public IntPtr Data; public uint Size, OldSpeed; public int Speed; public byte Port; public uint PortSet;
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int FVoid();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int FGpus([In, Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 64)] IntPtr[] gpus, out uint n);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int FDisplays(IntPtr gpu, IntPtr ids, ref uint n, uint flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int FOutput(uint display, out IntPtr gpu, out uint output);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int FEdid(IntPtr gpu, uint output, IntPtr edid);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int FI2c(IntPtr gpu, ref I2c info);

    static T Function<T>(uint id) where T : class
    {
        IntPtr p = Lookup(id); if (p == IntPtr.Zero) throw new DdcException("this NVIDIA driver lacks a needed function (" + id.ToString("X8") + "); update the driver");
        return (T)(object)Marshal.GetDelegateForFunctionPointer(p, typeof(T));
    }
    FI2c read, write; FVoid unload;

    class Link : ILink
    {
        public Nvidia Nv; public IntPtr Gpu; public uint Output;
        public string Driver { get { return "NVIDIA"; } }
        void Transfer(FI2c f, byte[] reg, byte[] data, string what)
        {
            GCHandle d = GCHandle.Alloc(data, GCHandleType.Pinned), r = GCHandle.Alloc(reg, GCHandleType.Pinned);
            try
            {
                var i = new I2c { Version = (uint)Marshal.SizeOf(typeof(I2c)) | 3 << 16, DisplayMask = Output, IsDdc = 1, Address = 0x6E, OldSpeed = 0xFFFF,
                    Reg = reg == null ? IntPtr.Zero : r.AddrOfPinnedObject(), RegSize = reg == null ? 0 : (uint)reg.Length, Data = d.AddrOfPinnedObject(), Size = (uint)data.Length };
                int rc = f(Gpu, ref i); if (rc != 0) throw new DdcException("the NVIDIA driver could not " + what + " (error " + rc + ")");
            }
            finally { d.Free(); r.Free(); }
        }
        // The driver sends the address itself. 51 goes in the register field, which puts the same bytes on the wire.
        public void Send(byte[] msg)
        {
            var body = new byte[msg.Length - 2]; Array.Copy(msg, 2, body, 0, body.Length);
            Transfer(Nv.write, new[] { msg[1] }, body, "send the command");
        }
        public byte[] Read(int n) { var r = new byte[n]; Transfer(Nv.read, null, r, "read a reply"); return r; }
    }

    // null when there is no NVIDIA driver or card
    public static Nvidia Open()
    {
        try
        {
            if (Function<FVoid>(0x0150E828)() != 0) return null;
            var n = new Nvidia { unload = Function<FVoid>(0xD22BDD7E) };
            try { n.read = Function<FI2c>(0x2FDE12C5); n.write = Function<FI2c>(0xE812EB07); return n; } catch { n.Dispose(); throw; }
        }
        catch (DllNotFoundException) { return null; }
    }
    public List<ILink> Find()
    {
        var found = new List<ILink>(); var gpus = new IntPtr[64]; uint count;
        if (Function<FGpus>(0xE5AC921F)(gpus, out count) != 0) return found;
        var displays = Function<FDisplays>(0x0078DBA2); var output = Function<FOutput>(0x112BA1A5); var edid = Function<FEdid>(0x37D32E69);
        const int IdSize = 16, EdidSize = 272;     // NV_GPU_DISPLAYIDS, NV_EDID_V3
        for (int g = 0; g < count; g++)
        {
            uint n = 0; if (displays(gpus[g], IntPtr.Zero, ref n, 0) != 0 || n == 0) continue;
            IntPtr ids = Marshal.AllocHGlobal((int)n * IdSize), e = Marshal.AllocHGlobal(EdidSize);
            try
            {
                for (int i = 0; i < n * IdSize; i += 4) Marshal.WriteInt32(ids, i, i % IdSize == 0 ? IdSize | 3 << 16 : 0);
                if (displays(gpus[g], ids, ref n, 0) != 0) continue;
                for (int i = 0; i < n; i++)
                {
                    IntPtr gpu; uint o;
                    if (output((uint)Marshal.ReadInt32(ids, i * IdSize + 8), out gpu, out o) != 0) continue;
                    for (int k = 0; k < EdidSize; k += 4) Marshal.WriteInt32(e, k, k == 0 ? EdidSize | 3 << 16 : 0);
                    if (edid(gpu, o, e) != 0) continue;
                    var b = new byte[128]; Marshal.Copy(IntPtr.Add(e, 4), b, 0, b.Length);
                    if (Edid.IsFO48U(b)) found.Add(new Link { Nv = this, Gpu = gpu, Output = o });
                }
            }
            finally { Marshal.FreeHGlobal(ids); Marshal.FreeHGlobal(e); }
        }
        return found;
    }
    public void Dispose() { if (unload != null) unload(); unload = null; }
}
