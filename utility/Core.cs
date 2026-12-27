// FO48U DDC/CI commands. The driver-specific transfers are in Gpu.cs. C# 5, no dependencies.
using System;
using System.Collections.Generic;
using System.Globalization;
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
    readonly List<IDisposable> drivers = new List<IDisposable>();
    readonly ILink link;
    readonly object gate = new object();
    public string Driver { get { return link.Driver; } }

    // Looks on every AMD and NVIDIA card, and needs exactly one FO48U.
    public Monitor() : this(true) { }
    public Monitor(bool useAmd)      // false only in the NVIDIA test
    {
        try
        {
            var found = new List<ILink>(); DdcException problem = null;
            Amd amd = useAmd ? Amd.Open() : null; if (amd != null) { drivers.Add(amd); found.AddRange(amd.Find()); }
            // A fault in one driver must not hide a monitor on the other
            try { Nvidia nv = Nvidia.Open(); if (nv != null) { drivers.Add(nv); found.AddRange(nv.Find()); } } catch (DdcException e) { problem = e; }
            if (found.Count == 0 && problem != null) throw problem;
            if (drivers.Count == 0) throw new DdcException("this tool needs an AMD or NVIDIA graphics card and driver");
            if (found.Count == 0) throw new DdcException("no FO48U found on an AMD or NVIDIA graphics output");
            if (found.Count > 1) throw new DdcException("more than one FO48U connection found; connect only one");
            link = found[0];
        }
        catch { Dispose(); throw; }
    }

    void Send(byte[] msg) { link.Send(msg); }

    ushort Query(byte[] msg, byte code, int sub, out ushort max)
    {
        lock (gate)
            for (int attempt = 1; ; attempt++)
                try
                {
                    Send(msg); Thread.Sleep(60);
                    return Packets.Parse(link.Read(11), code, sub, out max);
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
    public void Dispose() { foreach (IDisposable d in drivers) d.Dispose(); drivers.Clear(); }

    public string Status()
    {
        return "Panel hours:  " + VendorGet(0x7F)
            + "\r\nAPCS:         " + VendorGet(0x81) + " runs" + (VendorGet(0x80) != 0 ? ", due now" : ", not due")
            + "\r\nAOCS:         " + VendorGet(0x83) + " runs" + (VendorGet(0x82) != 0 ? ", due now" : ", not due");
    }
    // Two ordinary reads, nothing is set. E0 53 is the monitor's own HDR state.
    public string DimCheck() { return Text.DimCheck(VendorGet(0x53) != 0, Get(0x10)); }
}

public static class Text
{
    // Meant for stock firmware, where VCP 10h is always the SDR brightness.
    public static string DimCheck(bool hdr, int sdr)
    {
        string s = "HDR on the monitor:  " + (hdr ? "on" : "off") + "\r\nSDR brightness:      " + sdr + " (stock firmware)\r\n\r\nIf the picture is too dark right now:\r\n";
        if (!hdr) return s + "The monitor sees the signal as SDR, so it uses the SDR brightness, not the HDR one.";
        if (sdr >= 100) return s + "The HDR brightness fault is not the cause: it would leave the panel at the SDR brightness, which is 100.\r\nStatic-image dimming that did not end is more likely.";
        return s + "Two causes are possible, and these readings cannot tell them apart:\r\n"
            + "- the HDR brightness fault, which leaves the panel at the SDR brightness (" + sdr + ")\r\n"
            + "- static-image dimming that did not end, which leaves it at 70% or 50% of the HDR brightness\r\n"
            + "To find out, set the SDR brightness to 100. If it still gets stuck after that, the HDR brightness fault is not the cause.";
    }
    public const string Apcs = "APCS starts immediately. The screen goes blank while it runs.\r\nDo not unplug or switch off the monitor until it has finished.";
    public const string Aocs = "AOCS is the long cycle, meant for every 1500 hours. The firmware says it takes about an hour.\r\nThe screen is unusable until then. Do not unplug or switch off the monitor.\r\nRunning it more often than needed may wear the panel.";
}
