// MIDI file playback inside the graph. A MIDI file holds only notes, so the sound comes from Windows' own
// General MIDI instruments (C:\Windows\System32\drivers\gm.dls, the "Microsoft GS Wavetable Synth" set),
// played by a small sampler here. Nothing is downloaded.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace AppToMic
{
    // ================================================================== instruments (DLS level 1)
    class DlsSet
    {
        public class Wave { public float[] Data; public int Rate; public Sample Smp; }
        public class Sample { public int Unity = 60; public int Fine; public double Gain = 1; public int LoopStart = -1, LoopLen; }
        public class Env { public double Attack = 0.002, Decay = 0, Sustain = 1, Release = 0.3; }
        public class Region { public int KeyLo, KeyHi = 127, VelLo, VelHi = 127, Wave; public Sample Smp; public Env Env; }
        public class Instrument { public int Bank, Program; public bool Drums; public List<Region> Regions = new List<Region>(); public Env Env; }

        public readonly List<Instrument> Instruments = new List<Instrument>();
        public readonly List<Wave> Waves = new List<Wave>();
        readonly Dictionary<int, Instrument> melodic = new Dictionary<int, Instrument>(), drums = new Dictionary<int, Instrument>();

        static DlsSet cached; static readonly object cl = new object();
        // Linux: copy gm.dls from a Windows install (C:\Windows\System32\drivers) into ~/.local/share/AudioNodes
        public static string FilePath
        {
            get
            {
                string own = Path.Combine(AppPaths.Data, "gm.dls");
                if (File.Exists(own)) return own;
                string beside = Path.Combine(AppPaths.Program, "gm.dls");
                return File.Exists(beside) ? beside : own;
            }
        }

        public static DlsSet Get()
        {
            lock (cl)
            {
                if (cached == null) cached = Load(FilePath);
                return cached;
            }
        }

        public Instrument Find(int program, bool drum)
        {
            Instrument i;
            if (drum) return drums.TryGetValue(program, out i) ? i : drums.TryGetValue(0, out i) ? i : drums.Values.FirstOrDefault();
            return melodic.TryGetValue(program, out i) ? i : melodic.TryGetValue(0, out i) ? i : null;
        }

        static DlsSet Load(string path)
        {
            var d = new DlsSet();
            var b = File.ReadAllBytes(path);
            if (b.Length < 12 || Encoding.ASCII.GetString(b, 0, 4) != "RIFF" || Encoding.ASCII.GetString(b, 8, 4) != "DLS ") throw new InvalidDataException("not a DLS file");
            int end = Math.Min(b.Length, 8 + BitConverter.ToInt32(b, 4));
            var waveOffsets = new List<int>(); int wvpl = -1;
            int lins = -1, linsEnd = 0;
            for (int p = 12; p + 8 <= end; )
            {
                string id = Encoding.ASCII.GetString(b, p, 4); int size = BitConverter.ToInt32(b, p + 4);
                if (id == "LIST")
                {
                    string type = Encoding.ASCII.GetString(b, p + 8, 4);
                    if (type == "lins") { lins = p + 12; linsEnd = p + 8 + size; }
                    else if (type == "wvpl") wvpl = p + 12;
                }
                else if (id == "ptbl")
                {
                    int cb = BitConverter.ToInt32(b, p + 8), cues = BitConverter.ToInt32(b, p + 12);
                    for (int i = 0; i < cues; i++) waveOffsets.Add(BitConverter.ToInt32(b, p + 8 + cb + i * 4));
                }
                p += 8 + size + (size & 1);
            }
            if (lins < 0 || wvpl < 0) throw new InvalidDataException("DLS file is missing instruments or waves");
            foreach (var off in waveOffsets) d.Waves.Add(ReadWave(b, wvpl + off));
            for (int p = lins; p + 8 <= linsEnd; )
            {
                string id = Encoding.ASCII.GetString(b, p, 4); int size = BitConverter.ToInt32(b, p + 4);
                if (id == "LIST" && Encoding.ASCII.GetString(b, p + 8, 4) == "ins ") d.Instruments.Add(ReadInstrument(b, p + 12, p + 8 + size));
                p += 8 + size + (size & 1);
            }
            foreach (var ins in d.Instruments)
            {
                if (ins.Bank != 0 && !ins.Drums) continue;   // only the standard General MIDI bank (and the drum kits)
                var map = ins.Drums ? d.drums : d.melodic;
                if (!map.ContainsKey(ins.Program)) map[ins.Program] = ins;
            }
            return d;
        }

        static Wave ReadWave(byte[] b, int p)
        {
            // p points at a "LIST" chunk of type "wave"
            int size = BitConverter.ToInt32(b, p + 4), end = p + 8 + size;
            var w = new Wave { Rate = 22050 };
            int bits = 16, ch = 1;
            for (int q = p + 12; q + 8 <= end; )
            {
                string id = Encoding.ASCII.GetString(b, q, 4); int sz = BitConverter.ToInt32(b, q + 4);
                if (id == "fmt ") { ch = BitConverter.ToInt16(b, q + 10); w.Rate = BitConverter.ToInt32(b, q + 12); bits = BitConverter.ToInt16(b, q + 22); }
                else if (id == "wsmp") w.Smp = ReadWsmp(b, q + 8);
                else if (id == "data")
                {
                    int frames = sz / (bits / 8) / Math.Max(1, ch);
                    w.Data = new float[frames];
                    for (int i = 0; i < frames; i++)
                        w.Data[i] = bits == 8 ? (b[q + 8 + i * ch] - 128) / 128f : BitConverter.ToInt16(b, q + 8 + i * ch * 2) / 32768f;
                }
                q += 8 + sz + (sz & 1);
            }
            if (w.Data == null) w.Data = new float[1];
            return w;
        }

        static Sample ReadWsmp(byte[] b, int p)
        {
            int cb = BitConverter.ToInt32(b, p);
            var s = new Sample { Unity = BitConverter.ToUInt16(b, p + 4), Fine = BitConverter.ToInt16(b, p + 6) };
            int att = BitConverter.ToInt32(b, p + 8);
            s.Gain = Math.Min(4, Math.Pow(10, att / 655360.0 / 20));   // DLS gain units: 1/655360 dB
            int loops = BitConverter.ToInt32(b, p + 16);
            if (loops > 0) { int lp = p + cb; s.LoopStart = BitConverter.ToInt32(b, lp + 8); s.LoopLen = BitConverter.ToInt32(b, lp + 12); }
            return s;
        }

        static Env ReadArt(byte[] b, int p)
        {
            int cb = BitConverter.ToInt32(b, p), n = BitConverter.ToInt32(b, p + 4);
            var e = new Env();
            for (int i = 0; i < n; i++)
            {
                int q = p + cb + i * 12;
                int src = BitConverter.ToUInt16(b, q), dst = BitConverter.ToUInt16(b, q + 4), scale = BitConverter.ToInt32(b, q + 8);
                if (src != 0) continue;   // only the fixed values, not velocity/key modulation
                double tc = scale == int.MinValue ? 0 : Math.Pow(2, scale / 65536.0 / 1200);   // time cents → seconds
                switch (dst)
                {
                    case 0x0206: e.Attack = Math.Min(tc, 10); break;
                    case 0x0207: e.Decay = Math.Min(tc, 30); break;
                    case 0x0209: e.Release = Math.Min(tc, 10); break;
                    case 0x020A: e.Sustain = Math.Max(0, Math.Min(1, scale / 65536.0 / 1000)); break;
                }
            }
            return e;
        }

        static Instrument ReadInstrument(byte[] b, int p, int end)
        {
            var ins = new Instrument();
            for (int q = p; q + 8 <= end; )
            {
                string id = Encoding.ASCII.GetString(b, q, 4); int sz = BitConverter.ToInt32(b, q + 4);
                if (id == "insh")
                {
                    uint bank = BitConverter.ToUInt32(b, q + 12);
                    ins.Drums = (bank & 0x80000000u) != 0;
                    ins.Bank = (int)((bank >> 8) & 0x7f) * 128 + (int)(bank & 0x7f);
                    ins.Program = BitConverter.ToInt32(b, q + 16) & 0x7f;
                }
                else if (id == "LIST")
                {
                    string type = Encoding.ASCII.GetString(b, q + 8, 4);
                    if (type == "lrgn")
                        for (int r = q + 12; r + 8 <= q + 8 + sz; )
                        {
                            int rsz = BitConverter.ToInt32(b, r + 4);
                            if (Encoding.ASCII.GetString(b, r, 4) == "LIST" && Encoding.ASCII.GetString(b, r + 8, 4) == "rgn ") ins.Regions.Add(ReadRegion(b, r + 12, r + 8 + rsz));
                            r += 8 + rsz + (rsz & 1);
                        }
                    else if (type == "lart") ins.Env = ReadLart(b, q + 12, q + 8 + sz);
                }
                q += 8 + sz + (sz & 1);
            }
            return ins;
        }

        static Env ReadLart(byte[] b, int p, int end)
        {
            for (int q = p; q + 8 <= end; )
            {
                int sz = BitConverter.ToInt32(b, q + 4);
                if (Encoding.ASCII.GetString(b, q, 4) == "art1") return ReadArt(b, q + 8);
                q += 8 + sz + (sz & 1);
            }
            return null;
        }

        static Region ReadRegion(byte[] b, int p, int end)
        {
            var r = new Region();
            for (int q = p; q + 8 <= end; )
            {
                string id = Encoding.ASCII.GetString(b, q, 4); int sz = BitConverter.ToInt32(b, q + 4);
                if (id == "rgnh") { r.KeyLo = BitConverter.ToUInt16(b, q + 8); r.KeyHi = BitConverter.ToUInt16(b, q + 10); r.VelLo = BitConverter.ToUInt16(b, q + 12); r.VelHi = BitConverter.ToUInt16(b, q + 14); }
                else if (id == "wsmp") r.Smp = ReadWsmp(b, q + 8);
                else if (id == "wlnk") r.Wave = BitConverter.ToInt32(b, q + 16);
                else if (id == "LIST" && Encoding.ASCII.GetString(b, q + 8, 4) == "lart") r.Env = ReadLart(b, q + 12, q + 8 + sz);
                q += 8 + sz + (sz & 1);
            }
            if (r.VelHi == 0) r.VelHi = 127;
            return r;
        }
    }

    // ================================================================== MIDI file
    class MidiSong
    {
        public struct Ev { public double Time; public byte Status, A, B; }
        public readonly List<Ev> Events = new List<Ev>();
        public double Length;

        public static MidiSong Load(string path)
        {
            var b = File.ReadAllBytes(path);
            int p = 0;
            // some .mid files are wrapped in a RIFF "RMID" container
            if (b.Length > 20 && Encoding.ASCII.GetString(b, 0, 4) == "RIFF" && Encoding.ASCII.GetString(b, 8, 4) == "RMID")
            {
                for (int q = 12; q + 8 <= b.Length; ) { int sz = BitConverter.ToInt32(b, q + 4); if (Encoding.ASCII.GetString(b, q, 4) == "data") { p = q + 8; break; } q += 8 + sz + (sz & 1); }
            }
            if (b.Length < p + 14 || Encoding.ASCII.GetString(b, p, 4) != "MThd") throw new InvalidDataException("not a MIDI file");
            int hlen = Be32(b, p + 4), ntrks = Be16(b, p + 10), division = Be16(b, p + 12);
            p += 8 + hlen;
            // events of every track by tick (tempo changes too)
            var raw = new List<KeyValuePair<long, Ev>>(); var tempos = new SortedList<long, int>();
            int order = 0; var orders = new List<int>();
            for (int t = 0; t < ntrks && p + 8 <= b.Length; t++)
            {
                if (Encoding.ASCII.GetString(b, p, 4) != "MTrk") { p += 8 + Be32(b, p + 4); t--; if (p >= b.Length) break; continue; }
                int len = Be32(b, p + 4), q = p + 8, end = Math.Min(b.Length, q + len);
                long tick = 0; byte running = 0;
                while (q < end)
                {
                    tick += Vlq(b, ref q);
                    if (q >= end) break;
                    byte st = b[q];
                    if (st == 0xFF)
                    {
                        byte type = b[q + 1]; q += 2; int ml = (int)Vlq(b, ref q);
                        if (type == 0x51 && ml >= 3) tempos[tick] = (b[q] << 16) | (b[q + 1] << 8) | b[q + 2];
                        q += ml;
                        if (type == 0x2F) break;
                        continue;
                    }
                    if (st == 0xF0 || st == 0xF7) { q++; int sl = (int)Vlq(b, ref q); q += sl; continue; }
                    if (st >= 0x80) { running = st; q++; } else st = running;
                    if (st < 0x80) break;   // broken data
                    int kind = st & 0xF0;
                    byte a = q < end ? b[q++] : (byte)0, c = 0;
                    if (kind != 0xC0 && kind != 0xD0) c = q < end ? b[q++] : (byte)0;
                    raw.Add(new KeyValuePair<long, Ev>(tick, new Ev { Status = st, A = a, B = c })); orders.Add(order++);
                }
                p = q > p + 8 + len ? q : p + 8 + len;
            }
            if (!tempos.ContainsKey(0)) tempos[0] = 500000;
            // ticks → seconds through the tempo map
            bool smpte = (division & 0x8000) != 0;
            double secPerTickFixed = smpte ? 1.0 / ((256 - (division >> 8)) * (division & 0xFF)) : 0;
            var tk = tempos.Keys.ToList(); var tv = tempos.Values.ToList();
            Func<long, double> toSec = tick =>
            {
                if (smpte) return tick * secPerTickFixed;
                double sec = 0; long prev = 0; int us = tv[0];
                for (int i = 0; i < tk.Count && tk[i] <= tick; i++) { sec += (tk[i] - prev) * us / 1e6 / division; prev = tk[i]; us = tv[i]; }
                return sec + (tick - prev) * us / 1e6 / division;
            };
            var song = new MidiSong();
            var idx = Enumerable.Range(0, raw.Count).OrderBy(i => raw[i].Key).ThenBy(i => orders[i]);
            foreach (var i in idx) { var e = raw[i].Value; e.Time = toSec(raw[i].Key); song.Events.Add(e); }
            song.Length = song.Events.Count > 0 ? song.Events[song.Events.Count - 1].Time : 0;
            return song;
        }

        static int Be32(byte[] b, int p) { return (b[p] << 24) | (b[p + 1] << 16) | (b[p + 2] << 8) | b[p + 3]; }
        static int Be16(byte[] b, int p) { return (b[p] << 8) | b[p + 1]; }
        static long Vlq(byte[] b, ref int p) { long v = 0; for (int i = 0; i < 4 && p < b.Length; i++) { byte x = b[p++]; v = (v << 7) | (uint)(x & 0x7f); if ((x & 0x80) == 0) break; } return v; }
    }

    // ================================================================== synth
    class MidiSynth
    {
        const int MaxVoices = 96;
        readonly DlsSet set;
        readonly int rate;

        class Channel { public int Program; public double Volume = 100 / 127.0, Expr = 1, Pan = 0.5, Bend; public bool Sustain; }
        class Voice
        {
            public int Ch, Key; public DlsSet.Wave W; public DlsSet.Sample S; public DlsSet.Env E;
            public double Pos, Step, Gain, Level; public int Stage; // 0 attack, 1 decay, 2 sustain, 3 release, 4 done
            public bool Held, Pedal; public long Age; public bool Drum;
        }
        readonly Channel[] ch = new Channel[16];
        readonly List<Voice> voices = new List<Voice>();
        long age;

        public MidiSynth(DlsSet set, int rate) { this.set = set; this.rate = rate; Reset(); }

        public void Reset() { for (int i = 0; i < 16; i++) ch[i] = new Channel(); voices.Clear(); }
        public int Active { get { return voices.Count; } }

        public void Event(byte status, byte a, byte b, int transpose)
        {
            int c = status & 0x0F, kind = status & 0xF0;
            var C = ch[c];
            switch (kind)
            {
                case 0x90: if (b > 0) { NoteOn(c, c == 9 ? a : a + transpose, b); break; } goto case 0x80;
                case 0x80: NoteOff(c, c == 9 ? a : a + transpose); break;
                case 0xC0: C.Program = a; break;
                case 0xE0: C.Bend = ((b << 7 | a) - 8192) / 8192.0 * 2; break;   // ±2 semitones
                case 0xB0:
                    if (a == 7) C.Volume = b / 127.0;
                    else if (a == 11) C.Expr = b / 127.0;
                    else if (a == 10) C.Pan = b / 127.0;
                    else if (a == 64) { C.Sustain = b >= 64; if (!C.Sustain) foreach (var v in voices) if (v.Ch == c && v.Pedal) { v.Pedal = false; if (!v.Held) v.Stage = 3; } }
                    else if (a == 120 || a == 123) foreach (var v in voices) if (v.Ch == c) { v.Held = false; v.Pedal = false; v.Stage = a == 120 ? 4 : 3; }
                    else if (a == 121) { C.Volume = 100 / 127.0; C.Expr = 1; C.Pan = 0.5; C.Bend = 0; C.Sustain = false; }
                    break;
            }
        }

        void NoteOn(int c, int key, int vel)
        {
            if (key < 0 || key > 127) return;
            bool drum = c == 9;
            var ins = set.Find(drum ? 0 : ch[c].Program, drum);
            if (ins == null) return;
            var rg = ins.Regions.FirstOrDefault(r => key >= r.KeyLo && key <= r.KeyHi && vel >= r.VelLo && vel <= r.VelHi)
                  ?? ins.Regions.FirstOrDefault(r => key >= r.KeyLo && key <= r.KeyHi);
            if (rg == null || rg.Wave < 0 || rg.Wave >= set.Waves.Count) return;
            var w = set.Waves[rg.Wave];
            var s = rg.Smp ?? w.Smp ?? new DlsSet.Sample();
            if (drum) foreach (var v in voices) if (v.Ch == c && v.Key == key) v.Stage = 3;   // retriggered drum: let the old hit go
            if (voices.Count >= MaxVoices) { var old = voices.OrderBy(v => v.Stage == 3 ? 0 : 1).ThenBy(v => v.Age).First(); voices.Remove(old); }
            var vc = new Voice { Ch = c, Key = key, W = w, S = s, E = rg.Env ?? ins.Env ?? new DlsSet.Env(), Held = true, Age = age++, Drum = drum };
            double v01 = vel / 127.0;
            vc.Gain = s.Gain * v01 * v01;
            voices.Add(vc);
        }

        void NoteOff(int c, int key)
        {
            foreach (var v in voices)
                if (v.Ch == c && v.Key == key && v.Held)
                {
                    v.Held = false;
                    if (ch[c].Sustain) v.Pedal = true;
                    else if (!v.Drum || v.S.LoopLen > 0) v.Stage = 3;   // one-shot drums play out
                }
        }

        // add `frames` of stereo sound into out (interleaved)
        public void Render(float[] outp, int frames, double speed)
        {
            double dt = 1.0 / rate;
            for (int vi = voices.Count - 1; vi >= 0; vi--)
            {
                var v = voices[vi]; var C = ch[v.Ch];
                var data = v.W.Data; int n = data.Length;
                double step = Math.Pow(2, (v.Key - v.S.Unity + C.Bend) / 12.0 + v.S.Fine / 1200.0) * v.W.Rate / rate;
                if (v.Drum) step = Math.Pow(2, v.S.Fine / 1200.0) * Math.Pow(2, (v.Key - v.S.Unity) / 12.0) * v.W.Rate / rate;
                double amp = v.Gain * C.Volume * C.Volume * C.Expr;
                double pl = Math.Cos(C.Pan * Math.PI / 2), pr = Math.Sin(C.Pan * Math.PI / 2);
                bool loop = v.S.LoopLen > 0 && v.S.LoopStart >= 0 && v.S.LoopStart + v.S.LoopLen <= n;
                int ls = v.S.LoopStart, le = v.S.LoopStart + v.S.LoopLen;
                var e = v.E;
                for (int i = 0; i < frames; i++)
                {
                    // envelope
                    switch (v.Stage)
                    {
                        case 0: v.Level += e.Attack <= 0.001 ? 1 : dt / e.Attack; if (v.Level >= 1) { v.Level = 1; v.Stage = 1; } break;
                        case 1:
                            if (e.Decay <= 0.001) { v.Level = e.Sustain; v.Stage = 2; }
                            else { v.Level -= (1 - e.Sustain) * dt / e.Decay; if (v.Level <= e.Sustain) { v.Level = e.Sustain; v.Stage = 2; } }
                            if (v.Level < 0.0005 && e.Sustain < 0.0005) v.Stage = 4;
                            break;
                        case 3: v.Level -= dt / Math.Max(0.005, e.Release); if (v.Level <= 0) { v.Level = 0; v.Stage = 4; } break;
                    }
                    if (v.Stage == 4) break;
                    int a = (int)v.Pos; double f = v.Pos - a;
                    if (a >= n - 1 && !loop) { v.Stage = 4; break; }
                    float x0 = data[Math.Min(a, n - 1)], x1 = data[loop && a + 1 >= le ? ls : Math.Min(a + 1, n - 1)];
                    double x = (x0 + (x1 - x0) * f) * amp * v.Level;
                    outp[2 * i] += (float)(x * pl); outp[2 * i + 1] += (float)(x * pr);
                    v.Pos += step;
                    if (loop && v.Pos >= le) v.Pos -= v.S.LoopLen;
                }
                if (v.Stage == 4) voices.RemoveAt(vi);
            }
        }
    }

    // ================================================================== the node
    class MidiFileNode : Node
    {
        readonly Param file, playing, loop, speed, transpose, volume;
        volatile MidiSong song; string loadedPath = "";
        MidiSynth synth;
        double time; int next;
        volatile bool restart;

        public MidiFileNode()
        {
            HasInput = false;
            file = Text("File", "(no file)");
            file.OnChanged = Load;
            Button("Choose file…", Choose);
            playing = Toggle("Playing", true);
            playing.OnChanged = () => { if (!playing.On) restart = false; };
            loop = Toggle("Loop", true);
            Button("Restart", () => { restart = true; playing.On = true; });
            speed = F("Speed", 25, 200, 100, "%");
            transpose = F("Transpose", -24, 24, 0, "semitones");
            volume = F("Volume", -30, 12, 0, "dB", 0);
        }

        public override string SourceMeta { get { return "MIDI: " + (file.Key.Length > 0 ? Path.GetFileName(file.Key) : "none"); } }
        public override void OnEnableChanged(bool on) { if (on) { restart = true; playing.On = true; } }
        public override void Loaded() { Load(); }

        void Choose()
        {
            Ui.PickFile("Choose a MIDI file", "MIDI files", new[] { "*.mid", "*.midi", "*.rmi", "*.kar" }, path => { file.Key = path; Load(); });
        }

        void Load()
        {
            string path = file.Key.Trim();
            if (path == loadedPath && song != null) return;
            loadedPath = path; song = null;
            if (path.Length == 0) { Info = null; Error = null; return; }
            if (!File.Exists(path)) { Error = "File not found: " + Path.GetFileName(path); return; }
            Error = null; Info = "Loading…";
            new Thread(() =>
            {
                try
                {
                    var set = DlsSet.Get();   // Windows' instruments, loaded once
                    var s = MidiSong.Load(path);
                    if (loadedPath != path) return;
                    synth = new MidiSynth(set, SR);
                    restart = true;
                    song = s;
                }
                catch (FileNotFoundException) { Error = "Needs gm.dls from Windows (System32/drivers) in ~/.local/share/AudioNodes"; }
                catch (DirectoryNotFoundException) { Error = "Needs gm.dls from Windows (System32/drivers) in ~/.local/share/AudioNodes"; }
                catch (Exception e) { if (loadedPath == path) Error = "Can't read this file (" + e.Message.Trim() + ")"; }
            }) { IsBackground = true, Name = "midi-load" }.Start();
        }

        static string Time(double s) { var t = TimeSpan.FromSeconds(Math.Max(0, s)); return (int)t.TotalMinutes + ":" + t.Seconds.ToString("00"); }

        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            var s = song; var sy = synth;
            if (s == null || sy == null) return;
            if (restart) { restart = false; time = 0; next = 0; sy.Reset(); }
            if (playing.On)
            {
                double sp = speed.Value / 100.0;
                time += B / (double)SR * sp;
                int tr = (int)Math.Round(transpose.Value);
                while (next < s.Events.Count && s.Events[next].Time <= time) { var e = s.Events[next++]; sy.Event(e.Status, e.A, e.B, tr); }
                if (next >= s.Events.Count && sy.Active == 0)
                {
                    if (loop.On) { time = 0; next = 0; sy.Reset(); }
                    else { playing.On = false; restart = true; }
                }
            }
            sy.Render(output, B, 1);
            // volume, then a soft limit so many loud notes can't clip harshly
            float g = (float)Math.Pow(10, volume.Value / 20);
            for (int i = 0; i < output.Length; i++) { float x = output[i] * g; output[i] = x / (1 + Math.Abs(x) * 0.25f); }
            Info = Path.GetFileName(loadedPath) + "  " + Time(time) + " / " + Time(s.Length) + (playing.On ? "" : "  (paused)");
        }
    }
}
