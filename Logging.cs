// Metadata and logging nodes.
//   Metadata: replaces the internal metadata (where the signal came from) on audio or text.
//   Save:     records audio to WAV (metadata embedded) or appends text to a daily log with timestamp + metadata.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace AppToMic
{
    static class KindParam
    {
        public static List<Option> Options()
        {
            return new List<Option> { new Option("audio", "Audio"), new Option("text", "Text") };
        }
        public static PortKind Of(Param p) { return p.Key == "text" ? PortKind.Text : PortKind.Audio; }
    }

    // ================================================================== metadata replace
    class MetaNode : Node
    {
        readonly Param kind, meta;

        public MetaNode()
        {
            kind = Choice("Works on", KindParam.Options, "audio", "Audio");
            kind.OnChanged = () => SetKinds(KindParam.Of(kind));
            meta = Text("Metadata", "(type the replacement)");
            meta.Label2 = "Set";
        }

        public override void Loaded() { SetKinds(KindParam.Of(kind)); }
        public override string MetaOverride { get { return Enabled && meta.Key.Trim().Length > 0 ? meta.Key.Trim().Replace("\r\n", " ") : null; } }   // off: passes metadata unchanged

        public override void Process(float[] input, float[] output)
        {
            Array.Copy(input, output, input.Length);
            if (InKind == PortKind.Audio) Info = "In: " + (InMeta.Length > 0 ? InMeta : "(nothing)");
        }

        public override void OnText(string text, string m, string lang)
        {
            Info = "In: " + (m.Length > 0 ? m : "(nothing)");
            EmitText(text, m, lang);   // EmitText applies MetaOverride
        }
    }

    // ================================================================== mix
    // Joins wires: everything plugged into the input comes out of the output (audio is added together,
    // text messages are passed along). Handy for tidying up wiring.
    class MixNode : Node
    {
        readonly Param kind;
        public MixNode()
        {
            kind = Choice("Works on", KindParam.Options, "audio", "Audio");
            kind.OnChanged = () => SetKinds(KindParam.Of(kind));
        }
        public override void Loaded() { SetKinds(KindParam.Of(kind)); }
        public override void OnText(string text, string meta, string lang) { EmitText(text, meta, lang); }
    }

    // ================================================================== delay (audio buffer)
    // Keeps the last minute of sound and plays it back late by the set time. It keeps recording while switched
    // off (the sound then passes straight through), so switching it back on plays from the buffer at once.
    class DelayNode : Node
    {
        const int MaxSeconds = 60;
        readonly Param delay;
        float[] ring;            // stereo, interleaved
        int write;               // next frame to write
        long filled;             // frames recorded so far (until the buffer is full)

        public DelayNode()
        {
            delay = F("Delay", 0.01f, MaxSeconds, 2, "s", 2, true);
        }

        public override bool BypassWhenOff { get { return false; } }
        public override void Reset() { if (ring != null) Array.Clear(ring, 0, ring.Length); write = 0; filled = 0; }
        public override void Start() { if (ring == null) ring = new float[SR * MaxSeconds * 2]; }   // 23 MB: not on the sound thread

        public override void Process(float[] input, float[] output)
        {
            int size = SR * MaxSeconds;
            if (ring == null) ring = new float[size * 2];
            int d = Math.Max(1, Math.Min(size - 1, (int)Math.Round(delay.Value * SR)));
            for (int i = 0; i < B; i++)
            {
                ring[2 * write] = input[2 * i]; ring[2 * write + 1] = input[2 * i + 1];
                int r = write - d; if (r < 0) r += size;
                if (Enabled) { output[2 * i] = ring[2 * r]; output[2 * i + 1] = ring[2 * r + 1]; }
                else { output[2 * i] = input[2 * i]; output[2 * i + 1] = input[2 * i + 1]; }
                if (++write == size) write = 0;
            }
            if (filled < size) filled += B;
            if (!Enabled) Info = "Off: sound passes through (still recording)";
            else if (filled < d) Info = "Filling: " + (filled / (double)SR).ToString("0.0") + " of " + (d / (double)SR).ToString("0.0") + " s";
            else Info = "Playing " + (d / (double)SR).ToString(d < SR ? "0.00" : "0.0") + " s late";
        }
    }
    // ================================================================== switch
    // Lets audio or text through while on, blocks it while off: quicker than unplugging wires.
    class SwitchNode : Node
    {
        readonly Param kind, on;
        float g = 1;

        public SwitchNode()
        {
            kind = Choice("Works on", KindParam.Options, "audio", "Audio");
            kind.OnChanged = () => SetKinds(KindParam.Of(kind));
            on = Toggle("On (let through)", true);
        }

        public override void Loaded() { SetKinds(KindParam.Of(kind)); }
        public override bool BypassWhenOff { get { return false; } }   // the green input switches it, like the toggle

        public override void Process(float[] input, float[] output)
        {
            float target = on.On && Enabled ? 1 : 0, step = 1f / (SR * 0.01f);   // 10 ms fade so switching doesn't click
            for (int i = 0; i < B; i++)
            {
                if (g < target) g = Math.Min(target, g + step); else if (g > target) g = Math.Max(target, g - step);
                output[2 * i] = input[2 * i] * g; output[2 * i + 1] = input[2 * i + 1] * g;
            }
            Info = on.On && Enabled ? "Letting through" : "Blocking";
        }

        public override void OnText(string text, string meta, string lang)
        {
            if (on.On && Enabled) EmitText(text, meta, lang);
            Info = on.On ? "Letting through" : "Blocked: " + text;
        }
    }

    // ================================================================== coupler
    // Either 2 inputs → 1 output (picks which input gets through) or 1 input → 2 outputs (picks which
    // output it goes to). Only the active side, A or B, carries anything.
    class SplitterNode : Node
    {
        readonly Param kind, dir, active;
        float gA = 1, gB;

        public SplitterNode()
        {
            kind = Choice("Works on", KindParam.Options, "audio", "Audio");
            kind.OnChanged = ApplyShape;
            dir = Choice("Shape", () => new List<Option> { new Option("merge", "2 inputs → 1 output"), new Option("split", "1 input → 2 outputs") },
                "merge", "2 inputs → 1 output");
            dir.OnChanged = ApplyShape;
            active = Choice("Active", () => new List<Option> { new Option("A", "A is active"), new Option("B", "B is active") }, "A", "A is active");
            Button("Swap A ↔ B", () => { bool a = active.Key == "A"; active.Key = a ? "B" : "A"; active.Label = a ? "B is active" : "A is active"; });
            ApplyShape();
        }

        bool Merge { get { return dir.Key != "split"; } }
        bool UseB { get { return Owner != null && HasEnableWire() ? !Enabled : active.Key == "B"; } }
        public override bool BypassWhenOff { get { return false; } }   // the green input picks A (on) or B (off)
        bool HasEnableWire() { lock (Owner.Lock) return Owner.Links.Exists(l => l.To == this && l.Port == 3); }

        void ApplyShape()
        {
            In2 = Merge; Out2 = !Merge;
            SetKinds(KindParam.Of(kind));   // also drops wires that no longer fit
        }

        public override void Loaded() { ApplyShape(); }

        public override void Process(float[] input, float[] output)
        {
            float tA = UseB ? 0 : 1, step = 1f / (SR * 0.01f);   // 10 ms crossfade
            for (int i = 0; i < B; i++)
            {
                gA += Math.Max(-step, Math.Min(step, tA - gA)); gB = 1 - gA;
                if (Merge)
                {
                    output[2 * i] = input[2 * i] * gA + In2Buf[2 * i] * gB;
                    output[2 * i + 1] = input[2 * i + 1] * gA + In2Buf[2 * i + 1] * gB;
                }
                else
                {
                    output[2 * i] = input[2 * i] * gA; output[2 * i + 1] = input[2 * i + 1] * gA;
                    Out2Buf[2 * i] = input[2 * i] * gB; Out2Buf[2 * i + 1] = input[2 * i + 1] * gB;
                }
            }
            if (Merge) OutMeta = UseB ? In2Meta : InMeta;
            else { OutMeta = InMeta; Out2Meta = InMeta; }
            Info = Merge ? (UseB ? "Passing input B" : "Passing input A") : (UseB ? "Sending to output B" : "Sending to output A");
        }

        public override void OnTextAt(string text, string meta, string lang, int port)
        {
            if (Merge)
            {
                if ((port == 2) == UseB) EmitText(text, meta, lang);
            }
            else EmitText(text, meta, lang, UseB ? 1 : 0);
        }
    }

    // ================================================================== save
    class SaveNode : Node
    {
        public override bool BypassWhenOff { get { return false; } }
        public static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Audio Nodes logs");
        readonly Param kind, on;
        WavWriter wav;
        string lastMeta;

        public SaveNode()
        {
            HasOutput = false;
            kind = Choice("Save", KindParam.Options, "audio", "Audio");
            kind.OnChanged = () => { SetKinds(KindParam.Of(kind)); Restart(); };
            on = Toggle("Saving", true);
            on.OnChanged = Restart;
            Button("Open folder", () =>
            {
                try { Directory.CreateDirectory(Folder); System.Diagnostics.Process.Start("explorer.exe", "\"" + Folder + "\""); } catch { }
            });
        }

        public override void Loaded() { SetKinds(KindParam.Of(kind)); }

        void Restart() { if (Engine.Running) { Stop(); Start(); } else Info = null; }

        public override void Start()
        {
            Error = null; lastMeta = null;
            if (!on.On) { Info = "Not saving"; return; }
            if (InKind == PortKind.Text) { Info = "Saving text to " + TextFile(); return; }
            try
            {
                Directory.CreateDirectory(Folder);
                string name = DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss") + " audio.wav";
                wav = new WavWriter(Path.Combine(Folder, name));
                Info = "Recording " + name;
            }
            catch (Exception e) { Error = "Can't save: " + e.Message; }
        }

        public override void Stop()
        {
            var w = wav; wav = null;
            if (w != null) w.Close();
        }

        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            var w = wav;
            if (w == null || InKind != PortKind.Audio) return;
            if (!Enabled) { Info = "Paused (on input off)"; return; }
            if (InMeta != lastMeta) { lastMeta = InMeta; w.Note(InMeta); }
            w.Write(input);
            Info = "Recording " + TimeSpan.FromSeconds(w.Frames / (double)SR).ToString(@"hh\:mm\:ss") + (InMeta.Length > 0 ? " · " + InMeta : "");
        }

        static string TextFile() { return Path.Combine(Folder, DateTime.Now.ToString("yyyy-MM-dd") + " text log.txt"); }

        public override void OnText(string text, string meta, string lang)
        {
            if (!on.On || !Enabled) return;
            try
            {
                Directory.CreateDirectory(Folder);
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\t" + (meta.Length > 0 ? meta : "(no metadata)") + "\t" + text.Replace("\r", " ").Replace("\n", " ");
                lock (typeof(SaveNode)) File.AppendAllText(TextFile(), line + Environment.NewLine, Encoding.UTF8);
                Info = "Saved: " + text;
            }
            catch (Exception e) { Error = "Can't save: " + e.Message; }
        }
    }

    // 48 kHz 16-bit stereo WAV written on a background thread. Metadata changes are kept with their time
    // and written into the file's INFO chunk (comment field) when it is closed.
    class WavWriter
    {
        readonly FileStream fs;
        readonly object l = new object();
        readonly Queue<short[]> q = new Queue<short[]>();
        readonly Thread thread;
        readonly DateTime started = DateTime.Now;
        readonly List<string> notes = new List<string>();
        bool closing;
        long dataBytes;
        public long Frames;

        public WavWriter(string path)
        {
            fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            WriteHeader(0);
            thread = new Thread(Run) { IsBackground = true, Name = "wav" };
            thread.Start();
        }

        public void Note(string meta)
        {
            var at = TimeSpan.FromSeconds(Frames / (double)Audio.RATE).ToString(@"hh\:mm\:ss");
            lock (l) notes.Add(at + " " + (meta.Length > 0 ? meta : "(no metadata)"));
        }

        public void Write(float[] block)
        {
            var s = new short[block.Length];
            for (int i = 0; i < block.Length; i++) s[i] = (short)Math.Max(-32768, Math.Min(32767, block[i] * 32767f));
            Frames += block.Length / 2;
            lock (l) { q.Enqueue(s); Monitor.Pulse(l); }
        }

        void Run()
        {
            var bytes = new byte[Engine.BLOCK * 4];
            while (true)
            {
                short[] s;
                lock (l)
                {
                    while (q.Count == 0 && !closing) Monitor.Wait(l);
                    if (q.Count == 0) break;
                    s = q.Dequeue();
                }
                if (bytes.Length < s.Length * 2) bytes = new byte[s.Length * 2];
                Buffer.BlockCopy(s, 0, bytes, 0, s.Length * 2);
                fs.Write(bytes, 0, s.Length * 2);
                dataBytes += s.Length * 2;
            }
        }

        public void Close()
        {
            lock (l) { closing = true; Monitor.Pulse(l); }
            thread.Join(3000);
            try
            {
                string comment;
                lock (l) comment = "Recorded by Audio Nodes. Metadata: " + string.Join("; ", notes);
                var info = new MemoryStream();
                Action<string, string> sub = (id, val) =>
                {
                    var b = Encoding.UTF8.GetBytes(val + "\0");
                    info.Write(Encoding.ASCII.GetBytes(id), 0, 4);
                    info.Write(BitConverter.GetBytes(b.Length), 0, 4);
                    info.Write(b, 0, b.Length);
                    if ((b.Length & 1) == 1) info.WriteByte(0);
                };
                sub("ICRD", started.ToString("yyyy-MM-dd HH:mm:ss"));
                sub("ICMT", comment);
                sub("ISFT", "Audio Nodes");
                var body = info.ToArray();
                fs.Seek(0, SeekOrigin.End);
                if ((dataBytes & 1) == 1) fs.WriteByte(0);
                fs.Write(Encoding.ASCII.GetBytes("LIST"), 0, 4);
                fs.Write(BitConverter.GetBytes(body.Length + 4), 0, 4);
                fs.Write(Encoding.ASCII.GetBytes("INFO"), 0, 4);
                fs.Write(body, 0, body.Length);
                long total = fs.Length;
                fs.Seek(0, SeekOrigin.Begin);
                WriteHeader(dataBytes, total);
            }
            finally { fs.Dispose(); }
        }

        void WriteHeader(long data, long total = 0)
        {
            var h = new MemoryStream();
            var w = new BinaryWriter(h);
            w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write((int)(total > 0 ? total - 8 : 36 + data));
            w.Write(Encoding.ASCII.GetBytes("WAVE"));
            w.Write(Encoding.ASCII.GetBytes("fmt ")); w.Write(16); w.Write((short)1); w.Write((short)2);
            w.Write(Audio.RATE); w.Write(Audio.RATE * 4); w.Write((short)4); w.Write((short)16);
            w.Write(Encoding.ASCII.GetBytes("data")); w.Write((int)data);
            w.Flush();
            fs.Write(h.ToArray(), 0, 44);
        }
    }
}
