// All node types: inputs, processors and outputs. Audio is stereo interleaved float, 48 kHz, 480-frame blocks.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace AppToMic
{
    static class NodeTypes
    {
        public class Entry
        {
            public string Type, Name, Category; public Func<Node> Make;
        }

        static Entry E(string type, string name, string cat, Func<Node> make)
        {
            return new Entry { Type = type, Name = name, Category = cat, Make = make };
        }

        // Add-menu groups, in menu order.
        public static readonly string[] Categories = { "Inputs", "Outputs", "Voice cleanup", "Privacy", "Volume & dynamics", "Tone & pitch", "Effects", "Speech", "Video", "Routing", "Logic" };

        public static readonly List<Entry> All = new List<Entry>
        {
            E("mic", "Microphone", "Inputs", () => new MicNode()),
            E("app", "App audio", "Inputs", () => new AppSourceNode()),
            E("file", "Audio file (mp3, wav, m4a, flac…)", "Inputs", () => new AudioFileNode()),
            E("midi", "MIDI file (needs Windows' gm.dls)", "Inputs", () => new MidiFileNode()),
            E("textin", "Text input", "Inputs", () => new TextInNode()),
            E("tone", "Test tone", "Inputs", () => new ToneNode()),

            E("out", "Output (speakers / virtual mic)", "Outputs", () => new OutputNode()),
            E("appout", "App output (be an app's microphone)", "Outputs", () => new AppOutputNode()),
            E("textout", "Text output (.txt log)", "Outputs", () => new TextOutNode()),
            E("save", "Save (audio file or text log)", "Outputs", () => new SaveNode()),
            E("recorder", "Recorder / instant replay (video + sound)", "Outputs", () => new RecorderNode()),

            E("denoise", "Noise suppression", "Voice cleanup", () => new DenoiseNode()),
            E("declick", "Click removal (keyboard/mouse)", "Voice cleanup", () => new DeclickNode()),
            E("gate", "Noise gate", "Voice cleanup", () => new GateNode()),
            E("filter", "Filter", "Voice cleanup", () => new FilterNode()),

            E("hum", "Mains hum removal", "Privacy", () => new HumNode()),
            E("decoy", "Fake Doppler curves (decoy planes)", "Privacy", () => new DecoyNode()),
            E("anon", "Voice anonymizer", "Privacy", () => new AnonymizerNode()),
            E("meta", "Metadata (replace)", "Privacy", () => new MetaNode()),

            E("gain", "Volume", "Volume & dynamics", () => new GainNode()),
            E("agc", "Auto loudness", "Volume & dynamics", () => new AgcNode()),
            E("comp", "Compressor", "Volume & dynamics", () => new CompressorNode()),
            E("limit", "Limiter", "Volume & dynamics", () => new LimiterNode()),
            E("duck", "Ducking (A quieter while B plays)", "Volume & dynamics", () => new DuckNode()),

            E("eq", "Equalizer", "Tone & pitch", () => new EqNode()),
            E("pitch", "Pitch shift", "Tone & pitch", () => new PitchNode()),
            E("stereo", "Stereo / pan", "Tone & pitch", () => new StereoNode()),

            E("reverb", "Reverb", "Effects", () => new ReverbNode()),
            E("echo", "Echo", "Effects", () => new EchoNode()),
            E("chorus", "Chorus", "Effects", () => new ChorusNode()),
            E("dist", "Distortion", "Effects", () => new DistortionNode()),
            E("crush", "Bitcrusher", "Effects", () => new BitcrusherNode()),
            E("robot", "Robot voice", "Effects", () => new RobotNode()),

            E("stt", "Speech to text", "Speech", () => new SttNode()),
            E("tts", "Text to speech", "Speech", () => new TtsNode()),
            E("language", "Language (pick one)", "Speech", () => new LanguageNode()),
            E("translate", "Translate", "Speech", () => new TranslateNode()),
            E("langdetect", "Language detect", "Speech", () => new LangDetectNode()),

            E("camera", "Camera (webcam)", "Video", () => new CameraNode()),
            E("screen", "Screen input (screen or window)", "Video", () => new ScreenNode()),
            E("videofile", "Video file (picture + sound)", "Video", () => new VideoFileNode()),
            E("youtube", "YouTube link (streamed)", "Video", () => new YouTubeNode()),
            E("crop", "Crop (cut edges off)", "Video", () => new CropNode()),
            E("resize","Resize (sharp up/down scaling)", "Video", () => new ResizeNode()),
            E("imgstream", "Picture / MJPEG stream (as video)", "Video", () => new ImageStreamNode()),
            E("pip", "Picture-in-picture (B in a corner of A)", "Video", () => new PipNode()),
            E("multiview", "Multi-view (up to 4 side by side)", "Video", () => new MultiViewNode()),
            E("greenscreen", "Green screen (take out the background)", "Video", () => new GreenScreenNode()),
            E("overlay", "Picture overlay (logo, frame…)", "Video", () => new ImageOverlayNode()),
            E("blur", "Blur / hide a region", "Video", () => new BlurNode()),
            E("fliprotate", "Flip & rotate", "Video", () => new FlipRotateNode()),
            E("grade", "Colour grading (light, colour, vignette, grain)", "Video", () => new ColourGradeNode()),
            E("mixer", "Colour mixer (each colour on its own)", "Video", () => new ColourMixerNode()),
            E("subtitles", "Live subtitles (text on the picture)", "Video", () => new SubtitlesNode()),
            E("clock", "Clock / timer on the picture", "Video", () => new ClockNode()),
            E("vdelay", "Video delay (lip sync)", "Video", () => new VideoDelayNode()),
            E("preview","Preview window", "Video", () => new PreviewNode()),
            E("windowout", "Window output (share it as a window)", "Video", () => new WindowOutNode()),
            E("vcam", "Virtual camera (needs v4l2loopback)", "Video", () => new VirtualCamNode()),

            E("note", "Note (text on the canvas)", "Routing", () => new NoteNode()),
            E("delay", "Delay (audio buffer, up to 60 s)", "Routing", () => new DelayNode()),
            E("mix", "Mix (join wires)", "Routing", () => new MixNode()),
            E("switch", "Switch (on/off)", "Routing", () => new SwitchNode()),
            E("coupler", "Splitter (A/B)", "Routing", () => new SplitterNode()),

            E("gatedet", "Noise gate (detector, on/off out)", "Logic", () => new GateDetectorNode()),
            E("logic", "Logic gate (AND, OR, XOR, …)", "Logic", () => new LogicGateNode()),
            E("langcheck", "Language check (on when it matches)", "Logic", () => new LangCheckNode()),
            E("onoff", "On/off", "Logic", () => new OnOffNode()),
            E("timer", "On/off timer", "Logic", () => new TimerNode()),
            E("textpass", "Text passthrough (text + on/off in)", "Logic", () => new TextPassNode()),
            E("number", "Number (0–65535)", "Numbers", () => new NumberNode()),
            E("random", "Random number (min–max)", "Numbers", () => new RandomNode()),
            E("nummath", "Math (add, subtract, multiply)", "Numbers", () => new NumMathNode()),
            E("compare", "Compare (number → on/off)", "Numbers", () => new CompareNode()),
            E("loudness", "Loudness → number", "Numbers", () => new LoudnessNode()),
            E("motion", "Motion detect (video → on/off)", "Logic", () => new MotionNode()),
            E("brightness", "Brightness → number (video)", "Numbers", () => new BrightnessNode()),
            E("numsplit", "Number → 16 on/off", "Numbers", () => new NumSplitNode()),
            E("numjoin", "16 on/off → number", "Numbers", () => new NumJoinNode()),
        };
        public static Node Create(string type)
        {
            var e = All.FirstOrDefault(x => x.Type == type);
            if (e == null) return null;
            var n = e.Make(); n.Type = type; n.Title = e.Name;
            return n;
        }
    }

    // ================================================================== inputs
    static class SourceHelper
    {
        // Pull one block from a capture ring, keeping latency low and absorbing jitter.
        public static int Underruns, Skips, MinHave = int.MaxValue;
        public static void Read(Ring ring, float[] output, ref bool primed)
        {
            int have = ring.Count;
            if (primed && have < MinHave) MinHave = have;
            if (have > Audio.RATE / 10) { ring.Skip(have - Engine.BLOCK * 2); have = Engine.BLOCK * 2; Skips++; }
            if (!primed)
            {
                if (have < Engine.BLOCK * 2) { Array.Clear(output, 0, output.Length); return; }
                primed = true;
            }
            int n = ring.Read(output, Engine.BLOCK);
            if (n < Engine.BLOCK) { Array.Clear(output, n * 2, (Engine.BLOCK - n) * 2); primed = false; Underruns++; }
        }
    }

    class AppSourceNode : Node
    {
        readonly Param app;
        volatile CaptureWorker worker;
        int pid; bool primed;

        public AppSourceNode()
        {
            HasInput = false;
            app = Choice("App", () => Audio.FindApps().Select(a => new Option(a.ExeName, a.ToString())).ToList(), "", "(click to pick)");
            app.OnChanged = Restart;
            muteIt = Toggle("Mute in my headphones", true);
            muteIt.OnChanged = Restart;
        }

        readonly Param muteIt;
        string held;   // exe whose volume we turned down

        public override string SourceMeta { get { return "App: " + (app.Key == "" ? "none" : app.Key); } }
        public override void Start() { Restart(); }
        public override void Stop()
        {
            var w = worker; worker = null; if (w != null) w.Stop(); pid = 0;
            var h = held; held = null; if (h != null) AppMute.Release(h);
        }

        void Restart()
        {
            Stop();
            if (!Engine.Running) return;
            if (app.Key == "") { Error = "Pick an app"; return; }
            // On Linux an app is only listed while it has an audio stream open.
            var item = Audio.FindApps().FirstOrDefault(a => string.Equals(a.ExeName, app.Key, StringComparison.OrdinalIgnoreCase));
            if (item == null) { Error = null; Info = "Waiting for the app to play sound…"; return; }
            pid = item.Pid;
            var w = new CaptureWorker(pid, null) { Binary = app.Key };
            if (muteIt.On) { AppMute.Hold(app.Key); held = app.Key; w.Boost = AppMute.Boost; }
            w.Start(); worker = w;
            Error = null; Info = muteIt.On ? "Muted in your headphones" : null;
        }

        public override void Watch()
        {
            if (!Engine.Running) return;
            var w = worker;
            if (w != null && w.Error != null) Error = w.Error;
            bool alive = false;
            if (pid > 0) try { alive = !System.Diagnostics.Process.GetProcessById(pid).HasExited; } catch { }
            if (!alive && app.Key != "") Restart();   // app closed or restarted: follow it
        }

        public override void Process(float[] input, float[] output)
        {
            var w = worker;
            if (w == null) { Array.Clear(output, 0, output.Length); return; }
            SourceHelper.Read(w.Ring, output, ref primed);
        }
    }

    class MicNode : Node
    {
        readonly Param dev;
        volatile CaptureWorker worker;
        bool primed;

        public MicNode()
        {
            HasInput = false;
            dev = Choice("Device", () =>
            {
                var l = new List<Option> { new Option("", "Default microphone") };
                l.AddRange(Audio.GetDevices(Audio.CAPTURE).Select(d => new Option(d.Id, d.Name)));
                return l;
            }, "", "Default microphone");
            dev.OnChanged = Restart;
        }

        public override string SourceMeta { get { return "Microphone: " + dev.Label; } }
        public override void Start() { Restart(); }
        public override void Stop() { var w = worker; worker = null; if (w != null) w.Stop(); }

        void Restart()
        {
            Stop();
            if (dev.Key.StartsWith("{")) { dev.Key = ""; dev.Label = "Default microphone"; }   // a device from a layout made on Windows
            if (!Engine.Running) return;
            try
            {
                string id = dev.Key == "" ? Audio.RealDefaultSource() : dev.Key;
                if (id == "") { Error = "No microphone found"; return; }
                var w = new CaptureWorker(0, id); w.Start(); worker = w; Error = null;
            }
            catch (Exception e) { Error = "Can't open microphone: " + e.Message; }
        }

        public override void Watch()
        {
            var w = worker;
            if (w != null && w.Error != null) Error = w.Error;
        }

        public override void Process(float[] input, float[] output)
        {
            var w = worker;
            if (w == null) { Array.Clear(output, 0, output.Length); return; }
            SourceHelper.Read(w.Ring, output, ref primed);
        }
    }

    class ToneNode : Node
    {
        readonly Param freq, level;
        double phase;
        public override string SourceMeta { get { return "Test tone"; } }
        public ToneNode()
        {
            HasInput = false;
            freq = F("Frequency", 20, 8000, 440, "Hz", 0, true);
            level = F("Level", -60, 0, -18, "dB");
        }
        public override void Process(float[] input, float[] output)
        {
            double inc = 2 * Math.PI * freq.Value / SR; float a = Db(level.Value);
            for (int i = 0; i < B; i++)
            {
                float s = (float)Math.Sin(phase) * a;
                output[2 * i] = s; output[2 * i + 1] = s;
                phase += inc; if (phase > 2 * Math.PI) phase -= 2 * Math.PI;
            }
        }
    }

    // ================================================================== outputs
    class OutputNode : Node
    {
        readonly Param dev, vol;
        volatile RenderWorker worker;
        float g = 1;

        public OutputNode()
        {
            HasOutput = false;
            var cable = Audio.FindCableInput(false);   // only look: making a node must not bring back a deleted cable
            dev = Choice("Device", () => Audio.GetDevices(Audio.RENDER).Select(d => new Option(d.Id, d.Name)).ToList(),
                cable != null ? cable.Id : "", cable != null ? cable.Name : "(click to pick)");
            vol = F("Volume", -60, 12, 0, "dB", 1);
            dev.OnChanged = Restart;
            UpdateInfo();
        }

        void UpdateInfo()
        {
            Info = dev.Key == Audio.CableSink ? "Other apps: use \"" + Audio.VirtualMicName(Audio.CableSink) + "\" as mic" : null;
        }

        public override void Start() { Restart(); }
        public override void Stop() { var w = worker; worker = null; if (w != null) w.Stop(); }

        void Restart()
        {
            Stop(); UpdateInfo();
            if (dev.Key.StartsWith("{")) dev.Key = "";   // a device from a layout made on Windows (there: the virtual cable)
            if (dev.Key == "" || dev.Key == Audio.CableSink)
            {   // this output plays into the virtual microphone: make it if it isn't there (any more)
                var cable = Audio.FindCableInput();
                if (cable != null) { dev.Key = cable.Id; dev.Label = cable.Name; UpdateInfo(); }
            }
            if (!Engine.Running) return;
            if (dev.Key == "") { Error = "Pick an output device"; return; }
            var w = new RenderWorker(dev.Key); w.Start(); worker = w; Error = null;
        }

        public override void Watch()
        {
            var w = worker;
            if (w != null && w.Error != null) Error = w.Error;
        }

        public override bool BypassWhenOff { get { return false; } }
        public override void Process(float[] input, float[] output)
        {
            float target = Enabled ? Db(vol.Value) : 0, step = (target - g) / B;   // off: fades to silence
            for (int i = 0; i < B; i++)
            {
                g += step;
                output[2 * i] = input[2 * i] * g; output[2 * i + 1] = input[2 * i + 1] * g;
            }
            g = target;
            var w = worker;
            if (w != null) w.Ring.Write(output, B);
        }
    }

    // ================================================================== loudness
    class GainNode : Node
    {
        readonly Param gain, mute;
        float g = 1;
        public GainNode() { gain = F("Gain", -60, 24, 0, "dB", 1); mute = Toggle("Mute", false); }
        public override void Process(float[] input, float[] output)
        {
            float target = mute.On ? 0 : Db(gain.Value), step = (target - g) / B;
            for (int i = 0; i < B; i++)
            {
                g += step;
                output[2 * i] = input[2 * i] * g; output[2 * i + 1] = input[2 * i + 1] * g;
            }
            g = target;
        }
    }

    // Keeps the level steady: boosts quiet parts, turns down loud parts.
    class AgcNode : Node
    {
        readonly Param target, maxBoost, maxCut, speed;
        double ms = 1e-6, gainDb; float g = 1;
        public AgcNode()
        {
            target = F("Target level", -40, -6, -20, "dB");
            maxBoost = F("Max boost", 0, 30, 12, "dB");
            maxCut = F("Max cut", 0, 30, 15, "dB");
            speed = F("Response", 0.3f, 10, 2, "s", 1, true);
        }
        public override void Reset() { ms = 1e-6; gainDb = 0; g = 1; }
        public override void Process(float[] input, float[] output)
        {
            double sum = 0;
            for (int i = 0; i < B; i++) { double m = (input[2 * i] + input[2 * i + 1]) * 0.5; sum += m * m; }
            double a = Math.Exp(-(double)B / (0.4 * SR));
            ms = ms * a + (sum / B) * (1 - a);
            double lvl = 10 * Math.Log10(ms + 1e-12);
            if (lvl > -55)  // don't pump up silence/background hiss
            {
                double want = Math.Max(-maxCut.Value, Math.Min(maxBoost.Value, target.Value - lvl));
                double k = 1 - Math.Exp(-(double)B / (speed.Value * SR));
                if (want < gainDb) k = Math.Min(1, k * 4);   // turn down faster than up
                gainDb += (want - gainDb) * k;
            }
            float tg = Db((float)gainDb), step = (tg - g) / B;
            for (int i = 0; i < B; i++)
            {
                g += step;
                output[2 * i] = input[2 * i] * g; output[2 * i + 1] = input[2 * i + 1] * g;
            }
            g = tg;
            Info = "Applying " + (gainDb >= 0 ? "+" : "") + gainDb.ToString("F1") + " dB";
        }
    }

    class CompressorNode : Node
    {
        readonly Param thr, ratio, atk, rel, makeup;
        float env; // gain reduction in dB
        public CompressorNode()
        {
            thr = F("Threshold", -60, 0, -22, "dB", 1);
            ratio = F("Ratio", 1, 20, 4, ":1", 1, true);
            atk = F("Attack", 0.1f, 100, 5, "ms", 1, true);
            rel = F("Release", 10, 1000, 150, "ms", 0, true);
            makeup = F("Makeup", 0, 24, 6, "dB", 1);
        }
        public override void Reset() { env = 0; }
        public override void Process(float[] input, float[] output)
        {
            float t = thr.Value, slope = 1 - 1 / ratio.Value, ca = Coef(atk.Value), cr = Coef(rel.Value), mk = makeup.Value;
            float maxGr = 0;
            for (int i = 0; i < B; i++)
            {
                float l = input[2 * i], r = input[2 * i + 1];
                float x = Math.Max(Math.Abs(l), Math.Abs(r));
                float xdb = 20 * (float)Math.Log10(x + 1e-9f);
                float gr = xdb > t ? (xdb - t) * slope : 0;
                env += (gr - env) * (gr > env ? ca : cr);
                if (env > maxGr) maxGr = env;
                float g = Db(mk - env);
                output[2 * i] = l * g; output[2 * i + 1] = r * g;
            }
            Info = "Reducing " + maxGr.ToString("F1") + " dB";
        }
    }

    class LimiterNode : Node
    {
        readonly Param ceiling, rel;
        float g = 1;
        public LimiterNode() { ceiling = F("Ceiling", -24, 0, -1, "dB", 1); rel = F("Release", 10, 1000, 80, "ms", 0, true); }
        public override void Reset() { g = 1; }
        public override void Process(float[] input, float[] output)
        {
            float c = Db(ceiling.Value), cr = Coef(rel.Value);
            for (int i = 0; i < B; i++)
            {
                float l = input[2 * i], r = input[2 * i + 1];
                float pk = Math.Max(Math.Abs(l), Math.Abs(r));
                float need = pk > c ? c / pk : 1;
                if (need < g) g = need; else g += (1 - g) * cr;
                l *= g; r *= g;
                output[2 * i] = Math.Max(-c, Math.Min(c, l)); output[2 * i + 1] = Math.Max(-c, Math.Min(c, r));
            }
        }
    }

    // ================================================================== clean up
    class GateNode : Node
    {
        readonly Param thr, floor, atk, rel;
        float env, g; int hold;
        public GateNode()
        {
            thr = F("Threshold", -80, 0, -45, "dB");
            floor = F("Closed level", -80, 0, -60, "dB");
            atk = F("Attack", 0.1f, 50, 2, "ms", 1, true);
            rel = F("Release", 5, 1000, 150, "ms", 0, true);
        }
        public override void Reset() { env = 0; g = 0; hold = 0; }
        public override void Process(float[] input, float[] output)
        {
            float t = Db(thr.Value), fl = Db(floor.Value), ca = Coef(atk.Value), cr = Coef(rel.Value), ce = Coef(10);
            int holdLen = SR * 40 / 1000;
            for (int i = 0; i < B; i++)
            {
                float l = input[2 * i], r = input[2 * i + 1];
                float x = Math.Max(Math.Abs(l), Math.Abs(r));
                env = x > env ? x : env + (x - env) * ce;
                if (env > t) hold = holdLen; else if (hold > 0) hold--;
                float target = hold > 0 ? 1 : fl;
                g += (target - g) * (target > g ? ca : cr);
                output[2 * i] = l * g; output[2 * i + 1] = r * g;
            }
            Info = hold > 0 ? "Open" : "Closed";
        }
    }

    // Spectral noise suppression: learns the steady background noise (fans, hiss, hum) and removes it.
    class DenoiseNode : Node
    {
        readonly Param strength, maxRed;
        readonly Denoiser[] ch = { new Denoiser(), new Denoiser() };
        public DenoiseNode()
        {
            strength = F("Strength", 0, 100, 70, "%");
            maxRed = F("Max reduction", 0, 60, 30, "dB");
        }
        public override void Reset() { ch[0] = new Denoiser(); ch[1] = new Denoiser(); }
        public override void Process(float[] input, float[] output)
        {
            double s = strength.Value / 100.0 * 2.5, fl = Db(-maxRed.Value);
            for (int i = 0; i < B; i++)
            {
                output[2 * i] = ch[0].Process(input[2 * i], s, fl);
                output[2 * i + 1] = ch[1].Process(input[2 * i + 1], s, fl);
            }
        }
    }

    class Denoiser
    {
        const int N = 512, H = 256, BINS = N / 2 + 1;
        static readonly double[] win = MakeWindow();
        readonly double[] inBuf = new double[N], outAcc = new double[N], outFifo = new double[H];
        readonly double[] re = new double[N], im = new double[N];
        readonly double[] power = new double[BINS], noise = new double[BINS], gain = new double[BINS], gs = new double[BINS];
        int pos; bool init;

        static double[] MakeWindow()
        {
            var w = new double[N];
            for (int i = 0; i < N; i++) w[i] = Math.Sqrt(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / N)); // sqrt-Hann, periodic
            return w;
        }

        public float Process(float x, double strength, double floor)
        {
            float y = (float)outFifo[pos];
            inBuf[N - H + pos] = x;
            if (++pos == H)
            {
                pos = 0;
                Frame(strength, floor);
                Array.Copy(inBuf, H, inBuf, 0, N - H);
            }
            return y;
        }

        void Frame(double strength, double floor)
        {
            for (int i = 0; i < N; i++) { re[i] = inBuf[i] * win[i]; im[i] = 0; }
            Fft.Run(re, im, false);
            for (int k = 0; k < BINS; k++)
            {
                double p = re[k] * re[k] + im[k] * im[k];
                if (!init) { power[k] = p; noise[k] = p; gain[k] = 1; }
                else
                {
                    power[k] = 0.6 * power[k] + 0.4 * p;
                    // minimum tracking: falls quickly to quiet levels, creeps up slowly
                    if (power[k] < noise[k]) noise[k] = 0.85 * noise[k] + 0.15 * power[k];
                    else noise[k] = Math.Min(noise[k] * 1.004, power[k]);
                }
                // minimum tracking sits below the true noise average, so scale it back up (bias compensation)
                double g = 1 - strength * 2.5 * noise[k] / (power[k] + 1e-20);
                if (g < floor) g = floor;
                gain[k] = g > gain[k] ? g : 0.65 * gain[k] + 0.35 * g;   // open fast, close smoothly
            }
            init = true;
            for (int k = 0; k < BINS; k++)
                gs[k] = (gain[Math.Max(0, k - 1)] + 2 * gain[k] + gain[Math.Min(BINS - 1, k + 1)]) * 0.25;
            for (int k = 0; k < BINS; k++)
            {
                re[k] *= gs[k]; im[k] *= gs[k];
                if (k > 0 && k < N / 2) { re[N - k] *= gs[k]; im[N - k] *= gs[k]; }
            }
            Fft.Run(re, im, true);
            for (int i = 0; i < N; i++) outAcc[i] += re[i] / N * win[i];
            Array.Copy(outAcc, 0, outFifo, 0, H);
            Array.Copy(outAcc, H, outAcc, 0, N - H);
            Array.Clear(outAcc, N - H, H);
        }
    }

    // Keyboard / mouse click removal. A click makes many frequency bands jump up for a few ms and fall straight back;
    // the voice stays up on at least one side. Each band is compared with its quietest level 5–21 ms before and after
    // (counting neighbouring bands, so a voice gliding in pitch still counts as there); when many bands at once are
    // far above both sides, the excess is removed. Tested on speech with fast typing: about 22 dB less typing in the
    // pauses, the voice left practically untouched.
    class DeclickNode : Node
    {
        readonly Param strength, sens, maxRed;
        Declicker dc = new Declicker();
        public DeclickNode()
        {
            strength = F("Strength", 0, 100, 100, "%");
            sens = F("Sensitivity", 0, 100, 50, "%");
            maxRed = F("Max reduction", 0, 60, 30, "dB");
        }
        public override void Reset() { dc = new Declicker(); }
        public override void Process(float[] input, float[] output)
        {
            dc.Strength = strength.Value / 100.0;
            dc.Beta = Math.Pow(10, (18 - 0.12 * sens.Value) / 20);   // a band must be 18 dB (sens 0) .. 6 dB (sens 100) above its surroundings
            dc.Floor = Db(-maxRed.Value);
            for (int i = 0; i < B; i++) dc.Process(input, output, 2 * i);
            Info = "Clicks removed: " + dc.Removed;
        }
    }

    class Declicker
    {
        // 256-point frames, 50% overlap (sqrt-Hann in and out). Each frame is compared with the level ~30 ms
        // before and ~30 ms after it. Speech is still (or already) loud on one side; a click is gone on both.
        const int N = 256, H = 128, BINS = N / 2 + 1, K = 12, M = 2 * K + 1;
        static readonly double[] win = MakeWindow();
        public double Strength = 0.9, Beta = 4, Floor = 0.03;
        readonly double[] sortBuf = new double[M];
        public List<int> HitLog;   // testing: the frame number of each click found
        public int Removed;
        readonly double[][] inBuf = { new double[N], new double[N] }, outAcc = { new double[N], new double[N] }, outFifo = { new double[H], new double[H] };
        readonly double[][][] sRe = new double[2][][], sIm = new double[2][][];   // [channel][frame slot][bin]
        readonly double[][] mag = new double[M][];
        readonly double[] refm = new double[BINS], gain = new double[BINS];
        int pos, frames; bool inClick;

        static double[] MakeWindow()
        {
            var w = new double[N];
            for (int i = 0; i < N; i++) w[i] = Math.Sqrt(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / N));
            return w;
        }

        public Declicker()
        {
            for (int c = 0; c < 2; c++)
            {
                sRe[c] = new double[M][]; sIm[c] = new double[M][];
                for (int m = 0; m < M; m++) { sRe[c][m] = new double[N]; sIm[c][m] = new double[N]; }
            }
            for (int m = 0; m < M; m++) mag[m] = new double[BINS];
        }

        public void Process(float[] input, float[] output, int at)
        {
            output[at] = (float)outFifo[0][pos]; output[at + 1] = (float)outFifo[1][pos];
            inBuf[0][N - H + pos] = input[at]; inBuf[1][N - H + pos] = input[at + 1];
            if (++pos == H)
            {
                pos = 0;
                Frame();
                Array.Copy(inBuf[0], H, inBuf[0], 0, N - H);
                Array.Copy(inBuf[1], H, inBuf[1], 0, N - H);
            }
        }

        // a band's level counting its neighbours (±2 bands, about ±375 Hz), so a voice gliding in pitch still counts as there
        static double Near(double[] f, int k)
        {
            double m = 0;
            for (int j = Math.Max(0, k - 2); j <= Math.Min(BINS - 1, k + 2); j++) if (f[j] > m) m = f[j];
            return m;
        }

        double Level(int k, int from)   // median of bin k over 3 frames starting at slot offset 'from' (oldest = 0)
        {
            int oldest = frames % M;
            double a = mag[(oldest + from) % M][k], b = mag[(oldest + from + 1) % M][k], c = mag[(oldest + from + 2) % M][k];
            return Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));
        }
        void Frame()
        {
            int slot = frames % M;
            for (int c = 0; c < 2; c++)
            {
                double[] re = sRe[c][slot], im = sIm[c][slot], x = inBuf[c];
                for (int i = 0; i < N; i++) { re[i] = x[i] * win[i]; im[i] = 0; }
                Fft.Run(re, im, false);
            }
            double[] mg = mag[slot];
            for (int k = 0; k < BINS; k++)
            {
                double l = sRe[0][slot][k] * sRe[0][slot][k] + sIm[0][slot][k] * sIm[0][slot][k];
                double r = sRe[1][slot][k] * sRe[1][slot][k] + sIm[1][slot][k] * sIm[1][slot][k];
                mg[k] = Math.Sqrt((l + r) * 0.5);
            }
            frames++;

            // after the increment, slot 'frames % M' is the oldest; the center is K frames newer
            int center = (frames + K) % M;
            for (int k = 0; k < BINS; k++) gain[k] = 1;

            if (frames >= M)
            {
                double[] cm = mag[center];
                int oldest = frames % M;
                int lo = 1000 * N / Audio.RATE, hi = 12000 * N / Audio.RATE, cut = 0;
                // Each frequency band on its own: its quietest level 5–21 ms before, and 5–21 ms after. A click makes
                // a band jump up for a few ms and fall back, so it's quiet on BOTH sides; speech stays up on at least
                // one side (a vowel is held, a "t" runs into its vowel). Only the part above the margin (Beta) is
                // removed: a click 20 dB up loses most of it, a slightly bursty consonant only a little.
                for (int k = 0; k < BINS; k++)
                {
                    double before = double.MaxValue, after = double.MaxValue;
                    for (int d = 2; d <= 8; d++)
                    {
                        before = Math.Min(before, Near(mag[(oldest + K - d) % M], k));
                        after = Math.Min(after, Near(mag[(oldest + K + d) % M], k));
                    }
                    double level = Math.Max(Math.Max(before, after), 1e-6);
                    double allowed = Beta * level;
                    if (cm[k] <= allowed) continue;
                    double g = 1 - Strength * (1 - allowed / cm[k]);
                    gain[k] = g < Floor ? Floor : g;
                    if (k >= lo && k <= hi && gain[k] < 0.5) cut++;
                }
                bool click = cut > (hi - lo + 1) / 6;   // a sixth of the 1–12 kHz bands cut by over 6 dB: a click
                // clicks hit many bands at once; a few bands on their own are the voice moving: leave those alone
                if (cut < (hi - lo + 1) / 10) for (int k = 0; k < BINS; k++) gain[k] = 1;
                if (click && !inClick) { Removed++; if (HitLog != null) HitLog.Add(frames); }
                inClick = click;
            }
            for (int c = 0; c < 2; c++)
            {
                double[] re = (double[])sRe[c][center].Clone(), im = (double[])sIm[c][center].Clone();
                for (int k = 0; k < BINS; k++)
                {
                    re[k] *= gain[k]; im[k] *= gain[k];
                    if (k > 0 && k < N / 2) { re[N - k] *= gain[k]; im[N - k] *= gain[k]; }
                }
                Fft.Run(re, im, true);
                double[] acc = outAcc[c];
                for (int i = 0; i < N; i++) acc[i] += re[i] / N * win[i];   // sqrt-Hann² at 50% overlap sums to 1
                Array.Copy(acc, 0, outFifo[c], 0, H);
                Array.Copy(acc, H, acc, 0, N - H);
                Array.Clear(acc, N - H, H);
            }
        }
    }

    static class Fft
    {
        public static void Run(double[] re, double[] im, bool inverse)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) { double t = re[i]; re[i] = re[j]; re[j] = t; t = im[i]; im[i] = im[j]; im[j] = t; }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = 2 * Math.PI / len * (inverse ? 1 : -1);
                double wr = Math.Cos(ang), wi = Math.Sin(ang);
                for (int i = 0; i < n; i += len)
                {
                    double cr = 1, ci = 0;
                    for (int j = 0; j < len / 2; j++)
                    {
                        int a = i + j, b = i + j + len / 2;
                        double xr = re[b] * cr - im[b] * ci, xi = re[b] * ci + im[b] * cr;
                        re[b] = re[a] - xr; im[b] = im[a] - xi;
                        re[a] += xr; im[a] += xi;
                        double nr = cr * wr - ci * wi; ci = cr * wi + ci * wr; cr = nr;
                    }
                }
            }
        }
    }

    // ================================================================== filters / tone
    class Biquad
    {
        double b0, b1, b2, a1, a2;
        readonly double[] z1 = new double[2], z2 = new double[2];

        public void Reset() { z1[0] = z1[1] = z2[0] = z2[1] = 0; }

        public void Set(string type, double f, double q, double gainDb)
        {
            f = Math.Max(10, Math.Min(f, Audio.RATE * 0.49));
            double w = 2 * Math.PI * f / Audio.RATE, cs = Math.Cos(w), sn = Math.Sin(w);
            double alpha = sn / (2 * q), A = Math.Pow(10, gainDb / 40), sa = 2 * Math.Sqrt(A) * (sn / 2 * Math.Sqrt(2));
            double a0, nb0, nb1, nb2, na1, na2;
            switch (type)
            {
                case "lp": nb0 = (1 - cs) / 2; nb1 = 1 - cs; nb2 = nb0; a0 = 1 + alpha; na1 = -2 * cs; na2 = 1 - alpha; break;
                case "hp": nb0 = (1 + cs) / 2; nb1 = -(1 + cs); nb2 = nb0; a0 = 1 + alpha; na1 = -2 * cs; na2 = 1 - alpha; break;
                case "bp": nb0 = alpha; nb1 = 0; nb2 = -alpha; a0 = 1 + alpha; na1 = -2 * cs; na2 = 1 - alpha; break;
                case "notch": nb0 = 1; nb1 = -2 * cs; nb2 = 1; a0 = 1 + alpha; na1 = -2 * cs; na2 = 1 - alpha; break;
                case "peak":
                    nb0 = 1 + alpha * A; nb1 = -2 * cs; nb2 = 1 - alpha * A; a0 = 1 + alpha / A; na1 = -2 * cs; na2 = 1 - alpha / A; break;
                case "lowshelf":
                    nb0 = A * ((A + 1) - (A - 1) * cs + sa); nb1 = 2 * A * ((A - 1) - (A + 1) * cs); nb2 = A * ((A + 1) - (A - 1) * cs - sa);
                    a0 = (A + 1) + (A - 1) * cs + sa; na1 = -2 * ((A - 1) + (A + 1) * cs); na2 = (A + 1) + (A - 1) * cs - sa; break;
                default: // highshelf
                    nb0 = A * ((A + 1) + (A - 1) * cs + sa); nb1 = -2 * A * ((A - 1) + (A + 1) * cs); nb2 = A * ((A + 1) + (A - 1) * cs - sa);
                    a0 = (A + 1) - (A - 1) * cs + sa; na1 = 2 * ((A - 1) - (A + 1) * cs); na2 = (A + 1) - (A - 1) * cs - sa; break;
            }
            b0 = nb0 / a0; b1 = nb1 / a0; b2 = nb2 / a0; a1 = na1 / a0; a2 = na2 / a0;
        }

        public float Run(int c, float x)
        {
            double y = b0 * x + z1[c];
            z1[c] = b1 * x - a1 * y + z2[c];
            z2[c] = b2 * x - a2 * y;
            return (float)y;
        }
    }

    // Removes the electrical-grid hum (50/60 Hz and its harmonics). The tiny drift of that hum over time
    // is unique per power grid and moment ("ENF"), so it can reveal which grid a recording was made on
    // and when. The node measures the actual hum frequency every half second and keeps narrow notches on it.
    class HumNode : Node
    {
        const int HN = 4096;                   // ~4 s of 1 kHz history for frequency measurement
        static readonly double[] hann = Enumerable.Range(0, HN).Select(i => 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / HN)).ToArray();
        class Tone { public double Base, Est; public bool Found; public Biquad[] N; public double[] Set; }

        readonly Param grid, harmonics;
        Tone[] tones = new Tone[0];
        string builtFor = "";
        readonly double[] hist = new double[HN], lin = new double[HN];
        int hpos, hfill, decN, sinceScan; double decAcc;

        public HumNode()
        {
            grid = Choice("Grid", () => new List<Option> {
                new Option("both", "50 + 60 Hz (safest)"),
                new Option("50", "50 Hz (Europe, Asia, Africa, Oceania)"),
                new Option("60", "60 Hz (Americas, parts of Asia)") }, "both", "50 + 60 Hz (safest)");
            harmonics = F("Harmonics", 1, 20, 12, "");
        }

        public override void Reset() { builtFor = ""; hfill = 0; hpos = 0; decN = 0; decAcc = 0; }

        void Build()
        {
            int h = (int)Math.Round(harmonics.Value);
            string key = grid.Key + "/" + h;
            if (key == builtFor) return;
            var bases = grid.Key == "50" ? new[] { 50.0 } : grid.Key == "60" ? new[] { 60.0 } : new[] { 50.0, 60.0 };
            tones = bases.Select(b =>
            {
                var t = new Tone { Base = b, Est = b, N = new Biquad[h * 2], Set = new double[1] };
                for (int i = 0; i < t.N.Length; i++) t.N[i] = new Biquad();
                Tune(t);
                return t;
            }).ToArray();
            builtFor = key;
        }

        static void Tune(Tone t)
        {
            for (int k = 1; k <= t.N.Length / 2; k++)
            {
                double f = t.Est * k, bw = 2.0 + 0.25 * k;   // Hz; wider on higher harmonics, which drift k times as far
                t.N[2 * k - 2].Set("notch", f, f / bw, 0);
                t.N[2 * k - 1].Set("notch", f, f / bw, 0);
            }
            t.Set[0] = t.Est;
        }

        double Score(double f)   // windowed power at f and its first harmonics in the 1 kHz history
        {
            double s = 0;
            for (int k = 1; k <= 4; k++)
            {
                double w = 2 * Math.PI * f * k / 1000.0, c = 2 * Math.Cos(w), s1 = 0, s2 = 0;
                for (int i = 0; i < HN; i++) { double s0 = lin[i] + c * s1 - s2; s2 = s1; s1 = s0; }
                s += s1 * s1 + s2 * s2 - c * s1 * s2;
            }
            return s;
        }

        void Measure()
        {
            for (int i = 0; i < HN; i++) lin[i] = hist[(hpos + i) % HN] * hann[i];
            foreach (var t in tones)
            {
                double best = -1, bf = t.Base, prev = 0, next = 0; double step = 0.02;
                double[] sc = new double[41];
                for (int j = 0; j < 41; j++) sc[j] = Score(t.Base - 0.4 + j * step);
                int bj = 0; for (int j = 1; j < 41; j++) if (sc[j] > sc[bj]) bj = j;
                best = sc[bj]; bf = t.Base - 0.4 + bj * step;
                if (bj > 0 && bj < 40)
                {
                    prev = sc[bj - 1]; next = sc[bj + 1];
                    double den = prev - 2 * best + next;
                    if (den < 0) bf += 0.5 * (prev - next) / den * step;
                }
                double off = Score(t.Base + 2.5) + Score(t.Base - 2.5);
                t.Found = best > 20 * (off * 0.5 + 1e-12);
                if (t.Found && Math.Abs(bf - t.Est) > 0.005) { t.Est = bf; Tune(t); }
            }
            var found = tones.Where(x => x.Found).ToList();
            Info = found.Count == 0 ? "No hum found (notches stay on)" : "Hum at " + string.Join(" + ", found.Select(x => x.Est.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) + " Hz")) + ", removing";
        }

        public override void Process(float[] input, float[] output)
        {
            Build();
            var ts = tones;
            for (int i = 0; i < B; i++)
            {
                float l = input[2 * i], r = input[2 * i + 1];
                decAcc += (l + r) * 0.5;
                if (++decN == 48) { hist[hpos] = decAcc / 48; hpos = (hpos + 1) % HN; if (hfill < HN) hfill++; decN = 0; decAcc = 0; sinceScan++; }
                foreach (var t in ts)
                    for (int j = 0; j < t.N.Length; j++) { l = t.N[j].Run(0, l); r = t.N[j].Run(1, r); }
                output[2 * i] = l; output[2 * i + 1] = r;
            }
            if (hfill == HN && sinceScan >= 500) { sinceScan = 0; Measure(); }
            else if (hfill < HN) Info = "Measuring hum…";
        }
    }

    // Fake Doppler curves. Adds made-up aircraft flyovers: engine/propeller tones (a harmonic series) whose
    // pitch glides the way a real pass does, with loudness and left/right position following the made-up
    // flight path. A real plane's Doppler curve then sits among several fake ones that match no real flight.
    class DecoyNode : Node
    {
        public override string SourceMeta { get { return "Fake planes"; } }

        const double C = 343;                       // speed of sound, m/s
        const int MaxPlanes = 100, Harm = 14;
        readonly Param count, levelMin, levelMax, rumbleMin, rumbleMax, distMin, distMax, speedMin, speedMax, pitchMin, pitchMax, durMin, durMax, gapMin, gapMax;
        readonly Random rnd = new Random();
        readonly Plane[] planes = new Plane[MaxPlanes];

        class Plane
        {
            public double Wait;                     // seconds until this plane starts
            public double T, Dur;                   // time since start, total time of the pass
            public double F0, V, D, TPass;          // blade-pass pitch, speed, closest distance, time of closest approach
            public double Noise, Lp;                // a little engine rumble
            public double Gain;                     // its loudness at its closest, picked from the range
            public double Rumble;                   // how much engine rumble it has (0–1), picked from the range
            public double[] Amp = new double[Harm + 1], Re = new double[Harm + 1], Im = new double[Harm + 1];
            public bool Live;
        }

        public DecoyNode()
        {
            HasInput = false;   // a source: wire its output in next to whatever it should be mixed with
            count = F("Planes at once", 1, MaxPlanes, 3, "", 0);
            // peak level of one plane at its closest, each plane picked from this range
            levelMin = F("Loudness min", -70, -20, -55, "dB", 0);
            levelMax = F("Loudness max", -70, -20, -45, "dB", 0);
            rumbleMin = F("Engine rumble min", 0, 100, 15, "%");
            rumbleMax = F("Engine rumble max", 0, 100, 35, "%");
            // ranges each new plane is picked from (min above max is fine: they are swapped)
            distMin = F("Distance min", 0.2f, 20, 1, "km", 1);
            distMax = F("Distance max", 0.2f, 20, 6, "km", 1);
            speedMin = F("Speed min", 50, 1000, 216, "km/h");
            speedMax = F("Speed max", 50, 1000, 900, "km/h");
            pitchMin = F("Engine pitch min", 20, 1000, 60, "Hz", 0, true);
            pitchMax = F("Engine pitch max", 20, 1000, 400, "Hz", 0, true);
            durMin = F("Pass length min", 10, 300, 40, "s");
            durMax = F("Pass length max", 10, 300, 90, "s");
            gapMin = F("Gap between planes min", 0, 120, 0, "s");
            gapMax = F("Gap between planes max", 0, 120, 8, "s");
            for (int i = 0; i < MaxPlanes; i++) { planes[i] = new Plane(); planes[i].Wait = rnd.NextDouble() * 6; }
        }

        bool oldLayout;
        public override bool LoadOld(string name, string value)
        {
            if (name == "Loudness") { levelMin.Load(value); levelMax.Load(value); }
            else if (name == "Engine rumble") { rumbleMin.Load(value); rumbleMax.Load(value); }
            else return false;
            oldLayout = true;
            return true;
        }
        // a wire into a setting pin, saved when Loudness and Engine rumble were single settings (pins 1 and 2):
        // Loudness → its min, Engine rumble → its min, everything after them two places further down
        public override int MapOldPort(int port)
        {
            if (!oldLayout || port < SetPort + 2) return port;
            return port == SetPort + 2 ? SetPort + 3 : port + 2;
        }

        // a random value between two settings, whichever way round they are
        double Between(Param a, Param b) { double lo = Math.Min(a.Value, b.Value), hi = Math.Max(a.Value, b.Value); return lo + rnd.NextDouble() * (hi - lo); }
        double BetweenLog(Param a, Param b) { double lo = Math.Min(a.Value, b.Value), hi = Math.Max(a.Value, b.Value); return lo * Math.Pow(hi / lo, rnd.NextDouble()); }

        void Launch(Plane p)
        {
            // blade-pass pitch (propellers ~60–150 Hz, jets/turbines higher), speed, distance and length of the pass,
            // each picked from its range; pitch evenly in octaves, so low and high engines are equally likely
            p.F0 = BetweenLog(pitchMin, pitchMax);
            p.V = Between(speedMin, speedMax) / 3.6;
            p.D = Between(distMin, distMax) * 1000;
            p.Dur = Between(durMin, durMax);
            p.TPass = p.Dur * (0.3 + rnd.NextDouble() * 0.4);
            p.T = 0; p.Noise = 0.5 + rnd.NextDouble(); p.Lp = 0;
            for (int k = 1; k <= Harm; k++)
            {
                p.Amp[k] = (0.4 + rnd.NextDouble()) / Math.Pow(k, 0.6 + rnd.NextDouble() * 0.5);
                double ph = rnd.NextDouble() * 2 * Math.PI; p.Re[k] = Math.Cos(ph); p.Im[k] = Math.Sin(ph);
            }
            p.Gain = Db((float)Between(levelMin, levelMax));
            p.Rumble = Between(rumbleMin, rumbleMax) / 100.0;
            p.Live = true;
        }

        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            int want = (int)Math.Round(count.Value), live = 0;
            double dt = B / (double)SR;
            for (int pi = 0; pi < MaxPlanes; pi++)
            {
                var p = planes[pi];
                if (!p.Live)
                {
                    if (pi >= want) continue;
                    p.Wait -= dt;
                    if (p.Wait <= 0) Launch(p); else continue;
                }
                live++;
                // flight geometry at the middle of this block
                double t = p.T + dt / 2, x = p.V * (t - p.TPass), dist = Math.Sqrt(p.D * p.D + x * x);
                double cos = -x / dist;                                   // > 0 while approaching
                double f = p.F0 / (1 - p.V * cos / C);                      // Doppler-shifted blade-pass pitch
                double a = p.Gain * (p.D / dist) * 3.3;                     // louder when close (3.3: makes "Loudness" ≈ the peak level heard)
                double pan = 0.5 + 0.45 * (x / dist);                       // drifts from one side to the other
                double fade = Math.Min(1, Math.Min(p.T / 2, (p.Dur - p.T) / 2));
                a *= Math.Max(0, fade);
                double gl = a * Math.Sqrt(1 - pan), gr = a * Math.Sqrt(pan);
                for (int k = 1; k <= Harm; k++)
                {
                    double fk = f * k;
                    if (fk > SR * 0.45) break;
                    // air absorbs high frequencies over distance (~5 dB/km at 1 kHz, more above)
                    double absorb = Math.Pow(10, -(dist / 1000) * 5 * Math.Pow(fk / 1000, 1.5) / 20);
                    double w = 2 * Math.PI * fk / SR, amp = p.Amp[k] * 0.12 * absorb;
                    if (amp * a < 1e-6)
                    {   // too quiet to hear (far away, or faded out): just move the phase on
                        double adv = w * B, ar = Math.Cos(adv), ai = Math.Sin(adv), r0 = p.Re[k];
                        p.Re[k] = r0 * ar - p.Im[k] * ai; p.Im[k] = r0 * ai + p.Im[k] * ar;
                        continue;
                    }
                    double cw = Math.Cos(w), sw = Math.Sin(w);
                    double re = p.Re[k], im = p.Im[k];
                    for (int i = 0; i < B; i++)
                    {
                        double nr = re * cw - im * sw; im = re * sw + im * cw; re = nr;
                        output[2 * i] += (float)(im * amp * gl); output[2 * i + 1] += (float)(im * amp * gr);
                    }
                    double norm = 1 / Math.Sqrt(re * re + im * im); p.Re[k] = re * norm; p.Im[k] = im * norm;
                }
                if (p.Rumble > 0)
                {
                    double nlp = p.Lp, na = a * p.Rumble * p.Noise * 0.15;
                    for (int i = 0; i < B; i++)
                    {
                        nlp += ((rnd.NextDouble() * 2 - 1) - nlp) * 0.08;
                        output[2 * i] += (float)(nlp * na * Math.Sqrt(1 - pan)); output[2 * i + 1] += (float)(nlp * na * Math.Sqrt(pan));
                    }
                    p.Lp = nlp;
                }
                p.T += dt;
                if (p.T >= p.Dur) { p.Live = false; p.Wait = Between(gapMin, gapMax); }
            }
            Info = live == 0 ? "Next fake plane soon…" : live + " fake plane" + (live == 1 ? "" : "s") + " flying";
        }
    }
    class FilterNode : Node
    {
        readonly Param type, cutoff, q;
        readonly Biquad bq = new Biquad();
        string lastKey = ""; float lastF, lastQ;
        public FilterNode()
        {
            type = Choice("Type", () => new List<Option> { new Option("hp", "High-pass (cut rumble)"), new Option("lp", "Low-pass (cut hiss)"), new Option("bp", "Band-pass (radio)") },
                "hp", "High-pass (cut rumble)");
            cutoff = F("Cutoff", 20, 20000, 90, "Hz", 0, true);
            q = F("Resonance", 0.3f, 10, 0.707f, "Q", 2, true);
        }
        public override void Reset() { bq.Reset(); }
        public override void Process(float[] input, float[] output)
        {
            if (type.Key != lastKey || cutoff.Value != lastF || q.Value != lastQ)
            { lastKey = type.Key; lastF = cutoff.Value; lastQ = q.Value; bq.Set(lastKey, lastF, lastQ, 0); }
            for (int i = 0; i < B; i++) { output[2 * i] = bq.Run(0, input[2 * i]); output[2 * i + 1] = bq.Run(1, input[2 * i + 1]); }
        }
    }

    class EqNode : Node
    {
        readonly Param lg, lf, mg, mf, hg, hf;
        readonly Biquad lo = new Biquad(), mid = new Biquad(), hi = new Biquad();
        float[] last = new float[6];
        public EqNode()
        {
            lg = F("Bass", -18, 18, 0, "dB", 1); lf = F("Bass freq", 30, 500, 120, "Hz", 0, true);
            mg = F("Mid", -18, 18, 0, "dB", 1); mf = F("Mid freq", 200, 8000, 1000, "Hz", 0, true);
            hg = F("Treble", -18, 18, 0, "dB", 1); hf = F("Treble freq", 1000, 16000, 6000, "Hz", 0, true);
            last[0] = float.NaN;
        }
        public override void Reset() { lo.Reset(); mid.Reset(); hi.Reset(); last[0] = float.NaN; }
        public override void Process(float[] input, float[] output)
        {
            var now = new[] { lg.Value, lf.Value, mg.Value, mf.Value, hg.Value, hf.Value };
            if (!now.SequenceEqual(last))
            {
                last = now;
                lo.Set("lowshelf", lf.Value, 0.707, lg.Value);
                mid.Set("peak", mf.Value, 0.8, mg.Value);
                hi.Set("highshelf", hf.Value, 0.707, hg.Value);
            }
            for (int i = 0; i < B; i++)
                for (int c = 0; c < 2; c++)
                    output[2 * i + c] = hi.Run(c, mid.Run(c, lo.Run(c, input[2 * i + c])));
        }
    }

    // Voice anonymizer: changes pitch and formants separately, so the voice sounds like a different person
    // rather than the same person sped up or slowed down. Pitch is shifted first (which also drags the formants
    // along); then the spectral envelope ("mouth shape", found by cepstral smoothing) is stretched so the
    // formants end up exactly where "Formant" asks, while the harmonics of the voice stay put.
    class AnonymizerNode : Node
    {
        const int N = 1024, H = 256, BINS = N / 2 + 1, LIFTER = 50;
        static readonly double[] win = Enumerable.Range(0, N).Select(i => Math.Sqrt(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / N))).ToArray();
        readonly Param pitch, formant, mix;
        readonly PitchNode pitcher = new PitchNode();
        readonly float[] shifted = new float[Engine.BLOCK * 2];
        readonly double[][] inBuf = { new double[N], new double[N] }, outAcc = { new double[N], new double[N] }, outFifo = { new double[H], new double[H] };
        readonly double[][] dry = { new double[N], new double[N] };   // input delayed by N samples, for Mix
        readonly double[] re = new double[N], im = new double[N], cr = new double[N], ci = new double[N], env = new double[BINS], gain = new double[BINS];
        int pos;

        public AnonymizerNode()
        {
            pitch = F("Pitch", -12, 12, -3, "st", 1);
            formant = F("Formant", -30, 30, 12, "%", 0);
            mix = F("Mix", 0, 100, 100, "%");
        }

        public override void Reset()
        {
            pitcher.Reset(); pos = 0;
            for (int c = 0; c < 2; c++) { Array.Clear(inBuf[c], 0, N); Array.Clear(outAcc[c], 0, N); Array.Clear(outFifo[c], 0, H); Array.Clear(dry[c], 0, N); }
        }

        public override void Process(float[] input, float[] output)
        {
            pitcher.Params[0].Value = pitch.Value; pitcher.Params[1].Value = 100;
            pitcher.Process(input, shifted);
            double wet = mix.Value / 100.0;
            for (int i = 0; i < B; i++)
            {
                int h = pos % H;
                for (int c = 0; c < 2; c++)
                {
                    double d = dry[c][pos];
                    dry[c][pos] = input[2 * i + c];
                    output[2 * i + c] = (float)(outFifo[c][h] * wet + d * (1 - wet));
                    inBuf[c][N - H + h] = shifted[2 * i + c];
                }
                pos++;
                if (pos % H == 0)
                {
                    Frame();
                    for (int c = 0; c < 2; c++) Array.Copy(inBuf[c], H, inBuf[c], 0, N - H);
                }
                if (pos == N) pos = 0;
            }
            Info = "Pitch " + (pitch.Value >= 0 ? "+" : "") + pitch.Value.ToString("0.#") + " st, formants " + (formant.Value >= 0 ? "+" : "") + formant.Value.ToString("0") + " %";
        }

        void Frame()
        {
            // net envelope stretch: the pitch shift already moved the formants by `ratio`
            double ratio = Math.Pow(2, pitch.Value / 12.0), target = 1 + formant.Value / 100.0, beta = target / ratio;
            for (int c = 0; c < 2; c++)
            {
                for (int i = 0; i < N; i++) { re[i] = inBuf[c][i] * win[i]; im[i] = 0; }
                Fft.Run(re, im, false);
                if (Math.Abs(beta - 1) > 0.005)
                {
                    // smoothed log spectrum (spectral envelope) via the cepstrum
                    for (int k = 0; k < BINS; k++)
                    {
                        double lm = Math.Log(Math.Sqrt(re[k] * re[k] + im[k] * im[k]) + 1e-9);
                        cr[k] = lm; ci[k] = 0;
                        if (k > 0 && k < N / 2) { cr[N - k] = lm; ci[N - k] = 0; }
                    }
                    Fft.Run(cr, ci, true);
                    for (int q = 0; q < N; q++) { cr[q] /= N; ci[q] = 0; }
                    for (int q = LIFTER + 1; q < N - LIFTER; q++) cr[q] = 0;
                    Fft.Run(cr, ci, false);
                    for (int k = 0; k < BINS; k++) env[k] = cr[k];
                    // move the envelope: new envelope at bin k = old envelope at k / beta
                    for (int k = 0; k < BINS; k++)
                    {
                        double src = k / beta, e;
                        if (src >= BINS - 1) e = env[BINS - 1] - 3;          // beyond the top: fade out
                        else { int k0 = (int)src; double fr = src - k0; e = env[k0] * (1 - fr) + env[k0 + 1] * fr; }
                        double g = Math.Exp(e - env[k]);
                        gain[k] = g < 0.02 ? 0.02 : g > 40 ? 40 : g;
                    }
                    for (int k = 0; k < BINS; k++)
                    {
                        re[k] *= gain[k]; im[k] *= gain[k];
                        if (k > 0 && k < N / 2) { re[N - k] *= gain[k]; im[N - k] *= gain[k]; }
                    }
                }
                Fft.Run(re, im, true);
                var acc = outAcc[c];
                for (int i = 0; i < N; i++) acc[i] += re[i] / N * win[i] * 0.5;   // sqrt-Hann² at 75 % overlap sums to 2
                Array.Copy(acc, 0, outFifo[c], 0, H);
                Array.Copy(acc, H, acc, 0, N - H);
                Array.Clear(acc, N - H, H);
            }
        }
    }

    // Pitch shifter: two crossfaded read heads sliding through a short delay line.
    class PitchNode : Node
    {
        const int W = 2048, SIZE = 8192;
        readonly Param semis, mix;
        readonly float[][] buf = { new float[SIZE], new float[SIZE] };
        int wp; double d;
        public PitchNode() { semis = F("Pitch", -12, 12, 0, "st", 1); mix = F("Mix", 0, 100, 100, "%"); }
        public override void Reset() { Array.Clear(buf[0], 0, SIZE); Array.Clear(buf[1], 0, SIZE); d = 0; }

        float Tap(int c, double delay)
        {
            double p = wp - delay; if (p < 0) p += SIZE;
            int i0 = (int)p; double fr = p - i0;
            int i1 = (i0 + 1) & (SIZE - 1);
            return (float)(buf[c][i0 & (SIZE - 1)] * (1 - fr) + buf[c][i1] * fr);
        }

        public override void Process(float[] input, float[] output)
        {
            double ratio = Math.Pow(2, semis.Value / 12.0);
            float wet = mix.Value / 100f;
            for (int i = 0; i < B; i++)
            {
                buf[0][wp] = input[2 * i]; buf[1][wp] = input[2 * i + 1];
                d += 1 - ratio;
                while (d < 0) d += W; while (d >= W) d -= W;
                double d2 = d + W / 2; if (d2 >= W) d2 -= W;
                double s = Math.Sin(Math.PI * d / W); float w1 = (float)(s * s), w2 = 1 - w1;
                for (int c = 0; c < 2; c++)
                {
                    float y = Tap(c, d) * w1 + Tap(c, d2) * w2;
                    output[2 * i + c] = input[2 * i + c] * (1 - wet) + y * wet;
                }
                wp = (wp + 1) & (SIZE - 1);
            }
        }
    }

    class StereoNode : Node
    {
        readonly Param pan, width;
        public StereoNode() { pan = F("Pan", -100, 100, 0, "%"); width = F("Width", 0, 200, 100, "%"); }
        public override void Process(float[] input, float[] output)
        {
            float p = pan.Value / 100f, wd = width.Value / 100f;
            float gl = Math.Min(1, 1 - p), gr = Math.Min(1, 1 + p);
            for (int i = 0; i < B; i++)
            {
                float m = (input[2 * i] + input[2 * i + 1]) * 0.5f, s = (input[2 * i] - input[2 * i + 1]) * 0.5f * wd;
                output[2 * i] = (m + s) * gl; output[2 * i + 1] = (m - s) * gr;
            }
        }
    }

    // ================================================================== effects
    class EchoNode : Node
    {
        readonly Param time, fb, mix;
        readonly float[][] buf = { new float[Audio.RATE * 2], new float[Audio.RATE * 2] };
        int wp;
        public EchoNode() { time = F("Time", 10, 1500, 300, "ms", 0, true); fb = F("Feedback", 0, 95, 35, "%"); mix = F("Mix", 0, 100, 30, "%"); }
        public override void Reset() { Array.Clear(buf[0], 0, buf[0].Length); Array.Clear(buf[1], 0, buf[1].Length); }
        public override void Process(float[] input, float[] output)
        {
            int len = buf[0].Length, dl = (int)(time.Value * SR / 1000);
            float f = fb.Value / 100f, wet = mix.Value / 100f;
            for (int i = 0; i < B; i++)
            {
                int rp = wp - dl; if (rp < 0) rp += len;
                for (int c = 0; c < 2; c++)
                {
                    float x = input[2 * i + c], e = buf[c][rp];
                    buf[c][wp] = x + e * f;
                    output[2 * i + c] = x * (1 - wet) + e * wet;
                }
                wp = (wp + 1) % len;
            }
        }
    }

    // Freeverb-style reverb.
    class ReverbNode : Node
    {
        class Comb
        {
            readonly float[] b; int i; float store;
            public Comb(int n) { b = new float[n]; }
            public float Run(float x, float fb, float damp)
            {
                float o = b[i]; store = o * (1 - damp) + store * damp;
                b[i] = x + store * fb; if (++i == b.Length) i = 0; return o;
            }
        }
        class Allpass
        {
            readonly float[] b; int i;
            public Allpass(int n) { b = new float[n]; }
            public float Run(float x)
            {
                float bo = b[i]; b[i] = x + bo * 0.5f; if (++i == b.Length) i = 0; return bo - x;
            }
        }

        readonly Param room, damp, mix;
        Comb[][] combs; Allpass[][] aps;
        public ReverbNode()
        {
            room = F("Room size", 0, 100, 60, "%"); damp = F("Damping", 0, 100, 50, "%"); mix = F("Mix", 0, 100, 25, "%");
            Reset();
        }
        public override void Reset()
        {
            int[] ct = { 1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617 }, at = { 556, 441, 341, 225 };
            double sc = Audio.RATE / 44100.0;
            combs = new Comb[2][]; aps = new Allpass[2][];
            for (int c = 0; c < 2; c++)
            {
                int spread = c * 23;
                combs[c] = ct.Select(t => new Comb((int)((t + spread) * sc))).ToArray();
                aps[c] = at.Select(t => new Allpass((int)((t + spread) * sc))).ToArray();
            }
        }
        public override void Process(float[] input, float[] output)
        {
            float fb = room.Value / 100f * 0.28f + 0.7f, dp = damp.Value / 100f * 0.4f, wet = mix.Value / 100f;
            for (int i = 0; i < B; i++)
            {
                float x = (input[2 * i] + input[2 * i + 1]) * 0.015f;
                for (int c = 0; c < 2; c++)
                {
                    float o = 0;
                    foreach (var cb in combs[c]) o += cb.Run(x, fb, dp);
                    foreach (var ap in aps[c]) o = ap.Run(o);
                    output[2 * i + c] = input[2 * i + c] * (1 - wet) + o * 3 * wet;
                }
            }
        }
    }

    class ChorusNode : Node
    {
        const int SIZE = 4096;
        readonly Param rate, depth, mix;
        readonly float[][] buf = { new float[SIZE], new float[SIZE] };
        int wp; double ph;
        public ChorusNode() { rate = F("Speed", 0.05f, 5, 0.8f, "Hz", 2, true); depth = F("Depth", 0, 10, 3, "ms", 1); mix = F("Mix", 0, 100, 50, "%"); }
        public override void Reset() { Array.Clear(buf[0], 0, SIZE); Array.Clear(buf[1], 0, SIZE); }
        public override void Process(float[] input, float[] output)
        {
            double inc = 2 * Math.PI * rate.Value / SR, dep = depth.Value * SR / 1000.0, bas = 0.015 * SR;
            float wet = mix.Value / 100f;
            for (int i = 0; i < B; i++)
            {
                buf[0][wp] = input[2 * i]; buf[1][wp] = input[2 * i + 1];
                for (int c = 0; c < 2; c++)
                {
                    double dl = bas + dep * (0.5 + 0.5 * Math.Sin(ph + c * Math.PI / 2));
                    double p = wp - dl; if (p < 0) p += SIZE;
                    int i0 = (int)p; double fr = p - i0;
                    float y = (float)(buf[c][i0] * (1 - fr) + buf[c][(i0 + 1) & (SIZE - 1)] * fr);
                    output[2 * i + c] = input[2 * i + c] * (1 - wet * 0.5f) + y * wet * 0.7f;
                }
                ph += inc; if (ph > 2 * Math.PI) ph -= 2 * Math.PI;
                wp = (wp + 1) & (SIZE - 1);
            }
        }
    }

    class DistortionNode : Node
    {
        readonly Param drive, mix, outv;
        public DistortionNode() { drive = F("Drive", 0, 40, 12, "dB", 1); mix = F("Mix", 0, 100, 100, "%"); outv = F("Output", -24, 6, -6, "dB", 1); }
        public override void Process(float[] input, float[] output)
        {
            float d = Db(drive.Value), wet = mix.Value / 100f, o = Db(outv.Value);
            for (int i = 0; i < B * 2; i++)
            {
                float x = input[i];
                output[i] = (x * (1 - wet) + (float)Math.Tanh(x * d) * wet) * o;
            }
        }
    }

    class BitcrusherNode : Node
    {
        readonly Param bits, down, mix;
        int count; float hl, hr;
        public BitcrusherNode() { bits = F("Bits", 1, 16, 8, "bit"); down = F("Downsample", 1, 40, 4, "x"); mix = F("Mix", 0, 100, 100, "%"); }
        public override void Process(float[] input, float[] output)
        {
            float steps = (float)Math.Pow(2, Math.Round(bits.Value) - 1), wet = mix.Value / 100f;
            int ds = Math.Max(1, (int)Math.Round(down.Value));
            for (int i = 0; i < B; i++)
            {
                if (count++ % ds == 0)
                {
                    hl = (float)Math.Round(input[2 * i] * steps) / steps;
                    hr = (float)Math.Round(input[2 * i + 1] * steps) / steps;
                }
                output[2 * i] = input[2 * i] * (1 - wet) + hl * wet;
                output[2 * i + 1] = input[2 * i + 1] * (1 - wet) + hr * wet;
            }
        }
    }

    class RobotNode : Node
    {
        readonly Param freq, mix;
        double ph;
        public RobotNode() { freq = F("Frequency", 20, 500, 50, "Hz", 0, true); mix = F("Mix", 0, 100, 100, "%"); }
        public override void Process(float[] input, float[] output)
        {
            double inc = 2 * Math.PI * freq.Value / SR; float wet = mix.Value / 100f;
            for (int i = 0; i < B; i++)
            {
                float m = (float)Math.Sin(ph) * 1.4f;
                ph += inc; if (ph > 2 * Math.PI) ph -= 2 * Math.PI;
                for (int c = 0; c < 2; c++) { float x = input[2 * i + c]; output[2 * i + c] = x * (1 - wet) + x * m * wet; }
            }
        }
    }
}
