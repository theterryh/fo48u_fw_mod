// Runs the flasher against a simulated chip. Never opens a USB device. See test_flash.ps1.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

class Chip : IReports
{
    public byte[] Flash = new byte[0x400000]; public byte[] R = new byte[256];
    public List<string> Trace = new List<string>(); public bool Locked = true, Isp = false, Restarted = false;
    public int FailAfterPages = -1, CorruptPages = 0, StuckErase = -1; public bool BadRead = false;
    public int SneakyAt = -1, SneakyTimes = 0, SlowErase = 0; public bool KeepLock = false; int busy = 0;
    byte latch = 0xFF; bool first = false;   // a real FO48U (chip C8-40-16) returns the previous byte in place of the first one after each read command
    public byte Status = 0xFC; public bool DropOnRestart = false;
    public int Erases = 0, Pages = 0, FirstErase = -1; byte[] reply; int rp;
    public int OutLength { get { return 193; } } public int InLength { get { return 193; } }
    // The page buffer. Nobody has documented what this chip does with a half-filled one, so every plausible behaviour is simulated.
    public enum Buffer { StartResets, KeepsRunning, RefusesWhenFull }
    public Buffer Mode = Buffer.StartResets; byte[] sram = new byte[256]; int pos = 0, sent = 0;
    void Load(byte b) { sent++; if (Mode == Buffer.RefusesWhenFull && pos == 256) return; sram[pos & 255] = b; pos = Mode == Buffer.RefusesWhenFull ? pos + 1 : (pos + 1) & 255; }
    // One transfer that goes wrong. Lost: not delivered. Late: delivered, but reported as failed. Half: page data cut off partway.
    // Silent: a write that is lost without an error. Unplug: every later transfer fails too.
    public enum Fault { Lost, Late, Half, Silent, Unplug }
    public Fault Kind; public int FaultAt = -1, Sends = 0; public bool Faulted = false; public List<int> PageSends = new List<int>();
    int Addr(int r) { return R[r] << 16 | R[r + 1] << 8 | R[r + 2]; }
    public int Lowest = int.MaxValue, Highest = -1;
    void Touch(int a) { Lowest = Math.Min(Lowest, a); Highest = Math.Max(Highest, a); }

    static readonly byte[] Table = Enumerable.Range(0, 256).Select(x => { for (int k = 0; k < 8; k++) x = (x & 0x80) != 0 ? (x << 1 ^ 7) & 0xFF : x << 1; return (byte)x; }).ToArray();
    public int WriteReg(byte[] d)
    {
        Trace.Add(BitConverter.ToString(d)); byte r = d[0];
        if (r == 0x70) { if (d.Length != 65 && !Faulted) throw new Exception("data size"); for (int i = 1; i < d.Length; i++) Load(d[i]); return 0; }
        if (d.Length != 2) throw new Exception("write size"); byte v = d[1];
        if (r == 0x6F && (v & 0x80) != 0 && !Isp) { Isp = true; return 0; }
        if (!Isp) throw new Exception("not in programming mode");
        R[r] = v;
        if (r == 0x60 && (v & 1) != 0) Command(v, R[0x61]);
        if (r == 0x6F && (v & 4) != 0) { int c = 0; for (int i = Addr(0x64); i <= Addr(0x72); i++) c = Table[c ^ Flash[i]]; R[0x75] = (byte)c; }
        if (r == 0x6F && (v & 0x20) != 0)
        {
            if (FailAfterPages >= 0 && Pages >= FailAfterPages) { Faulted = true; throw new IspException("simulated USB unplug"); }
            if (sent != 256 && !Faulted || R[0x6D] != 2 || R[0x71] != 0xFF) throw new Exception("bad page program");
            int a = Addr(0x64); Touch(a); Pages++;
            if (!Locked) for (int i = 0; i < 256; i++) Flash[a + i] &= sram[i];
            if (CorruptPages > 0) { CorruptPages--; Flash[a + 7] ^= 0x10; }
            if (a == SneakyAt && SneakyTimes > 0) { SneakyTimes--; Flash[a + 10] ^= 0x01; Flash[a + 11] ^= 0x07; }   // damage that leaves every CRC-8 unchanged
            sent = 0; if (Mode != Buffer.KeepsRunning) pos = 0;
        }
        if (r == 0xEE && v == 2) { Restarted = true; if (DropOnRestart) throw new IspException("USB write failed (error 31)."); }
        return 0;
    }
    void Command(byte c, byte op)
    {
        if (c == 0x47 && op == 0x9F) { R[0x67] = 0xC8; R[0x68] = 0x40; R[0x69] = 0x16; }
        else if (c == 0x43 && (op == 5 || op == 0x35 || op == 0x15)) R[0x67] = op == 5 ? Status : (byte)0;
        else if (c == 0x5B && op == 0xAB) R[0x67] = 0x15;
        else if ((c == 0x47 || c == 0x5F) && op == 3) { rp = Addr(0x64); first = true; if (c == 0x5F) Array.Copy(Flash, rp, R, 0x67, 3); }
        else if (c == 0x69 && op == 1) { if (KeepLock) return; Locked = R[0x64] != 0; Status = (byte)(R[0x64] & 0xFC); }
        else if (c == 0xB9 && op == 0xD8) { int a = Addr(0x64); Touch(a); if (Erases++ == 0) FirstErase = Sends; busy = SlowErase; if (!Locked && a >> 16 != StuckErase) for (int i = 0; i < 0x10000; i++) Flash[a + i] = 0xFF; }
        else if (!Faulted) throw new Exception("unknown command " + c.ToString("X2") + "/" + op.ToString("X2"));
    }
    public byte[] ReadReg(byte r, int n)
    {
        var o = new byte[n];
        if (r == 0x70) { for (int i = 0; i < n; i++) { byte f = Flash[rp++ & 0x3FFFFF]; o[i] = first ? latch : f; latch = f; first = false; } if (BadRead) o[3] ^= 1; }
        else if (r == 0x6F) o[0] = (byte)((Isp ? 0x80 : 0) | (pos == 256 ? 0 : 0x10)); else if (r == 0x60) o[0] = (byte)(R[r] & 0xFE | (busy > 0 && busy-- > 0 ? 1 : 0)); else o[0] = R[r];
        return o;
    }
    public void Send(byte[] b)
    {
        int at = Sends++; bool page = b[2] == 0xC6 && b[65] == 0x70; if (page) PageSends.Add(at);
        if (FaultAt >= 0 && (at == FaultAt || Kind == Fault.Unplug && at > FaultAt) && (Kind != Fault.Silent || b[2] == 0xC6))
        {
            Faulted = true; if (Kind == Fault.Silent) return;
            if (Kind == Fault.Late) Deliver(b); else if (Kind == Fault.Half && page) for (int i = 0; i < 23; i++) Load(b[66 + i]);
            throw new IspException("simulated transfer error");
        }
        Deliver(b);
    }
    void Deliver(byte[] b)
    {
        if (b[9] == 0x6E) { Ddc(b); return; }
        if (b[1] != 0x40 || b[9] != 0x94 || b[11] != 0x80) throw new Exception("bad report");
        if (b[2] == 0xC6) WriteReg(b.Skip(65).Take(b[7]).ToArray()); else if (b[2] == 0xD6 && b[10] == 1) reply = ReadReg(b[3], b[7]); else throw new Exception("bad report");
    }
    // The monitor's normal command channel, answering as F06 and F08 do in the emulator (tools/test_model.py)
    public string Model = "FO48U"; public byte Checksum = 0; public bool BadReply = false; public int Asked = 0;
    void Ddc(byte[] b)
    {
        if (b[1] != 0x40 || b[11] != 0x80 || b[7] != 36) throw new Exception("bad report");
        if (b[2] == 0xC6)
        {
            Asked++; if (BitConverter.ToString(b, 65, 5) != "51-83-01-E0-5E" || b[70] != 0x6D && b[70] != 0x03) throw new Exception("bad model request");
            reply = new byte[36]; if (Model == null || Checksum != 0 && b[70] != Checksum) return;
            var r = new List<byte> { 0x6E, (byte)(0x85 + Model.Length), 2, 0, 0xE0, 0x5E, 0xFF }; r.AddRange(System.Text.Encoding.ASCII.GetBytes(Model));
            r.Add(r.Aggregate((byte)0x50, (x, y) => (byte)(x ^ y))); if (BadReply) r[8] ^= 1; r.CopyTo(reply);
        }
        else if (b[2] != 0xD6 || b[3] != 0x51 || b[10] != 1) throw new Exception("bad report");
    }
    public byte[] Receive() { var o = new byte[193]; Array.Copy(reply, 0, o, 1, reply.Length); return o; }
    public void Dispose() { }
}

static class FlashTest
{
    static int bad = 0;
    static void Ok(bool c, string n) { Console.WriteLine((c ? "ok   " : "FAIL ") + n); if (!c) bad++; }
    static bool Throws(Action a) { try { a(); return false; } catch (IspException) { return true; } }
    static Chip New(byte[] user) { var c = new Chip(); new Random(1).NextBytes(c.Flash); Array.Copy(user, 0, c.Flash, 0x200000, user.Length); return c; }
    static Isp Open(Chip c) { return new Isp(c) { PollDelay = 0, ReplyDelay = 0 }; }
    static bool Same(byte[] f, int at, byte[] d) { for (int i = 0; i < d.Length; i++) if (f[at + i] != d[i]) return false; return true; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryW(string n);
    [DllImport("kernel32.dll")] static extern IntPtr GetProcAddress(IntPtr h, string n);
    [DllImport("kernel32.dll")] static extern bool VirtualProtect(IntPtr a, IntPtr n, uint p, out uint o);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int F0();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int F1(int a);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int F2(int a, int b);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int FW(IntPtr p, int n, int slave, int speed);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int FR(int reg, int rl, IntPtr p, int n, int slave, int speed, int t);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)] delegate uint Vendor(int src, int id, int vid, int pid, int boot, [MarshalAs(UnmanagedType.LPWStr)] string path);
    static List<Delegate> keep = new List<Delegate>();

    static uint RunVendor(string dll, Chip c, string image)
    {
        Directory.SetCurrentDirectory(Path.GetDirectoryName(Path.GetFullPath(dll)));
        IntPtr h = LoadLibraryW(Path.GetFullPath(dll)); if (h == IntPtr.Zero) throw new Exception("cannot load " + dll + " " + Marshal.GetLastWin32Error());
        // Import slots of RtHIDlib in this build of RFlash.dll, each replaced before anything is called
        var slots = new Dictionary<int, Delegate> {
            { 0x2b2a8, new F0(delegate { return 0; }) }, { 0x2b2ac, new F1(delegate(int i) { return 0; }) }, { 0x2b2b0, new F2(delegate(int v, int p) { return 1; }) },
            { 0x2b2b4, new FR(delegate(int reg, int rl, IntPtr p, int n, int s, int sp, int t) { byte[] o = c.ReadReg((byte)reg, n & 255); Marshal.Copy(o, 0, p, o.Length); return 0; }) },
            { 0x2b2b8, new FW(delegate(IntPtr p, int n, int s, int sp) { var d = new byte[n & 255]; Marshal.Copy(p, d, 0, d.Length); return c.WriteReg(d); }) },
            { 0x2b2bc, new F0(delegate { return 0; }) } };
        string[] names = { "Close_HID", "Open_mutiHID", "Get_mutiHID", "HID_i2cread", "HID_i2cwrite", "Put_mutiHID" }; int k = 0;
        IntPtr hid = LoadLibraryW(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dll)), "RtHIDlib.dll"));
        foreach (var s in slots)
        {
            IntPtr at = IntPtr.Add(h, s.Key); uint o;
            if (Marshal.ReadIntPtr(at) != GetProcAddress(hid, names[k++])) throw new Exception("different RFlash.dll build, not running it");
            VirtualProtect(at, (IntPtr)4, 0x40, out o); keep.Add(s.Value); Marshal.WriteIntPtr(at, Marshal.GetFunctionPointerForDelegate(s.Value));
        }
        var f = (Vendor)Marshal.GetDelegateForFunctionPointer(GetProcAddress(h, "fnNewFlashBIOS"), typeof(Vendor));
        return f(2, 0, 0x0BDA, 0x1100, 0, image);
    }

    // Breaks one transfer, at every step of writing a page and at others spread over the whole job, and expects a correct flash
    static void Faults(byte[] old, byte[] mod)
    {
        Chip ok = New(old); var o = Open(ok); o.Enter(); int enter = ok.Sends; o.Flash(mod, delegate { }, delegate { });
        int erase = ok.FirstErase, page = ok.PageSends[4 * 2000], end = ok.Sends; var at = new List<int>();
        for (int i = -3; i < 9; i++) at.Add(page + i);
        for (int i = 1; i < 12; i++) at.Add(erase + (end - erase) / 12 * i); at.Add(end - 1);
        var jobs = (from m in new[] { Chip.Buffer.StartResets, Chip.Buffer.KeepsRunning, Chip.Buffer.RefusesWhenFull }
                    from k in new[] { Chip.Fault.Lost, Chip.Fault.Late, Chip.Fault.Half, Chip.Fault.Silent, Chip.Fault.Unplug } from n in at select new { m, k, n }).ToArray();
        var fail = new string[jobs.Length]; var limit = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };
        Parallel.For(0, jobs.Length, limit, x =>
        {
            var j = jobs[x]; Chip c = New(old); byte[] low = c.Flash.Take(0x200000).ToArray(); c.Mode = j.m; c.Kind = j.k; c.FaultAt = j.n; string r = null;
            try
            {
                var i = Open(c); i.Enter();
                try { i.Flash(mod, delegate { }, delegate { }); if (j.k == Chip.Fault.Unplug) r = "unplugging went unnoticed"; }
                catch (IspException) { if (j.k != Chip.Fault.Unplug) throw; c.FaultAt = -1; i = Open(c); i.Enter(); i.Flash(mod, delegate { }, delegate { }); }
                if (r == null && !(Same(c.Flash, 0x200000, mod) && Same(c.Flash, 0, low) && c.Locked)) r = "wrong flash contents";
            }
            catch (Exception e) { r = e.Message; }
            if (r != null) fail[x] = j.m + ", " + j.k + " at " + (j.n - page) + ": " + r;
        });
        bool safe = true; int kept = 0; object one = new object();
        Parallel.For(erase - 14, erase + 2, limit, n =>
        {
            Chip c = New(old); byte[] low = c.Flash.Take(0x200000).ToArray(); c.Kind = Chip.Fault.Silent; c.FaultAt = n; var i = Open(c); i.Enter(); bool began = false, good, stop = false;
            try { i.Flash(mod, delegate { began = true; }, delegate { }); good = Same(c.Flash, 0x200000, mod); } catch (IspException) { stop = true; good = !began && Same(c.Flash, 0x200000, old); }
            lock (one) { safe &= good && Same(c.Flash, 0, low); if (stop) kept++; }
        });
        Ok(safe && kept < 8, "a write lost around the first erase never erases the start-up firmware");
        foreach (var g in jobs.Select((j, x) => new { j, f = fail[x] }).GroupBy(z => z.j.m + ", " + z.j.k))
        {
            var f = g.Where(z => z.f != null).ToList(); Ok(f.Count == 0, "failed transfer (" + g.Key + "): " + (g.Count() - f.Count) + " of " + g.Count() + " places recovered");
            foreach (var z in f.Take(3)) Console.WriteLine("       " + z.f);
        }
    }

    static int Main(string[] a)
    {
        string stockPath = Path.GetFullPath(a[0]); byte[] stock = File.ReadAllBytes(stockPath), mod = (byte[])stock.Clone(); mod[0x12915B] ^= 1; mod[0x12FF00] = 0;
        byte[] old = (byte[])stock.Clone(); for (int i = 0; i < 5000; i++) old[i * 300] ^= 0x55;
        if (a.Length > 1 && a[1] != "-")
        {
            Chip v = New(old), m = New(old); uint r = RunVendor(a[1], v, stockPath);
            var isp = Open(m); isp.ExtraVerify = false; isp.Enter(); isp.Flash(stock, delegate { }, delegate { }); isp.Restart();
            int d = 0; while (d < v.Trace.Count && d < m.Trace.Count && v.Trace[d] == m.Trace[d]) d++;
            Ok(r == 0 && Same(v.Flash, 0x200000, stock), "vendor DLL flashes the simulated chip");
            Ok(v.Trace.Count == m.Trace.Count && d == v.Trace.Count, "all " + v.Trace.Count + " register writes identical to the vendor's");
            if (d < v.Trace.Count) Console.WriteLine("  first difference at " + d + ": vendor " + v.Trace[d] + " mine " + (d < m.Trace.Count ? m.Trace[d] : "-"));
            Ok(Same(m.Flash, 0, v.Flash), "same final flash");
        }
        {
            Chip c = New(old); byte[] before = (byte[])c.Flash.Clone(); var i = Open(c); i.Enter();
            var all = new byte[0x400000]; for (int b = 0; b < 64; b++) Array.Copy(i.ReadBank(b), 0, all, b << 16, 65536);
            Guard.Backup(all); Guard.SameMonitor(i, all); i.Restart();
            Ok(Same(all, 0, before) && Same(c.Flash, 0, before) && c.Erases + c.Pages == 0 && c.Locked && c.Restarted, "backup is exact and writes nothing");
            i.Flash(mod, delegate { }, delegate { });
            Ok(Same(c.Flash, 0x200000, mod) && c.Locked, "flash with extra checks");
            Ok(Same(c.Flash.Take(0x200000).ToArray(), 0, before.Take(0x200000).ToArray()) && Same(c.Flash, 0x3F0000, before.Skip(0x3F0000).ToArray()) && c.Lowest == 0x200000 && c.Highest < 0x3F0000, "lower 2 MB and last bank untouched");
        }
        { Chip c = New(old); c.BadRead = true; var i = Open(c); i.Enter(); Ok(Throws(delegate { i.ReadBank(0); }), "misread is detected"); }
        { Chip c = New(old); c.CorruptPages = 2; var i = Open(c); i.Enter(); i.Flash(mod, delegate { }, delegate { }); Ok(Same(c.Flash, 0x200000, mod), "corrupted page is caught and rewritten"); }
        { Chip c = New(old); c.CorruptPages = 1 << 30; var i = Open(c); i.Enter(); Ok(Throws(delegate { i.Flash(mod, delegate { }, delegate { }); }) && !c.Restarted && c.Flash[0x200000] == 0xFF, "permanent failure stops, no restart, first bank left blank"); }
        { Chip c = New(old); c.StuckErase = 0x25; var i = Open(c); i.Enter(); Ok(Throws(delegate { i.Flash(mod, delegate { }, delegate { }); }), "failed erase stops"); }
        {
            Chip c = New(old); c.SneakyAt = 0x2A0500; c.SneakyTimes = 1; var i = Open(c); i.Enter(); int seen = 0; i.Flash(mod, delegate { }, delegate(int n) { seen = n; });
            Ok(c.SneakyTimes == 0 && Same(c.Flash, 0x200000, mod) && c.Locked && seen == 31 && c.Erases == 32 + 3, "damage the chip's checksum cannot see is found by reading back, and repaired");
            c = New(old); c.SneakyAt = 0x200500; c.SneakyTimes = 2; i = Open(c); i.Enter(); i.Flash(mod, delegate { }, delegate { }); Ok(c.SneakyTimes == 0 && Same(c.Flash, 0x200000, mod), "the same in the first bank");
            c = New(old); c.SneakyAt = 0x2A0500; c.SneakyTimes = 1 << 30; i = Open(c); i.Enter(); Ok(Throws(delegate { i.Flash(mod, delegate { }, delegate { }); }) && !c.Restarted, "the same, permanent: stops, no restart");
            c = New(old); byte[] was = (byte[])c.Flash.Clone(); c.KeepLock = true; i = Open(c); i.Enter(); bool began = false;
            Ok(Throws(delegate { i.Flash(mod, delegate { began = true; }, delegate { }); }) && !began && c.Erases + c.Pages == 0 && Same(c.Flash, 0, was), "chip stays write-protected: stops before the first erase");
            c = New(old); c.SlowErase = 1500; i = Open(c); i.Enter(); i.Flash(mod, delegate { }, delegate { }); Ok(Same(c.Flash, 0x200000, mod) && c.Erases == 32, "slow erase is waited for");
        }
        {
            Chip c = New(old); byte[] bak = (byte[])c.Flash.Clone(); c.FailAfterPages = 2000; var i = Open(c); i.Enter();
            bool t = Throws(delegate { i.Flash(mod, delegate { }, delegate { }); }); c.FailAfterPages = -1; var j = Open(c); 
            j.Enter(); Guard.SameMonitor(j, bak);
            j.Flash(stock, delegate { }, delegate { }); Ok(t && Same(c.Flash, 0x200000, stock), "unplugged midway, then resumed with stock");
            j.Flash(mod, delegate { }, delegate { }); int wrote = c.Erases + c.Pages; Guard.SameMonitor(j, bak);
            Ok(Same(c.Flash, 0x200000, mod) && c.Erases + c.Pages == wrote, "backup still accepted after flashing another image");
            c.Flash[5] ^= 1; bool boot = Throws(delegate { Guard.SameMonitor(j, bak); }); c.Flash[5] ^= 1;
            bool serial = true; foreach (int at in new[] { 0x1F0000, 0x1F004D, 0x1F8000, 0x1FFFFF }) { c.Flash[at] ^= 1; serial &= Throws(delegate { Guard.SameMonitor(j, bak); }); c.Flash[at] ^= 1; }
            Guard.SameMonitor(j, bak); Ok(boot && serial, "backup from another monitor refused");
        }
        Faults(old, mod);
        {
            Chip c = New(old); Ok(Guard.Model(Open(c), false).Contains("is an FO48U") && c.Asked == 1 && !c.Isp && c.Trace.Count == 0, "model read over USB, without entering programming mode");
            c.Checksum = 0x03; Ok(Guard.Model(Open(c), false).Contains("is an FO48U"), "standard checksum tried as well"); c.Checksum = 0;
            c.Model = "M32U"; Ok(Throws(delegate { Guard.Model(Open(c), false); }) && Throws(delegate { Guard.Model(Open(c), true); }), "another model refused, also with --resume");
            c.Model = "FO48U2"; Ok(Throws(delegate { Guard.Model(Open(c), false); }), "similar name refused");
            c.Model = null; Ok(Throws(delegate { Guard.Model(Open(c), false); }) && Guard.Model(Open(c), true).Contains("does not answer"), "no answer: refused, except with --resume");
            c.Model = "FO48U"; c.BadReply = true; Ok(Throws(delegate { Guard.Model(Open(c), false); }), "damaged reply refused");
            Ok(!c.Isp && c.Trace.Count == 0, "no refusal touched the chip");
        }
        {
            Chip c = New(stock); c.DropOnRestart = true; var i = Open(c); i.Enter(); byte[] before = (byte[])c.Flash.Clone(); int from = c.Trace.Count;
            Ok(i.Status()[0] == 0xFC && Same(c.Flash, 0, before) && c.Locked && c.Trace.Skip(from).All(x => x == "60-42" || x == "60-43" || x == "61-05" || x == "61-35" || x == "61-15"), "status registers are only read");
            i.Restart(); Ok(c.Restarted, "dropping off USB at restart is not an error");
        }
        Ok(Guard.Image(stock, null) == "stock F08", "stock accepted"); Ok(Throws(delegate { Guard.Image(mod, null); }), "unknown image refused");
        Ok(Guard.Image(mod, Guard.Sha(mod)) != null, "unknown image accepted with its full hash"); Ok(Throws(delegate { Guard.Image(new byte[0x1F0000], Guard.Sha(new byte[0x1F0000])); }), "non-FO48U file refused");
        Ok(Throws(delegate { Guard.Backup(new byte[0x400000]); }), "empty backup refused");
        for (int k = 2; k < a.Length; k++) Ok(!Guard.Image(File.ReadAllBytes(a[k]), null).StartsWith("unlisted"), "listed: " + Path.GetFileName(a[k]) + " = " + Guard.Image(File.ReadAllBytes(a[k]), null));
        Console.WriteLine(bad == 0 ? "ALL PASSED" : bad + " FAILED"); return bad;
    }
}
