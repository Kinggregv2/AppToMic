// Number nodes. A number wire (yellow) carries a whole number from 0 to 65535 (16 bits), updated every block
// (10 ms) like an on/off wire. Arithmetic wraps around: 65535 + 1 = 0, 0 − 1 = 65535, 300 × 300 = 24464.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;

namespace AppToMic
{
    static class Num16
    {
        public const int Max = 65535;
        public static string Bits(int v)
        {
            var c = new char[19];
            for (int i = 15, j = 0; i >= 0; i--) { c[j++] = ((v >> i) & 1) != 0 ? '1' : '0'; if (i % 4 == 0 && i > 0) c[j++] = ' '; }
            return new string(c);
        }
    }

    // A number you set: drag it in the node, type it, or use its slider on the Controls page.
    class NumberNode : Node
    {
        public override bool BypassWhenOff { get { return false; } }
        public readonly Param Value;

        public NumberNode()
        {
            HasInput = false; OutKind = PortKind.Number;
            Value = F("Value", 0, Num16.Max, 0, "", 0);
            Button("Type a number…", () =>
            {
                string s = Theme.Prompt(Form.ActiveForm, Title, ((int)Value.Value).ToString(), "OK");
                int v;
                if (s != null && int.TryParse(s.Trim(), out v)) Value.Value = v & 0xFFFF;
            });
        }

        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            Num = Enabled ? (int)Math.Round(Value.Value) & 0xFFFF : 0;
            Info = Enabled ? Num16.Bits(Num) : "Off: sends 0";
        }
    }

    // Number → 16 on/off pins, one per bit (bit 0 = 1, bit 1 = 2, … bit 15 = 32768).
    class NumSplitNode : Node
    {
        public override bool BypassWhenOff { get { return false; } }

        public NumSplitNode()
        {
            InKind = PortKind.Number; HasOutput = false; BitOuts = 16;
        }

        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            int v = Enabled ? NumIn : 0;
            for (int b = 0; b < 16; b++) BitOut[b] = ((v >> b) & 1) != 0;
            Info = v + " = " + Num16.Bits(v);
        }
    }

    // 16 on/off pins → one number: each pin that is on adds its bit's value.
    class NumJoinNode : Node
    {
        public override bool BypassWhenOff { get { return false; } }

        public NumJoinNode()
        {
            HasInput = false; BitIns = 16; OutKind = PortKind.Number;
        }

        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            int v = 0;
            if (Enabled) for (int b = 0; b < 16; b++) if (BitIn[b]) v |= 1 << b;
            Num = v;
            Info = "= " + v;
        }
    }

    // A op B, wrapping around the 16-bit range. With nothing wired into B, the "B" setting is used.
    class NumMathNode : Node
    {
        public override bool BypassWhenOff { get { return false; } }
        readonly Param op, b;

        public NumMathNode()
        {
            InKind = PortKind.Number; In2 = true; OutKind = PortKind.Number;
            op = Choice("Do", () => new List<Option> {
                new Option("add", "A + B (add)"), new Option("sub", "A − B (subtract)"), new Option("mul", "A × B (multiply)") },
                "add", "A + B (add)");
            b = F("B (when nothing is wired to B)", 0, Num16.Max, 1, "", 0);
        }

        bool BWired() { var g = Owner; if (g == null) return false; lock (g.Lock) return g.Links.Exists(l => l.To == this && l.Port == 2); }

        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            if (!Enabled) { Num = NumIn; Info = "Off: passes A through"; return; }
            long a = NumIn, bv = BWired() ? NumIn2 : (long)Math.Round(b.Value);
            long r = op.Key == "mul" ? a * bv : op.Key == "sub" ? a - bv : a + bv;
            Num = (int)(r & 0xFFFF);
            string sign = op.Key == "mul" ? " × " : op.Key == "sub" ? " − " : " + ";
            Info = a + sign + bv + " = " + Num + (r < 0 || r > Num16.Max ? "  (wrapped around)" : "");
        }
    }

    // A random whole number from Min to Max (both included; either way round). A new one comes every
    // "New number every", and each time the green input turns on. While the green input is off it keeps the last one.
    class RandomNode : Node
    {
        public override bool BypassWhenOff { get { return false; } }
        readonly Param min, max, every;
        readonly Random rnd = new Random();
        double left;
        bool fresh = true;

        public RandomNode()
        {
            HasInput = false; OutKind = PortKind.Number;
            min = F("Min", 0, Num16.Max, 1, "", 0);
            max = F("Max", 0, Num16.Max, 100, "", 0);
            every = F("New number every", 0, 60000, 1000, "ms", 0);
        }

        public override void OnEnableChanged(bool on) { if (on) fresh = true; }

        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            if (!Enabled) { Info = Num + "  (held: green input is off)"; return; }
            left -= B * 1000.0 / SR;
            if (fresh || left <= 0)
            {
                fresh = false;
                left = Math.Max(0, every.Value);
                int lo = (int)Math.Min(min.Value, max.Value), hi = (int)Math.Max(min.Value, max.Value);
                Num = rnd.Next(lo, hi + 1);
            }
            Info = Num + "  (" + (int)Math.Min(min.Value, max.Value) + "–" + (int)Math.Max(min.Value, max.Value) + ")";
        }
    }

    // Compare: on while A and B (numbers) stand in the chosen relation. With nothing wired to B, its setting is used.
    class CompareNode : Node
    {
        public override bool BypassWhenOff { get { return false; } }
        readonly Param op, b;

        public CompareNode()
        {
            InKind = PortKind.Number; In2 = true; OutKind = PortKind.Binary;
            op = Choice("On when", () => new List<Option> {
                new Option("eq", "A = B"), new Option("ne", "A ≠ B"), new Option("gt", "A > B"),
                new Option("ge", "A ≥ B"), new Option("lt", "A < B"), new Option("le", "A ≤ B") },
                "gt", "A > B");
            b = F("B (when nothing is wired to B)", 0, Num16.Max, 50, "", 0);
        }

        bool BWired() { var g = Owner; if (g == null) return false; lock (g.Lock) return g.Links.Exists(l => l.To == this && l.Port == 2); }

        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            int a = NumIn, bv = BWired() ? NumIn2 : (int)Math.Round(b.Value);
            bool r;
            switch (op.Key)
            {
                case "eq": r = a == bv; break;
                case "ne": r = a != bv; break;
                case "ge": r = a >= bv; break;
                case "lt": r = a < bv; break;
                case "le": r = a <= bv; break;
                default: r = a > bv; break;
            }
            Bin = r && Enabled;
            Info = !Enabled ? "Off" : a + " " + op.Label.Substring(2, 1) + " " + bv + "  →  " + (r ? "on" : "off");
        }
    }

    // Loudness → number: how loud the sound coming in is, as a number. "Quiet at" and below gives 0,
    // "Loud at" and above gives "Number when loud", in between it rises evenly with the dB.
    class LoudnessNode : Node
    {
        public override bool BypassWhenOff { get { return false; } }
        readonly Param quiet, loud, top, release;
        double level = -100;   // smoothed level, dB

        public LoudnessNode()
        {
            OutKind = PortKind.Number;
            quiet = F("Quiet at", -90, 0, -50, "dB", 0);
            loud = F("Loud at", -90, 0, -10, "dB", 0);
            top = F("Number when loud", 1, Num16.Max, 100, "", 0);
            release = F("Falls back over", 10, 3000, 300, "ms", 0, true);
        }

        public override void Reset() { level = -100; }

        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            double sum = 0;
            for (int i = 0; i < input.Length; i++) sum += input[i] * input[i];
            double db = sum > 0 ? 10 * Math.Log10(sum / input.Length) : -100;
            // rises at once (within this 10 ms block), falls back slowly so it doesn't flicker between words
            if (db > level) level = db;
            else level += (db - level) * (1 - Math.Exp(-B * 1000.0 / SR / Math.Max(1, release.Value)));
            if (!Enabled) { Num = 0; Info = "Off: sends 0"; return; }
            double lo = Math.Min(quiet.Value, loud.Value), hi = Math.Max(quiet.Value, loud.Value);
            double t = hi > lo ? (level - lo) / (hi - lo) : (level >= hi ? 1 : 0);
            t = Math.Max(0, Math.Min(1, t));
            Num = (int)Math.Round(t * top.Value) & 0xFFFF;
            Info = (level <= -99 ? "silence" : level.ToString("0") + " dB") + "  →  " + Num;
        }
    }
}
