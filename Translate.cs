// Language nodes, using the offline speech engine.
//   Language detect: audio in -> language out (Whisper's language identification)
//   Translate:       text in  -> text out (NLLB-200), purple input sets the language to translate into
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;

namespace AppToMic
{
    // ================================================================== language detect
    // Listens for speech and, every few seconds of it, asks Whisper which language it is. Sends the language
    // out when it changes (and once at the start), so whatever is wired to it switches along.
    class LangDetectNode : Node
    {
        public override string[] Needs { get { return new[] { "speech" }; } }
        const int FRAME = 320;   // 20 ms at 16 kHz
        readonly Param listen, sure, sens;
        readonly Biquad lp = new Biquad();
        readonly short[] frameBuf = new short[FRAME];
        readonly List<short> voiced = new List<short>();
        int phase, fpos, hang;
        double floorDb = -70;
        volatile bool busy, started;
        volatile string current = "";

        public LangDetectNode()
        {
            OutKind = PortKind.Language;
            listen = F("Listen for", 1, 10, 3, "s", 0);
            sure = F("Switch when sure", 30, 99, 60, "%");
            sens = F("Sensitivity", 0, 100, 50, "%");
            lp.Set("lp", 7000, 0.707, 0);
        }

        public override bool BypassWhenOff { get { return false; } }
        public override void OnEnableChanged(bool on) { if (!on) { voiced.Clear(); Info = "Off: not listening"; } else if (started) Info = Shown(); }

        string Shown() { return current.Length > 0 ? Languages.Name(current) : "Listening…"; }

        public override void Start()
        {
            lp.Reset(); phase = 0; fpos = 0; voiced.Clear(); floorDb = -70; busy = false;
            if (!SpeechEngine.Installed) { Error = SpeechEngine.SetupHint; return; }
            Error = null; Info = "Loading Whisper…"; started = false;
            SpeechEngine.Send(new Dictionary<string, object> { { "op", "preload" }, { "what", "stt" } }, r =>
            {
                var err = SpeechEngine.Str(r, "error");
                if (err.Length > 0) { Error = "Speech engine: " + err; return; }
                started = true; Info = Shown();
                if (current.Length > 0) EmitLanguage(current, InMeta);
            });
        }

        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            if (!Enabled) return;
            for (int i = 0; i < B; i++)
            {
                float m = lp.Run(0, (input[2 * i] + input[2 * i + 1]) * 0.5f);
                if (++phase < 3) continue;
                phase = 0;
                frameBuf[fpos++] = (short)Math.Max(-32768, Math.Min(32767, m * 32768f));
                if (fpos == FRAME) { fpos = 0; OnFrame(); }
            }
        }

        void OnFrame()
        {
            double sum = 0;
            for (int i = 0; i < FRAME; i++) sum += (double)frameBuf[i] * frameBuf[i];
            double db = 10 * Math.Log10(sum / FRAME / (32768.0 * 32768.0) + 1e-12);
            double margin = 16 - 0.12 * sens.Value;
            bool loud = db > Math.Max(floorDb + margin, -60);
            if (!loud) floorDb += (db - floorDb) * (db < floorDb ? 0.2 : 0.005);
            hang = loud ? 10 : Math.Max(0, hang - 1);        // keep 200 ms after each loud frame (word endings)
            if (hang == 0) return;
            voiced.AddRange(frameBuf);
            if (voiced.Count >= (int)(listen.Value * 16000) && started && !busy) Detect();
            if (voiced.Count > 16000 * 30) voiced.RemoveRange(0, voiced.Count - 16000 * 30);
        }

        void Detect()
        {
            busy = true;
            var pcm = new byte[voiced.Count * 2];
            for (int i = 0; i < voiced.Count; i++) { pcm[2 * i] = (byte)voiced[i]; pcm[2 * i + 1] = (byte)(voiced[i] >> 8); }
            voiced.Clear();
            string meta = InMeta;
            SpeechEngine.Send(new Dictionary<string, object> { { "op", "lid" }, { "pcm", Convert.ToBase64String(pcm) } }, r =>
            {
                try
                {
                    var err = SpeechEngine.Str(r, "error");
                    if (err.Length > 0) { Error = "Speech engine: " + err; return; }
                    Error = null;
                    string lang = SpeechEngine.Str(r, "lang");
                    double prob; double.TryParse(SpeechEngine.Str(r, "prob"), NumberStyles.Float, CultureInfo.InvariantCulture, out prob);
                    string guess = (lang.Length > 0 ? Languages.Name(lang) : SpeechEngine.Str(r, "whisper")) + " " + Math.Round(prob * 100) + " %";
                    if (lang.Length > 0 && prob * 100 >= sure.Value && lang != current)
                    {
                        current = lang;
                        EmitLanguage(lang, meta);
                    }
                    Info = current.Length > 0 ? Languages.Name(current) + (current == lang ? " (" + Math.Round(prob * 100) + " % sure)" : " (last heard: " + guess + ")")
                                              : "Not sure yet: " + guess;
                }
                finally { busy = false; }
            });
        }
    }

    // ================================================================== language (picker)
    // Just a language: wire its purple output into Speech to text, Translate or Text to speech to set theirs.
    // Sends it when started, when changed, when switched back on, and to anything newly wired to it.
    class LanguageNode : Node
    {
        readonly Param lang;
        int blocks, lastLinks = -1;
        volatile bool dirty = true;

        public LanguageNode()
        {
            HasInput = false; OutKind = PortKind.Language;
            lang = Choice("Language", () => Languages.Any(null, null), "ces_Latn", "Czech");
            lang.OnChanged = () => dirty = true;
        }

        public override string SourceMeta { get { return "Language: " + lang.Label; } }
        public override bool BypassWhenOff { get { return false; } }
        public override void Start() { dirty = true; }
        public override void OnEnableChanged(bool on) { if (on) dirty = true; }

        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            if (++blocks >= 20)   // every 0.2 s: anything newly wired gets the language too
            {
                blocks = 0;
                var g = Owner; int n = 0;
                if (g != null) lock (g.Lock) n = g.Links.Count(l => l.From == this);
                if (n != lastLinks) { lastLinks = n; dirty = true; }
            }
            if (!dirty || !Enabled) return;
            dirty = false;
            EmitLanguage(lang.Key, SourceMeta);
            Info = Enabled ? "Sending: " + lang.Label : "Off";
        }
    }

    // ================================================================== language check
    // Green output on while the language coming in (e.g. from Language detect or Speech to text) is the one
    // wanted. The wanted language is picked here, or wired into the purple input (e.g. from a Language node).
    class LangCheckNode : Node
    {
        readonly Param want;
        volatile string heard = "", wiredWant = "";

        public LangCheckNode()
        {
            InKind = PortKind.Language; OutKind = PortKind.Binary;
            LangIn = true;
            want = Choice("Should be", () => Languages.Any(null, null), "ces_Latn", "Czech");
        }

        public override bool BypassWhenOff { get { return false; } }
        string Want { get { var w = wiredWant; return w.Length > 0 ? w : want.Key; } }

        public override void OnLanguageAt(string lang, string meta, int port)
        {
            if (port == 1) wiredWant = lang ?? ""; else heard = lang ?? "";
        }

        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            string h = heard, w = Want;
            bool match = h.Length > 0 && h == w;
            Bin = match && Enabled;
            if (!Enabled) Info = "Off";
            else if (h.Length == 0) Info = "Nothing heard yet (wants " + Languages.Name(w) + ")";
            else Info = match ? Languages.Name(h) + ": yes" : Languages.Name(h) + ", not " + Languages.Name(w);
        }
    }

    // ================================================================== translate
    // Translates text into another language with NLLB-200 (offline, on the CPU). The source language comes with
    // the text (Speech to text tags it) or is set here. Word-by-word text is collected into whole sentences first,
    // because translating single words gives nonsense.
    class TranslateNode : Node
    {
        public override string[] Needs { get { return new[] { "speech-extras" }; } }
        readonly Param to, from, mode, wait;
        readonly object bl = new object();
        readonly StringBuilder buf = new StringBuilder();
        string bufLang = "", bufMeta = "";
        Timer flushTimer;
        volatile string wiredTo = "", last;
        volatile bool loaded;

        public TranslateNode()
        {
            InKind = PortKind.Text; OutKind = PortKind.Text;
            LangIn = true;   // purple input: the language to translate into
            to = Choice("Translate to", () => Languages.Any(null, null), "ces_Latn", "Czech");
            from = Choice("From", () => Languages.Any("", "The text's own language"), "", "The text's own language");
            mode = Choice("Send", () => new List<Option> { new Option("sentence", "Whole sentences"), new Option("each", "Each message as it comes") },
                "sentence", "Whole sentences");
            wait = F("Sentence ends after", 0.3f, 5, 1.2f, "s", 1);
        }

        string Target { get { var w = wiredTo; return w.Length > 0 ? w : to.Key; } }
        public override string CurrentText { get { return last; } }
        public override bool BypassWhenOff { get { return false; } }
        public override void OnLanguage(string lang, string meta) { wiredTo = lang ?? ""; Info = "Into " + Languages.Name(Target); }

        public override void Start()
        {
            if (!SpeechEngine.Installed) { Error = SpeechEngine.SetupHint; return; }
            if (loaded) return;
            Error = null; Info = "Loading the translator (takes a moment)…";
            SpeechEngine.Send(new Dictionary<string, object> { { "op", "preload" }, { "what", "translate" } }, r =>
            {
                var err = SpeechEngine.Str(r, "error");
                if (err.Length > 0) { Error = "Speech engine: " + err; return; }
                loaded = true; Info = "Ready: into " + Languages.Name(Target);
            });
        }

        public override void Stop() { Flush(); }
        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }

        public override void OnText(string text, string meta, string lang)
        {
            if (!Enabled) { EmitText(text, meta, lang); Info = "Off: passing text through"; return; }   // off: untranslated
            string src = from.Key.Length > 0 ? from.Key : lang ?? "";
            if (mode.Key == "each") { Translate(text, src, meta); return; }
            bool full;
            lock (bl)
            {
                if (buf.Length > 0 && src != bufLang) FlushLocked();   // language changed: finish the old sentence first
                if (buf.Length > 0) buf.Append(' ');
                buf.Append(text.Trim()); bufLang = src; bufMeta = meta;
                var t = buf.ToString().TrimEnd();
                full = t.Length > 0 && ".!?…。！？".IndexOf(t[t.Length - 1]) >= 0;
                if (full) FlushLocked();
                else
                {
                    if (flushTimer == null) flushTimer = new Timer(_ => Flush());
                    flushTimer.Change((int)(wait.Value * 1000), Timeout.Infinite);
                }
            }
        }

        void Flush() { lock (bl) FlushLocked(); }

        void FlushLocked()
        {
            if (flushTimer != null) flushTimer.Change(Timeout.Infinite, Timeout.Infinite);
            string t = buf.ToString().Trim();
            buf.Clear();
            if (t.Length > 0) Translate(t, bufLang, bufMeta);
        }

        // engine requests are answered in order, so the translations come out in the order the text came in
        void Translate(string text, string src, string meta)
        {
            string tgt = Target;
            if (src.Length == 0) src = "eng_Latn";   // nothing says what language it is: assume English
            if (src == tgt) { last = text; EmitText(text, meta, tgt); return; }
            SpeechEngine.Send(new Dictionary<string, object> { { "op", "translate" }, { "text", text }, { "src", src }, { "tgt", tgt } }, r =>
            {
                var err = SpeechEngine.Str(r, "error");
                if (err.Length > 0) { Error = "Translate: " + err; return; }
                Error = null; loaded = true;
                var outText = SpeechEngine.Str(r, "text").Trim();
                if (outText.Length == 0) return;
                last = outText;
                Info = Languages.Name(src) + " → " + Languages.Name(tgt) + ": " + outText;
                EmitText(outText, meta, tgt);
            });
        }
    }
}
