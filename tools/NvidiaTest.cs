// Runs the NVIDIA code against a simulated nvapi driver. Sends nothing to a real monitor. See test_nvidia.ps1.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

static class NvidiaTest
{
    static int bad = 0; static List<Delegate> keep = new List<Delegate>(); static Dictionary<uint, IntPtr> table = new Dictionary<uint, IntPtr>();
    static void Ok(bool c, string n) { Console.WriteLine((c ? "ok   " : "FAIL ") + n); if (!c) bad++; }
    static string Error(Action a) { try { a(); return ""; } catch (DdcException e) { return e.Message; } }
    [DllImport("kernel32.dll")] static extern IntPtr VirtualAlloc(IntPtr at, IntPtr size, uint type, uint protect);
    // Through a native stub (mov rax, target; jmp rax), so .NET makes a real native call instead of recognising its own delegate
    static void Add(uint id, Delegate d)
    {
        keep.Add(d); IntPtr stub = VirtualAlloc(IntPtr.Zero, (IntPtr)16, 0x3000, 0x40);
        var code = new byte[] { 0x48, 0xB8, 0, 0, 0, 0, 0, 0, 0, 0, 0xFF, 0xE0 }; BitConverter.GetBytes(Marshal.GetFunctionPointerForDelegate(d).ToInt64()).CopyTo(code, 2);
        Marshal.Copy(code, 0, stub, code.Length); table[id] = stub;
    }

    static readonly List<string> wire = new List<string>(); static byte[] reply; static int failReads = 0, writes = 0, writeError = 0, unloads = 0, fo48u = 1;
    static ushort brightness = 50; static bool initFails = false, hdr = false;

    // The I2C fields are read at the offsets of the C structure, not through the utility's own type
    static byte[] Check(IntPtr gpu, IntPtr p, bool read)
    {
        if (gpu != (IntPtr)0x200 || Marshal.ReadInt32(p) != (64 | 3 << 16) || Marshal.ReadInt32(p, 4) != 0x100 || Marshal.ReadByte(p, 8) != 1 || Marshal.ReadByte(p, 9) != 0x6E
            || Marshal.ReadInt32(p, 44) != 0xFFFF || Marshal.ReadInt32(p, 48) != 0 || Marshal.ReadInt32(p, 56) != 0) throw new Exception("bad I2C request");
        int reg = Marshal.ReadInt32(p, 24), n = Marshal.ReadInt32(p, 40);
        if (read) { if (reg != 0 || Marshal.ReadIntPtr(p, 16) != IntPtr.Zero) throw new Exception("read with a register"); return new byte[n]; }
        if (reg > 4 || n > 16) throw new Exception("too long");
        var b = new byte[1 + reg + n]; b[0] = 0x6E; Marshal.Copy(Marshal.ReadIntPtr(p, 16), b, 1, reg); Marshal.Copy(Marshal.ReadIntPtr(p, 32), b, 1 + reg, n); return b;
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int RawI2c(IntPtr gpu, IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int RawGpus(IntPtr list, IntPtr n);

    static int Write(IntPtr gpu, IntPtr p)
    {
        byte[] m = Check(gpu, p, false); wire.Add(BitConverter.ToString(m)); writes++; if (writeError != 0) return writeError;
        if (m.Aggregate((a, b) => (byte)(a ^ b)) != 0) throw new Exception("bad checksum");
        if (m[3] == 3 && m[4] == 0x10) brightness = (ushort)(m[5] << 8 | m[6]);
        if (m[3] == 1)
        {
            byte sub = m[4] == 0xE0 ? m[5] : (byte)0; ushort v = m[4] == 0x10 ? brightness : sub == 0x53 ? (ushort)(hdr ? 1 : 0) : (ushort)5599;
            reply = new byte[] { 0x6E, 0x88, 2, 0, m[4], sub, 0, 100, (byte)(v >> 8), (byte)v, 0x50 }; for (int i = 0; i < 10; i++) reply[10] ^= reply[i];
        }
        return 0;
    }
    static int Read(IntPtr gpu, IntPtr p)
    {
        byte[] b = Check(gpu, p, true); if (failReads > 0) { failReads--; return -1; }
        Marshal.Copy(reply, 0, Marshal.ReadIntPtr(p, 32), Math.Min(b.Length, reply.Length)); return 0;
    }
    static int Displays(IntPtr gpu, IntPtr ids, ref uint n, uint flags)
    {
        if (ids == IntPtr.Zero) { n = gpu == (IntPtr)0x100 ? 0u : 4u; return 0; }
        for (int i = 0; i < n; i++) { if (Marshal.ReadInt32(ids, i * 16) != (16 | 3 << 16)) return -9; Marshal.WriteInt32(ids, i * 16 + 8, unchecked((int)0x80061080) + i); }
        return 0;
    }
    static int Output(uint id, out IntPtr gpu, out uint o) { int i = (int)(id - 0x80061080); gpu = (IntPtr)0x200; o = 0x80u << i; return i == 3 ? -1 : 0; }   // 3: behind an MST hub
    static int ReadEdid(IntPtr gpu, uint o, IntPtr e)
    {
        if (Marshal.ReadInt32(e) != (272 | 3 << 16)) return -9;
        bool mine = o == 0x100 && fo48u > 0 || o == 0x200 && fo48u > 1;
        byte[] id = mine ? new byte[] { 0x1C, 0x54, 0x00, 0x48 } : new byte[] { 0x30, 0xAE, 0x12, 0x34 }; Marshal.Copy(id, 0, IntPtr.Add(e, 12), 4); return 0;
    }

    static int Main()
    {
        // Real cards are left out so the result does not depend on this PC
        Add(0x0150E828, new Nvidia.FVoid(delegate { return initFails ? -6 : 0; })); Add(0xD22BDD7E, new Nvidia.FVoid(delegate { unloads++; return 0; }));
        Add(0xE5AC921F, new RawGpus(delegate(IntPtr l, IntPtr n) { Marshal.WriteIntPtr(l, (IntPtr)0x100); Marshal.WriteIntPtr(l, 8, (IntPtr)0x200); Marshal.WriteInt32(n, 2); return 0; }));
        Add(0x0078DBA2, new Nvidia.FDisplays(Displays)); Add(0x112BA1A5, new Nvidia.FOutput(Output)); Add(0x37D32E69, new Nvidia.FEdid(ReadEdid));
        Add(0x2FDE12C5, new RawI2c(Read)); Add(0xE812EB07, new RawI2c(Write));
        Nvidia.Lookup = delegate(uint id) { IntPtr p; return table.TryGetValue(id, out p) ? p : IntPtr.Zero; };

        using (var m = new Monitor(false))
        {
            Ok(m.Driver == "NVIDIA", "finds the FO48U on the second card and ignores other displays");
            Ok(m.VendorGet(0x7F) == 5599 && wire.Last() == BitConverter.ToString(Packets.VendorGet(0x7F)), "vendor read, same bytes on the wire as on AMD");
            m.Set(0x10, 42); Ok(wire.Last() == BitConverter.ToString(Packets.Set(0x10, 42)) && m.Get(0x10) == 42, "set and read back brightness");
            // dimcheck: two reads and nothing else, and only claims what the readings show
            wire.Clear(); hdr = true; string d = m.DimCheck();
            Ok(wire.SequenceEqual(new[] { BitConverter.ToString(Packets.VendorGet(0x53)), BitConverter.ToString(Packets.Get(0x10)) }), "dimcheck sends only its two reads");
            Ok(d.Contains(" on\r\n") && d.Contains("(42)") && d.Contains("cannot tell them apart") && !d.Contains("not the cause: it would"), "dimcheck in HDR, SDR brightness 42: undecided");
            Ok(Text.DimCheck(true, 100).Contains("is not the cause: it would") && Text.DimCheck(true, 99).Contains("cannot tell them apart"), "dimcheck in HDR, SDR brightness 100: HDR fault ruled out");
            hdr = false; d = m.DimCheck(); Ok(d.Contains(" off\r\n") && d.Contains("sees the signal as SDR") && !d.Contains("cause"), "dimcheck in SDR");
            failReads = 2; Ok(m.Get(0x10) == 42, "failed reads are retried");
            failReads = 99; Ok(Error(delegate { m.Get(0x10); }).Contains("NVIDIA driver could not read"), "a lasting failure is reported"); failReads = 0;
            writes = 0; m.StartApcs(); Ok(writes == 1 && wire.Last() == BitConverter.ToString(Packets.VendorSet(0x80, 2)), "APCS is sent once");
            writes = 0; writeError = -1; Ok(Error(m.StartAocs) != "" && writes == 1, "a failed AOCS is not retried"); writeError = 0;
        }
        Ok(unloads == 1, "driver closed");
        fo48u = 0; Ok(Error(delegate { new Monitor(false); }).Contains("no FO48U"), "other monitors only: refused");
        fo48u = 2; Ok(Error(delegate { new Monitor(false); }).Contains("more than one"), "two FO48Us: refused"); fo48u = 1;
        initFails = true; Ok(Error(delegate { new Monitor(false); }).Contains("needs an AMD or NVIDIA"), "driver without a card"); initFails = false;
        table.Remove(0x112BA1A5); Ok(Error(delegate { new Monitor(false); }).Contains("update the driver"), "old driver: clear message");
        Console.WriteLine(bad == 0 ? "ALL PASSED" : bad + " FAILED"); return bad;
    }
}
