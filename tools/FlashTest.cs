// Runs the flasher against a simulated chip. Never opens a USB device. See test_flash.ps1.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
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
    public bool Quiet = false;    // no trace, for the runs that are repeated hundreds of times
    public bool KeepOpen = false, Asleep = false, Partial = false; public int EraseInstead = -1; public HashSet<int> Banks = new HashSet<int>();
    public int Erases = 0, Pages = 0, FirstErase = -1; byte[] reply; int rp;
    public int OutLength { get { return 193; } } public int InLength { get { return 193; } }
    // The page buffer. Real: what an FO48U did on 27 December 2026, see Replay. A ring of 512 bytes; each page write takes the
    // next 256, whether or not they have arrived, and the control register always says that there is room.
    // StartResets: writing a page empties it, as one would expect. NeedsReset: once out of step it slips further with every page,
    // and only the controller reset helps, which also ends programming mode. Hopeless: not even that helps.
    public enum Buffer { Real, StartResets, NeedsReset, Hopeless }
    public static readonly Buffer[] Curable = { Buffer.Real, Buffer.StartResets };
    public Buffer Mode = Buffer.Real; byte[] ring = new byte[512]; int loaded = 0, taken = 0, sent = 0; public int Resets = 0;
    void Load(byte b) { sent++; ring[loaded++ & 511] = b; }
    void Store()
    {
        int a = Addr(0x64); if (!Locked && R[0x6D] == 2 && R[0x71] == 0xFF) for (int i = 0; i < 256; i++) Flash[a + i] &= ring[taken + i & 511];
        taken += 256; if (Mode == Buffer.StartResets) loaded = taken = 0; else if (Mode != Buffer.Real && (loaded - taken & 511) != 0) taken++;
    }
    // One transfer that goes wrong. Lost: not delivered. Late: delivered, but reported as failed. Half: page data cut off partway.
    // Silent: a write that is lost without an error. Unplug: every later transfer fails too.
    public enum Fault { Lost, Late, Half, Silent, Unplug }
    public Fault Kind; public int FaultAt = -1, FaultAgain = -1, Sends = 0; public List<int> EraseSends = new List<int>(); public bool Faulted = false; public List<int> PageSends = new List<int>();
    int Addr(int r) { return R[r] << 16 | R[r + 1] << 8 | R[r + 2]; }
    public int Lowest = int.MaxValue, Highest = -1;
    void Touch(int a) { Banks.Add(a >> 16); Lowest = Math.Min(Lowest, a); Highest = Math.Max(Highest, a); }

    static readonly byte[] Table = Enumerable.Range(0, 256).Select(x => { for (int k = 0; k < 8; k++) x = (x & 0x80) != 0 ? (x << 1 ^ 7) & 0xFF : x << 1; return (byte)x; }).ToArray();
    public int WriteReg(byte[] d)
    {
        if (!Quiet) Trace.Add(BitConverter.ToString(d)); byte r = d[0];
        if (r == 0x70) { if (d.Length != 65 && !Faulted && !Partial) throw new Exception("data size"); for (int i = 1; i < d.Length; i++) Load(d[i]); return 0; }
        if (d.Length != 2) throw new Exception("write size"); byte v = d[1];
        if (r == 0x6F && (v & 0x80) != 0 && !Isp) { Isp = true; return 0; }
        if (!Isp) throw new Exception("not in programming mode");
        if (r == 0x6F && (v & 1) != 0) { Resets++; Isp = false; if (Mode != Buffer.Hopeless) loaded = taken = 0; return 0; }
        R[r] = v;
        if (r == 0x60 && (v & 1) != 0) Command(v, R[0x61]);
        if (r == 0x6F && (v & 4) != 0) { int c = 0; for (int i = Addr(0x64); i <= Addr(0x72); i++) c = Table[c ^ Flash[i]]; R[0x75] = (byte)c; }
        if (r == 0x6F && (v & 0x20) != 0)
        {
            if (FailAfterPages >= 0 && Pages >= FailAfterPages) { Faulted = true; throw new IspException("simulated USB unplug"); }
            bool set = R[0x6D] == 2 && R[0x71] == 0xFF; if (sent != 256 && !Faulted && !Partial || !set && !Faulted) throw new Exception("bad page program");
            int a = Addr(0x64); Touch(a); Pages++; Store();
            if (CorruptPages > 0) { Partial = true; CorruptPages--; Flash[a + 7] ^= 0x10; }
            if (a == SneakyAt && SneakyTimes > 0) { Partial = true; SneakyTimes--; Flash[a + 10] ^= 0x01; Flash[a + 11] ^= 0x07; }   // damage that leaves every CRC-8 unchanged
            sent = 0;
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
        else if (c == 0x69 && op == 1) { if (KeepLock || KeepOpen && R[0x64] != 0) return; Locked = R[0x64] != 0; Status = (byte)(R[0x64] & 0xFC); }
        else if (c == 0xB9 && op == 0xD8) { int a = EraseInstead >= 0 ? EraseInstead << 16 : Addr(0x64); Touch(a); EraseSends.Add(Sends); if (Erases++ == 0) FirstErase = Sends; busy = SlowErase; if (!Locked && a >> 16 != StuckErase) for (int i = 0; i < 0x10000; i++) Flash[a + i] = 0xFF; }
        else if (!Faulted) throw new Exception("unknown command " + c.ToString("X2") + "/" + op.ToString("X2"));
    }
    public byte[] ReadReg(byte r, int n)
    {
        var o = new byte[n];
        if (r == 0x70) { for (int i = 0; i < n; i++) { byte f = Flash[rp++ & 0x3FFFFF]; o[i] = first ? latch : f; latch = f; first = false; } if (BadRead) o[3] ^= 1; }
        else if (r == 0x6F) o[0] = (byte)((Isp ? 0x80 : 0) | 0x12); else if (r == 0x60) o[0] = (byte)(R[r] & 0xFE | (busy > 0 && busy-- > 0 ? 1 : 0)); else o[0] = R[r];
        if (Asleep && r != 0x60 && r != 0x6F) return new byte[n];
        return o;
    }
    public void Send(byte[] b)
    {
        int at = Sends++; bool page = b[2] == 0xC6 && b[65] == 0x70; if (page) PageSends.Add(at);
        if (FaultAt >= 0 && (at == FaultAt || at == FaultAgain || Kind == Fault.Unplug && at > FaultAt) && (Kind != Fault.Silent || b[2] == 0xC6))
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
        if (b[2] == 0xC6) { var d = new byte[b[7]]; System.Buffer.BlockCopy(b, 65, d, 0, d.Length); WriteReg(d); } else if (b[2] == 0xD6 && b[10] == 1) reply = ReadReg(b[3], b[7]); else throw new Exception("bad report");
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
    static readonly byte[] Noise = MakeNoise(); static byte[] MakeNoise() { var b = new byte[0x400000]; new Random(1).NextBytes(b); return b; }
    static Chip New(byte[] user) { var c = new Chip(); System.Buffer.BlockCopy(Noise, 0, c.Flash, 0, Noise.Length); Array.Copy(user, 0, c.Flash, 0x200000, user.Length); return c; }
    static Isp Open(Chip c) { return new Isp(c) { PollDelay = 0, ReplyDelay = 0 }; }
    static bool Range(byte[] a, byte[] b, int from, int to) { for (int i = from; i < to; i++) if (a[i] != b[i]) return false; return true; }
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
    static void Faults(byte[] old, byte[] mod, bool part)
    {
        Chip ok = New(old); var o = Open(ok); o.Enter(); int enter = ok.Sends; o.Flash(mod, delegate { }, delegate { }, part);
        int erase = ok.FirstErase, page = ok.PageSends[ok.PageSends.Count / 12 * 4], end = ok.Sends; var at = new List<int>(); string way = part ? " (changed banks only)" : "";
        for (int i = -3; i < 21; i++) at.Add(page + i);
        for (int i = 1; i < 36; i++) at.Add(erase + (end - erase) / 36 * i); for (int i = 1; i < 14; i += part ? 1 : 3) at.Add(end - i);
        if (part) for (int i = 1; i < 6; i++) at.Add(enter + (erase - enter) / 6 * i);
        var jobs = (from m in Chip.Curable
                    from k in new[] { Chip.Fault.Lost, Chip.Fault.Late, Chip.Fault.Half, Chip.Fault.Silent, Chip.Fault.Unplug } from n in at select new { m, k, n }).ToArray();
        var fail = new string[jobs.Length]; var limit = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 4) };
        Parallel.For(0, jobs.Length, limit, x =>
        {
            var j = jobs[x]; Chip c = New(old); byte[] low = Noise; c.Quiet = true; c.Mode = j.m; c.Kind = j.k; c.FaultAt = j.n; string r = null;
            try
            {
                var i = Open(c); i.Enter();
                try { i.Flash(mod, delegate { }, delegate { }, part); if (j.k == Chip.Fault.Unplug) { if (i.Protected) r = "unplugging went unnoticed"; else { c.FaultAt = -1; i = Open(c); i.Enter(); i.Flash(mod, delegate { }, delegate { }, part); } } }
                catch (IspException) { if (j.k != Chip.Fault.Unplug && j.n >= erase) throw; if (j.n < erase - 40 && !Same(c.Flash, 0x200000, old)) throw new Exception("changed too early"); c.FaultAt = -1; i = Open(c); i.Enter(); i.Flash(mod, delegate { }, delegate { }, part); }
                if (r == null && !(Same(c.Flash, 0x200000, mod) && Range(c.Flash, low, 0, 0x200000) && c.Locked && i.Protected)) r = "wrong flash contents";
            }
            catch (Exception e) { r = e.Message; }
            if (r != null) fail[x] = j.m + ", " + j.k + " at " + (j.n - page) + ": " + r;
        });
        bool safe = true; int kept = 0; object one = new object();
        Parallel.For(erase - 14, erase + 2, limit, n =>
        {
            Chip c = New(old); byte[] low = Noise; c.Kind = Chip.Fault.Silent; c.FaultAt = n; var i = Open(c); i.Enter(); bool began = false, good, stop = false;
            try { i.Flash(mod, delegate { began = true; }, delegate { }, part); good = Same(c.Flash, 0x200000, mod); } catch (IspException) { stop = true; good = !began && Same(c.Flash, 0x200000, old) && c.Locked; }
            lock (one) { safe &= good && Range(c.Flash, low, 0, 0x200000); if (stop) kept++; }
        });
        Ok(safe && kept < 8, "a write lost around the first erase never erases the start-up firmware" + way);
        foreach (var g in jobs.Select((j, x) => new { j, f = fail[x] }).GroupBy(z => z.j.m + ", " + z.j.k))
        {
            var f = g.Where(z => z.f != null).ToList(); Ok(f.Count == 0, "failed transfer (" + g.Key + ")" + way + ": " + (g.Count() - f.Count) + " of " + g.Count() + " places recovered");
            foreach (var z in f.Take(3)) Console.WriteLine("       " + z.f);
        }
    }

    // Breaks a transfer while a page is loaded, and a second one at every step of the recovery from that
    static void Twice(byte[] old, byte[] mod)
    {
        Chip ok = New(old); var o = Open(ok); o.Enter(); o.Flash(mod, delegate { }, delegate { }, true); int page = ok.PageSends[ok.PageSends.Count / 12 * 4 + 2];
        foreach (var k in new[] { Chip.Fault.Lost, Chip.Fault.Late, Chip.Fault.Half, Chip.Fault.Silent })
        {
            Chip one = New(old); one.Quiet = true; one.Kind = k; one.FaultAt = page; o = Open(one); o.Enter(); o.Flash(mod, delegate { }, delegate { }, true);
            var e = one.EraseSends.Where(x => x > page).ToList(); int from = e[0] - 12, to = e[2] + 4, wrong = 0; string why = "";      // the recovery measures, corrects and measures again
            Parallel.For(from, to, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 4) }, n =>
            {
                Chip c = New(old); c.Quiet = true; c.Kind = k; c.FaultAt = page; c.FaultAgain = n; var i = Open(c); string r = null;
                try { i.Enter(); i.Flash(mod, delegate { }, delegate { }, true); if (!(Same(c.Flash, 0x200000, mod) && Range(c.Flash, Noise, 0, 0x200000) && c.Locked && i.Protected && c.Resets == 0)) r = "wrong flash contents"; } catch (Exception x) { r = x.Message; }
                if (r != null) lock (one) { wrong++; why = " (at " + (n - from) + ": " + r + ")"; }
            });
            Ok(wrong == 0, "failed transfer (" + k + "), and a second one during the recovery: " + (to - from - wrong) + " of " + (to - from) + " places recovered" + why);
        }
    }

    // The write test, with the chip as given. Checks that nothing outside the test bank changed, whatever happened.
    static string TryWrite(Chip c, Isp i, byte[] bak, out bool intact, out string said, bool resume = false)
    {
        bool safe = true; var s = new List<string>(); string r; c.Partial = true;
        try { i.Enter(); r = Guard.WriteTest(i, bak, s.Add, delegate(bool x) { safe = !x; }, resume) ? "passed" : "no recovery"; } catch (IspException e) { r = e.Message; }
        intact = safe; said = string.Join("\n", s.ToArray()); return r;
    }
    const int T0 = 0x370000;
    static bool Rest(Chip c, byte[] bak) { return Range(c.Flash, bak, 0, T0) && Range(c.Flash, bak, T0 + 0x10000, bak.Length); }
    static bool Blank(Chip c) { for (int i = 0; i < 0x10000; i++) if (c.Flash[T0 + i] != 0xFF) return false; return true; }
    static object Call(Isp i, string name, params object[] a) { try { return typeof(Isp).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance).Invoke(i, a); } catch (TargetInvocationException e) { throw e.InnerException; } }
    // Repeats what the write test of 27 December 2026 (18:53) did on a real FO48U after leaving pages at 0 and 64 bytes, and
    // compares the 15 test pages with what the real chip returned (as a SHA-256 of all of them)
    static void Replay(byte[] stock)
    {
        Chip c = New(stock); c.Partial = true; var i = Open(c); i.Enter(); Call(i, "Unlock"); var got = new List<byte>(); var off = new List<int>(); byte[] fill = Enumerable.Repeat((byte)0xA5, 256).ToArray();
        Action<int, int, bool> step = delegate(int left, int add, bool start)
        {
            Call(i, "Load", Noise, left); Call(i, "Erase", 0x37); Call(i, "PageSetup", 0x37); c.WriteReg(new byte[] { 0x65, 0 }); Call(i, "Load", fill, add); if (start) Call(i, "Start", "");
            off.Add((int)Call(i, "Offset", 0x37)); got.AddRange(c.Flash.Skip(T0 + 0x100).Take(0x300));
        };
        step(0, 256, true); step(64, 256, true); step(0, 256, true); step(0, 0, true); c.WriteReg(new byte[] { 0x6F, 0x81 }); i.Enter(); Call(i, "EnableWrites"); step(0, 0, false);
        Ok(Guard.Sha(got.ToArray()) == "cc7d31129a70f4c69b3075741674970d57664f5b299bf5150cf9dad62a101ee7", "the simulated page buffer returns the same 15 test pages as the real chip did");
        Ok(string.Join(" ", off) == "0 64 64 320 0", "the offset is measured correctly from them (" + string.Join(" ", off) + ")");
    }
    // Leaves the page buffer at every possible fill level, or writes the page too early, and expects the next bank to be written correctly
    static void Levels(byte[] stock)
    {
        foreach (var m in Chip.Curable)
        {
            var wrong = new System.Collections.Concurrent.ConcurrentBag<int>(); int most = 0;
            Parallel.For(0, 4, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 4) }, part =>
            {
                Chip c = New(stock); c.Quiet = c.Partial = true; c.Mode = m; var i = Open(c); i.Enter(); Call(i, "Unlock");
                for (int n = part - 256; n <= 256; n += 4)
                    try
                    {
                        i.ReadBank(0x37); Call(i, "Load", Noise, n < 0 ? n + 256 : n); if (n < 0) { Call(i, "PageSetup", 0x37); Call(i, "Start", ""); }
                        int e = c.Erases; if (!(bool)Call(i, "AlignBuffer", 0x37, false)) wrong.Add(n); lock (wrong) most = Math.Max(most, c.Erases - e);
                        Call(i, "FlashBank", 0x17, Noise, (n + 256) * 256); if (!Same(c.Flash, 0x370000, Noise.Skip((n + 256) * 256).Take(65536).ToArray())) wrong.Add(n);
                    }
                    catch (IspException) { wrong.Add(n); }
                if (c.Resets > 0 || c.Banks.Count != 1) wrong.Add(-999);
            });
            Ok(wrong.IsEmpty && most == 2, "page buffer (" + m + "): back in step from each of 513 states in at most " + most + " attempts, without the controller reset" + (wrong.IsEmpty ? "" : ", not from " + string.Join(" ", wrong.OrderBy(x => x).Take(12))));
        }
    }
    static void WriteTests(byte[] stock)
    {
        bool ok; string said; Replay(stock); Levels(stock);
        foreach (var m in Chip.Curable)
        {
            Chip c = New(stock); byte[] bak = (byte[])c.Flash.Clone(); c.Partial = true; c.Mode = m; var i = Open(c); string r = TryWrite(c, i, bak, out ok, out said);
            Ok(r == "passed" && ok && i.Protected && c.Locked && Same(c.Flash, 0, bak) && c.Banks.Count == 1 && c.Banks.Contains(0x37) && c.Pages >= 600 && c.Erases >= 14 && c.Resets == 0, "write test (" + m + "): only bank 37 is written, and it ends blank and protected");
        }
        {
            Chip c = New(stock); byte[] bak = (byte[])c.Flash.Clone(); c.Partial = true; c.Mode = Chip.Buffer.Hopeless; var i = Open(c); string r = TryWrite(c, i, bak, out ok, out said);
            Ok(r == "no recovery" && ok && said.Contains("Recovery did not work") && said.Contains("stays out of step") && Same(c.Flash, 0, bak) && c.Locked, "write test: a page buffer that cannot be recovered is reported");
            c = New(stock); bak = (byte[])c.Flash.Clone(); c.Mode = Chip.Buffer.NeedsReset; i = Open(c); r = TryWrite(c, i, bak, out ok, out said);
            Ok(r == "no recovery" && ok && c.Resets == 1 && said.Contains("only a reset") && Same(c.Flash, 0, bak) && c.Locked && i.Protected, "write test: a page buffer that needs the controller reset is reported, not accepted");
            c = New(stock); c.Flash[T0 + 0x1234] = 0x12; bak = (byte[])c.Flash.Clone(); i = Open(c); r = TryWrite(c, i, bak, out ok, out said);
            bool used = r.Contains("in use") && ok && c.Erases + c.Pages == 0 && Same(c.Flash, 0, bak);
            for (int k = 0; k < 0x10000; k++) bak[T0 + k] = 0xFF; r = TryWrite(c, i, bak, out ok, out said); Ok(used && r.Contains("not blank") && ok && c.Erases + c.Pages == 0, "write test: refuses a bank that is in use, or not blank without --resume");
            r = TryWrite(c, i, bak, out ok, out said, true); Ok(r == "passed" && ok && Same(c.Flash, 0, bak), "write test: --resume clears what an interrupted test left behind");
            c = New(stock); bak = (byte[])c.Flash.Clone(); c.KeepLock = true; i = Open(c); r = TryWrite(c, i, bak, out ok, out said);
            Ok(r.Contains("write-protected") && ok && c.Erases + c.Pages == 0, "write test: chip stays write-protected, stops before the first erase");
            c = New(stock); bak = (byte[])c.Flash.Clone(); c.CorruptPages = 1; i = Open(c); r = TryWrite(c, i, bak, out ok, out said);
            Ok(r.Contains("failed its checksum") && ok && Same(c.Flash, 0, bak) && c.Locked, "write test: a badly written page is reported, not retried");
            c = New(stock); bak = (byte[])c.Flash.Clone(); c.SneakyAt = T0 + 0x500; c.SneakyTimes = 1; i = Open(c); r = TryWrite(c, i, bak, out ok, out said);
            Ok(r.Contains("reads back differently") && ok && Same(c.Flash, 0, bak), "write test: damage the chip's checksum cannot see is reported");
            c = New(stock); bak = (byte[])c.Flash.Clone(); c.Partial = true; c.StuckErase = 0x37; i = Open(c); r = TryWrite(c, i, bak, out ok, out said);
            Ok(r != "passed" && ok && Rest(c, bak) && c.Locked, "write test: an erase that does nothing is reported");
            foreach (int wrong in new[] { 0x00, 0x1F, 0x20, 0x33 }) { c = New(stock); bak = (byte[])c.Flash.Clone(); c.Partial = true; c.EraseInstead = wrong; i = Open(c); r = TryWrite(c, i, bak, out ok, out said); if (!(r.Contains("differs from the backup at bank " + wrong.ToString("X2")) && !ok)) { Ok(false, "wrong erase of " + wrong.ToString("X2") + ": " + r); return; } }
            Ok(true, "write test: a chip that erases another bank is noticed, and the monitor would not be restarted");
            c = New(stock); bak = (byte[])c.Flash.Clone(); bak[0x250000] ^= 1; i = Open(c); r = TryWrite(c, i, bak, out ok, out said);
            Ok(r.Contains("bank 25") && ok && c.Erases + c.Pages == 0, "write test: refuses if the backup holds other firmware");
            c = New(stock); c.Asleep = true; i = Open(c); i.Enter(); bool a = i.Asleep(); c.Asleep = false; i.Enter(); Ok(a && !i.Asleep(), "standby is recognised");
        }
        // One broken transfer anywhere: nothing outside the bank may change, and a pass must be a real one. Then the test is run again.
        Chip g = New(stock); byte[] b0 = (byte[])g.Flash.Clone(); g.Partial = true; TryWrite(g, Open(g), b0, out ok, out said); int first = g.FirstErase, last = g.Sends;
        var at = Enumerable.Range(first - 30, 45).Concat(Enumerable.Range(1, 60).Select(k => first + (last - first) / 61 * k)).ToArray();
        var kinds = new[] { Chip.Fault.Lost, Chip.Fault.Late, Chip.Fault.Half, Chip.Fault.Silent, Chip.Fault.Unplug }; var fail = new string[at.Length * 5]; int passed = 0;
        Parallel.For(0, fail.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 4) }, x =>
        {
            Chip c = New(stock); byte[] bak = (byte[])c.Flash.Clone(); c.Quiet = c.Partial = true; c.Mode = Chip.Curable[x % Chip.Curable.Length]; c.Kind = kinds[x / at.Length]; c.FaultAt = at[x % at.Length]; bool fine; string s, name = c.Kind + " at " + (c.FaultAt - first) + ": ";
            try
            {
                string r = TryWrite(c, Open(c), bak, out fine, out s); if (r == "passed") System.Threading.Interlocked.Increment(ref passed);
                if (!Rest(c, bak)) fail[x] = name + "changed another bank"; else if (r == "passed" && !(Blank(c) && c.Locked && fine)) fail[x] = name + "passed wrongly";
                else if (c.Kind == Chip.Fault.Unplug && c.Faulted && r == "passed") fail[x] = name + "unplugging went unnoticed"; else if (!fine && c.Kind != Chip.Fault.Unplug) fail[x] = name + "not confirmed: " + r;
                c.FaultAt = -1; var i = Open(c); r = TryWrite(c, i, bak, out fine, out s, c.Kind == Chip.Fault.Unplug); if (fail[x] == null && !(r == "passed" && fine && i.Protected && Same(c.Flash, 0, bak))) fail[x] = name + "second run: " + r;
            }
            catch (Exception e) { fail[x] = name + e.Message; }
        });
        var f = fail.Where(z => z != null).ToList(); Ok(f.Count == 0, "write test with a broken transfer at " + fail.Length + " places: no other bank changes, and it can be run again (" + passed + " still passed)");
        foreach (string z in f.Take(8)) Console.WriteLine("       " + z);
    }
    // Runs the program itself, as typed on the command line
    static string dir;
    static string Run(Chip c, string typed, out int code, params string[] args)
    {
        FlashCli.Connect = delegate { return c; }; var w = new StringWriter(); TextWriter was = Console.Out; TextReader input = Console.In; c.Isp = c.Isp && !c.Restarted; c.Restarted = false;
        Console.SetOut(w); Console.SetIn(new StringReader(typed)); try { code = FlashCli.Main(args); } finally { Console.SetOut(was); Console.SetIn(input); }
        return w.ToString();
    }
    static string Put(string n, byte[] d) { string p = Path.Combine(dir, n); File.WriteAllBytes(p, d); return p; }
    static void Program(byte[] stock, byte[] mod)
    {
        string home = Directory.GetCurrentDirectory(); dir = Path.Combine(Path.GetTempPath(), "fo48u_cli_" + System.Diagnostics.Process.GetCurrentProcess().Id); Directory.CreateDirectory(dir); Directory.SetCurrentDirectory(dir);
        try
        {
            int r; Chip c = New(stock); byte[] was = (byte[])c.Flash.Clone(), after = (byte[])was.Clone(); Array.Copy(mod, 0, after, 0x200000, mod.Length);
            string bak = Put("bak.bin", was), st = Put("stock.bin", stock), mo = Put("mod.bin", mod), other, hash = Guard.Sha(mod); { byte[] x = (byte[])was.Clone(); x[0x1F0010] ^= 1; other = Put("other.bin", x); }
            Func<Chip> fresh = delegate { return new Chip { Flash = (byte[])was.Clone(), Partial = true, Quiet = true }; };
            c = fresh(); string o = Run(c, "no\n", out r, "writetest", bak); Ok(r == 1 && !c.Isp && o.Contains("Cancelled"), "program: writetest needs the typed confirmation");
            c = fresh(); o = Run(c, "WRITETEST\n", out r, "writetest", bak); int whole = c.Sends, start = c.FirstErase;
            Ok(r == 0 && c.Restarted && c.Locked && Same(c.Flash, 0, was) && o.Contains("work on this monitor") && o.Contains("protection is back on") && o.Contains("as before") && o.Contains("USB transfer works too"), "program: writetest passes and restarts the monitor");
            c = fresh(); c.Kind = Chip.Fault.Unplug; c.FaultAt = start + (whole - start) / 4; o = Run(c, "WRITETEST\n", out r, "writetest", bak); bool a = r == 1 && !c.Restarted && o.Contains("Do NOT switch off");
            c.FaultAt = -1; c.Model = null; o = Run(c, "WRITETEST\n", out r, "writetest", bak); a &= r == 1 && o.Contains("did not say which monitor");
            o = Run(c, "WRITETEST\n", out r, "writetest", bak, "--resume"); Ok(a && r == 0 && c.Restarted && c.Locked && Same(c.Flash, 0, was), "program: writetest unplugged midway, no restart, then --resume");
            c = fresh(); c.Mode = Chip.Buffer.Hopeless; o = Run(c, "WRITETEST\n", out r, "writetest", bak); Ok(r == 0 && c.Restarted && c.Locked && Same(c.Flash, 0, was) && o.Contains("transfer does not work. Do not flash") && !o.Contains("works too"), "program: writetest says not to flash if the recovery fails");
            c = fresh(); c.EraseInstead = 0x25; o = Run(c, "WRITETEST\n", out r, "writetest", bak); a = r == 1 && !c.Restarted && o.Contains("at bank 25") && o.Contains("Do NOT switch off"); c.EraseInstead = -1;
            o = Run(c, "WRITETEST\n", out r, "writetest", bak, "--resume"); a &= r == 1 && !c.Restarted && o.Contains("Do NOT switch off");
            o = Run(c, "FLASH\n", out r, "flash", st, "--backup", bak, "--resume"); Ok(a && r == 0 && c.Restarted && Same(c.Flash, 0x200000, stock), "program: writetest that damaged another bank never restarts it, and flash --resume repairs it");
            c = fresh(); c.CorruptPages = 1; o = Run(c, "WRITETEST\n", out r, "writetest", bak); Ok(r == 1 && c.Restarted && Same(c.Flash, 0, was) && o.Contains("firmware on the monitor was not changed") && !o.Contains("work on this monitor"), "program: writetest that fails harmlessly restarts the monitor");
            c = fresh(); c.Asleep = true; o = Run(c, "WRITETEST\n", out r, "writetest", bak); Ok(r == 1 && c.Erases + c.Pages == 0 && (o.Contains("standby") || o.Contains("did not say")), "program: nothing is written in standby");

            c = fresh(); o = Run(c, "FLASH\n", out r, "flash", mo, "--backup", bak); Ok(r == 1 && !c.Isp && o.Contains(hash), "program: flash refuses an unknown image");
            c = fresh(); o = Run(c, "FLASH\n", out r, "flash", mo, "--backup", bak, "--sha256", hash); start = c.FirstErase; whole = c.Sends;
            Ok(r == 0 && c.Restarted && c.Locked && Same(c.Flash, 0, after) && c.Erases == 3 && o.Contains("Writing 2 of 31 banks") && o.Contains("Every byte matches") && o.Contains("as before"), "program: flash writes the changed banks and restarts the monitor");
            o = Run(c, "FLASH\n", out r, "flash", mo, "--backup", bak, "--sha256", hash); Ok(r == 0 && c.Restarted && c.Erases == 3 && o.Contains("already has this firmware"), "program: flash again writes nothing");
            o = Run(c, "FLASH\n", out r, "flash", st, "--backup", bak, "--all"); Ok(r == 0 && c.Restarted && c.Erases == 3 + 32 && Same(c.Flash, 0, was), "program: flash --all writes all 31 banks");
            c = fresh(); c.Kind = Chip.Fault.Unplug; c.FaultAt = start + (whole - start) / 30; o = Run(c, "FLASH\n", out r, "flash", mo, "--backup", bak, "--sha256", hash); a = r == 1 && !c.Restarted && o.Contains("INCOMPLETE") && c.Flash[0x20F8FE] == 0xFF; c.FaultAt = -1; c.Model = null;
            o = Run(c, "FLASH\n", out r, "flash", st, "--backup", other, "--resume"); a &= r == 1 && !c.Restarted && o.Contains("Do NOT switch off");
            o = Run(c, "FLASH\n", out r, "flash", st, "--backup", bak, "--resume"); Ok(a && r == 0 && c.Restarted && c.Locked && Same(c.Flash, 0, was), "program: flash unplugged midway, wrong backup refused without a restart, then --resume with stock");
            c = fresh(); c.KeepOpen = true; o = Run(c, "FLASH\n", out r, "flash", mo, "--backup", bak, "--sha256", hash); Ok(r == 0 && o.Contains("WARNING") && !o.Contains("is back on"), "program: warns if write protection does not come back");
            c = fresh(); o = Run(c, "CHECK\n", out r, "check", mo); a = r == 0 && o.Contains("1 of 31 banks differ"); string nb = Path.Combine(dir, "new.bin"); o = Run(c, "BACKUP\n", out r, "backup", nb); Ok(a && r == 0 && Same(File.ReadAllBytes(nb), 0, was) && c.Erases + c.Pages == 0, "program: check and backup still work");
        }
        finally { Directory.SetCurrentDirectory(home); Directory.Delete(dir, true); }
    }
    static void ChangedOnly(byte[] stock, byte[] mod)
    {
        Chip c = New(stock); byte[] was = (byte[])c.Flash.Clone(); var i = Open(c); i.Enter(); var w = new List<string>(); int seen = 0;
        bool wrote = i.Flash(mod, delegate(int n, int of) { w.Add(n + "/" + of); }, delegate(int n, int of) { seen = n; }, true);
        Ok(wrote && Same(c.Flash, 0x200000, mod) && Same(c.Flash.Take(0x200000).ToArray(), 0, was.Take(0x200000).ToArray()) && c.Erases == 3 && c.Banks.SetEquals(new[] { 0x20, 0x32 }) && string.Join(" ", w.ToArray()) == "0/2 1/2 2/2" && seen == 31 && c.Locked && i.Protected, "changed banks only: writes 2 of 31 banks, reads back all, protection back on");
        c = New(mod); i = Open(c); i.Enter(); int from = c.Trace.Count; wrote = i.Flash(mod, delegate { }, delegate { }, true);
        Ok(!wrote && c.Erases + c.Pages == 0 && !c.Trace.Skip(from).Any(x => x == "60-69" || x.StartsWith("E3-")), "changed banks only: same firmware, nothing is written or unlocked");
        c = New(stock); c.Flash[0x2A050A] ^= 0x01; c.Flash[0x2A050B] ^= 0x07; i = Open(c); i.Enter(); i.Flash(mod, delegate { }, delegate { }, true);
        Ok(Same(c.Flash, 0x200000, mod) && c.Banks.SetEquals(new[] { 0x20, 0x32, 0x2A }) && c.Locked, "changed banks only: a difference the checksums cannot see is found by reading back, and repaired");
        c = New(stock); c.FailAfterPages = 300; i = Open(c); i.Enter(); bool t = Throws(delegate { i.Flash(mod, delegate { }, delegate { }, true); }) && c.Flash[0x20F8FE] == 0xFF; c.FailAfterPages = -1; i = Open(c); i.Enter(); i.Flash(stock, delegate { }, delegate { }, true);
        Ok(t && Same(c.Flash, 0x200000, stock) && c.Locked && i.Protected && c.Banks.SetEquals(new[] { 0x20, 0x32 }), "changed banks only: unplugged midway, then resumed with stock");
        c = New(stock); c.KeepOpen = true; i = Open(c); i.Enter(); i.Flash(mod, delegate { }, delegate { }, true); Ok(Same(c.Flash, 0x200000, mod) && !i.Protected, "write protection that does not come back is reported");
        c.KeepOpen = false; i = Open(c); i.Enter(); int pages = c.Pages; wrote = i.Flash(mod, delegate { }, delegate { }, true); Ok(wrote && c.Pages == pages && c.Locked && i.Protected, "running it again then only reads back and protects the chip");
    }

    static int Main(string[] a)
    {
        string part = a[a.Length - 1]; a = a.Take(a.Length - 1).ToArray();
        string stockPath = Path.GetFullPath(a[0]); byte[] stock = File.ReadAllBytes(stockPath), mod = (byte[])stock.Clone(); mod[0x12915B] ^= 1; mod[0x12FF00] = 0;
        byte[] old = (byte[])stock.Clone(); for (int i = 0; i < 5000; i++) old[i * 300] ^= 0x55;
        if (part == "faults-all") Faults(old, mod, false);
        else if (part == "faults-changed") Faults(stock, mod, true);
        else if (part == "faults-twice") Twice(stock, mod);
        else if (part == "writetest") WriteTests(stock);
        else if (part == "program") Program(stock, mod);
        if (part != "main") return bad;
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
        { Chip c = New(old); c.CorruptPages = 1 << 30; var i = Open(c); i.Enter(); Ok(Throws(delegate { i.Flash(mod, delegate { }, delegate { }); }) && !c.Restarted && c.Flash[0x200000] == 0xFF && c.Resets == 0, "permanent failure stops, no restart, first bank left blank"); }
        { Chip c = New(old); c.StuckErase = 0x25; var i = Open(c); i.Enter(); Ok(Throws(delegate { i.Flash(mod, delegate { }, delegate { }); }), "failed erase stops"); }
        {
            Chip c = New(old); c.SneakyAt = 0x2A0500; c.SneakyTimes = 1; var i = Open(c); i.Enter(); int seen = 0; i.Flash(mod, delegate { }, delegate(int n, int of) { seen = n; });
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
        ChangedOnly(stock, mod);
        { int c = 0; foreach (byte b in stock) { c ^= b; for (int k = 0; k < 8; k++) c = (c & 0x80) != 0 ? (c << 1 ^ 7) & 0xFF : c << 1; } Ok(Isp.Crc8(stock, 0, stock.Length) == c, "checksum table agrees with the bit-by-bit calculation"); }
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
        return bad;
    }
}
