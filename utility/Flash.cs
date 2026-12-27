using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

// Rules that decide whether a flash may start. Kept apart from the console so the tests can run them.
public static class Guard
{
    public const string Stock = "3dd2e95afce675d3b299dc29bffa1bf43aaee5efdad12d88a562442804bfdf5f";
    static readonly Dictionary<string, string> Known = new Dictionary<string, string> {
        { Stock, "stock F08" },
        { "3ac6f4c0fdd70b506f8bcd3497cb8f9d115d425af4cf999a5997b802802bf1fc", "stock F06" },
        { "9829e14ebd2a8d705aba516d43b083e4f945abba6436e34cadb768feaa4fe165", "F08 + ddcci_brightness+prompt+asc+sleepapcs+hdr_brightness_restore+dimming_restore" } };

    // The first published build. It has code at FF00-FFFF, which no stock bank uses, so the processor may not be able to run it.
    public const string Withdrawn = "b12f2de5601e71f8297cc614ea3c6d36aad8c235f628a12575cd5b91e2033f84";

    public static string Sha(byte[] d) { using (var s = SHA256.Create()) return BitConverter.ToString(s.ComputeHash(d)).Replace("-", "").ToLowerInvariant(); }
    static bool Has(byte[] d, int from, string s)
    {
        byte[] k = Encoding.ASCII.GetBytes(s);
        for (int i = from; i <= d.Length - k.Length; i++) { int j = 0; while (j < k.Length && d[i + j] == k[j]) j++; if (j == k.Length) return true; }
        return false;
    }
    public static string Image(byte[] d, string typedHash)
    {
        if (d.Length != Isp.UserBanks * Isp.Bank) throw new IspException("Not an FO48U firmware image: wrong size.");
        if (!Has(d, 0, "FO48U   RTD2718")) throw new IspException("Not an FO48U firmware image: model name missing.");
        string h = Sha(d), name; if (h == Withdrawn) throw new IspException("This is a withdrawn build of the patched image that may crash the monitor. Build a new one with tools/patch_f08.py.");
        if (Known.TryGetValue(h, out name)) return name;
        if (typedHash != null && typedHash.ToLowerInvariant() == h) return "unlisted image " + h;
        throw new IspException("This image is not on the known list. Its SHA-256 is\r\n  " + h + "\r\nIf you built it yourself, add: --sha256 " + h);
    }
    public static void Backup(byte[] b)
    {
        if (b.Length != Isp.FlashBanks * Isp.Bank) throw new IspException("The backup file has the wrong size.");
        if (!Has(b, Isp.UserBase * Isp.Bank, "FO48U   RTD2718")) throw new IspException("The backup does not contain FO48U firmware where it is expected.");
    }
    // Asked before anything stops the monitor. A half-flashed monitor may not answer, so --resume accepts silence
    // (the backup match still applies), but never another model.
    public static string Model(Isp isp, bool resume)
    {
        string m = isp.Model(); if (m == "FO48U") return "The monitor on USB is an FO48U.";
        if (m != null) throw new IspException("The monitor on USB is a " + m + ", not an FO48U. Nothing was changed.");
        if (resume) return "The monitor does not answer over USB, as expected after an interrupted flash. The backup match will identify it.";
        throw new IspException("The USB device did not say which monitor it is, so it is not safe to continue. Nothing was changed.\r\nMake sure the FO48U is switched on.");
    }
    // The connected monitor must be the one the backup came from. Only the first 2 MB is compared: flashing never
    // changes it, so one backup stays valid whatever firmware is installed. Its last bank holds this monitor's own data
    // (serial number etc.), and is compared in small pieces because a CRC-8 misses 1 difference in 256.
    // The write test compares everything except the bank it uses.
    public static void SameMonitor(Isp isp, byte[] backup, bool everything = false)
    {
        for (int b = 0; b < (everything ? Isp.FlashBanks : Isp.UserBase); b++)
            for (int s = 0, n = b == Isp.UserBase - 1 ? 0x400 : 0x4000; s < Isp.Bank && b != Isp.UserBase + Isp.TestBank; s += n)
                if (!isp.Check(b * Isp.Bank + s, n, Isp.Crc8(backup, b * Isp.Bank + s, n)))
                    throw new IspException("The monitor's flash differs from the backup at bank " + b.ToString("X2") + ". Use a backup made from this monitor" + (b < Isp.UserBase ? "." : " with the firmware it has now."));
    }
    // Tries out writing on an unused bank, and compares the rest of the flash with the backup before and after, also if the
    // test fails. risk(true) is called just before the first erase, risk(false) once the rest is known to be unchanged.
    public static bool WriteTest(Isp isp, byte[] backup, Action<string> say, Action<bool> risk, bool resume = false)
    {
        for (int i = 0, at = (Isp.UserBase + Isp.TestBank) * Isp.Bank; i < Isp.Bank; i++) if (backup[at + i] != 0xFF) throw new IspException("The bank for the write test is in use, according to the backup.");
        say("Comparing the monitor with the backup..."); SameMonitor(isp, backup, true);
        bool began = false, recovers = false; IspException failed = null;
        try { recovers = isp.WriteTest(say, delegate { began = true; risk(true); }, resume); } catch (IspException e) { if (!began) throw; failed = e; }
        say((failed == null ? "" : "The test failed: " + failed.Message + "\r\n") + "Checking that the rest of the flash has not changed..."); SameMonitor(isp, backup, true);
        risk(false); if (failed != null) throw failed;
        return recovers;
    }
}

static class FlashCli
{
    const string Usage = @"fo48uflash - AORUS FO48U firmware backup and flashing over USB

  usb                                  ask the monitor on USB for its model (does not disturb it)
  check  FIRMWARE.bin                  compare the monitor's firmware with a file (writes no flash)
  backup NEW.bin                       save the whole 4 MB flash, checksummed (writes no flash)
  writetest BACKUP.bin [--resume]      try out erasing and writing on one unused 64 KB bank;
                                       the backup must hold the firmware the monitor has now
  flash  FIRMWARE.bin --backup BACKUP.bin [--sha256 HASH] [--all] [--resume]
                                       write firmware; needs a backup of this same monitor.
                                       Only banks that differ are written, unless --all is given

All except usb pause the monitor's processor. The picture may stay on, but do not use the monitor's
buttons or change HDR, resolution or input, and keep the PC and the monitor awake.
Use a second screen for flash. A failed flash may permanently brick the monitor.";
    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint f);
    static StreamWriter log;
    public static Func<IReports> Connect = delegate { return new UsbReports(); };     // the tests connect a simulated chip
    static void Say(string s) { Console.WriteLine(s); if (log != null) { log.WriteLine(DateTime.Now.ToString("HH:mm:ss ") + s); log.Flush(); } }
    static void Detail(string s) { if (log != null) { log.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff   ") + s); log.Flush(); } }
    static bool Confirm(string word) { Console.Write("Type " + word + " to continue: "); return Console.ReadLine() == word; }

    static void SayProtection(Isp isp, byte[] was)
    {
        string t; try { t = BitConverter.ToString(isp.Status()); } catch (IspException) { t = "unknown"; }
        if (!isp.Protected) Say("WARNING: the flash chip's write protection is not back on (status " + t + ").");
        else Say("The flash chip's write protection is back on (status " + t + (t == BitConverter.ToString(was) ? ", as before)." : ", was " + BitConverter.ToString(was) + ")."));
    }

    public static int Main(string[] a)
    {
        // Until the flash is known to be in order again, trouble says what to do and the monitor is not restarted
        string trouble = null; bool entered = false; Isp isp = null;
        try
        {
            string c = a.Length > 0 ? a[0].ToLowerInvariant() : "";
            if (c == "usb") { using (var u = Connect()) { Console.WriteLine("USB control device found. Report sizes: out " + u.OutLength + ", in " + u.InLength); Console.WriteLine(Guard.Model(new Isp(u), false)); } return 0; }
            if (a.Length < 2 || c != "check" && c != "backup" && c != "flash" && c != "writetest") { Console.WriteLine(Usage); return 2; }
            string old = c == "writetest" ? a[1] : null, hash = null; bool resume = false, every = false;
            for (int i = 2; i < a.Length; i++)
                if ((c == "flash" || c == "writetest") && a[i] == "--resume") resume = true;
                else if (c == "flash" && a[i] == "--all") every = true;
                else if (c == "flash" && a[i] == "--backup" && i + 1 < a.Length) old = a[++i];
                else if (c == "flash" && a[i] == "--sha256" && i + 1 < a.Length) hash = a[++i];
                else { Console.WriteLine(Usage); return 2; }

            byte[] img = null, bak = null; string name = null;
            if (c == "backup") { if (File.Exists(a[1])) throw new IspException("That file already exists. Choose a new name."); }
            else if (c != "writetest") { img = File.ReadAllBytes(a[1]); if (c == "flash") name = Guard.Image(img, hash); else if (img.Length != Isp.UserBanks * Isp.Bank) throw new IspException("Wrong firmware file size."); }
            if (c == "flash" || c == "writetest")
            {
                if (old == null) throw new IspException("flash needs --backup with a file made by the backup command.");
                bak = File.ReadAllBytes(old); Guard.Backup(bak);
            }
            using (var usb = Connect())
            {
                isp = new Isp(usb) { Detail = Detail }; Console.WriteLine(Guard.Model(isp, resume));
                Console.WriteLine();
                if (c == "flash")
                {
                    Console.WriteLine("Image: " + name + "\r\nTHIS CAN PERMANENTLY BRICK THE MONITOR. Do not switch off or unplug the monitor or the PC, or close this window, until it finishes.\r\nExpect about 20 minutes if a few banks differ, and about 30 if all do.");
                    if (!Confirm("FLASH")) { Console.WriteLine("Cancelled, nothing sent."); return 1; }
                }
                else
                {
                    Console.WriteLine("The monitor's processor is paused while this runs, then the monitor restarts. " + (c == "writetest"
                        ? "Bank " + (Isp.UserBase + Isp.TestBank).ToString("X2") + " of its flash, which\r\nthe firmware does not use, is erased and written several times and left blank. The rest is compared before and after.\r\nTHIS IS A REAL WRITE. The risk is small, but do not switch off or unplug the monitor or the PC until it finishes."
                        : "Its flash is not changed.") + "\r\nThe picture may stay usable. Do not use its buttons or change HDR, resolution or input, and keep the PC awake." + (c == "backup" ? "\r\nThis takes about 35 minutes." : c == "writetest" ? "\r\nExpect about 5 minutes." : "") + "\r\nIf it does not come back, disconnect its power for a minute.");
                    if (!Confirm(c.ToUpperInvariant())) { Console.WriteLine("Cancelled, nothing sent."); return 1; }
                }
                log = new StreamWriter("fo48uflash-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");
                Console.CancelKeyPress += delegate(object s, ConsoleCancelEventArgs e) { e.Cancel = true; Console.WriteLine("Please wait, stopping now is not safe."); };
                SetThreadExecutionState(0x80000003);
                if (resume) trouble = "The earlier write is still not completed or checked. Do NOT switch off or unplug the monitor.";
                try
                {
                    entered = true; isp.Enter();
                    Say("Flash chip ID: " + BitConverter.ToString(isp.Id));
                    byte[] was = isp.Status(); Say("Flash status registers: " + BitConverter.ToString(was));
                    if (isp.Asleep()) throw new IspException("The monitor returns only zeros. It is probably in standby. Wake it, stop the PC from turning the screen off, and try again.");
                    if (isp.Id[2] != 0x16) throw new IspException("Expected a 4 MB flash chip.");

                    if (c == "check")
                    {
                        int bad = 0;
                        for (int n = 0; n < Isp.UserBanks; n++)
                        {
                            byte want = Isp.Crc8(img, n * Isp.Bank, Isp.Bank), got = isp.Crc((Isp.UserBase + n) * Isp.Bank, Isp.Bank);
                            if (want != got) { bad++; Say("Bank " + n.ToString("X2") + ": differs"); }
                        }
                        Say(bad == 0 ? "All 31 firmware bank checksums match the file." : bad + " of 31 banks differ.");
                        isp.ReadBank(Isp.UserBase); Say("Reading flash back works, so a backup is possible.");
                    }
                    else if (c == "backup")
                    {
                        var all = new byte[Isp.FlashBanks * Isp.Bank];
                        for (int b = 0; b < Isp.FlashBanks; b++) { Array.Copy(isp.ReadBank(b), 0, all, b * Isp.Bank, Isp.Bank); Console.Write("\r" + (b + 1) + " / " + Isp.FlashBanks + " banks "); }
                        Console.WriteLine(); File.WriteAllBytes(a[1], all); Say("Saved " + a[1] + "  SHA-256 " + Guard.Sha(all)); Guard.Backup(all);
                    }
                    else if (c == "writetest")
                    {
                        bool recovers = Guard.WriteTest(isp, bak, Say, delegate(bool r)
                        {
                            if (!r) { trouble = null; SayProtection(isp, was); return; }
                            trouble = "The test could not confirm that the rest of the flash is unchanged. Do NOT switch off or unplug the monitor.\r\nCheck the USB cable and run the same command again with --resume. If it then reports a difference in banks 20 to 3E,\r\nwrite the stock firmware with flash and --resume.";
                        }, resume);
                        Say("Erasing, writing and reading back work on this monitor. The test bank is blank again and nothing else changed.");
                        Say(recovers ? "Recovering from a broken USB transfer works too." : "Recovering from a broken USB transfer does not work. Do not flash until that is understood.");
                    }
                    else
                    {
                        Say("Comparing the monitor with the backup..."); Guard.SameMonitor(isp, bak);
                        Say(every ? "Writing " + name : "Looking for banks that differ from " + name + "...");
                        bool wrote = isp.Flash(img, delegate(int n, int of)
                        {
                            trouble = "THE FLASH IS INCOMPLETE. Do NOT switch off or unplug the monitor.\r\nRun the same command again with --resume, using this image or the stock one.";
                            Say(of == 0 ? "All banks match, but an earlier flash was not finished." : n == 0 ? "Writing " + of + " of " + Isp.UserBanks + " banks. Do not interrupt this." : n + " / " + of + " banks written, checksums match");
                            if (n == of) Say("Reading all " + Isp.UserBanks + " banks back to compare every byte. This takes about 16 minutes.");
                        }, delegate(int n, int of) { Say(n + " / " + of + " banks read back and identical"); }, !every);
                        trouble = null; Say(wrote ? "Finished. Every byte matches the file." : "By its checksums, the monitor already has this firmware. Nothing was written. Add --all to write it anyway.");
                        if (wrote) SayProtection(isp, was);
                    }
                    entered = false; isp.Restart(); Say("Restart command sent. If the monitor does not come back within a minute, disconnect its power for a minute.");
                    return 0;
                }
                catch { if (entered && trouble == null) try { isp.Restart(); } catch (IspException) { } throw; }
            }
        }
        catch (Exception e)
        {
            Say("Error: " + e.Message);
            if (trouble != null) Say(trouble);
            else if (entered) Say("The firmware on the monitor was not changed. If the monitor does not come back within a minute, disconnect its power for a minute.");
            return 1;
        }
        // The second call restarts Windows' idle timers, so that it does not turn the screen off while the monitor restarts
        finally { if (log != null) { SetThreadExecutionState(0x80000000); SetThreadExecutionState(3); log.Close(); log = null; } }
    }
}
