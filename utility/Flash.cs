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
        { "c5824cfb883100523b8912e12bf409857bb98935ffacca5a886184c4d1c279e3", "F08 + brightness" },
        { "3b26a630096c3a8a2eff3b87f0c96a01001393c9cf0137d7e082763ea1f012ac", "F08 + sleepapcs" },
        { "8ea66d2291314d5bcf2cf89fed8015844a0e1e4d472097c7c46c5ee956560aa0", "F08 + brightness+prompt+asc" },
        { "3441dfd70081132a6e6375cf0ab806be1ba0c4e607f8ae4fc169521539ebf52f", "F08 + brightness+prompt+asc+sleepapcs" } };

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
        string h = Sha(d), name; if (Known.TryGetValue(h, out name)) return name;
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
    // The connected monitor must be the one the backup came from. The last bank holds changing settings, so it is not compared.
    // After an interrupted flash only the lower half can still match.
    public static void SameMonitor(Isp isp, byte[] backup, bool resume)
    {
        for (int b = 0; b < (resume ? Isp.UserBase : Isp.UserBase + Isp.UserBanks); b++)
            for (int s = 0; s < Isp.Bank; s += 0x4000)
                if (isp.Crc(b * Isp.Bank + s, 0x4000) != Isp.Crc8(backup, b * Isp.Bank + s, 0x4000))
                    throw new IspException("The monitor's flash differs from the backup at bank " + b.ToString("X2") + ". Make a new backup of this monitor first.");
    }
}

static class FlashCli
{
    const string Usage = @"fo48uflash - AORUS FO48U firmware backup and flashing over USB

  usb                                  ask the monitor on USB for its model (does not disturb it)
  check  FIRMWARE.bin                  compare the monitor's firmware with a file (writes no flash)
  backup NEW.bin                       save the whole 4 MB flash, checksummed (writes no flash)
  flash  FIRMWARE.bin --backup OLD.bin [--sha256 HASH] [--resume]
                                       write firmware; needs a backup of this same monitor

check, backup and flash stop the monitor while they run: its screen may go blank or freeze.
Use a second screen. A failed flash may permanently brick the monitor.";
    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint f);
    static StreamWriter log;
    static void Say(string s) { Console.WriteLine(s); if (log != null) { log.WriteLine(DateTime.Now.ToString("HH:mm:ss ") + s); log.Flush(); } }
    static bool Confirm(string word) { Console.Write("Type " + word + " to continue: "); return Console.ReadLine() == word; }

    static int Main(string[] a)
    {
        bool writing = false, entered = false; Isp isp = null;
        try
        {
            string c = a.Length > 0 ? a[0].ToLowerInvariant() : "";
            if (c == "usb") { using (var u = new UsbReports()) { Console.WriteLine("USB control device found. Report sizes: out " + u.OutLength + ", in " + u.InLength); Console.WriteLine(Guard.Model(new Isp(u), false)); } return 0; }
            if (a.Length < 2 || c != "check" && c != "backup" && c != "flash") { Console.WriteLine(Usage); return 2; }
            string old = null, hash = null; bool resume = false;
            for (int i = 2; i < a.Length; i++)
                if (c == "flash" && a[i] == "--resume") resume = true;
                else if (c == "flash" && a[i] == "--backup" && i + 1 < a.Length) old = a[++i];
                else if (c == "flash" && a[i] == "--sha256" && i + 1 < a.Length) hash = a[++i];
                else { Console.WriteLine(Usage); return 2; }

            byte[] img = null, bak = null; string name = null;
            if (c == "backup") { if (File.Exists(a[1])) throw new IspException("That file already exists. Choose a new name."); }
            else { img = File.ReadAllBytes(a[1]); if (c == "flash") name = Guard.Image(img, hash); else if (img.Length != Isp.UserBanks * Isp.Bank) throw new IspException("Wrong firmware file size."); }
            if (c == "flash")
            {
                if (old == null) throw new IspException("flash needs --backup with a file made by the backup command.");
                bak = File.ReadAllBytes(old); Guard.Backup(bak);
            }
            using (var usb = new UsbReports())
            {
                isp = new Isp(usb); Console.WriteLine(Guard.Model(isp, resume));
                Console.WriteLine();
                if (c == "flash")
                {
                    Console.WriteLine("Image: " + name + "\r\nTHIS CAN PERMANENTLY BRICK THE MONITOR. Do not switch off or unplug the monitor or the PC until it finishes.");
                    if (!Confirm("FLASH")) { Console.WriteLine("Cancelled, nothing sent."); return 1; }
                }
                else
                {
                    Console.WriteLine("The monitor stops responding while this runs, then restarts. Its flash is not changed.\r\nIf it does not come back, disconnect its power for a minute.");
                    if (!Confirm(c.ToUpperInvariant())) { Console.WriteLine("Cancelled, nothing sent."); return 1; }
                }
                log = new StreamWriter("fo48uflash-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");
                Console.CancelKeyPress += delegate(object s, ConsoleCancelEventArgs e) { e.Cancel = true; Console.WriteLine("Please wait, stopping now is not safe."); };
                SetThreadExecutionState(0x80000003);
                try
                {
                    entered = true; isp.Enter();
                    Say("Flash chip ID: " + BitConverter.ToString(isp.Id));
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
                    else
                    {
                        Say("Comparing the monitor with the backup..."); Guard.SameMonitor(isp, bak, resume);
                        Say("Writing " + name); writing = true;
                        isp.Flash(img, delegate(int n) { Say(n + " / " + Isp.UserBanks + " banks written and checked"); });
                        writing = false; Say("Finished. Every bank matches the file.");
                    }
                    entered = false; isp.Restart(); Say("The monitor is restarting.");
                    return 0;
                }
                catch { if (entered && !writing) try { isp.Restart(); } catch (IspException) { } throw; }
            }
        }
        catch (Exception e)
        {
            Say("Error: " + e.Message);
            if (writing) Say("THE FLASH IS INCOMPLETE. Do NOT switch off or unplug the monitor.\r\nRun the same command again with --resume, using this image or the stock one.");
            else if (entered) Say("No flash was changed. Disconnect the monitor's power for a minute to restart it.");
            return 1;
        }
        finally { SetThreadExecutionState(0x80000000); if (log != null) log.Close(); }
    }
}
