// Audio engine: node graph, scheduling, ring buffers and device capture/playback threads.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace AppToMic
{
    // ------------------------------------------------------------------ ring buffer (stereo interleaved floats)
    class Ring
    {
        readonly float[] buf;
        int r, w, count; // count in samples
        readonly object l = new object();

        public Ring(int frames) { buf = new float[frames * 2]; }

        public int Count { get { lock (l) return count / 2; } }

        public void Write(float[] src, int frames)
        {
            lock (l)
            {
                int n = frames * 2;
                for (int i = 0; i < n; i++)
                {
                    buf[w] = src[i];
                    w = (w + 1) % buf.Length;
                }
                count += n;
                if (count > buf.Length) { int drop = count - buf.Length; r = (r + drop) % buf.Length; count = buf.Length; }
            }
        }

        public int Read(float[] dst, int frames)
        {
            lock (l)
            {
                int n = Math.Min(frames * 2, count);
                for (int i = 0; i < n; i++)
                {
                    dst[i] = buf[r];
                    r = (r + 1) % buf.Length;
                }
                count -= n;
                return n / 2;
            }
        }

        public void Skip(int frames)
        {
            lock (l)
            {
                int n = Math.Min(frames * 2, count);
                r = (r + n) % buf.Length; count -= n;
            }
        }
    }

    // ------------------------------------------------------------------ capture thread (an app or a microphone)
    class CaptureWorker
    {
        public readonly Ring Ring = new Ring(Audio.RATE);
        public volatile string Error;
        public volatile float Boost = 1;   // app capture: undoes the volume reduction used to keep the app out of your headphones
        readonly int pid; readonly string deviceId;
        Thread thread; volatile bool stop;

        public CaptureWorker(int pid, string deviceId) { this.pid = pid; this.deviceId = deviceId; }

        public void Start()
        {
            thread = new Thread(Run) { IsBackground = true, Name = "capture" };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        public void Stop() { stop = true; if (thread != null) thread.Join(2000); }

        static IAudioClient OpenLoopback(int pid, IntPtr fmt)
        {
            Exception last = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                IAudioClient c = Audio.OpenProcessLoopback(pid);
                try
                {
                    if (attempt == 0)
                        c.Initialize(0, Audio.LOOPBACK | Audio.EVENTCALLBACK | Audio.AUTOCONVERTPCM | Audio.SRC_DEFAULT_QUALITY, 200000, 0, fmt, IntPtr.Zero);
                    else
                        c.Initialize(0, Audio.LOOPBACK | Audio.EVENTCALLBACK, 200000, 0x80000000L, fmt, IntPtr.Zero);
                    return c;
                }
                catch (Exception e) { last = e; Marshal.ReleaseComObject(c); }
            }
            throw last;
        }

        void Run()
        {
            Audio.BoostThread();
            bool isFloat = pid > 0;
            IntPtr fmt = isFloat ? Audio.MakeFloatFormat() : Audio.MakeFormat();
            IAudioClient c = null; IAudioCaptureClient cc = null;
            var ev = new AutoResetEvent(false);
            try
            {
                if (pid > 0) c = OpenLoopback(pid, fmt);
                else
                {
                    c = Audio.OpenDevice(deviceId);
                    c.Initialize(0, Audio.EVENTCALLBACK | Audio.AUTOCONVERTPCM | Audio.SRC_DEFAULT_QUALITY, 200000, 0, fmt, IntPtr.Zero);
                }
                c.SetEventHandle(ev.SafeWaitHandle.DangerousGetHandle());
                cc = (IAudioCaptureClient)Audio.Service(c, Audio.IID_CaptureClient);
                c.Start();
                short[] s = new short[9600]; float[] f = new float[9600];
                while (!stop)
                {
                    ev.WaitOne(100);
                    while (!stop)
                    {
                        uint packet; cc.GetNextPacketSize(out packet);
                        if (packet == 0) break;
                        IntPtr data; uint frames, flags; ulong p1, p2;
                        cc.GetBuffer(out data, out frames, out flags, out p1, out p2);
                        int n = (int)frames * 2;
                        if (s.Length < n) { s = new short[n]; f = new float[n]; }
                        if ((flags & 2) != 0) Array.Clear(f, 0, n);
                        else if (isFloat)
                        {
                            Marshal.Copy(data, f, 0, n);
                            float g = Boost;
                            if (g != 1)
                            {
                                // A turned-down app can't exceed AppMute.Level. Louder means a stream that
                                // hasn't been turned down yet: don't boost it (that would be deafening).
                                float pk = 0;
                                for (int i = 0; i < n; i++) { float a = Math.Abs(f[i]); if (a > pk) pk = a; }
                                if (pk > AppMute.Level * 1.5f) g = 1;
                                for (int i = 0; i < n; i++) f[i] *= g;
                            }
                        }
                        else
                        {
                            Marshal.Copy(data, s, 0, n);
                            for (int i = 0; i < n; i++) f[i] = s[i] / 32768f;
                        }
                        cc.ReleaseBuffer(frames);
                        Ring.Write(f, (int)frames);
                    }
                }
                try { c.Stop(); } catch { }
            }
            catch (Exception e) { if (!stop) Error = e.Message; }
            finally
            {
                if (cc != null) try { Marshal.ReleaseComObject(cc); } catch { }
                if (c != null) try { Marshal.ReleaseComObject(c); } catch { }
                Marshal.FreeHGlobal(fmt);
                ev.Dispose();
            }
        }
    }

    // ------------------------------------------------------------------ playback thread (virtual mic or headphones)
    class RenderWorker
    {
        public readonly Ring Ring = new Ring(Audio.RATE);
        public volatile string Error;
        readonly string deviceId;
        Thread thread; volatile bool stop;

        public volatile int Underruns, Skips, Events, Short, BufFrames;
        public RenderWorker(string deviceId) { this.deviceId = deviceId; }

        public void Start()
        {
            thread = new Thread(Run) { IsBackground = true, Name = "render" };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        public void Stop() { stop = true; if (thread != null) thread.Join(2000); }

        void Run()
        {
            Audio.BoostThread();
            IntPtr fmt = Audio.MakeFormat();
            IAudioClient c = null; IAudioRenderClient rc = null;
            var ev = new AutoResetEvent(false);
            // The first output to open becomes the clock: it asks the graph for audio exactly when the device needs it.
            bool master = Engine.TryClaimClock(this);
            try
            {
                c = Audio.OpenDevice(deviceId);
                // Allocate a roomy 100 ms buffer (VB-CABLE glitches with small ones) but only keep ~40 ms queued.
                c.Initialize(0, Audio.EVENTCALLBACK | Audio.AUTOCONVERTPCM | Audio.SRC_DEFAULT_QUALITY, 1000000, 0, fmt, IntPtr.Zero);
                c.SetEventHandle(ev.SafeWaitHandle.DangerousGetHandle());
                uint bufFrames; c.GetBufferSize(out bufFrames); BufFrames = (int)bufFrames;
                int fill = Math.Min((int)bufFrames, Audio.RATE * 40 / 1000);
                rc = (IAudioRenderClient)Audio.Service(c, Audio.IID_RenderClient);
                c.Start();
                float[] f = new float[bufFrames * 2]; short[] s = new short[bufFrames * 2];
                bool primed = false;
                int prime = Engine.BLOCK * 2, maxQueue = Audio.RATE * 60 / 1000;
                while (!stop)
                {
                    ev.WaitOne(100);
                    if (!master) master = Engine.TryClaimClock(this);   // previous clock output went away
                    uint pad; c.GetCurrentPadding(out pad);
                    int want = fill - (int)pad;
                    if (want <= 0) continue;
                    int n;
                    if (master)
                    {
                        for (int guard = 0; Ring.Count < want && !stop && guard < 20; guard++) Engine.ProduceBlock();
                        n = Ring.Read(f, want);
                    }
                    else
                    {
                        if (primed && pad == 0) Underruns++;
                        int queued = Ring.Count;
                        if (queued > maxQueue) { Ring.Skip(queued - prime); queued = prime; Skips++; }   // drifted behind: catch up
                        if (!primed) { if (queued < prime) continue; primed = true; }
                        n = Ring.Read(f, want);
                    }
                    Events++; if (n < want) Short++;
                    if (n == 0) { if (pad == 0) primed = false; continue; }
                    for (int i = 0; i < n * 2; i++)
                    {
                        float v = f[i] * 32767f;
                        s[i] = (short)(v > 32767f ? 32767 : v < -32768f ? -32768 : v);
                    }
                    IntPtr rb; rc.GetBuffer((uint)n, out rb);
                    Marshal.Copy(s, 0, rb, n * 2);
                    rc.ReleaseBuffer((uint)n, 0);
                }
                try { c.Stop(); } catch { }
            }
            catch (Exception e) { if (!stop) Error = e.Message; }
            finally
            {
                Engine.ReleaseClock(this);
                if (rc != null) try { Marshal.ReleaseComObject(rc); } catch { }
                if (c != null) try { Marshal.ReleaseComObject(c); } catch { }
                Marshal.FreeHGlobal(fmt);
                ev.Dispose();
            }
        }
    }

    // ------------------------------------------------------------------ parameters
    enum ParamKind { Float, Choice, Toggle, Text, Button }

    class Option
    {
        public string Key, Label;
        public Option(string key, string label) { Key = key; Label = label; }
        public override string ToString() { return Label; }
    }

    class Param
    {
        public string Name, Unit = "";
        public ParamKind Kind;
        public float Min, Max, Default;
        public bool Log;
        public int Decimals;
        volatile float v;
        public string Key = "", Label = "";
        public string Label2;   // Text params: caption of the dialog's OK button
        public bool Lines;      // Text params: Enter starts a new line (notes)
        public Func<List<Option>> Options;
        public Action OnChanged;
        public bool UnitBefore;               // "$5" instead of "5 %"
        public Func<int, float> FromNumber;   // how a wired number becomes this setting's value, when not the usual way

        // ---- a number wired into this setting (input port SetPort + its index). Numbers set a value directly
        // (below 0 when the setting goes negative: 65501 is −35), pick an option by number % option count,
        // and switch an on/off setting (0 off, anything else on). Applied whenever the number changes.
        public volatile bool Wired;
        internal int LastIn = -1;
        public static Action<Action> OnUi = a => a();   // the UI sets this so option lists and OnChanged run on its thread
        public bool Wireable { get { return Kind == ParamKind.Float || Kind == ParamKind.Toggle || Kind == ParamKind.Choice; } }

        // Wired numbers are whole numbers, so a setting with decimals takes them in a smaller unit:
        // km → metres (1500 = 1.5 km), s → milliseconds, semitones → cents, otherwise tenths / hundredths.
        public int NumScale
        {
            get
            {
                if (Decimals <= 0) return 1;
                if (Unit == "km") return 1000;
                if (Unit == "s") return Max * 1000 <= 65535 ? 1000 : 10;
                if (Unit == "st") return 100;
                return Decimals == 1 ? 10 : 100;
            }
        }

        public string NumUnit
        {
            get
            {
                int k = NumScale;
                if (k == 1) return Unit;
                if (Unit == "km") return "m";
                if (Unit == "s") return k == 1000 ? "ms" : "tenths of s";
                if (Unit == "st") return "cents";
                return k == 10 ? "tenths" : k == 100 ? "hundredths" : "tenths of s";
            }
        }

        internal int Hold;          // blocks to wait before a wired list setting may change again
        int queued;                 // 1 while a change is waiting for the UI thread
        volatile int pick;          // the latest number wired into a list setting

        // Only one piece of work per setting waits for the UI thread at a time, however fast the number changes.
        void Queue(Action a)
        {
            if (Interlocked.Exchange(ref queued, 1) != 0) return;
            OnUi(() => { Interlocked.Exchange(ref queued, 0); a(); });
        }

        public void Drive(int n)
        {
            if (Kind == ParamKind.Float)
            {
                float was = v;
                Value = FromNumber != null ? FromNumber(n) : (Min < 0 ? (short)n : n) / (float)NumScale;
                if (v != was && OnChanged != null) Queue(OnChanged);
            }
            else if (Kind == ParamKind.Toggle)
            {
                bool was = On;
                On = n != 0;
                if (On != was && OnChanged != null) Queue(OnChanged);
            }
            else if (Kind == ParamKind.Choice && Options != null)
            {
                pick = n;
                Queue(() =>
                {
                    var o = Options();   // may ask the audio server for its devices: that is why this isn't done per block
                    if (o == null || o.Count == 0) return;
                    var want = o[pick % o.Count];
                    if (want.Key == Key) return;
                    Key = want.Key; Label = want.Label;
                    if (OnChanged != null) OnChanged();
                });
            }
        }

        public float Value
        {
            get { return v; }
            set { v = Math.Max(Min, Math.Min(Max, value)); }
        }

        public bool On { get { return v > 0.5f; } set { v = value ? 1 : 0; } }

        // the value as typed: "1.5", "1,5", "-12 dB", "48000" (the unit and spaces are ignored); false if no number is in it
        public bool SetTyped(string text)
        {
            if (text == null) return false;
            var m = System.Text.RegularExpressions.Regex.Match(text.Replace(',', '.'), @"[-+]?\d*\.?\d+");
            float f;
            if (!m.Success || !float.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) return false;
            Value = f;
            return true;
        }

        // the value for typing over (no unit)
        public string TypedText { get { return v.ToString("F" + Decimals, CultureInfo.InvariantCulture); } }

        public float Norm
        {
            get
            {
                if (Max <= Min) return 0;   // no range (a Number node with "Slider from" = "Slider to"): 0, not 0 ÷ 0
                return Log ? (float)(Math.Log(v / Min) / Math.Log(Max / Min)) : (v - Min) / (Max - Min);
            }
            set
            {
                float n = Math.Max(0, Math.Min(1, value));
                Value = Log ? (float)(Min * Math.Pow(Max / Min, n)) : Min + n * (Max - Min);
            }
        }

        public string Display()
        {
            if (Kind == ParamKind.Toggle) return On ? "On" : "Off";
            if (Kind == ParamKind.Choice) return Label;
            if (Kind == ParamKind.Text) return Key.Length > 0 ? Key : Label;
            if (Kind == ParamKind.Button) return Name;
            float shown = v;
            string sign = Min < 0 && shown > 0.0001f ? "+" : "";
            string num = sign + shown.ToString("F" + Decimals, CultureInfo.InvariantCulture);
            if (Unit.Length == 0) return num;
            return UnitBefore ? Unit + num : num + " " + Unit;
        }

        public string Save()
        {
            if (Kind == ParamKind.Choice) return Key + "\u001f" + Label;
            if (Kind == ParamKind.Text) return Key.Replace('\t', ' ').Replace("\r\n", "\u001e").Replace('\n', '\u001e').Replace('\r', '\u001e');
            return v.ToString("R", CultureInfo.InvariantCulture);
        }

        public void Load(string s)
        {
            if (Kind == ParamKind.Text) Key = s.Replace("\u001e", "\r\n");
            else if (Kind == ParamKind.Button) { }
            else if (Kind == ParamKind.Choice)
            {
                int i = s.IndexOf('\u001f');
                Key = i < 0 ? s : s.Substring(0, i);
                Label = i < 0 ? s : s.Substring(i + 1);
            }
            else { float f; if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) Value = f; }
        }
    }

    // ------------------------------------------------------------------ node base
    // What flows through a port. Audio is processed in blocks; text and languages are delivered as messages;
    // binary is an on/off value updated every block (10 ms).
    // Adding a kind here: also give it a color in NodeEditor.PortColors.
    // number: a whole number 0–65535 (16 bits), updated every block like binary; it wraps around past either end.
    enum PortKind { Audio, Text, Language, Binary, Video, Number }

    abstract class Node
    {
        public const int B = Engine.BLOCK, SR = Audio.RATE;
        public int Id;
        public float X, Y;
        public string Type, Title;
        public bool TitleCustom;   // renamed by the user (saved with the layout)
        public string Category = "";   // where its control sits on the Controls page: "Planes" or "Planes/Fine tuning" ("" = top level)
        // shown on the Controls page (a switch, slider, language list or text box)
        public bool IsControl { get { return this is OnOffNode || this is NumberNode || this is LanguageNode || this is TextInNode; } }

        // "a / b//c " → "a/b/c"
        public static string CleanCategory(string c)
        {
            if (c == null) return "";
            return string.Join("/", c.Replace('\t', ' ').Split('/').Select(x => x.Trim()).Where(x => x.Length > 0));
        }
        public bool HasInput = true, HasOutput = true;
        public PortKind InKind = PortKind.Audio, OutKind = PortKind.Audio;
        public bool LangIn;   // has a second input that takes a language (sets the node's current language)
        // Second main input (port 2, "B") / second output (output port 1, "B"), used by the Splitter.
        public bool In2, Out2;
        public PortKind? In2Kind;   // what the second input takes, when not the same as the main input (e.g. video + text)
        public PortKind KindIn2 { get { return In2Kind ?? InKind; } }
        public PortKind Out2Kind = PortKind.Audio;   // the second output can carry a different kind (e.g. a gate detector's on/off)
        public readonly float[] In2Buf = new float[Engine.BLOCK * 2], Out2Buf = new float[Engine.BLOCK * 2];
        public volatile string In2Meta = "", Out2Meta = "";
        public Graph Owner;

        // ---- binary (on/off) signals, updated every block
        public volatile bool Bin, Bin2;          // this node's binary output(s): main output / second output
        public volatile bool BinIn, BinIn2;      // binary inputs (main / second), set by the graph before Process
        public volatile bool Enabled = true;     // the "on" input every audio processor has; on when nothing is wired to it
        public long Active;                      // when something last went in or out of this node (for the editor's glow)
        internal bool PrevBin, PrevBin2;         // last block's binary outputs, to spot changes
        // ---- numbers (0–65535), updated every block
        public volatile int Num, Num2;           // number output(s): main / second
        public volatile int NumIn, NumIn2;       // number inputs (main / second); several wires into one add up (wrapping)
        internal int PrevNum, PrevNum2, PrevBits;
        // ---- one on/off pin per bit: inputs are ports 10–25, outputs are output ports 10–25 (bit 0 = 1 … bit 15 = 32768)
        public int BitIns, BitOuts;              // how many bit pins (0 or 16)
        public readonly bool[] BitIn = new bool[16], BitOut = new bool[16];
        public const int BitPort = 10;
        public const int SetPort = 100;          // number inputs into settings: port 100 + the setting's index
        // Every node has a green "on" input (port 3), on when nothing is wired to it. Off: an audio processor is bypassed
        // (the sound passes unchanged), a source goes silent; other nodes handle it themselves (BypassWhenOff false).
        public virtual bool HasEnable { get { return true; } }
        public bool IsSource { get { return !HasInput || InKind != PortKind.Audio; } }
        public PortKind KindOut(int fromPort) { return fromPort >= BitPort ? PortKind.Binary : fromPort == 1 ? Out2Kind : OutKind; }
        // false for nodes that read Enabled themselves (Switch: on/off; Splitter: A/B) instead of being bypassed
        public virtual bool BypassWhenOff { get { return true; } }
        // ---- text values: a node that holds text (Text input) exposes it, so nodes wired after it can mirror it
        public virtual string CurrentText { get { return null; } }
        public string UpstreamText()
        {
            var g = Owner; if (g == null) return null;
            Link l; lock (g.Lock) l = g.Links.Find(x => x.To == this && x.Port == 0 && x.From.KindOut(x.FromPort) == PortKind.Text);
            return l == null ? null : l.From.CurrentText;
        }

        // called (on the audio thread) when the "on" input switches: off → on, or on → off
        public virtual void OnEnableChanged(bool on) { }

        // ---- internal metadata: where the signal came from ("Microphone: …", "App: …", "Test tone", …).
        // Processing nodes pass it through untouched; sources set it; a Metadata node replaces it.
        public volatile string InMeta = "", OutMeta = "";
        public virtual string SourceMeta { get { return null; } }    // non-null for source nodes
        public virtual string MetaOverride { get { return null; } }  // non-null to replace

        public static string CombineMeta(IEnumerable<string> metas)
        {
            var parts = new List<string>();
            foreach (var m in metas)
                if (!string.IsNullOrEmpty(m))
                    foreach (var p in m.Split(new[] { " + " }, StringSplitOptions.RemoveEmptyEntries))
                        if (!parts.Contains(p)) parts.Add(p);
            parts.Sort(StringComparer.OrdinalIgnoreCase);
            return string.Join(" + ", parts);
        }

        // text ports: a text-input node receives messages here (any thread), with the message's metadata and
        // language (a Languages key such as "deu_Latn", or "" if unknown)
        public virtual void OnText(string text, string meta, string lang) { }

        // which input the text arrived on (0 main, 2 second main); nodes with two inputs override this
        public virtual void OnTextAt(string text, string meta, string lang, int port) { OnText(text, meta, lang); }

        // video: a frame arrives (on the producing node's thread). Frames are shared and read-only: copy what you keep.
        public virtual void OnFrame(VideoFrame frame, string meta) { }
        // which node sent it and which input it arrived on (0 main, 2 second); nodes with two video inputs, or that
        // tell several wires apart (multi-view), override this
        public virtual void OnFrameFrom(Node from, VideoFrame frame, string meta, int port) { if (port == 0) OnFrame(frame, meta); }

        protected void EmitFrame(VideoFrame frame, string meta, int fromPort = 0)
        {
            if (KindOut(fromPort) != PortKind.Video || frame == null) return;
            if (MetaOverride != null) meta = MetaOverride;
            if (fromPort == 1) Out2Meta = meta ?? ""; else OutMeta = meta ?? "";
            foreach (var l in OutLinks())
            {
                if (l.FromPort != fromPort || (l.Port != 0 && l.Port != 2)) continue;
                l.Touch();
                try
                {
                    if (l.Port == 2) l.To.In2Meta = meta ?? ""; else l.To.InMeta = meta ?? "";
                    if (l.To.Enabled || !l.To.BypassWhenOff) l.To.OnFrameFrom(this, frame, meta ?? "", l.Port);
                }
                catch (Exception e) { l.To.Error = e.Message; }
            }
        }

        // language: arrives on the language input (LangIn), or on the main input of a language-kind node
        public virtual void OnLanguage(string lang, string meta) { }
        // which input the language arrived on (0 main, 1 purple language input); nodes with both override this
        public virtual void OnLanguageAt(string lang, string meta, int port) { OnLanguage(lang, meta); }

        List<Link> OutLinks()
        {
            var g = Owner;
            if (g == null) return new List<Link>();
            lock (g.Lock) return g.Links.Where(l => l.From == this).ToList();
        }

        // send text to every node wired to this node's text output
        protected void EmitText(string text, string meta, string lang, int fromPort = 0)
        {
            if (OutKind != PortKind.Text || string.IsNullOrWhiteSpace(text)) return;
            if (MetaOverride != null) meta = MetaOverride;
            if (fromPort == 1) Out2Meta = meta ?? ""; else OutMeta = meta ?? "";
            foreach (var l in OutLinks())
            {
                if (l.FromPort != fromPort) continue;
                l.Touch();
                try
                {
                    if (l.Port == 2) l.To.In2Meta = meta ?? ""; else l.To.InMeta = meta ?? "";
                    l.To.OnTextAt(text, meta ?? "", lang ?? "", l.Port);
                }
                catch (Exception e) { l.To.Error = e.Message; }
            }
        }

        // send a language to every node wired to this node's language output
        protected void EmitLanguage(string lang, string meta, int fromPort = 0)
        {
            if (KindOut(fromPort) != PortKind.Language || string.IsNullOrEmpty(lang)) return;
            if (MetaOverride != null) meta = MetaOverride;
            if (fromPort == 1) Out2Meta = meta ?? ""; else OutMeta = meta ?? "";
            foreach (var l in OutLinks())
            {
                if (l.FromPort != fromPort) continue;
                l.Touch();
                try { l.To.OnLanguageAt(lang, meta ?? "", l.Port); } catch (Exception e) { l.To.Error = e.Message; }
            }
        }

        // Nodes that can switch between audio and text call this after changing InKind/OutKind.
        protected void SetKinds(PortKind k)
        {
            InKind = k; OutKind = k; Out2Kind = k;
            if (Owner != null) Owner.DropMismatched();
        }

        public virtual void Loaded() { }
        // layouts saved by older versions: a setting that no longer exists under that name (true: handled), and the
        // input a saved wire went to, for nodes whose settings moved
        public virtual bool LoadOld(string name, string value) { return false; }
        public virtual int MapOldPort(int port) { return port; }   // after settings were loaded from disk / duplicated
        public readonly List<Param> Params = new List<Param>();
        public readonly float[] Out = new float[Engine.BLOCK * 2];
        public volatile float Peak;
        public volatile string Error;
        protected volatile string Info;

        // while something this node needs is being installed (or couldn't be), that shows instead
        public string Status { get { return Installer.StatusFor(this) ?? Error ?? Info; } }
        // what has to be on the computer for this node to work ("ffmpeg", "speech", …); installed automatically
        public virtual string[] Needs { get { return null; } }

        // input: sum of everything connected to this node (silence if nothing is)
        public virtual void Process(float[] input, float[] output) { Array.Copy(input, output, input.Length); }
        public virtual void Reset() { }
        public virtual void Start() { }   // open devices (engine starting)
        public virtual void Stop() { }    // close devices
        public virtual void Watch() { }   // called on the UI thread every ~2 s while running

        protected Param F(string name, float min, float max, float def, string unit, int decimals = 0, bool log = false)
        {
            var p = new Param { Name = name, Kind = ParamKind.Float, Min = min, Max = max, Default = def, Unit = unit, Decimals = decimals, Log = log };
            p.Value = def; Params.Add(p); return p;
        }

        protected Param Toggle(string name, bool def)
        {
            var p = new Param { Name = name, Kind = ParamKind.Toggle, Min = 0, Max = 1, Default = def ? 1 : 0 };
            p.Value = p.Default; Params.Add(p); return p;
        }

        protected Param Choice(string name, Func<List<Option>> options, string key, string label)
        {
            var p = new Param { Name = name, Kind = ParamKind.Choice, Options = options, Key = key, Label = label };
            Params.Add(p); return p;
        }

        protected Param Text(string name, string placeholder)
        {
            var p = new Param { Name = name, Kind = ParamKind.Text, Label = placeholder };
            Params.Add(p); return p;
        }

        protected Param Button(string name, Action click)
        {
            var p = new Param { Name = name, Kind = ParamKind.Button, OnChanged = click };
            Params.Add(p); return p;
        }

        public static float Db(float db) { return (float)Math.Pow(10, db / 20.0); }
        public static float Coef(float ms) { return ms <= 0 ? 1f : 1f - (float)Math.Exp(-1.0 / (ms * 0.001 * SR)); }
    }

    // Port: 0 = main input, 1 = language input, 2 = second main input ("B").  FromPort: 0 = main output, 1 = second output ("B").
    class Link
    {
        public Node From, To; public int Port, FromPort;
        public long Active;   // when something last passed along it (Stopwatch ticks), for the editor's glow
        public void Touch() { Active = System.Diagnostics.Stopwatch.GetTimestamp(); var f = From; if (f != null) f.Active = Active; var to = To; if (to != null) to.Active = Active; }
    }

    // ------------------------------------------------------------------ graph
    class Graph
    {
        public readonly object Lock = new object();
        public int Skipped;   // lines of the layout file that couldn't be read
        public readonly List<Node> Nodes = new List<Node>();
        public readonly List<Link> Links = new List<Link>();
        List<Node> order = new List<Node>();
        Dictionary<Node, Dictionary<int, List<Link>>> setIn = new Dictionary<Node, Dictionary<int, List<Link>>>();
        Dictionary<Node, List<Link>> incoming = new Dictionary<Node, List<Link>>(), incoming2 = new Dictionary<Node, List<Link>>(), enableIn = new Dictionary<Node, List<Link>>(), bitIn = new Dictionary<Node, List<Link>>(), outgoing = new Dictionary<Node, List<Link>>();

        // what a binary wire carries right now
        public static bool BinOf(Link l) { return l.FromPort >= Node.BitPort ? l.From.BitOut[l.FromPort - Node.BitPort] : l.FromPort == 1 ? l.From.Bin2 : l.From.Bin; }

        // a binary input is on when any wire into it is on
        static bool AnyOn(List<Link> links)
        {
            foreach (var l in links) if (BinOf(l)) return true;
            return false;
        }
        bool dirty = true;
        int nextId = 1;

        public void Add(Node n)
        {
            lock (Lock)
            {
                if (n.Id == 0) n.Id = nextId++; else nextId = Math.Max(nextId, n.Id + 1);
                Nodes.Add(n); n.Owner = this; dirty = true;
            }
            if (Engine.Running && !loading) { n.Reset(); n.Start(); }
        }

        bool loading;   // being read from a file: its nodes are started by the engine once the layout is actually used

        public void Remove(Node n)
        {
            lock (Lock)
            {
                Nodes.Remove(n);
                Links.RemoveAll(l => l.From == n || l.To == n);
                dirty = true;
            }
            n.Stop();
        }

        public void BringToFront(Node n)
        {
            lock (Lock) { if (Nodes.Remove(n)) Nodes.Add(n); }
        }

        // ports: 0 main input, 1 language input, 2 second input ("B"), 3 "on" input of audio processors, 10–25 bit pins
        public static bool Fits(Node from, Node to, int port, int fromPort = 0)
        {
            if (from == to) return false;
            if (fromPort >= Node.BitPort) { if (fromPort - Node.BitPort >= from.BitOuts) return false; }
            else if (!from.HasOutput || (fromPort == 1 && !from.Out2)) return false;
            var k = from.KindOut(fromPort);
            bool numeric = k == PortKind.Number || k == PortKind.Binary;   // on/off counts as the number 0 or 1
            if (port >= Node.SetPort) { int i = port - Node.SetPort; return i < to.Params.Count && to.Params[i].Wireable && numeric; }
            if (port >= Node.BitPort) return port - Node.BitPort < to.BitIns && k == PortKind.Binary;
            if (port == 1) return to.LangIn && k == PortKind.Language;
            if (port == 2) return to.In2 && (k == to.KindIn2 || to.KindIn2 == PortKind.Number && numeric);
            if (port == 3) return to.HasEnable && k == PortKind.Binary;
            return to.HasInput && (k == to.InKind || to.InKind == PortKind.Number && numeric);
        }

        public bool Connect(Node from, Node to, int port = 0, int fromPort = 0)
        {
            if (!Fits(from, to, port, fromPort)) return false;
            lock (Lock)
            {
                if (Links.Any(l => l.From == from && l.To == to && l.Port == port && l.FromPort == fromPort)) return false;
                if (Reaches(to, from)) return false; // would create a loop
                Links.Add(new Link { From = from, To = to, Port = port, FromPort = fromPort });
                dirty = true;
            }
            return true;
        }

        public void Disconnect(Link l) { lock (Lock) { Links.Remove(l); dirty = true; } }

        public void DropMismatched()
        {
            lock (Lock) { if (Links.RemoveAll(l => !Fits(l.From, l.To, l.Port, l.FromPort)) > 0) dirty = true; }
        }

        bool Reaches(Node a, Node target)
        {
            var stack = new Stack<Node>(); var seen = new HashSet<Node>();
            stack.Push(a);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                if (n == target) return true;
                if (!seen.Add(n)) continue;
                foreach (var l in Links) if (l.From == n) stack.Push(l.To);
            }
            return false;
        }

        void Rebuild()
        {
            incoming = Nodes.ToDictionary(n => n, n => Links.Where(l => l.To == n && l.Port == 0).ToList());
            incoming2 = Nodes.ToDictionary(n => n, n => Links.Where(l => l.To == n && l.Port == 2).ToList());
            outgoing = Nodes.ToDictionary(n => n, n => Links.Where(l => l.From == n).ToList());
            enableIn = Nodes.ToDictionary(n => n, n => Links.Where(l => l.To == n && l.Port == 3).ToList());
            bitIn = Nodes.ToDictionary(n => n, n => Links.Where(l => l.To == n && l.Port >= Node.BitPort && l.Port < Node.SetPort).ToList());
            setIn = Nodes.ToDictionary(n => n, n => Links.Where(l => l.To == n && l.Port >= Node.SetPort).GroupBy(l => l.Port - Node.SetPort).ToDictionary(g => g.Key, g => g.ToList()));
            foreach (var n in Nodes)
                for (int i = 0; i < n.Params.Count; i++)
                {
                    bool w = setIn[n].ContainsKey(i);
                    if (!w) n.Params[i].LastIn = -1;
                    n.Params[i].Wired = w;
                }
            var indeg = Nodes.ToDictionary(n => n, n => Links.Count(l => l.To == n));
            var q = new Queue<Node>(Nodes.Where(n => indeg[n] == 0));
            order = new List<Node>();
            while (q.Count > 0)
            {
                var n = q.Dequeue(); order.Add(n);
                foreach (var l in Links) if (l.From == n && --indeg[l.To] == 0) q.Enqueue(l.To);
            }
            dirty = false;
        }

        // Called by the engine thread with Lock held.
        public void ProcessBlock(float[] input)
        {
            if (dirty) Rebuild();
            foreach (var n in order)
            {
                Array.Clear(input, 0, input.Length);
                if (n.InKind == PortKind.Audio) n.InMeta = Sum(incoming[n], input);
                else if (n.InKind == PortKind.Binary) n.BinIn = AnyOn(incoming[n]);
                else if (n.InKind == PortKind.Number) n.NumIn = SumNum(incoming[n]);
                if (n.In2)
                {
                    var k2 = n.KindIn2;
                    if (k2 == PortKind.Audio) { Array.Clear(n.In2Buf, 0, n.In2Buf.Length); n.In2Meta = Sum(incoming2[n], n.In2Buf); }
                    else if (k2 == PortKind.Binary) n.BinIn2 = AnyOn(incoming2[n]);
                    else if (k2 == PortKind.Number) n.NumIn2 = SumNum(incoming2[n]);
                }
                foreach (var kv in setIn[n])
                {   // numbers wired into settings: apply when they change
                    int v = SumNum(kv.Value);
                    var prm = n.Params[kv.Key];
                    if (prm.Hold > 0) prm.Hold--;
                    if (v == prm.LastIn || (prm.Kind == ParamKind.Choice && prm.Hold > 0)) continue;
                    prm.LastIn = v;
                    if (prm.Kind == ParamKind.Choice) prm.Hold = 20;   // a list setting follows at most 5 times a second
                    try { prm.Drive(v); } catch (Exception e) { n.Error = e.Message; }
                }
                if (n.BitIns > 0)
                {
                    for (int b = 0; b < n.BitIns; b++) n.BitIn[b] = false;
                    foreach (var l in bitIn[n]) if (BinOf(l)) n.BitIn[l.Port - Node.BitPort] = true;
                }
                var en = enableIn[n];
                bool wasOn = n.Enabled;
                n.Enabled = en.Count == 0 || AnyOn(en);
                if (n.Enabled != wasOn) try { n.OnEnableChanged(n.Enabled); } catch (Exception e) { n.Error = e.Message; }
                if (n.OutKind == PortKind.Audio) n.OutMeta = n.MetaOverride ?? n.SourceMeta ?? (n.InKind == PortKind.Audio ? n.InMeta : "");
                if (n.HasEnable && !n.Enabled && n.BypassWhenOff)
                {   // switched off by its binary input: a processor passes the sound through untouched, a source is silent
                    if (n.IsSource) Array.Clear(n.Out, 0, n.Out.Length); else Array.Copy(input, n.Out, input.Length);
                    if (n.Out2) Array.Clear(n.Out2Buf, 0, n.Out2Buf.Length);
                    n.Bin = false; n.Bin2 = false; n.Num = 0; n.Num2 = 0;
                    for (int b = 0; b < n.BitOuts; b++) n.BitOut[b] = false;
                }
                else
                    try { n.Process(input, n.Out); }
                    catch (Exception e) { n.Error = e.Message; Array.Clear(n.Out, 0, n.Out.Length); }
                float pk = 0, pk2 = 0;
                var outp = n.Out;
                for (int i = 0; i < outp.Length; i++) { float a = Math.Abs(outp[i]); if (a > pk) pk = a; }
                if (n.Out2) { var o2 = n.Out2Buf; for (int i = 0; i < o2.Length; i++) { float a = Math.Abs(o2[i]); if (a > pk2) pk2 = a; } }
                // activity for the editor: sound above a whisper (-50 dB), or an on/off that just changed
                bool binCh = n.Bin != n.PrevBin, binCh2 = n.Bin2 != n.PrevBin2;
                n.PrevBin = n.Bin; n.PrevBin2 = n.Bin2;
                bool numCh = n.Num != n.PrevNum, numCh2 = n.Num2 != n.PrevNum2;
                n.PrevNum = n.Num; n.PrevNum2 = n.Num2;
                int bits = 0;
                for (int b = 0; b < n.BitOuts; b++) if (n.BitOut[b]) bits |= 1 << b;
                int bitsCh = bits ^ n.PrevBits; n.PrevBits = bits;
                List<Link> outs;
                if (outgoing.TryGetValue(n, out outs))
                    foreach (var l in outs)
                    {
                        var k = n.KindOut(l.FromPort);
                        bool moved = l.FromPort >= Node.BitPort ? (bitsCh >> (l.FromPort - Node.BitPort) & 1) != 0
                            : k == PortKind.Audio ? (l.FromPort == 1 ? pk2 : pk) > 0.00316f
                            : k == PortKind.Binary ? (l.FromPort == 1 ? binCh2 : binCh)
                            : k == PortKind.Number && (l.FromPort == 1 ? numCh2 : numCh);
                        if (moved) l.Touch();
                    }
                pk = Math.Max(pk, pk2);
                if (float.IsNaN(pk) || float.IsInfinity(pk)) { Array.Clear(outp, 0, outp.Length); Array.Clear(n.Out2Buf, 0, n.Out2Buf.Length); n.Reset(); pk = 0; }
                if (pk > n.Peak) n.Peak = pk;
            }
        }

        // numbers on several wires into one input add up, wrapping around at 65536
        static int SumNum(List<Link> links)
        {
            int sum = 0;
            foreach (var l in links)
                sum += l.From.KindOut(l.FromPort) == PortKind.Binary ? (BinOf(l) ? 1 : 0) : l.FromPort == 1 ? l.From.Num2 : l.From.Num;
            return sum & 0xFFFF;
        }

        // add up every wire into one input; returns the combined metadata
        static string Sum(List<Link> links, float[] into)
        {
            if (links.Count == 0) return "";
            foreach (var l in links)
            {
                var o = l.FromPort == 1 ? l.From.Out2Buf : l.From.Out;
                for (int i = 0; i < into.Length; i++) into[i] += o[i];
            }
            if (links.Count == 1) return links[0].FromPort == 1 ? links[0].From.Out2Meta : links[0].From.OutMeta;
            return Node.CombineMeta(links.Select(l => l.FromPort == 1 ? l.From.Out2Meta : l.From.OutMeta));
        }

        // ---- save / load
        public void Save(string path)
        {
            var lines = Lines();
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            // written next to the file and moved into place, so a crash mid-save can't leave half a layout
            string tmp = path + ".tmp";
            File.WriteAllLines(tmp, lines);
            MoveOver(tmp, path);
        }

        // the layout as text (what Save writes; FromText reads it back)
        public string ToText() { return string.Join("\n", Lines()); }

        List<string> Lines()
        {
            var lines = new List<string>();
            lock (Lock)
            {
                foreach (var n in Nodes)
                {
                    var parts = new List<string> { "node", n.Id.ToString(), n.Type,
                        n.X.ToString("R", CultureInfo.InvariantCulture), n.Y.ToString("R", CultureInfo.InvariantCulture) };
                    if (n.TitleCustom) parts.Add("#title=" + n.Title.Replace("\t", " "));
                    if (n.Category.Length > 0) parts.Add("#cat=" + n.Category);
                    foreach (var p in n.Params) parts.Add(p.Name + "=" + p.Save());
                    lines.Add(string.Join("\t", parts));
                }
                foreach (var l in Links) lines.Add("link\t" + l.From.Id + "\t" + l.To.Id + "\t" + l.Port + "\t" + l.FromPort);
            }
            return lines;
        }

        static void MoveOver(string tmp, string path)
        {
            try { if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path); }
            catch (IOException) { File.Copy(tmp, path, true); File.Delete(tmp); }   // drives where File.Replace isn't offered (network, FAT32, …)
            catch (UnauthorizedAccessException) { File.Copy(tmp, path, true); File.Delete(tmp); }
            catch (PlatformNotSupportedException) { File.Copy(tmp, path, true); File.Delete(tmp); }
        }

        public static Graph Load(string path) { return Parse(File.ReadAllLines(path)); }

        // a layout given as text (the starter layouts)
        public static Graph FromText(string text) { return Parse(text.Replace("\r\n", "\n").Split('\n')); }

        static Graph Parse(IEnumerable<string> lines)
        {
            var g = new Graph { loading = true };
            var byId = new Dictionary<int, Node>();
            foreach (var line in lines)
              try   // a line that can't be read is skipped (and counted) instead of losing the whole layout
              {
                var parts = line.Split('\t');
                if (parts[0] == "node" && parts.Length >= 5)
                {
                    var n = NodeTypes.Create(parts[2]);
                    if (n == null) continue;
                    n.Id = int.Parse(parts[1]);
                    n.X = float.Parse(parts[3], CultureInfo.InvariantCulture);
                    n.Y = float.Parse(parts[4], CultureInfo.InvariantCulture);
                    for (int i = 5; i < parts.Length; i++)
                    {
                        if (parts[i].StartsWith("#title=")) { n.Title = parts[i].Substring(7); n.TitleCustom = true; continue; }
                        if (parts[i].StartsWith("#cat=")) { n.Category = Node.CleanCategory(parts[i].Substring(5)); continue; }
                        int eq = parts[i].IndexOf('=');
                        if (eq < 0) continue;
                        var p = n.Params.FirstOrDefault(x => x.Name == parts[i].Substring(0, eq));
                        if (p != null) p.Load(parts[i].Substring(eq + 1));
                        else n.LoadOld(parts[i].Substring(0, eq), parts[i].Substring(eq + 1));   // a setting since renamed or split
                    }
                    n.Loaded();
                    g.Add(n); byId[n.Id] = n;
                }
                else if (parts[0] == "link" && parts.Length >= 3)
                {
                    Node a, b;
                    int port = parts.Length >= 4 ? int.Parse(parts[3]) : 0, fromPort = parts.Length >= 5 ? int.Parse(parts[4]) : 0;
                    if (byId.TryGetValue(int.Parse(parts[1]), out a) && byId.TryGetValue(int.Parse(parts[2]), out b)) g.Connect(a, b, b.MapOldPort(port), fromPort);
                }
              }
              catch { g.Skipped++; }
            g.loading = false;
            return g;
        }
    }

    // ------------------------------------------------------------------ engine clock
    class Engine
    {
        public const int BLOCK = 480; // 10 ms
        public static volatile bool Running;
        static Engine current;
        static RenderWorker clockOwner;
        Graph graph; Thread thread; volatile bool stop;
        readonly float[] input = new float[BLOCK * 2];

        public static bool TryClaimClock(RenderWorker w)
        {
            var prev = Interlocked.CompareExchange(ref clockOwner, w, null);
            return prev == null || prev == w;
        }
        public static void ReleaseClock(RenderWorker w) { Interlocked.CompareExchange(ref clockOwner, null, w); }

        // Run the whole graph for one block. Called by the clock output's thread (or the fallback timer).
        public static void ProduceBlock()
        {
            var e = current;
            if (e == null || e.graph == null || !Running) return;
            lock (e.graph.Lock) e.graph.ProcessBlock(e.input);
        }

        [DllImport("winmm.dll")] static extern int timeBeginPeriod(int ms);
        [DllImport("winmm.dll")] static extern int timeEndPeriod(int ms);

        public void Start(Graph g)
        {
            graph = g;
            current = this;
            Running = true;
            List<Node> nodes;
            lock (g.Lock) nodes = g.Nodes.ToList();
            foreach (var n in nodes) { n.Reset(); n.Error = null; n.Start(); }
            stop = false;
            thread = new Thread(Run) { IsBackground = true, Name = "engine", Priority = ThreadPriority.Highest };
            thread.Start();
        }

        public void Stop()
        {
            if (!Running) return;
            stop = true;
            if (thread != null) thread.Join(2000);
            Running = false;
            List<Node> nodes;
            lock (graph.Lock) nodes = graph.Nodes.ToList();
            foreach (var n in nodes) { n.Stop(); n.Peak = 0; }
        }

        void Run()
        {
            // Fallback clock, only used while no output device is driving the graph.
            timeBeginPeriod(1);
            var sw = Stopwatch.StartNew();
            long produced = 0;
            while (!stop)
            {
                long due = (long)(sw.Elapsed.TotalSeconds * Audio.RATE);
                if (clockOwner != null) produced = due;
                else
                {
                    if (due - produced > Audio.RATE / 4) produced = due - BLOCK; // stalled: don't try to catch up
                    while (due - produced >= BLOCK && !stop)
                    {
                        ProduceBlock();
                        produced += BLOCK;
                    }
                }
                Thread.Sleep(2);
            }
            timeEndPeriod(1);
        }
    }
}
