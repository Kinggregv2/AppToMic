// Binary (on/off) nodes: a gate detector that reports whether sound is present, logic gates, and a manual on/off.
// Binary values are updated every block (10 ms). Every audio processor has a green "on" input; when a wire
// into it is off, that processor is bypassed.
using System;
using System.Collections.Generic;

namespace AppToMic
{
    // Noise gate that never changes the sound: audio passes straight through, and the second output (B, green)
    // says whether the gate would be open, i.e. whether there is sound above the threshold.
    class GateDetectorNode : Node
    {
        readonly Param thr, hyst, attack, hold;
        int above, holdLeft;
        bool open;

        public GateDetectorNode()
        {
            Out2 = true; Out2Kind = PortKind.Binary;
            thr = F("Threshold", -80, 0, -45, "dB");
            hyst = F("Hysteresis", 0, 12, 3, "dB", 1);
            attack = F("Open after", 0, 100, 10, "ms", 0);
            hold = F("Stay open", 0, 2000, 250, "ms", 0);
        }

        public override void Reset() { above = 0; holdLeft = 0; open = false; }

        public override void Process(float[] input, float[] output)
        {
            Array.Copy(input, output, input.Length);
            Array.Clear(Out2Buf, 0, Out2Buf.Length);
            float pk = 0;
            for (int i = 0; i < input.Length; i++) { float a = Math.Abs(input[i]); if (a > pk) pk = a; }
            double db = 20 * Math.Log10(pk + 1e-9);
            double on = thr.Value, off = thr.Value - hyst.Value;
            int blockMs = B * 1000 / SR;
            if (db >= on) { above += blockMs; holdLeft = (int)hold.Value; }
            else { above = 0; if (db < off && holdLeft > 0) holdLeft -= blockMs; }
            if (!open && above >= attack.Value) open = true;
            if (open && db < off && holdLeft <= 0) open = false;
            Bin2 = open;
            Info = open ? "Open (sound)" : "Closed (quiet)";
        }
    }

    // AND, OR, XOR, NAND, NOR, XNOR on inputs A and B; NOT inverts A.
    class LogicGateNode : Node
    {
        public override bool BypassWhenOff { get { return false; } }
        readonly Param op;

        public LogicGateNode()
        {
            InKind = PortKind.Binary; OutKind = PortKind.Binary;
            op = Choice("Gate", () => new List<Option> {
                new Option("AND", "AND (both on)"), new Option("OR", "OR (either on)"), new Option("XOR", "XOR (exactly one on)"),
                new Option("NAND", "NAND (not both)"), new Option("NOR", "NOR (neither)"), new Option("XNOR", "XNOR (same)"), new Option("NOT", "NOT (inverts A)") },
                "AND", "AND (both on)");
            op.OnChanged = Shape;
            Shape();
        }

        void Shape()
        {
            In2 = op.Key != "NOT";
            if (Owner != null) Owner.DropMismatched();
        }

        public override void Loaded() { Shape(); }

        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            bool a = BinIn, b = In2 && BinIn2, r;
            switch (op.Key)
            {
                case "OR": r = a || b; break;
                case "XOR": r = a ^ b; break;
                case "NAND": r = !(a && b); break;
                case "NOR": r = !(a || b); break;
                case "XNOR": r = a == b; break;
                case "NOT": r = !a; break;
                default: r = a && b; break;
            }
            Bin = r && Enabled;
            Info = (In2 ? "A " + OnOff(a) + ", B " + OnOff(b) : "A " + OnOff(a)) + " → " + OnOff(r);
        }

        static string OnOff(bool v) { return v ? "on" : "off"; }
    }

    // Timer: switches its output on and off by itself, on for "On for", then off for "Off for", repeating.
    class TimerNode : Node
    {
        public override bool BypassWhenOff { get { return false; } }
        readonly Param onFor, offFor, startOn;
        double t;        // seconds into the current phase
        bool state;

        public TimerNode()
        {
            HasInput = false; OutKind = PortKind.Binary;
            onFor = F("On for", 0.1f, 3600, 5, "s", 1, true);
            offFor = F("Off for", 0.1f, 3600, 5, "s", 1, true);
            startOn = Toggle("Start on", true);
            Button("Restart", Reset);
            Reset();
        }

        public override void Reset() { t = 0; state = startOn.On; }

        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            if (!Enabled) { Bin = false; Info = "Paused (on input off)"; return; }
            t += B / (double)SR;
            double len = state ? onFor.Value : offFor.Value;
            if (t >= len) { t -= len; state = !state; }
            Bin = state;
            double left = (state ? onFor.Value : offFor.Value) - t;
            Info = (state ? "On" : "Off") + " — switches in " + (left >= 60 ? (int)(left / 60) + ":" + ((int)left % 60).ToString("00") : left.ToString("0.0") + " s");
        }
    }

    // Text passthrough: text in, green on/off in; passes the text while on, drops it while off.
    class TextPassNode : Node
    {
        public TextPassNode() { InKind = PortKind.Text; OutKind = PortKind.Text; }
        public override string CurrentText { get { return Enabled ? UpstreamText() : null; } }
        public override bool HasEnable { get { return true; } }          // the green on/off input
        public override bool BypassWhenOff { get { return false; } }
        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }
        public override void OnText(string text, string meta, string lang)
        {
            if (Enabled) { EmitText(text, meta, lang); Info = "Passed: " + text; }
            else Info = "Blocked: " + text;
        }
    }

    // Text input: type text; it's sent out when you click OK.
    class TextInNode : Node
    {
        public override bool BypassWhenOff { get { return false; } }
        readonly Param text;
        public override string CurrentText { get { return text.Key; } }
        public TextInNode()
        {
            HasInput = false; OutKind = PortKind.Text;
            text = Text("Text", "(click to type)");
            text.Label2 = "Send";
            text.OnChanged = () => { if (!Enabled) { Info = "Off: not sent"; return; } EmitText(text.Key, "Typed text", ""); Info = "Sent"; };
        }
        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }
    }

    // A manual on/off source: click to flip.
    class OnOffNode : Node
    {
        public override bool BypassWhenOff { get { return false; } }
        readonly Param on;
        public OnOffNode()
        {
            HasInput = false; OutKind = PortKind.Binary;
            on = Toggle("On", true);
        }
        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            Bin = on.On && Enabled;
            Info = on.On ? "On" : "Off";
        }
    }

    // A sticky note on the canvas: no wires, just text (to explain what a group of nodes does).
    class NoteNode : Node
    {
        public readonly Param Note;
        public NoteNode()
        {
            HasInput = false; HasOutput = false;
            Note = Text("Note", "(click to write a note)");
            Note.Lines = true; Note.Label2 = "Save";
        }
        public override bool HasEnable { get { return false; } }
        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }
    }
}