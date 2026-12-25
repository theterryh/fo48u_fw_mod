// FO48U DDC/CI access through the AMD driver (atiadlxx.dll). C# 5, no dependencies.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

public class DdcException : Exception { public DdcException(string m) : base(m) { } }

public static class Packets
{
    static byte[] Build(params byte[] body)
    {
        var p = new byte[body.Length + 4];
        p[0] = 0x6E; p[1] = 0x51; p[2] = (byte)(0x80 | body.Length);
        body.CopyTo(p, 3);
        byte ck = 0;
        for (int i = 0; i < p.Length - 1; i++) ck ^= p[i];
        p[p.Length - 1] = ck;
        return p;
    }
    public static byte[] Get(byte vcp) { return Build(0x01, vcp); }
    public static byte[] Set(byte vcp, ushort v) { return Build(0x03, vcp, (byte)(v >> 8), (byte)v); }
    public static byte[] VendorGet(byte sub) { return Build(0x01, 0xE0, sub); }
    public static byte[] VendorSet(byte sub, ushort v) { return Build(0x03, 0xE0, sub, (byte)(v >> 8), (byte)v); }

    // 6E 88 02 result code type/sub maxH maxL valH valL checksum
    public static ushort Parse(byte[] r, byte code, int sub, out ushort max)
    {
        if (r.Length < 11 || r[0] != 0x6E || r[1] != 0x88 || r[2] != 0x02) throw new DdcException("unexpected reply " + BitConverter.ToString(r));
        byte ck = 0x50;
        for (int i = 0; i < 10; i++) ck ^= r[i];
        if (ck != r[10]) throw new DdcException("bad checksum in reply " + BitConverter.ToString(r));
        if (r[3] != 0) throw new DdcException("the monitor does not support this setting");
        if (r[4] != code || (sub >= 0 && r[5] != sub)) throw new DdcException("reply is for another command " + BitConverter.ToString(r));
        max = (ushort)(r[6] << 8 | r[7]);
        return (ushort)(r[8] << 8 | r[9]);
    }
}

public class Monitor : IDisposable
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
    int adapter = -1, display = -1;
    readonly object gate = new object();

    public Monitor()
    {
        try { if (ADL_Main_Control_Create(Malloc, 1) != 0) throw new DdcException("the AMD driver interface did not start"); }
        catch (DllNotFoundException) { throw new DdcException("this tool needs an AMD graphics card and driver"); }
        try { Find(); } catch { ADL_Main_Control_Destroy(); throw; }
    }

    void Find()
    {
        int adapters; ADL_Adapter_NumberOfAdapters_Get(out adapters);
        var found = new HashSet<string>();
        for (int a = 0; a < adapters; a++)
        {
            int n; IntPtr info;
            if (ADL_Display_DisplayInfo_Get(a, out n, out info, 0) != 0 || info == IntPtr.Zero) continue;
            for (int i = 0; i < n; i++)
            {
                int logical = Marshal.ReadInt32(info, i * InfoSize), owner = Marshal.ReadInt32(info, i * InfoSize + 8);
                int flags = Marshal.ReadInt32(info, i * InfoSize + InfoSize - 4);
                if (owner != a || (flags & 1) == 0 || !IsFO48U(a, logical)) continue;   // connected FO48U only
                if (found.Add(a + "/" + logical) && adapter < 0) { adapter = a; display = logical; }
            }
            Marshal.FreeHGlobal(info);
        }
        if (found.Count == 0) throw new DdcException("no FO48U found on an AMD graphics output");
        if (found.Count > 1) throw new DdcException("more than one FO48U found; connect only one");
    }

    static bool IsFO48U(int a, int d)
    {
        IntPtr p = Marshal.AllocHGlobal(EdidSize);
        try
        {
            for (int i = 0; i < EdidSize; i += 4) Marshal.WriteInt32(p, i, 0);
            Marshal.WriteInt32(p, 0, EdidSize);
            if (ADL_Display_EdidData_Get(a, d, p) != 0) return false;
            // manufacturer GBT, product 0x4800
            return Marshal.ReadByte(p, 16 + 8) == 0x1C && Marshal.ReadByte(p, 16 + 9) == 0x54
                && Marshal.ReadByte(p, 16 + 10) == 0x00 && Marshal.ReadByte(p, 16 + 11) == 0x48;
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    void Send(byte[] msg)
    {
        int zero = 0;
        int rc = ADL_Display_DDCBlockAccess_Get(adapter, display, 0, 0, msg.Length, msg, ref zero, null);
        if (rc != 0) throw new DdcException("the driver could not send the command (error " + rc + ")");
    }

    ushort Query(byte[] msg, byte code, int sub, out ushort max)
    {
        lock (gate)
            for (int attempt = 1; ; attempt++)
                try
                {
                    Send(msg); Thread.Sleep(60);
                    var r = new byte[11]; int len = r.Length;
                    int rc = ADL_Display_DDCBlockAccess_Get(adapter, display, 0, 0, 1, new byte[] { 0x6F }, ref len, r);
                    if (rc != 0) throw new DdcException("the driver could not read a reply (error " + rc + ")");
                    return Packets.Parse(r, code, sub, out max);
                }
                catch (DdcException) { if (attempt == 4) throw; Thread.Sleep(100); }
    }

    public ushort Get(byte vcp, out ushort max) { return Query(Packets.Get(vcp), vcp, -1, out max); }
    public ushort Get(byte vcp) { ushort m; return Get(vcp, out m); }
    public ushort VendorGet(byte sub) { ushort m; return Query(Packets.VendorGet(sub), 0xE0, sub, out m); }
    public void Set(byte vcp, ushort v) { lock (gate) { Send(Packets.Set(vcp, v)); Thread.Sleep(60); } }
    // Sent exactly once, never retried: these start a panel cycle.
    public void StartApcs() { lock (gate) Send(Packets.VendorSet(0x80, 2)); }
    public void StartAocs() { lock (gate) Send(Packets.VendorSet(0x82, 2)); }
    public void Dispose() { ADL_Main_Control_Destroy(); }

    public string Status()
    {
        return "Panel hours:  " + VendorGet(0x7F)
            + "\r\nAPCS:         " + VendorGet(0x81) + " runs" + (VendorGet(0x80) != 0 ? ", due now" : ", not due")
            + "\r\nAOCS:         " + VendorGet(0x83) + " runs" + (VendorGet(0x82) != 0 ? ", due now" : ", not due");
    }
}

public static class Text
{
    public const string Apcs = "APCS starts immediately. The screen goes blank while it runs.\r\nDo not unplug or switch off the monitor until it has finished.";
    public const string Aocs = "AOCS is the long cycle, meant for every 1500 hours. The firmware says it takes about an hour.\r\nThe screen is unusable until then. Do not unplug or switch off the monitor.\r\nRunning it more often than needed may wear the panel.";
}
