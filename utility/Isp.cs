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
    const int DataOffset = 0x40 + 1, Page = 256, Chunk = 64, Sub = 0x1000;
    readonly IReports usb;
    public int PollDelay = 2, ReplyDelay = 150;
    public bool ExtraVerify = true;     // tests turn this off to compare with the vendor's exact traffic
    public byte[] Id;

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
    public static byte Crc8(byte[] d, int at, int n)
    {
        int c = 0;
        for (int i = at; i < at + n; i++) { c ^= d[i]; for (int k = 0; k < 8; k++) c = (c & 0x80) != 0 ? (c << 1 ^ 7) & 0xFF : c << 1; }
        return (byte)c;
    }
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
        Write(0x6D, 2); Write(0x71, 0xFF); Write(0x64, (byte)bank); Write(0x66, 0);
        for (int p = 0; p < Bank; p += Page)
        {
            Need(Wait(0x6F, 0x10, 0x10, 100), "the program buffer"); Write(0x65, (byte)(p >> 8));
            bool blank = true; for (int i = 0; i < Page && blank; i++) blank = img[at + p + i] == 0xFF;
            if (blank) continue;
            for (int c = 0; c < Page; c += Chunk) { var b = new byte[Chunk + 1]; b[0] = 0x70; Array.Copy(img, at + p + c, b, 1, Chunk); Write(b); }
            Write(0x6F, 0xA0); Need(Wait(0x6F, 0x20, 0, 600), "programming bank " + bank.ToString("X2"));
        }
    }
    void FlashBank(int n, byte[] img)
    {
        int bank = UserBase + n;
        Erase(bank); Program(bank, img, n * Bank);
        bool ok = Crc(bank * Bank, Bank) == Crc8(img, n * Bank, Bank);
        for (int s = 0; ExtraVerify && ok && s < Bank; s += Sub) ok = Crc(bank * Bank + s, Sub) == Crc8(img, n * Bank + s, Sub);
        if (!ok) throw new IspException("Bank " + bank.ToString("X2") + " failed its checksum after writing.");
    }
    // Retries start here, so a normal flash sends exactly what the vendor's does.
    void WriteBank(int n, byte[] img)
    {
        bool again = false; Retry(delegate { if (again) AlignBuffer(UserBase + n); again = true; FlashBank(n, img); });
    }
    // A transfer that fails partway through a page can leave data in the chip's page buffer, which would shift every page
    // written after it. How this chip empties the buffer is not known, so the result is measured: test pages are written to
    // the bank, which has to be rewritten anyway, and read back.
    void AlignBuffer(int bank)
    {
        Erase(bank); Write(0x6D, 2); Write(0x71, 0xFF); Write(0x64, (byte)bank); Write(0x66, 0);
        var test = new byte[Page]; for (int i = 0; i < Page; i++) test[i] = (byte)i;
        for (int p = 0; p < 4; p++)
        {
            // The first page fills up and writes out whatever is left over. A full buffer accepts nothing until it is written.
            Write(0x65, (byte)p);
            if ((Read(0x6F) & 0x10) != 0) try { Load(test, Page); } catch (IspException) { if (p > 0) throw; }
            else if (p > 0) throw new IspException("The chip's page buffer stays full.");
            Write(0x6F, 0xA0); Need(Wait(0x6F, 0x20, 0, 600), "emptying the page buffer"); if (p == 0) continue;
            byte[] b = ReadChecked(bank * Bank + (p << 8), Page); int shift = b[0];
            for (int i = 0; i < Page; i++) if (b[i] != (byte)(shift + i)) throw new IspException("The chip's page buffer returns wrong data.");
            if (shift == 0) return;
            Load(test, shift);      // the buffer wraps around, so this many more bytes bring it back to its start
            Write(0x64, (byte)bank); Write(0x66, 0);
        }
        throw new IspException("The chip's page buffer stays out of step.");
    }
    void Load(byte[] d, int n)
    {
        for (int c = 0; c < n; c += Chunk) { var b = new byte[Math.Min(Chunk, n - c) + 1]; b[0] = 0x70; Array.Copy(d, c, b, 1, b.Length - 1); Write(b); }
    }
    // First bank erased first and written last, as the vendor does. On an exception the monitor is left in programming mode.
    // written(0) is called just before the first erase: until then nothing has changed.
    public void Flash(byte[] img, Action<int> written, Action<int> compared)
    {
        if (img.Length != UserBanks * Bank) throw new ArgumentException("image size");
        EnableWrites();
        if (ExtraVerify && (Status()[0] & 0x7C) != 0) throw new IspException("The flash chip stayed write-protected.");
        if (ExtraVerify)
        {
            Address(0x64, UserBase * Bank);
            if (Read(0x64) != UserBase) throw new IspException("The erase address could not be read back from the chip, so erasing is not safe.");
        }
        written(0); Retry(delegate { Erase(UserBase); });
        for (int n = UserBanks - 1; n >= 0; n--) { WriteBank(n, img); written(UserBanks - n); }
        if (ExtraVerify) for (int n = UserBanks - 1; n >= 0; n--) { Compare(n, img); compared(UserBanks - n); }
        Retry(delegate { WriteStatus(false); });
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
            if (n != 0) { Retry(delegate { Erase(UserBase); }); WriteBank(n, img); }
            WriteBank(0, img);
        }
    }
    static void Retry(Action a) { for (int t = 0; ; t++) try { a(); return; } catch (IspException) { if (t == 2) throw; Thread.Sleep(50); } }
}
