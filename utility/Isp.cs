// Realtek flash programming over the monitor's USB control endpoint (HID 0BDA:1100).
// The write sequence is the one in RFlash.dll fnNewFlashBIOS(srcType 2), which Gigabyte's OSD Sidekick uses for the FO48U.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

public class IspException : Exception { public IspException(string m) : base(m) { } }

// One HID output/input report exchange. The tests replace this with a simulated chip.
public interface IReports : IDisposable
{
    int OutLength { get; }
    int InLength { get; }
    void Send(byte[] report);
    byte[] Receive();
}

public class UsbReports : IReports
{
    const ushort Vid = 0x0BDA, Pid = 0x1100;
    [StructLayout(LayoutKind.Sequential)] struct IfData { public int Size; public Guid Class; public int Flags; public IntPtr Reserved; }
    [StructLayout(LayoutKind.Sequential)] struct Attr { public int Size; public ushort Vid, Pid, Version; }
    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("hid.dll")] static extern bool HidD_GetAttributes(IntPtr h, ref Attr a);
    [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(IntPtr h, out IntPtr p);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr p);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr p, [Out] ushort[] caps);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_SetOutputReport(IntPtr h, byte[] b, int n);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetInputReport(IntPtr h, byte[] b, int n);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern IntPtr SetupDiGetClassDevsW(ref Guid g, IntPtr e, IntPtr w, int f);
    [DllImport("setupapi.dll")] static extern bool SetupDiEnumDeviceInterfaces(IntPtr s, IntPtr d, ref Guid g, int i, ref IfData o);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr s, ref IfData i, IntPtr d, int n, out int need, IntPtr x);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr s);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateFileW(string n, uint a, uint s, IntPtr p, uint c, uint f, IntPtr t);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    IntPtr handle = new IntPtr(-1);
    public int OutLength { get; private set; }
    public int InLength { get; private set; }

    static List<string> Find()
    {
        var found = new List<string>(); Guid g; HidD_GetHidGuid(out g);
        IntPtr set = SetupDiGetClassDevsW(ref g, IntPtr.Zero, IntPtr.Zero, 0x12);
        try
        {
            var d = new IfData { Size = Marshal.SizeOf(typeof(IfData)) };
            for (int i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref d); i++)
            {
                int need; SetupDiGetDeviceInterfaceDetailW(set, ref d, IntPtr.Zero, 0, out need, IntPtr.Zero);
                IntPtr p = Marshal.AllocHGlobal(need);
                try
                {
                    Marshal.WriteInt32(p, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetailW(set, ref d, p, need, out need, IntPtr.Zero)) continue;
                    string path = Marshal.PtrToStringUni(IntPtr.Add(p, 4));
                    if (path.ToLowerInvariant().Contains("vid_0bda&pid_1100")) found.Add(path);
                }
                finally { Marshal.FreeHGlobal(p); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return found;
    }

    public UsbReports()
    {
        List<string> all = Find();
        if (all.Count == 0) throw new IspException("The monitor's USB control device (0BDA:1100) was not found.\r\nConnect the monitor's USB upstream port to this PC.");
        if (all.Count > 1) throw new IspException("Found " + all.Count + " Realtek monitor control devices. Unplug the others so only the FO48U is connected.");
        // Opened for this program alone: another one talking to the monitor at the same time could mix up the replies
        handle = CreateFileW(all[0], 0xC0000000, 0, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle == new IntPtr(-1)) throw new IspException("Could not open the USB control device (error " + Marshal.GetLastWin32Error() + "). Close OSD Sidekick, Gigabyte Control Center and any other program that controls the monitor.");
        try
        {
            var a = new Attr { Size = Marshal.SizeOf(typeof(Attr)) }; IntPtr pp; var caps = new ushort[32];
            if (!HidD_GetAttributes(handle, ref a) || a.Vid != Vid || a.Pid != Pid) throw new IspException("Unexpected USB device.");
            if (!HidD_GetPreparsedData(handle, out pp)) throw new IspException("Could not read the USB report format.");
            int ok = HidP_GetCaps(pp, caps); HidD_FreePreparsedData(pp);
            if (ok != 0x110000) throw new IspException("Could not read the USB report format.");
            InLength = caps[2]; OutLength = caps[3];
        }
        catch { Dispose(); throw; }
    }

    public void Send(byte[] r) { if (!HidD_SetOutputReport(handle, r, r.Length)) throw new IspException("USB write failed (error " + Marshal.GetLastWin32Error() + ")."); }
    public byte[] Receive()
    {
        var b = new byte[InLength];
        if (!HidD_GetInputReport(handle, b, b.Length)) throw new IspException("USB read failed (error " + Marshal.GetLastWin32Error() + ").");
        return b;
    }
    public void Dispose() { if (handle != new IntPtr(-1)) { CloseHandle(handle); handle = new IntPtr(-1); } }
}

public class Isp
{
    public const int Bank = 0x10000, FlashBanks = 64, UserBase = 0x20, UserBanks = 31;
    const byte Slave = 0x94;
    const int DataOffset = 0x40 + 1, Page = 256, Ring = 512, Chunk = 64, Sub = 0x1000;
    readonly IReports usb;
    public int PollDelay = 2, ReplyDelay = 150;
    public bool ExtraVerify = true;     // tests turn this off to compare with the vendor's exact traffic
    public byte[] Id;
    public Action<string> Detail = delegate { };     // what the chip did while recovering, for the log file
    public bool Protected;              // after Flash or WriteTest: the chip confirmed that its write protection is back on

    public Isp(IReports r)
    {
        usb = r;
        if (r.OutLength < DataOffset + Chunk + 1 || r.InLength < Chunk + 1)
            throw new IspException("Unexpected USB report size (" + r.OutLength + "/" + r.InLength + ").");
    }

    // ---- register access: I2C to slave 0x94, tunnelled through HID reports ----
    void Write(params byte[] data) { WriteTo(Slave, data); }
    void WriteTo(byte slave, byte[] data)
    {
        var r = new byte[usb.OutLength];
        r[1] = 0x40; r[2] = 0xC6; r[7] = (byte)data.Length; r[9] = slave; r[11] = 0x80;
        Array.Copy(data, 0, r, DataOffset, data.Length); usb.Send(r);
    }
    byte[] Read(byte reg, int n) { return ReadFrom(Slave, reg, n); }
    byte[] ReadFrom(byte slave, byte reg, int n)
    {
        var r = new byte[usb.OutLength];
        r[1] = 0x40; r[2] = 0xD6; r[3] = reg; r[7] = (byte)n; r[9] = slave; r[10] = 1; r[11] = 0x80;
        usb.Send(r); byte[] a = usb.Receive(); var o = new byte[n]; Array.Copy(a, 1, o, 0, n); return o;
    }
    byte Read(byte reg) { return Read(reg, 1)[0]; }
    bool Wait(byte reg, byte mask, byte want, int tries)
    {
        for (int i = 0; i < tries; i++) { if ((Read(reg) & mask) == want) return true; if (PollDelay > 0) Thread.Sleep(PollDelay); }
        return false;
    }
    void Need(bool ok, string what) { if (!ok) throw new IspException("Timed out: " + what + "."); }

    // ---- identification ----
    // Ordinary DDC/CI read of the model name (E0 5E), as Gigabyte's FWUPD does it. Does not disturb the monitor.
    // Returns null if there is no valid answer.
    public string Model()
    {
        for (int t = 0; t < 4; t++)
        {
            // Gigabyte leaves the address 6E out of the checksum (6D); the DDC/CI standard includes it (03).
            // F06 and F08 answer both, once a packet reaches their command handler.
            var q = new byte[36]; q[0] = 0x51; q[1] = 0x83; q[2] = 0x01; q[3] = 0xE0; q[4] = 0x5E; q[5] = (byte)(t % 2 == 0 ? 0x6D : 0x03);
            WriteTo(0x6E, q); Thread.Sleep(ReplyDelay);
            string m = ParseModel(ReadFrom(0x6E, 0x51, 36)); if (m != null) return m;
            Thread.Sleep(ReplyDelay);
        }
        return null;
    }
    // 6E 80+n 02 00 E0 5E FF name checksum
    static string ParseModel(byte[] r)
    {
        int n = r[1] & 0x7F, name = n - 5; if (r[0] != 0x6E || (r[1] & 0x80) == 0 || name < 1 || n + 2 >= r.Length) return null;
        if (r[2] != 2 || r[3] != 0 || r[4] != 0xE0 || r[5] != 0x5E) return null;
        byte ck = 0x50; for (int i = 0; i < n + 2; i++) ck ^= r[i]; if (ck != r[n + 2]) return null;
        for (int i = 7; i < 7 + name; i++) if (r[i] < 0x20 || r[i] > 0x7E) return null;
        return System.Text.Encoding.ASCII.GetString(r, 7, name);
    }

    // ---- session ----
    // Stops the monitor's processor and sets up the flash controller. Changes no flash contents.
    public void Enter()
    {
        Write(0x6F, 0x80); Need(Wait(0x6F, 0x80, 0x80, 50), "the monitor did not enter programming mode");
        Write(0xF4, 0x9F); Write(0xF5, 0x06); Write(0xF4, 0xA0); Write(0xF5, 0x74);
        Write(0xF2, (byte)(Read(0xF2) & 0x7F)); Write(0x55, (byte)(Read(0x55) & 0x7F)); Write(0x55, (byte)(Read(0x55) & 0xFE | 0x80));
        Write(0x56, 0x47); Write(0x57, 0); Write(0x58, 0); Write(0x59, 3); Write(0x5A, 0x36); Write(0x5B, 0x22); Write(0x5C, 0x26); Write(0x5F, 1);
        Write(0x6A, 3); Write(0x6B, 0x0B); Write(0x6C, 0); Write(0x62, 6); Write(0x63, 0x50); Write(0xED, 0x88); Write(0xEE, 4);
        if (ExtraVerify) Id = ReadId();
    }
    // Restarts the monitor. It usually drops off USB before the write is acknowledged, which Windows reports as an error.
    public void Restart() { try { Write(0xEE, 2); } catch (IspException) { } }

    byte[] ReadId()
    {
        Write(0x60, 0x46); Write(0x61, 0x9F); Write(0x60, 0x47); Need(Wait(0x60, 1, 0, 600), "reading the flash ID");
        return new[] { Read(0x67), Read(0x68), Read(0x69) };
    }
    // Status registers 1-3 (05, 35, 15): shows the write protection. Chips without 2 and 3 return arbitrary values for them.
    public byte[] Status()
    {
        var o = new byte[3];
        for (int i = 0; i < 3; i++)
        {
            Write(0x60, 0x42); Write(0x61, new byte[] { 0x05, 0x35, 0x15 }[i]); Write(0x60, 0x43);
            Need(Wait(0x60, 1, 0, 600), "reading the flash status"); o[i] = Read(0x67);
        }
        return o;
    }
    // Reads return zeros while the monitor is in standby (reported for the M28U, which has a related scaler and the same
    // flash chip). The start-up firmware begins with a jump, so 64 zeros there are never real.
    public bool Asleep() { return Array.TrueForAll(Id, x => x == 0) || Array.TrueForAll(ReadRange(0, Chunk), x => x == 0); }
    byte Signature()
    {
        Write(0x60, 0x5A); Write(0x61, 0xAB); Write(0x64, 0); Write(0x65, 0); Write(0x66, 0); Write(0x60, 0x5B);
        Need(Wait(0x60, 1, 0, 600), "reading the flash signature"); return Read(0x67);
    }
    void WriteStatus(bool unlock)
    {
        byte[] id = ReadId(); byte sig = Signature();
        bool known = id[0] == 0xC2 && id[1] == 0x20 && id[2] == 0x16 && sig == 0x15;
        Write(0x60, 0x68); Write(0x61, 1); Write(0x64, (byte)(unlock ? 0 : known ? 0xBC : 0xFF)); Write(0x60, 0x69);
        Need(Wait(0x60, 1, 0, 600), "changing flash write protection");
    }
    void Address(byte reg, int a) { Write(reg, (byte)(a >> 16)); Write((byte)(reg + 1), (byte)(a >> 8)); Write((byte)(reg + 2), (byte)a); }

    // ---- reading ----
    // CRC-8 (polynomial 07) calculated by the chip over [start, start + length)
    public byte Crc(int start, int length)
    {
        Address(0x64, start); Address(0x72, start + length - 1);
        Write(0x6F, (byte)(Read(0x6F, 10)[0] | 4)); Need(Wait(0x6F, 4, 0, 600), "the chip's checksum"); return Read(0x75);
    }
    // True if the chip's checksum of this part is the expected one. Asked up to three times, as a lost transfer gives a wrong answer.
    public bool Check(int start, int length, byte want)
    {
        for (int t = 0; ; t++)
        {
            try { if (Crc(start, length) == want) return true; if (t == 2) return false; }
            catch (IspException) { if (t == 2) throw; Thread.Sleep(50); }
        }
    }
    static readonly byte[] CrcTable = MakeTable();
    static byte[] MakeTable()
    {
        var t = new byte[256];
        for (int i = 0; i < 256; i++) { int c = i; for (int k = 0; k < 8; k++) c = (c & 0x80) != 0 ? (c << 1 ^ 7) & 0xFF : c << 1; t[i] = (byte)c; }
        return t;
    }
    public static byte Crc8(byte[] d, int at, int n) { byte c = 0; for (int i = at; i < at + n; i++) c = CrcTable[c ^ d[i]]; return c; }
    // The vendor's updater never reads flash, so this path is checked against the chip's own checksums by ReadBank.
    // Measured on an FO48U: after a read command the data port (70) returns a stale byte in place of the first one, then
    // correct data. The result registers (67-69) hold the right first bytes when the address is sent with the command (5E).
    byte[] ReadRange(int start, int n)
    {
        Write(0x60, 0x5E); Write(0x61, 3); Address(0x64, start); Write(0x60, 0x5F); Need(Wait(0x60, 1, 0, 600), "a flash read"); byte first = Read(0x67);
        var o = new byte[n]; for (int i = 0; i < n; i += Chunk) Array.Copy(Read(0x70, Chunk), 0, o, i, Chunk);
        o[0] = first; return o;
    }
    byte[] ReadChecked(int start, int n)
    {
        for (int t = 0; ; t++)
        {
            byte[] b = ReadRange(start, n); if (Crc8(b, 0, n) == Crc(start, n)) return b;
            if (t == 2) throw new IspException("Flash read at " + start.ToString("X6") + " does not match the chip's checksum.");
        }
    }
    public byte[] ReadBank(int bank)
    {
        var o = new byte[Bank]; for (int s = 0; s < Bank; s += Sub) Array.Copy(ReadChecked(bank * Bank + s, Sub), 0, o, s, Sub);
        return o;
    }

    // ---- writing ----
    void EnableWrites()
    {
        // Releases the flash chip's write-protect pin
        Write(0xF4, 0x9F); Write(0xF5, 0x10); Write(0xF4, 0x0A); byte v = (byte)(Read(0xF5) & 0xF9 | 1);
        Write(0xF4, 0x0A); Write(0xF5, v); Write(0xE3, (byte)(Read(0xE3) | 4));
        WriteStatus(true);
    }
    // Allows writing, and checks everything that has to work before the first erase
    void Unlock()
    {
        if (!ExtraVerify) { EnableWrites(); return; }
        try
        {
            EnableWrites();
            if ((Status()[0] & 0x7C) != 0) throw new IspException("The flash chip stayed write-protected.");
            Address(0x64, UserBase * Bank);
            if (Read(0x64) != UserBase) throw new IspException("The erase address could not be read back from the chip, so erasing is not safe.");
        }
        catch (IspException) { Lock(); throw; }
    }
    // Bits 2-4 of the status are set on every supported chip while it is protected
    bool Guarded() { return (Status()[0] & 0x1C) == 0x1C; }
    // Switches write protection back on and asks the chip whether it is.
    // The pin released above is pulled low again by the firmware's own start-up code (F08 00:E073).
    bool Lock()
    {
        if (!ExtraVerify) { WriteStatus(false); return true; }
        for (int t = 0; t < 3; t++) try { WriteStatus(false); if (Guarded()) return true; } catch (IspException) { Thread.Sleep(50); }
        return false;
    }
    void Erase(int bank)
    {
        if (bank < UserBase || bank >= UserBase + UserBanks) throw new InvalidOperationException("bank outside the firmware area");
        Address(0x64, bank * Bank); Write(0x60, 0xB8); Write(0x61, 0xD8);
        // If the address did not arrive, the chip would erase wherever the last command pointed, possibly the start-up firmware
        if (ExtraVerify && Read(0x64) != bank) throw new IspException("The erase address did not reach the chip.");
        Write(0x60, 0xB9);
        Need(Wait(0x60, 1, 0, 3000), "erasing bank " + bank.ToString("X2"));     // chips of this kind may take over a second
        if (Crc(bank * Bank, Bank) != 0xDE) throw new IspException("Bank " + bank.ToString("X2") + " did not erase.");
    }
    void Program(int bank, byte[] img, int at)
    {
        PageSetup(bank);
        for (int p = 0; p < Bank; p += Page)
        {
            Need(Wait(0x6F, 0x10, 0x10, 100), "the program buffer"); Write(0x65, (byte)(p >> 8));
            bool blank = true; for (int i = 0; i < Page && blank; i++) blank = img[at + p + i] == 0xFF;
            if (blank) continue;
            for (int c = 0; c < Page; c += Chunk) { var b = new byte[Chunk + 1]; b[0] = 0x70; Array.Copy(img, at + p + c, b, 1, Chunk); Write(b); }
            Start("programming bank " + bank.ToString("X2"));
        }
    }
    void FlashBank(int n, byte[] img, int at)
    {
        int bank = UserBase + n;
        Erase(bank); Program(bank, img, at);
        bool ok = Crc(bank * Bank, Bank) == Crc8(img, at, Bank);
        for (int s = 0; ExtraVerify && ok && s < Bank; s += Sub) ok = Crc(bank * Bank + s, Sub) == Crc8(img, at + s, Sub);
        if (!ok) throw new IspException("Bank " + bank.ToString("X2") + " failed its checksum after writing.");
    }
    // Retries start here, so a normal flash sends exactly what the vendor's does.
    void WriteBank(int n, byte[] img, int at)
    {
        bool again = false; Retry(delegate { if (again) AlignBuffer(UserBase + n); again = true; FlashBank(n, img, at); });
    }
    // A transfer that fails partway through a page leaves the chip's page buffer out of step, which spoils every page after
    // it. Measured on an FO48U (27 December 2026): the buffer is a ring of 512 bytes. Each page write takes the next 256
    // bytes out of it, whether or not they have arrived, nothing empties it, and it never reports that it is full. So the
    // distance between what was loaded and what was written stays wrong until it is corrected. It is measured with test pages
    // in the bank, which has to be rewritten anyway, and then made up with exactly the missing bytes. Returns true if that
    // worked. mayReset is only for the write test: if nothing else works, it resets the flash controller and returns false.
    // That may let the monitor's processor run for a moment, which must not happen while its firmware is erased.
    bool AlignBuffer(int bank, bool mayReset = false)
    {
        const int tries = 5; int off = 0;
        for (int t = 0; t < tries + (mayReset ? 1 : 0); t++)
        {
            try
            {
                if (t == tries) { Write(0x6F, 0x81); Detail("flash controller reset, control register " + Read(0x6F).ToString("X2")); off = 0; Enter(); EnableWrites(); }
                Erase(bank); PageSetup(bank);
                if (off > 0)
                {
                    int more = (Ring - off) % Page; bool page = (off + more) % Ring != 0; Load(TestPage(0), more);
                    if (page) { Write(0x65, 0); Start("emptying the page buffer"); }
                    Detail("added " + more + " bytes" + (page ? " and wrote a page" : ""));
                }
                off = Offset(bank); if (off == 0) return t < tries;
            }
            catch (IspException e) { Detail("failed: " + e.Message); off = 0; }
        }
        throw new IspException("The chip's page buffer stays out of step.");
    }
    static byte[] TestPage(int p) { var o = new byte[Page]; for (int i = 0; i < Page; i++) o[i] = (byte)((2 * p + 1) * i + 29 * p); return o; }
    // What test page p looks like if "off" more bytes were loaded than written: part of it is from the page before
    static byte[] Shifted(int p, int off)
    {
        byte[] was = TestPage(p - 1), now = TestPage(p), o = new byte[Page];
        for (int i = 0; i < Page; i++) { int k = (Page + i - off + Ring) % Ring; o[i] = k < Page ? was[k] : now[k - Page]; }
        return o;
    }
    // Writes three test pages, reads them back, and returns how many bytes more were loaded than written (0 to 511),
    // or -1 if the pages do not fit any number. The first page may hold older data, so only the other two are compared.
    int Offset(int bank)
    {
        for (int p = 1; p < 4; p++) { Need(Wait(0x6F, 0x10, 0x10, 100), "the program buffer"); Write(0x65, (byte)p); Load(TestPage(p), Page); Start("writing a test page"); }
        var b = new byte[4][]; for (int p = 1; p < 4; p++) b[p] = ReadChecked(bank * Bank + (p << 8), Page);
        int off = 0; while (off < Ring && !(Equal(b[2], Shifted(2, off)) && Equal(b[3], Shifted(3, off)))) off++;
        if (off == Ring || off == 0 && !Equal(b[1], TestPage(1))) off = -1;
        Detail(off == 0 ? "page buffer in step" : off > 0 ? "page buffer out of step by " + off + " bytes" : "page buffer out of step, test pages not recognised");
        for (int p = 1; p < 4 && off != 0; p++) Detail("test page " + p + ": " + BitConverter.ToString(b[p]).Replace("-", ""));
        return off;
    }
    static bool Equal(byte[] a, byte[] b) { for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false; return true; }
    void PageSetup(int bank) { Write(0x6D, 2); Write(0x71, 0xFF); Write(0x64, (byte)bank); Write(0x66, 0); }
    void Start(string what) { Write(0x6F, 0xA0); Need(Wait(0x6F, 0x20, 0, 600), what); }
    void Load(byte[] d, int n)
    {
        for (int c = 0; c < n; c += Chunk) { var b = new byte[Math.Min(Chunk, n - c) + 1]; b[0] = 0x70; Array.Copy(d, c, b, 1, b.Length - 1); Write(b); }
    }
    // Writes the image, or with changedOnly just the banks whose checksums differ from it. Returns false if there was
    // nothing to do. The first bank is always rewritten: it is erased first and written last, as the vendor does, so
    // the monitor never starts a half-written image. Every bank is read back at the end, including those left alone,
    // because a checksum misses 1 difference in 256. On an exception the monitor is left in programming mode.
    // written(0, total) is called just before the first erase: until then nothing has changed.
    public bool Flash(byte[] img, Action<int, int> written, Action<int, int> compared, bool changedOnly = false)
    {
        if (img.Length != UserBanks * Bank) throw new ArgumentException("image size");
        var todo = new List<int>(); for (int n = 0; n < UserBanks; n++) if (!changedOnly || Differs(n, img)) todo.Add(n);
        // Nothing to write, but unprotected: an earlier flash was cut off while reading back. Finish that and protect the chip.
        if (todo.Count == 0 && Guarded()) { Protected = true; return false; }
        if (todo.Count > 0 && todo[0] != 0) todo.Insert(0, 0);
        Protected = false; Unlock();
        written(0, todo.Count); if (todo.Count > 0) Retry(delegate { Erase(UserBase); });
        for (int i = todo.Count - 1; i >= 0; i--) { WriteBank(todo[i], img, todo[i] * Bank); written(todo.Count - i, todo.Count); }
        if (ExtraVerify) for (int n = UserBanks - 1; n >= 0; n--) { Compare(n, img); compared(UserBanks - n, UserBanks); }
        Protected = Lock(); return true;
    }
    bool Differs(int n, byte[] img)
    {
        for (int s = n * Bank; s < (n + 1) * Bank; s += Sub) if (!Check(UserBase * Bank + s, Sub, Crc8(img, s, Sub))) return true;
        return false;
    }
    // Reads a bank back and compares every byte. The chip's CRC-8 alone misses 1 in 256 damaged places, however small
    // the pieces it is taken over. A bad bank is written again, with the first bank erased meanwhile.
    void Compare(int n, byte[] img)
    {
        for (int t = 0; ; t++)
        {
            byte[] b = null; Retry(delegate { b = ReadBank(UserBase + n); }); int i = 0; while (i < Bank && b[i] == img[n * Bank + i]) i++;
            if (i == Bank) return;
            if (t == 2) throw new IspException("Bank " + (UserBase + n).ToString("X2") + " reads back differently from the file.");
            if (n != 0) { Retry(delegate { Erase(UserBase); }); WriteBank(n, img, n * Bank); }
            WriteBank(0, img, 0);
        }
    }

    // ---- write test ----
    // Does everything Flash does, on one bank that F06 and F08 leave blank and whose neighbours are blank too.
    public const int TestBank = 0x17;
    // Every page is different, and all bits are written both ways. One page in 16 is left out, as blank pages are in a flash.
    static byte[] Pattern(bool second)
    {
        var o = new byte[Bank];
        for (int i = 0; i < Bank; i++) { int p = i >> 8; o[i] = p % 16 == 15 ? (byte)0xFF : (byte)(second ? ~(i + p) : i + p); }
        return o;
    }
    // Returns false if only the last part, recovering from a broken transfer, did not work. Nothing is retried, so that a
    // problem shows. The bank is blank again afterwards. begin() is called just before the first erase.
    // resume: an earlier test was cut off, so the bank may hold its leftovers and the page buffer may be out of step.
    public bool WriteTest(Action<string> say, Action begin, bool resume = false)
    {
        int bank = UserBase + TestBank; var blank = new byte[Bank]; for (int i = 0; i < Bank; i++) blank[i] = 0xFF;
        if (!resume && !Array.TrueForAll(ReadBank(bank), x => x == 0xFF)) throw new IspException("Bank " + bank.ToString("X2") + " is not blank on this monitor. If an earlier write test was interrupted, run it again with --resume.");
        Protected = false; Unlock(); begin(); bool recovers = true; IspException failed = null;
        try
        {
            if (resume) AlignBuffer(bank);
            say("Erasing, writing and reading back bank " + bank.ToString("X2") + ", which the firmware does not use..."); byte[] first = Pattern(false); FlashBank(TestBank, first, 0); Same(ReadBank(bank), first, "reads back differently from what was written.");
            say("Worked. Now recovering from broken transfers: pages that are deliberately left unfinished...");
            // A negative number: the page is written although only so many bytes arrived, as if one transfer was lost unnoticed
            foreach (int n in new[] { 64, 192, 256, 100, -192 })
            {
                Load(Pattern(true), Math.Abs(n)); if (n < 0) { PageSetup(bank); Write(0x65, 0); Start("writing an unfinished page"); }
                string s = "page " + (n < 0 ? "written" : "left") + " after " + Math.Abs(n) + " bytes"; Detail(s);
                try { if (AlignBuffer(bank, true)) continue; s += ": only a reset of the flash controller helped, which flash does not do."; } catch (IspException e) { s += ": " + e.Message; }
                recovers = false; say("Recovery did not work, " + s); break;
            }
            if (recovers)
            {
                say("Worked. Now writing the bank after a broken transfer in the way flash does it..."); byte[] d = Pattern(true); Load(d, Chunk);
                try { WriteBank(TestBank, d, 0); } catch (IspException e) { recovers = false; say("Recovery did not work: " + e.Message); }
                if (recovers) Same(ReadBank(bank), d, "reads back differently from what was written.");
            }
        }
        catch (IspException e) { failed = e; try { AlignBuffer(bank); } catch (IspException) { } }
        try { Retry(delegate { Erase(bank); }); if (failed == null) Same(ReadBank(bank), blank, "is not blank after the last erase."); }
        catch (IspException e) { if (failed == null) failed = e; }
        Protected = Lock(); if (failed != null) throw failed;
        return recovers;
    }
    static void Same(byte[] a, byte[] b, string what) { if (!Equal(a, b)) throw new IspException("The test bank " + what); }

    void Retry(Action a) { for (int t = 0; ; t++) try { a(); return; } catch (IspException e) { Detail("failed: " + e.Message); if (t == 2) throw; Thread.Sleep(50); } }
}
