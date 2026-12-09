// Audio file input: plays an mp3 / wav / m4a / flac / ogg / … (anything ffmpeg can read) into the graph.
// The file is decoded once into memory by an ffmpeg child process (48 kHz stereo float), then played from there.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace AppToMic
{
    static class MediaFile
    {
        // Decode a whole file to 48 kHz stereo float. progressSeconds is told how far it has got.
        public static float[] Decode(string path, Action<double> progressSeconds)
        {
            var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            var args = new List<string> { "-v", "error", "-nostdin", "-i", path, "-vn", "-map", "0:a:0" };
            Ffmpeg.AddStereo(args, path);
            args.AddRange(new[] { "-f", "f32le", "-ar", Audio.RATE.ToString(), "-" });
            foreach (var a in args) psi.ArgumentList.Add(a);
            Process p;
            try { p = Process.Start(psi); }
            catch (System.ComponentModel.Win32Exception) { throw new Exception("ffmpeg isn't installed"); }
            using (p)
            {
                string err = "";
                p.ErrorDataReceived += (s, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) err = e.Data.Trim(); };
                p.BeginErrorReadLine();
                var chunks = new List<float[]>();
                long total = 0;
                var stream = p.StandardOutput.BaseStream;
                byte[] b = new byte[1 << 16];
                int have = 0;
                while (true)
                {
                    int got = stream.Read(b, have, b.Length - have);
                    if (got <= 0) break;
                    have += got;
                    int n = have / 8 * 2;                 // whole frames only
                    if (n == 0) continue;
                    var f = new float[n];
                    Buffer.BlockCopy(b, 0, f, 0, n * 4);
                    chunks.Add(f); total += n;
                    int rest = have - n * 4;
                    if (rest > 0) Buffer.BlockCopy(b, n * 4, b, 0, rest);
                    have = rest;
                    if (progressSeconds != null) progressSeconds(total / 2.0 / Audio.RATE);
                }
                p.WaitForExit();
                if (total == 0) throw new Exception(err.Length > 0 ? err : "no sound in this file");
                var all = new float[total];
                long at = 0;
                foreach (var c in chunks) { Array.Copy(c, 0, all, at, c.Length); at += c.Length; }
                return all;
            }
        }
    }

    // ---------------------------------------------------------------- the node
    class AudioFileNode : Node
    {
        public override string[] Needs { get { return new[] { "ffmpeg" }; } }
        readonly Param file, playing, loop;
        volatile float[] audio;          // 48 kHz stereo, decoded
        string loadedPath = "";
        int pos;                          // frame position

        public AudioFileNode()
        {
            HasInput = false;
            file = Text("File", "(no file)");
            file.OnChanged = Load;
            Button("Choose file…", Choose);
            playing = Toggle("Playing", true);
            loop = Toggle("Loop", true);
            Button("Restart", () => { pos = 0; playing.On = true; });
        }

        public override string SourceMeta { get { return "File: " + (file.Key.Length > 0 ? Path.GetFileName(file.Key) : "none"); } }

        // green input: off → on plays the file from the start; on → off mutes it (the graph does that)
        public override void OnEnableChanged(bool on) { if (on) { pos = 0; playing.On = true; } }
        public override void Loaded() { Load(); }

        void Choose()
        {
            Ui.PickFile("Choose an audio file", "Audio files", new[] { "*.mp3", "*.wav", "*.m4a", "*.aac", "*.wma", "*.flac", "*.ogg", "*.opus", "*.mp4" }, path =>
            {
                file.Key = path;
                pos = 0;
                Load();
            });
        }

        void Load()
        {
            string path = file.Key.Trim();
            if (path == loadedPath && audio != null) return;
            loadedPath = path; audio = null; pos = 0;
            if (path.Length == 0) { Info = null; Error = null; return; }
            if (!File.Exists(path)) { Error = "File not found: " + Path.GetFileName(path); return; }
            Error = null; Info = "Loading " + Path.GetFileName(path) + "…";
            var th = new Thread(() =>
            {
                try
                {
                    var a = MediaFile.Decode(path, s => { Info = "Loading " + Path.GetFileName(path) + "… " + Time(s); });
                    if (loadedPath == path) audio = a;
                }
                catch (Exception e) { if (loadedPath == path) Error = "Can't read this file (" + e.Message.Trim() + ")"; }
            }) { IsBackground = true, Name = "audio-file" };
            th.Start();
        }

        static string Time(double s) { var t = TimeSpan.FromSeconds(s); return (int)t.TotalMinutes + ":" + t.Seconds.ToString("00"); }

        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            var a = audio;
            if (a == null) return;
            int frames = a.Length / 2;
            if (playing.On && frames > 0)
            {
                for (int i = 0; i < B; i++)
                {
                    if (pos >= frames)
                    {
                        if (loop.On) pos = 0;
                        else { playing.On = false; pos = 0; break; }
                    }
                    output[2 * i] = a[2 * pos]; output[2 * i + 1] = a[2 * pos + 1];
                    pos++;
                }
            }
            Info = Path.GetFileName(loadedPath) + "  " + Time(pos / (double)SR) + " / " + Time(frames / (double)SR) + (playing.On ? "" : "  (paused)");
        }
    }
}
