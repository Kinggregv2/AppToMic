// Offline speech and text nodes. Nothing is sent over the network (the engine downloads a language's voice
// once, the first time it's used).
//   Speech to text: audio in  -> text out (Whisper, via the speech engine)
//   Text output:    text in   (.txt log / type into app)
//   Text to speech: text in   -> audio out (the system's espeak-ng voice, or an offline voice per language from the engine)
// Language detection and translation are in Translate.cs.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace AppToMic
{
    // ================================================================== text to speech
    class TtsNode : Node
    {
        readonly Param text, language, voice, speed;
        readonly object ql = new object();
        readonly Queue<float[]> queue = new Queue<float[]>();
        float[] cur; int curPos;
        int pending;   // prompts queued or speaking
        int gen;       // bumped when speech is interrupted, so voices still being made for old text are dropped
        volatile string wiredLang = "", textLang = "";

        public TtsNode()
        {
            InKind = PortKind.Text;
            LangIn = true;   // purple input: speak in this language
            text = Text("Text", "(click to type, or wire text in)");
            text.Label2 = "Speak";
            text.OnChanged = Speak;
            language = Choice("Language", LanguageList, "", "System voice");
            voice = Choice("Voice", VoiceList, "", "(default voice)");
            speed = F("Speed", -10, 10, 0, "", 0);
            Button("Speak again", Speak);
            Button("Stop speaking", Silence);
        }

        // layouts made on Windows name a Windows voice: use the default one here
        public override void Loaded()
        {
            if (voice.Key.StartsWith("Microsoft ", StringComparison.OrdinalIgnoreCase)) { voice.Key = ""; voice.Label = "(default voice)"; }
            if (language.Key == "" && language.Label == "Windows voice") language.Label = "System voice";
        }

        // the system voices: espeak-ng's (small and robotic, but always there and in over 100 languages)
        // macOS's "say": 16-bit mono WAVE at 22.05 kHz into a temporary file. Apple's WAVE files can hold extra
        // chunks before the sound, so the "data" chunk is looked for instead of assuming a 44-byte header.
        static float[] SayMac(string text, string voice, int wpm, out string err)
        {
            err = null;
            string file = Path.Combine(Path.GetTempPath(), "audionodes-say-" + Guid.NewGuid().ToString("N") + ".wav");
            try
            {
                var psi = new ProcessStartInfo("say") { RedirectStandardInput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                foreach (var a in new[] { "-r", wpm.ToString(), "-o", file, "--file-format=WAVE", "--data-format=LEI16@22050", "-f", "-" }) psi.ArgumentList.Add(a);
                if (voice.Length > 0) { psi.ArgumentList.Add("-v"); psi.ArgumentList.Add(voice); }
                using (var p = System.Diagnostics.Process.Start(psi))
                {
                    p.ErrorDataReceived += (o, e) => { };
                    p.BeginErrorReadLine();
                    var bytes = Encoding.UTF8.GetBytes(text);
                    p.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                    p.StandardInput.Close();
                    p.WaitForExit(60000);
                }
                var wav = File.Exists(file) ? File.ReadAllBytes(file) : new byte[0];
                int rate = 22050, at = 12;
                while (at + 8 <= wav.Length)
                {
                    string id = Encoding.ASCII.GetString(wav, at, 4); int len = BitConverter.ToInt32(wav, at + 4);
                    if (id == "fmt " && at + 16 <= wav.Length) rate = BitConverter.ToInt32(wav, at + 12);
                    if (id == "data") return Resample(wav, at + 8, Math.Min(len, wav.Length - at - 8), rate);
                    at += 8 + len + (len & 1);
                }
                err = "the system voice produced nothing";
                return null;
            }
            catch (Exception e) { err = "Speech failed: " + e.Message; return null; }
            finally { try { File.Delete(file); } catch { } }
        }

        static List<Option> VoiceList()
        {
            var list = new List<Option> { new Option("", "(default voice)") };
            if (OperatingSystem.IsMacOS())
            {   // macOS's own voices: "Samantha            en_US    # Hello! My name is Samantha."
                foreach (var line in (Sh.Run("say", "-v", "?") ?? "").Split('\n'))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(line, @"^(.+?)\s+([a-z]{2,3}[_-][A-Za-z0-9]+)\s+#");
                    if (m.Success) list.Add(new Option(m.Groups[1].Value.Trim(), m.Groups[1].Value.Trim() + "  (" + m.Groups[2].Value + ")"));
                }
                return list;
            }
            string o = Sh.Run("espeak-ng", "--voices");
            if (o == null) return list;
            foreach (var line in o.Split('\n').Skip(1))
            {
                // Pty Language       Age/Gender VoiceName          File                 Other Languages
                var p = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length < 4) continue;
                list.Add(new Option(p[1], p[3].Replace('_', ' ') + "  (" + p[1] + ")"));
            }
            return list;
        }

        // "" = the system (espeak-ng) voice, picked under Voice; "auto" = the language the text arrived in; else an offline voice
        static List<Option> LanguageList()
        {
            var o = new List<Option> { new Option("", "System voice"), new Option("auto", "Same as the incoming text") };
            o.AddRange(Languages.Voiced());
            return o;
        }

        public override void OnLanguage(string lang, string meta) { wiredLang = lang ?? ""; }

        // the offline-voice language to speak in, or "" for the system voice
        string SpeakLang()
        {
            string l = wiredLang.Length > 0 ? wiredLang : language.Key == "auto" ? textLang : language.Key;
            return Languages.HasVoice(l) && SpeechEngine.Installed ? l : "";
        }

        void SayOffline(string t, bool interrupt, string lang)
        {
            int g;
            lock (ql)
            {
                if (interrupt) { queue.Clear(); cur = null; gen++; }
                pending++; g = gen;
            }
            string name = Languages.Name(lang);
            Info = "Speaking (" + name + ")…";
            double rate = Math.Pow(2, speed.Value / 10.0);   // -10 … +10 → half … double speed
            SpeechEngine.Send(new Dictionary<string, object> { { "op", "tts" }, { "text", t }, { "lang", lang }, { "speed", rate } }, r =>
            {
                var err = SpeechEngine.Str(r, "error");
                float[] samples = null;
                if (err.Length == 0)
                {
                    int sr; int.TryParse(SpeechEngine.Str(r, "rate"), out sr);
                    byte[] pcm = Convert.FromBase64String(SpeechEngine.Str(r, "pcm"));
                    samples = Resample(pcm, 0, pcm.Length, sr > 0 ? sr : 22050);
                }
                lock (ql)
                {
                    if (pending > 0) pending--;
                    if (g != gen) return;   // interrupted meanwhile
                    if (samples != null) queue.Enqueue(samples);
                }
                if (err.Length > 0) Error = "Voice (" + name + "): " + err;
                else { Error = null; var note = SpeechEngine.Str(r, "note"); if (note.Length > 0) Info = name + note; }
            });
        }

        // 16-bit mono PCM at `rate` → floats at the engine rate
        static float[] Resample(byte[] pcm, int offset, int length, int rate)
        {
            int n = length / 2;
            if (n <= 0) return new float[0];
            var src = new float[n];
            for (int i = 0; i < n; i++) src[i] = (short)(pcm[offset + 2 * i] | (pcm[offset + 2 * i + 1] << 8)) / 32768f;
            if (rate == Audio.RATE) return src;
            int m = (int)((long)n * Audio.RATE / rate);
            var dst = new float[m];
            double step = (double)rate / Audio.RATE;
            for (int i = 0; i < m; i++)
            {
                double pos = i * step; int a = (int)pos; double f = pos - a;
                float x0 = src[Math.Min(a, n - 1)], x1 = src[Math.Min(a + 1, n - 1)];
                dst[i] = (float)(x0 + (x1 - x0) * f);
            }
            return dst;
        }

        // The system voice: espeak-ng writes a WAV to its output; that is read whole and queued.
        void SaySystem(string t, bool interrupt)
        {
            int g;
            lock (ql)
            {
                if (interrupt) { queue.Clear(); cur = null; gen++; }
                pending++; g = gen;
            }
            Info = "Speaking…";
            string v = voice.Key;
            int wpm = (int)Math.Round(175 * Math.Pow(2, speed.Value / 10.0));   // -10 … +10 → half … double speed
            ThreadPool.QueueUserWorkItem(_ =>
            {
                float[] samples = null; string err = null;
                try
                {
                    if (OperatingSystem.IsMacOS()) { samples = SayMac(t, v, wpm, out err); goto done; }
                    var psi = new ProcessStartInfo("espeak-ng") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                    foreach (var a in new[] { "--stdout", "--stdin", "-s", wpm.ToString() }) psi.ArgumentList.Add(a);
                    if (v.Length > 0) { psi.ArgumentList.Add("-v"); psi.ArgumentList.Add(v); }
                    using (var p = System.Diagnostics.Process.Start(psi))
                    {
                        p.ErrorDataReceived += (s, e) => { };
                        p.BeginErrorReadLine();
                        var bytes = Encoding.UTF8.GetBytes(t);
                        p.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                        p.StandardInput.Close();
                        var ms = new MemoryStream();
                        p.StandardOutput.BaseStream.CopyTo(ms);
                        p.WaitForExit();
                        var wav = ms.ToArray();
                        if (wav.Length <= 44) err = "the system voice produced nothing";
                        else samples = Resample(wav, 44, wav.Length - 44, BitConverter.ToInt32(wav, 24));
                    }
                }
                catch (System.ComponentModel.Win32Exception) { err = "Install espeak-ng for the system voice, or pick a Language (offline voices)"; }
                catch (Exception e) { err = "Speech failed: " + e.Message; }
                done:
                lock (ql)
                {
                    if (pending > 0) pending--;
                    if (g != gen) return;   // interrupted meanwhile
                    if (samples != null) queue.Enqueue(samples);
                }
                Error = err;
            });
        }

        void Say(string t, bool interrupt)
        {
            t = (t ?? "").Trim();
            if (t.Length == 0) return;
            string lang = SpeakLang();
            if (lang.Length > 0) SayOffline(t, interrupt, lang); else SaySystem(t, interrupt);
        }

        public void Speak() { Sync(); Say(text.Key, true); }

        // a wired text source (Text input, …) overrides this node's own text field
        void Sync() { var up = UpstreamText(); if (up != null && up != text.Key) text.Key = up; }

        // green input: off → on speaks the text from the start; on → off stops (and the graph mutes the output)
        public override void OnEnableChanged(bool on) { if (on) Speak(); else Silence(); }
        // wired text becomes this node's text (so "Speak again" and the green trigger repeat it), and is spoken;
        // text arriving while it's still talking queues up instead of interrupting
        public override void OnText(string t, string meta, string lang) { textLang = lang ?? ""; text.Key = t; Say(t, false); }
        public override string SourceMeta { get { return "Text to speech"; } }

        void Silence()
        {
            lock (ql) { queue.Clear(); cur = null; gen++; }
            Info = null;
        }

        public override void Stop() { Silence(); }

        public override void Process(float[] input, float[] output)
        {
            Sync();
            int i = 0; bool busy;
            lock (ql)
            {
                while (i < B)
                {
                    if (cur == null || curPos >= cur.Length)
                    {
                        if (queue.Count == 0) break;
                        cur = queue.Dequeue(); curPos = 0;
                    }
                    float x = cur[curPos++];
                    output[2 * i] = x; output[2 * i + 1] = x; i++;
                }
                busy = pending > 0 || queue.Count > 0;
            }
            if (i < B) Array.Clear(output, 2 * i, (B - i) * 2);
            if (!busy && i == 0 && Info != null && Engine.Running) Info = null;
        }
    }

    // ================================================================== speech to text
    // Speech to text with Whisper large-v3 (offline, on the GPU when available) via the speech engine.
    // Language: a fixed one, or auto-detected per sentence; the purple input sets it, the purple output tells
    // what was heard (so a Translate or Text to speech node can follow it).
    //
    // Streaming: while someone talks, what they've said so far is re-transcribed again and again (the next pass
    // starts as soon as the previous one returns). Words that come out the same in two passes in a row are
    // settled and sent out straight away; the rest follows, with a full-quality pass, when they pause.
    class SttNode : Node
    {
        public override string[] Needs { get { return new[] { "speech" }; } }
        const int FRAME = 320;                       // 20 ms at 16 kHz
        const int PREROLL = 15;                      // keep 300 ms before speech starts
        const int MAXFRAMES = 15 * 50;               // end a sentence after 15 s even without a pause
        const int MINNEW = 15;                       // ≥ 0.3 s of new audio before another live pass
        static readonly string[] Hallucinations = { "thank you", "thanks for watching", "thank you for watching", "thank you so much for watching",
                                                    "you", "bye", "please subscribe", "subtitles by the amara org community", "so",
                                                    "titulky vytvořil johnyx", "děkuji za pozornost", "děkuji za sledování", "děkujeme za pozornost",
                                                    "titulky" };
        readonly Param sens, pause, mode, language;
        volatile string wiredLang;      // set by the purple language input; wins over the Language setting
        string lastSentLang = "";
        readonly Biquad lp = new Biquad();
        readonly short[] frameBuf = new short[FRAME];
        readonly Queue<short[]> preroll = new Queue<short[]>();
        int phase, fpos, above, quiet;
        bool speaking, started;
        double floorDb = -70;
        Utterance cur;
        int nextUtt;

        // one stretch of speech, from the first sound to the pause after it
        class Utterance
        {
            public int Id, Voiced, FramesAtLastPass;
            public readonly List<short[]> Frames = new List<short[]>();
            public string Meta = "";
            public volatile bool Busy;                       // a live pass is running
            public string[] LastWords = new string[0];       // words of the previous live pass
            public int Sent;                                 // how many words were already sent out
            public volatile string Lang = "";               // language of this stretch, once known
        }

        public SttNode()
        {
            OutKind = PortKind.Text;
            LangIn = true; Out2 = true; Out2Kind = PortKind.Language;   // language in: what to listen for; language out: what was heard
            language = Choice("Language", Languages.Heard, "", "Auto-detect");
            language.OnChanged = () => { if (started) Info = "Listening (" + LangLabel + ")"; };
            mode = Choice("Send text", () => new List<Option> { new Option("live", "Word by word (live)"), new Option("sentence", "Whole sentences") },
                "live", "Word by word (live)");
            sens = F("Sensitivity", 0, 100, 50, "%");
            pause = F("Pause to end sentence", 0.2f, 2, 0.5f, "s", 1);
            lp.Set("lp", 7000, 0.707, 0);
        }

        bool Live { get { return mode.Key != "sentence"; } }

        // the language to listen for, or "" to detect it per sentence
        string Fixed { get { var w = wiredLang; return !string.IsNullOrEmpty(w) ? w : language.Key; } }
        string LangLabel { get { var f = Fixed; return f.Length > 0 ? Languages.Name(f) : "auto-detect"; } }

        public override void OnLanguage(string lang, string meta)
        {
            wiredLang = lang;
            if (started) Info = "Listening (" + LangLabel + ")";
        }
        public override bool BypassWhenOff { get { return false; } }
        public override void OnEnableChanged(bool on)
        {
            if (!on) { speaking = false; cur = null; preroll.Clear(); Info = "Off: not listening"; }
            else Info = started ? "Listening" : Info;
        }

        public override void Start()
        {
            lp.Reset(); phase = 0; fpos = 0; speaking = false; cur = null; preroll.Clear(); floorDb = -70;
            if (!SpeechEngine.Installed) { Error = SpeechEngine.SetupHint; return; }
            Error = null; Info = "Loading Whisper (first time takes a few seconds)…"; started = false;
            SpeechEngine.Send(new Dictionary<string, object> { { "op", "preload" }, { "what", "stt" } }, r =>
            {
                var err = SpeechEngine.Str(r, "error");
                if (err.Length > 0) { Error = "Speech engine: " + err; return; }
                started = true;
                Info = "Listening (" + LangLabel + (SpeechEngine.LastLog.Contains("CPU") ? ", CPU)" : ", GPU)");
            });
        }

        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            if (!Enabled) return;                                                // off: not listening
            for (int i = 0; i < B; i++)
            {
                float m = lp.Run(0, (input[2 * i] + input[2 * i + 1]) * 0.5f);   // 7 kHz low-pass, keep every 3rd sample → 16 kHz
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
            double margin = 16 - 0.12 * sens.Value;                      // speech must be 16 dB (sens 0) .. 4 dB (sens 100) over the background
            var copy = (short[])frameBuf.Clone();

            if (!speaking)
            {
                // background level: follows quiet stretches quickly, creeps up slowly during noise
                floorDb += (db - floorDb) * (db < floorDb ? 0.2 : 0.005);
                preroll.Enqueue(copy); if (preroll.Count > PREROLL) preroll.Dequeue();
                above = db > Math.Max(floorDb + margin, -60) ? above + 1 : 0;
                if (above >= 3)
                {
                    speaking = true; quiet = 0;
                    cur = new Utterance { Id = ++nextUtt, Meta = InMeta };
                    cur.Frames.AddRange(preroll); preroll.Clear();
                }
                return;
            }

            cur.Frames.Add(copy);
            if (db > floorDb + margin - 4) { quiet = 0; cur.Voiced++; } else quiet++;
            if (quiet >= (int)(pause.Value * 50) || cur.Frames.Count >= MAXFRAMES) { Finish(); return; }
            // auto-detect needs about a second of speech before the first pass, or it guesses the language wrong
            int minVoiced = Fixed.Length > 0 || cur.Lang.Length > 0 ? 10 : 40;
            if (Live && started && !cur.Busy && cur.Voiced >= minVoiced && cur.Frames.Count - cur.FramesAtLastPass >= MINNEW) LivePass(cur);
        }

        static string Pcm(List<short[]> frames, int count)
        {
            var pcm = new byte[count * FRAME * 2];
            for (int f = 0; f < count; f++) Buffer.BlockCopy(frames[f], 0, pcm, f * FRAME * 2, FRAME * 2);
            return Convert.ToBase64String(pcm);
        }

        static string Norm(string w) { return new string(w.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray()); }

        // quick pass over everything said so far; send the words two passes agree on
        void LivePass(Utterance u)
        {
            u.Busy = true; u.FramesAtLastPass = u.Frames.Count;
            string pcm = Pcm(u.Frames, u.Frames.Count);
            string want = Fixed.Length > 0 ? Fixed : u.Lang;
            SpeechEngine.Send(new Dictionary<string, object> { { "op", "stt" }, { "pcm", pcm }, { "lang", want }, { "fast", true } }, r =>
            {
                try
                {
                    if (SpeechEngine.Str(r, "error").Length > 0) return;
                    Learn(u, r);
                    var words = SpeechEngine.Str(r, "text").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    lock (u)
                    {
                        int agree = 0;
                        while (agree < words.Length && agree < u.LastWords.Length && Norm(words[agree]) == Norm(u.LastWords[agree])) agree++;
                        u.LastWords = words;
                        // nothing sent yet and all it "heard" is a stock phrase: probably noise, wait for the final pass
                        if (u.Sent == 0 && agree > 0 && IsJunk(string.Join(" ", words, 0, agree), 3 * 0.99)) agree = 0;
                        if (agree > u.Sent)
                        {
                            var settled = string.Join(" ", words, u.Sent, agree - u.Sent);
                            u.Sent = agree;
                            Emit(settled, u.Meta, u.Lang);
                        }
                        Info = "… " + string.Join(" ", words);
                    }
                }
                finally { u.Busy = false; }
            });
        }

        void Finish()
        {
            speaking = false; above = 0;
            var u = cur; cur = null;
            if (u == null) return;
            if (u.Voiced < 12 || !started) return;                       // under ~0.25 s of sound: a click or a bump, not speech
            double seconds = u.Frames.Count * 0.02;
            // full-quality pass over the whole stretch; send whatever the live passes didn't settle yet
            string want = Fixed.Length > 0 ? Fixed : u.Lang;
            SpeechEngine.Send(new Dictionary<string, object> { { "op", "stt" }, { "pcm", Pcm(u.Frames, u.Frames.Count) }, { "lang", want } }, r =>
            {
                var err = SpeechEngine.Str(r, "error");
                if (err.Length > 0) { Error = "Speech engine: " + err; return; }
                Error = null;
                Learn(u, r);
                var text = SpeechEngine.Str(r, "text").Trim();
                lock (u)
                {
                    if (u.Sent == 0)
                    {
                        if (IsJunk(text, seconds)) { Info = "Listening (" + LangLabel + ")"; return; }
                        Emit(text, u.Meta, u.Lang);
                        return;
                    }
                    // the final pass can differ slightly from the live ones: line it up on the words already sent
                    var words = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    int skip = AlignAfter(words, u.LastWords, u.Sent);
                    if (skip < words.Length) Emit(string.Join(" ", words, skip, words.Length - skip), u.Meta, u.Lang);
                    else Info = "Listening (" + LangLabel + ")";
                }
            });
        }

        // how many words of the final transcript correspond to the `sent` words already sent out
        static int AlignAfter(string[] final, string[] live, int sent)
        {
            if (sent <= 0) return 0;
            string lastSent = sent - 1 < live.Length ? Norm(live[sent - 1]) : "";
            // look for the last sent word near where it should be
            for (int d = 0; d <= 3; d++)
                foreach (int i in new[] { sent - 1 + d, sent - 1 - d })
                    if (i >= 0 && i < final.Length && Norm(final[i]) == lastSent) return i + 1;
            return Math.Min(sent, final.Length);
        }

        // remember the stretch's language: the one asked for, or the one Whisper detected (if it's sure enough)
        void Learn(Utterance u, Dictionary<string, object> r)
        {
            if (u.Lang.Length > 0) return;
            if (Fixed.Length > 0) { u.Lang = Fixed; return; }
            var lang = SpeechEngine.Str(r, "lang");
            double prob;
            double.TryParse(SpeechEngine.Str(r, "prob"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out prob);
            if (lang.Length > 0 && prob >= 0.5) u.Lang = lang;
        }

        void Emit(string text, string meta, string lang)
        {
            text = text.Trim();
            if (text.Length == 0) return;
            if (lang.Length > 0 && lang != lastSentLang) { lastSentLang = lang; EmitLanguage(lang, meta, 1); }
            Info = (lang.Length > 0 ? Languages.Name(lang) + ": " : "Heard: ") + text;
            EmitText(text, meta, lang);
        }

        // Whisper sometimes "hears" stock phrases in noise; drop them when that's all a short clip produced.
        static bool IsJunk(string text, double seconds)
        {
            if (text.Length == 0) return true;
            var norm = new string(text.ToLowerInvariant().Where(c => char.IsLetter(c) || c == ' ').ToArray()).Trim();
            if (norm.Length == 0) return true;
            return seconds < 3 && Hallucinations.Contains(norm);
        }
    }
    // ================================================================== text output
    // Writes every text message to a .txt log: one line each with time, metadata and the text.
    // A new file per day in Documents/Audio Nodes logs.
    class TextOutNode : Node
    {
        readonly Param typeIt;
        readonly StringBuilder session = new StringBuilder();   // what this node has written since the app opened

        public TextOutNode()
        {
            InKind = PortKind.Text; HasOutput = false;
            typeIt = Toggle("Also type into active app", false);
            Button("Open log", () => Open(LogFile()));
            Button("Open folder", () => Open(SaveNode.Folder));
        }

        public string Transcript { get { lock (session) return session.ToString().Trim(); } }

        public static string LogFile() { return Path.Combine(SaveNode.Folder, DateTime.Now.ToString("yyyy-MM-dd") + " text output.txt"); }

        static void Open(string path)
        {
            try
            {
                Directory.CreateDirectory(SaveNode.Folder);
                if (path.EndsWith(".txt") && !File.Exists(path)) File.WriteAllText(path, "", new UTF8Encoding(false));
                AppPaths.Open(path);
            }
            catch { }
        }

        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }

        public override bool BypassWhenOff { get { return false; } }
        public override void OnText(string text, string meta, string lang)
        {
            if (!Enabled) { Info = "Off: not logging"; return; }
            string clean = text.Replace("\r", " ").Replace("\n", " ").Trim();
            lock (session) session.Append(clean).Append(' ');
            try
            {
                Directory.CreateDirectory(SaveNode.Folder);
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\t" + (meta.Length > 0 ? meta : "(no metadata)") + "\t" + clean;
                lock (typeof(SaveNode)) File.AppendAllText(LogFile(), line + Environment.NewLine, new UTF8Encoding(false));
                Error = null; Info = "Logged: " + clean;
            }
            catch (Exception e) { Error = "Can't write log: " + e.Message; }
            if (typeIt.On && !TypeText(clean + " ")) Info = "Logged. Typing needs wtype, ydotool or xdotool installed";
        }

        // Types into whichever window has the keyboard. Linux has no single way to do that, so the usual tools
        // are tried in turn: wtype (Wayland), ydotool (anywhere, needs its service), xdotool (X11).
        static string typer;
        static bool TypeText(string s)
        {
            if (OperatingSystem.IsMacOS())
            {   // System Events types into the app in front (macOS asks to allow Audio Nodes under Accessibility)
                int code;
                Sh.Run(out code, "osascript", "-e", "on run argv", "-e", "tell application \"System Events\" to keystroke (item 1 of argv)", "-e", "end run", s);
                return code == 0;
            }
            var tools = typer != null ? new[] { typer } : new[] { "wtype", "ydotool", "xdotool" };
            foreach (var tool in tools)
            {
                int code;
                if (tool == "wtype") Sh.Run(out code, "wtype", "--", s);
                else if (tool == "ydotool") Sh.Run(out code, "ydotool", "type", "--", s);
                else Sh.Run(out code, "xdotool", "type", "--clearmodifiers", "--", s);
                if (code == 0) { typer = tool; return true; }
            }
            typer = null;
            return false;
        }
    }
}
