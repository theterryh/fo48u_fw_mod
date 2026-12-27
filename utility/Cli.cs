using System;
using System.Globalization;

static class Cli
{
    const string Usage = @"fo48uctl - AORUS FO48U control over the video cable (AMD or NVIDIA graphics)

  status                     panel hours, APCS/AOCS run counts, brightness
  brightness|contrast|volume [0-100]   show, or set
  get HH                     read a standard DDC/CI code (hex)
  vget HH                    read a vendor E0 subcommand (hex)
  dimcheck                   when HDR looks too dark: show the readings that narrow down the cause (changes nothing)
  apcs | aocs                start a panel-protection cycle (asks first)
  packet get|vget HH, packet set HH VALUE, packet apcs|aocs   print the bytes only, send nothing";

    static byte Hex(string s) { return byte.Parse(s, NumberStyles.HexNumber); }

    static int Main(string[] a)
    {
        try
        {
            if (a.Length == 0) { Console.WriteLine(Usage); return 2; }
            string c = a[0].ToLowerInvariant();
            if (c == "packet")
            {
                byte[] p = a[1] == "get" ? Packets.Get(Hex(a[2])) : a[1] == "vget" ? Packets.VendorGet(Hex(a[2]))
                    : a[1] == "set" ? Packets.Set(Hex(a[2]), ushort.Parse(a[3])) : a[1] == "apcs" ? Packets.VendorSet(0x80, 2)
                    : a[1] == "aocs" ? Packets.VendorSet(0x82, 2) : null;
                if (p == null) { Console.WriteLine(Usage); return 2; }
                Console.WriteLine(BitConverter.ToString(p)); return 0;
            }
            byte code = (byte)(c == "brightness" ? 0x10 : c == "contrast" ? 0x12 : c == "volume" ? 0x62 : 0);
            if (code == 0 && c != "status" && c != "dimcheck" && c != "get" && c != "vget" && c != "apcs" && c != "aocs") { Console.WriteLine(Usage); return 2; }
            ushort value = 0; bool set = code != 0 && a.Length > 1;
            if (set && (!ushort.TryParse(a[1], out value) || value > 100)) { Console.Error.WriteLine("value must be 0-100"); return 2; }
            byte arg = c == "get" || c == "vget" ? Hex(a[1]) : (byte)0;

            using (var m = new Monitor())
            {
                if (c == "status") { Console.WriteLine(m.Status()); Console.WriteLine("Brightness:   " + m.Get(0x10) + " (SDR value on stock firmware)"); }
                else if (c == "dimcheck") Console.WriteLine(m.DimCheck());
                else if (code != 0 && !set) Console.WriteLine(m.Get(code));
                else if (set)
                {
                    m.Set(code, value); int now = m.Get(code);
                    Console.WriteLine(c + " = " + now);
                    if (now != value) { Console.Error.WriteLine("the monitor did not accept the value"); return 1; }
                }
                else if (c == "get") { ushort max; ushort v = m.Get(arg, out max); Console.WriteLine(v + " (max " + max + ")"); }
                else if (c == "vget") { Console.WriteLine(m.VendorGet(arg)); }
                else
                {
                    Console.WriteLine(m.Status()); Console.WriteLine(); Console.WriteLine(c == "apcs" ? Text.Apcs : Text.Aocs);
                    Console.Write("Type " + c.ToUpperInvariant() + " to start: ");
                    if (Console.ReadLine() != c.ToUpperInvariant()) { Console.WriteLine("Cancelled, nothing sent."); return 1; }
                    if (c == "apcs") m.StartApcs(); else m.StartAocs();
                    Console.WriteLine("Command sent.");
                }
            }
            return 0;
        }
        catch (DdcException e) { Console.Error.WriteLine("Error: " + e.Message); return 1; }
        catch (Exception e)
        {
            if (!(e is FormatException || e is OverflowException || e is IndexOutOfRangeException)) throw;
            Console.WriteLine(Usage); return 2;
        }
    }
}
