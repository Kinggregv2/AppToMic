// Recorder / instant replay (the same file on Windows: Recorder.cs in the repo root; keep it C# 5).
//   A (pink): video, B (blue): sound. Either may be left empty.
//   "Recording" on → off saves everything in between; "Save replay" saves the last N seconds.
// The picture is encoded all the time (while recording or while the replay length is above 0) by ffmpeg into
// 2-second pieces in a temporary folder; saving joins the pieces it needs (no second encode) and adds the
// sound, which is kept in memory for the replay and written to a file while recording.
// Sound only (nothing on A): saved as .wav, without ffmpeg.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace AppToMic
{
    class RecorderNode : Node
    {
        const int SegSec = 2;
        readonly Param recording, replayLen, saveReplay, folder, size, fps;

        // ---- sound: the last replayLen seconds, and the recording's own file
        readonly object audioLock = new object();
        float[] ring = new float[0]; long total; long lastBlockMs;   // total: sound frames ever received
        RecWav recWav; long recWavStartMs;

        // ---- picture
        volatile VideoFrame latest; long latestMs;
        readonly object videoLock = new object();
        System.Diagnostics.Process enc; Thread writer; volatile bool stopVideo;
        string segDir; long videoStartMs; int vw, vh; double vfps;
        volatile bool videoRunning;
        readonly HashSet<string> deleted = new HashSet<string>();

        bool wasRec, wasSave; long recStartMs;
        volatile string lastSaved = "";
        int busy;   // saves in progress

        public RecorderNode()
        {
            InKind = PortKind.Video; HasOutput = false; In2 = true; In2Kind = PortKind.Audio;
            recording = Toggle("Recording", false);
            replayLen = F("Replay length", 0, 300, 30, "s");
            saveReplay = Toggle("Save replay (switch on)", false);
            folder = Text("Folder", DefaultFolder());
            size = Choice("Picture size", () => new List<Option> { new Option("same", "Same as the video (up to 1080p)"), new Option("720", "720p"), new Option("480", "480p") }, "same", "Same as the video (up to 1080p)");
            fps = F("Frames per second", 10, 60, 30, "fps");
        }

        public override string[] Needs { get { return new[] { "ffmpeg" }; } }
        public override bool BypassWhenOff { get { return false; } }

        static string DefaultFolder()
        {
            string v = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            if (string.IsNullOrEmpty(v)) v = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrEmpty(v)) v = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(v, "Audio Nodes");
        }

        string Folder()
        {
            string f = folder.Key.Trim();
            if (f.Length == 0) f = DefaultFolder();
            if (f.StartsWith("~")) f = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + f.Substring(1);
            Directory.CreateDirectory(f);
            return f;
        }

        string NewName(string what, string ext) { return Path.Combine(Folder(), what + " " + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss") + ext); }

        public override void OnFrame(VideoFrame f, string meta) { latest = f; latestMs = Fx.Ms(); }

        bool HasVideo { get { return latest != null && Fx.Ms() - latestMs < 5000; } }

        // ---------------------------------------------------------------- every 10 ms (audio thread)
        public override void Process(float[] input, float[] output)
        {
            Array.Clear(output, 0, output.Length);
            int len = (int)Math.Round(replayLen.Value);
            lock (audioLock)
            {
                int want = (len + SegSec * 2 + 2) * SR * 2;
                if (ring.Length != want) { ring = new float[want]; total = 0; }
                var b = In2Buf; int n = b.Length;
                long pos = total * 2 % ring.Length;
                for (int i = 0; i < n; i++) ring[(pos + i) % ring.Length] = b[i];
                total += n / 2; lastBlockMs = Fx.Ms();
                if (recWav != null) recWav.Write(b, n);
            }

            bool rec = recording.On && Enabled;
            if (rec != wasRec)
            {
                wasRec = rec;
                if (rec) StartRecording(); else StopRecording();
            }
            bool save = saveReplay.On && Enabled;
            if (save && !wasSave)
            {
                if (!saveReplay.Wired) saveReplay.On = false;   // a click: ready for the next one
                if (len > 0) SaveReplay(len);
                else Error = "Set a replay length first";
            }
            wasSave = save && saveReplay.Wired;

            bool needVideo = (rec || len > 0) && HasVideo;
            if (needVideo && !videoRunning) { videoRunning = true; ThreadPool.QueueUserWorkItem(_ => StartVideo()); }
            else if (!needVideo && videoRunning && !rec && len == 0) { videoRunning = false; ThreadPool.QueueUserWorkItem(_ => StopVideo()); }

            if (Error == null || Error.StartsWith("Saved") || Error.StartsWith("Recording"))
                Info = (rec ? "● Recording " + Clock((Fx.Ms() - recStartMs) / 1000) : len > 0 ? "Keeping the last " + len + " s" : "Ready")
                       + (HasVideo ? " · picture + sound" : " · sound only") + (lastSaved.Length > 0 ? " · saved " + lastSaved : "");
        }

        static string Clock(long s) { return (s / 60) + ":" + (s % 60).ToString("00"); }

        // sound between two moments (Fx.Ms times), from memory; null if that much isn't kept
        float[] AudioBetween(long fromMs, long toMs)
        {
            lock (audioLock)
            {
                if (total == 0 || ring.Length == 0) return null;
                long endFrame = total - (lastBlockMs - toMs) * SR / 1000, startFrame = total - (lastBlockMs - fromMs) * SR / 1000;
                long kept = ring.Length / 2;
                startFrame = Math.Max(startFrame, Math.Max(0, total - kept)); endFrame = Math.Min(endFrame, total);
                if (endFrame <= startFrame) return null;
                var o = new float[(endFrame - startFrame) * 2];
                for (long i = 0; i < o.Length; i++) o[i] = ring[(startFrame * 2 + i) % ring.Length];
                return o;
            }
        }

        // ---------------------------------------------------------------- recording
        void StartRecording()
        {
            recStartMs = Fx.Ms();
            try
            {
                string tmp = Path.Combine(Path.GetTempPath(), "audionodes-rec-" + Guid.NewGuid().ToString("N") + ".wav");
                var w = new RecWav(tmp);
                // a few seconds from before the start, so the sound can be lined up with the first picture piece
                var pre = AudioBetween(recStartMs - (SegSec + 1) * 1000, recStartMs);
                lock (audioLock)
                {
                    if (pre != null) w.Write(pre, pre.Length);
                    recWav = w; recWavStartMs = recStartMs - (pre == null ? 0 : pre.Length / 2 * 1000L / SR);
                }
                Error = null;
            }
            catch (Exception e) { Error = "Recording: " + e.Message; }
        }

        void StopRecording()
        {
            RecWav w; long wavStart, from = recStartMs, to = Fx.Ms();
            lock (audioLock) { w = recWav; recWav = null; wavStart = recWavStartMs; }
            if (w == null) return;
            bool video = segDir != null && videoRunning;
            Interlocked.Increment(ref busy);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    w.Close();
                    if (!video)
                    {
                        string dest = NewName("Recording", ".wav");
                        // the sound file starts a little before the recording did: cut that off
                        RecWav.CopyFrom(w.Path, dest, (int)((from - wavStart) * SR / 1000));
                        Saved(dest);
                    }
                    else
                    {
                        Thread.Sleep((SegSec + 1) * 1000);   // let the last piece finish
                        string dest = NewName("Recording", ".mp4");
                        Join(from, to, w.Path, wavStart, dest);
                        Saved(dest);
                    }
                }
                catch (Exception e) { Error = "Recording: " + e.Message; }
                finally { try { File.Delete(w.Path); } catch { } Interlocked.Decrement(ref busy); }
            });
        }

        // ---------------------------------------------------------------- replay
        void SaveReplay(int seconds)
        {
            long to = Fx.Ms(), from = to - seconds * 1000L;
            bool video = segDir != null && videoRunning && HasVideo;
            Interlocked.Increment(ref busy);
            Info = "Saving the replay…";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string tmp = null;
                try
                {
                    if (!video)
                    {
                        var a = AudioBetween(from, to);
                        if (a == null) throw new Exception("no sound kept yet");
                        string dest = NewName("Replay", ".wav");
                        var w = new RecWav(dest); w.Write(a, a.Length); w.Close();
                        Saved(dest);
                        return;
                    }
                    Thread.Sleep((SegSec + 1) * 1000);   // the piece being encoded right now has to finish first
                    var segs = Segments().Where(s => s.EndMs > from && s.StartMs < to).ToList();
                    if (segs.Count == 0) throw new Exception("no picture kept yet");
                    var snd = AudioBetween(segs[0].StartMs, segs[segs.Count - 1].EndMs);
                    if (snd != null)
                    {
                        tmp = Path.Combine(Path.GetTempPath(), "audionodes-replay-" + Guid.NewGuid().ToString("N") + ".wav");
                        var w = new RecWav(tmp); w.Write(snd, snd.Length); w.Close();
                    }
                    string dest2 = NewName("Replay", ".mp4");
                    Mux(segs, tmp, 0, dest2);
                    Saved(dest2);
                }
                catch (Exception e) { Error = "Replay: " + e.Message; }
                finally { if (tmp != null) try { File.Delete(tmp); } catch { } Interlocked.Decrement(ref busy); }
            });
        }

        void Saved(string path) { lastSaved = Path.GetFileName(path); Error = null; }

        // ---------------------------------------------------------------- joining pieces
        class Seg { public string File; public long StartMs, EndMs; }

        // the finished pieces, from ffmpeg's list (times from the start of the stream)
        List<Seg> Segments()
        {
            var list = new List<Seg>();
            string dir = segDir; if (dir == null) return list;
            string csv = Path.Combine(dir, "list.csv");
            string[] lines;
            try { using (var fs = new FileStream(csv, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) using (var r = new StreamReader(fs)) lines = r.ReadToEnd().Split('\n'); }
            catch { return list; }
            foreach (var l in lines)
            {
                var p = l.Trim().Split(',');
                double a, b;
                if (p.Length < 3 || !double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out a) || !double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out b)) continue;
                string f = Path.Combine(dir, p[0]);
                if (!File.Exists(f)) continue;
                list.Add(new Seg { File = f, StartMs = videoStartMs + (long)(a * 1000), EndMs = videoStartMs + (long)(b * 1000) });
            }
            return list;
        }

        void Join(long from, long to, string wav, long wavStartMs, string dest)
        {
            var segs = Segments().Where(s => s.EndMs > from && s.StartMs < to).ToList();
            if (segs.Count == 0) throw new Exception("no picture was recorded");
            Mux(segs, wav, Math.Max(0, segs[0].StartMs - wavStartMs) / 1000.0, dest);
        }

        // pieces (copied, not encoded again) + sound from wav starting `skip` seconds in → dest
        void Mux(List<Seg> segs, string wav, double skip, string dest)
        {
            string listFile = Path.Combine(Path.GetTempPath(), "audionodes-join-" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(listFile, string.Join("\n", segs.Select(s => "file '" + s.File.Replace("\\", "/").Replace("'", "'\\''") + "'")) + "\n");
            try
            {
                var a = new List<string> { "-v", "error", "-y", "-f", "concat", "-safe", "0", "-i", listFile };
                if (wav != null) { a.AddRange(new[] { "-ss", skip.ToString("0.000", CultureInfo.InvariantCulture), "-i", wav, "-map", "0:v", "-map", "1:a", "-c:a", "aac", "-b:a", "192k", "-shortest" }); }
                a.AddRange(new[] { "-c:v", "copy", "-movflags", "+faststart", dest });
                string err = Run(a);
                if (err != null) throw new Exception(err);
            }
            finally { try { File.Delete(listFile); } catch { } }
        }

        static string Run(List<string> args)
        {
            var psi = new ProcessStartInfo(Installer.FfmpegExe, Quote(args)) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            using (var p = System.Diagnostics.Process.Start(psi))
            {
                string err = p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode == 0) return null;
                var last = err.Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).LastOrDefault();
                return "ffmpeg: " + (last ?? "exit code " + p.ExitCode);
            }
        }

        static string Quote(IEnumerable<string> args)
        {
            return string.Join(" ", args.Select(a => a.Length > 0 && a.IndexOfAny(new[] { ' ', '"', '\t' }) < 0 ? a : "\"" + a.Replace("\"", "\\\"") + "\""));
        }

        // ---------------------------------------------------------------- the picture encoder
        static string encoder;
        static string Encoder()
        {
            if (encoder != null) return encoder;
            string list = "";
            try
            {
                var psi = new ProcessStartInfo(Installer.FfmpegExe, "-hide_banner -encoders") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                using (var p = System.Diagnostics.Process.Start(psi)) { list = p.StandardOutput.ReadToEnd(); p.WaitForExit(); }
            }
            catch { }
            // libx264 where it's there (Fedora's ffmpeg-free has openh264 instead), else the plain MPEG-4 encoder
            encoder = list.Contains(" libx264 ") ? "libx264" : list.Contains(" libopenh264 ") ? "libopenh264" : "mpeg4";
            return encoder;
        }

        void StartVideo()
        {
            lock (videoLock)
            {
                if (enc != null) return;
                var f = latest; if (f == null) { videoRunning = false; return; }
                int w = f.W, h = f.H, maxH = size.Key == "720" ? 720 : size.Key == "480" ? 480 : 1080;
                if (h > maxH) { w = (int)((long)w * maxH / h); h = maxH; }
                if (w > 1920) { h = (int)((long)h * 1920 / w); w = 1920; }
                vw = Math.Max(2, w & ~1); vh = Math.Max(2, h & ~1); vfps = Math.Round(fps.Value);
                segDir = Path.Combine(Path.GetTempPath(), "audionodes-replay-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(segDir);
                deleted.Clear();
                string e = Encoder(), g = ((int)vfps).ToString();
                var a = new List<string> { "-v", "error", "-f", "rawvideo", "-pix_fmt", "bgra", "-s", vw + "x" + vh, "-framerate", g, "-i", "-", "-an", "-c:v", e };
                if (e == "libx264") a.AddRange(new[] { "-preset", "veryfast", "-crf", "21" });
                else if (e == "libopenh264") a.AddRange(new[] { "-b:v", "6M" });
                else a.AddRange(new[] { "-q:v", "3" });
                a.AddRange(new[] { "-pix_fmt", "yuv420p", "-g", g, "-force_key_frames", "expr:gte(t,n_forced*" + SegSec + ")",
                                   "-f", "segment", "-segment_time", SegSec.ToString(), "-segment_format", "mpegts",
                                   "-segment_list", Path.Combine(segDir, "list.csv"), "-segment_list_type", "csv", Path.Combine(segDir, "p%06d.ts") });
                try
                {
                    enc = System.Diagnostics.Process.Start(new ProcessStartInfo(Installer.FfmpegExe, Quote(a)) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true });
                    var p = enc;
                    p.ErrorDataReceived += (s, ev) => { if (!string.IsNullOrWhiteSpace(ev.Data) && !stopVideo) Error = "Recorder: " + ev.Data.Trim(); };
                    p.BeginErrorReadLine();
                }
                catch (Exception ex) { Error = "Recorder: ffmpeg couldn't start (" + ex.Message + ")"; videoRunning = false; enc = null; return; }
                stopVideo = false;
                writer = new Thread(WriteLoop) { IsBackground = true, Name = "recorder" };
                writer.Start();
            }
        }

        void StopVideo()
        {
            lock (videoLock)
            {
                stopVideo = true;
                var t = writer; writer = null; if (t != null) t.Join(2000);
                var p = enc; enc = null;
                if (p != null) { try { p.StandardInput.Close(); if (!p.WaitForExit(3000)) p.Kill(); } catch { } try { p.Dispose(); } catch { } }
                // wait for saves that still need the pieces
                for (int i = 0; i < 300 && Thread.VolatileRead(ref busy) > 0; i++) Thread.Sleep(100);
                var d = segDir; segDir = null;
                if (d != null) try { Directory.Delete(d, true); } catch { }
            }
        }

        // the pictures at an even pace (the last one again when none came in), and old pieces cleared away
        void WriteLoop()
        {
            var canvas = new VideoFrame(vw, vh); var bytes = canvas.Px;
            var sw = Stopwatch.StartNew(); long n = 0; VideoFrame shown = null; long lastClean = 0;
            Stream pipe;
            try { pipe = enc.StandardInput.BaseStream; } catch { return; }
            videoStartMs = Fx.Ms();
            while (!stopVideo)
            {
                long due = (long)(n * 1000.0 / vfps), wait = due - sw.ElapsedMilliseconds;
                if (wait > 0) { Thread.Sleep((int)Math.Min(wait, 20)); continue; }
                n++;
                var f = latest;
                if (f != null && f != shown) { shown = f; Frames.Place(f, canvas, "fit"); }
                try { pipe.Write(bytes, 0, bytes.Length); }
                catch (Exception e) { if (!stopVideo) Error = "Recorder: " + e.Message; return; }
                if (sw.ElapsedMilliseconds - lastClean > 5000) { lastClean = sw.ElapsedMilliseconds; Clean(); }
            }
        }

        // pieces neither the replay nor a running recording can still need
        void Clean()
        {
            long now = Fx.Ms(), keepFrom = now - ((long)replayLen.Value + SegSec * 2 + 5) * 1000;
            if (wasRec) keepFrom = Math.Min(keepFrom, recStartMs - (SegSec + 1) * 1000);
            if (Thread.VolatileRead(ref busy) > 0) return;
            foreach (var s in Segments())
                if (s.EndMs < keepFrom && deleted.Add(s.File)) try { File.Delete(s.File); } catch { }
        }

        public override void Stop()
        {
            if (wasRec) { wasRec = false; StopRecording(); }
            if (videoRunning) { videoRunning = false; ThreadPool.QueueUserWorkItem(_ => StopVideo()); }
        }
    }

    // 16-bit stereo 48 kHz WAV, written as it goes; the sizes in the header are filled in at Close
    class RecWav
    {
        public readonly string Path;
        readonly FileStream fs; long frames; byte[] buf = new byte[0];

        public RecWav(string path)
        {
            Path = path;
            fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            fs.Write(new byte[44], 0, 44);
        }

        public void Write(float[] stereo, int count)
        {
            if (buf.Length < count * 2) buf = new byte[count * 2];
            for (int i = 0; i < count; i++)
            {
                float v = stereo[i]; int s = (int)Math.Round((v > 1 ? 1 : v < -1 ? -1 : v) * 32767);
                buf[i * 2] = (byte)s; buf[i * 2 + 1] = (byte)(s >> 8);
            }
            fs.Write(buf, 0, count * 2);
            frames += count / 2;
        }

        public void Close()
        {
            long data = frames * 4;
            fs.Position = 0;
            var h = new BinaryWriter(fs, Encoding.ASCII);
            h.Write(Encoding.ASCII.GetBytes("RIFF")); h.Write((int)(36 + data)); h.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            h.Write(16); h.Write((short)1); h.Write((short)2); h.Write(Audio.RATE); h.Write(Audio.RATE * 4); h.Write((short)4); h.Write((short)16);
            h.Write(Encoding.ASCII.GetBytes("data")); h.Write((int)data);
            h.Flush(); fs.Dispose();
        }

        // copies a WAV this class wrote, leaving out its first skipFrames frames
        public static void CopyFrom(string src, string dest, int skipFrames)
        {
            using (var i = File.OpenRead(src))
            {
                long dataLen = Math.Max(0, i.Length - 44 - (long)Math.Max(0, skipFrames) * 4);
                var w = new RecWav(dest);
                i.Position = 44 + (i.Length - 44 - dataLen);
                var b = new byte[1 << 16]; int n;
                while ((n = i.Read(b, 0, b.Length)) > 0) { w.fs.Write(b, 0, n); w.frames += n / 4; }
                w.Close();
            }
        }
    }
}
