using System;
using System.Drawing;
using System.Windows.Forms;

class Gui : Form
{
    readonly Monitor mon;
    readonly Label status = new Label { Left = 16, Top = 12, Width = 330, Height = 62, Font = new Font("Consolas", 10f) };

    Gui(Monitor m)
    {
        mon = m;
        Text = "FO48U Control"; ClientSize = new Size(362, 300); FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false;
        AutoScaleMode = AutoScaleMode.Dpi; AutoScaleDimensions = new SizeF(96, 96);
        Controls.Add(status);
        Slider("Brightness", 0x10, 84); Slider("Contrast", 0x12, 130); Slider("Volume", 0x62, 176);
        Controls.Add(new Label { Left = 16, Top = 222, Width = 330, Height = 32, ForeColor = SystemColors.GrayText, Text = "On stock firmware, HDR brightness set here is lost when the monitor's menu opens or it wakes." });
        Button("Run APCS...", 16, () => Cycle("APCS", global::Text.Apcs, mon.StartApcs));
        Button("Run AOCS...", 128, () => Cycle("AOCS", global::Text.Aocs, mon.StartAocs));
        Button("Refresh", 240, () => status.Text = mon.Status());
        status.Text = mon.Status();
    }

    void Button(string text, int left, Action act)
    {
        var b = new Button { Text = text, Left = left, Top = 260, Width = 104, Height = 28 };
        b.Click += (s, e) => Try(act);
        Controls.Add(b);
    }

    void Slider(string name, byte vcp, int top)
    {
        int now = Math.Min((int)mon.Get(vcp), 100), sent = now;
        var bar = new TrackBar { Left = 90, Top = top, Width = 220, Maximum = 100, TickFrequency = 10, LargeChange = 10, Value = now };
        var val = new Label { Left = 316, Top = top + 6, Width = 36, Text = now.ToString() };
        // write only after the slider rests, so dragging does not flood the monitor
        var t = new Timer { Interval = 200 };
        t.Tick += (s, e) => { t.Stop(); if (bar.Value != sent) { sent = bar.Value; Try(() => mon.Set(vcp, (ushort)sent)); } };
        bar.ValueChanged += (s, e) => { val.Text = bar.Value.ToString(); t.Stop(); t.Start(); };
        Controls.Add(new Label { Left = 16, Top = top + 6, Width = 72, Text = name });
        Controls.Add(bar); Controls.Add(val);
    }

    void Cycle(string name, string warning, Action start)
    {
        if (MessageBox.Show(this, warning + "\r\n\r\nStart " + name + " now?", "Start " + name, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes) start();
    }

    void Try(Action a) { try { a(); } catch (DdcException e) { MessageBox.Show(this, e.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); } }

    [STAThread]
    static void Main()
    {
        Application.EnableVisualStyles();
        try { using (var m = new Monitor()) Application.Run(new Gui(m)); }
        catch (DdcException e) { MessageBox.Show(e.Message, "FO48U Control", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }
}
