// Linux audio backend: PipeWire, reached through its PulseAudio-compatible server.
//   devices (mic in, speakers / virtual mic out) : libpulse-simple, in-process, blocking
//   one app's audio                              : a pw-record child whose inputs we link to the app's streams
//   lists, volumes, virtual microphones          : pactl / pw-dump / pw-link
// Replaces the Windows build's Interop.cs (WASAPI) and the capture/render workers of Engine.cs.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;

namespace AppToMic
{
    class DeviceInfo
    {
        public string Id, Name;
        public override string ToString() { return Name; }
    }

    class AppItem
    {
        public string ExeName, Label, Title;
        public int Pid;
        public bool Playing;
        public override string ToString()
        {
            string s = (Playing ? "♪  " : "") + Label;
            if (!string.IsNullOrEmpty(Title) && Title != Label)
                s += "  —  " + (Title.Length > 40 ? Title.Substring(0, 40) + "…" : Title);
            return s;
        }
    }

    // ------------------------------------------------------------------ running command-line tools
    static class Sh
    {
        // Runs a tool and returns what it printed (null if it isn't installed or failed).
        // LC_ALL=C: pactl's JSON is invalid under locales that write decimals with a comma (Czech, German, …).
        public static string Run(string file, params string[] args)
        {
            int code; return Run(out code, file, args);
        }

        public static string Run(out int exitCode, string file, params string[] args)
        {
            exitCode = -1;
            try
            {
                var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                foreach (var a in args) psi.ArgumentList.Add(a);
                psi.Environment["LC_ALL"] = "C";
                using (var p = Process.Start(psi))
                {
                    p.ErrorDataReceived += (s, e) => { };
                    p.BeginErrorReadLine();
                    string o = p.StandardOutput.ReadToEnd();
                    if (!p.WaitForExit(5000)) { try { p.Kill(); } catch { } return null; }
                    exitCode = p.ExitCode;
                    return o;
                }
            }
            catch { return null; }
        }

        // Same, but returns what the tool wrote to its error output (ffmpeg prints its listings there).
        public static string RunErr(string file, params string[] args)
        {
            try
            {
                var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                foreach (var a in args) psi.ArgumentList.Add(a);
                psi.Environment["LC_ALL"] = "C";
                using (var p = Process.Start(psi))
                {
                    p.OutputDataReceived += (s, e) => { };
                    p.BeginOutputReadLine();
                    string o = p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(5000)) { try { p.Kill(); } catch { } }
                    return o;
                }
            }
            catch { return null; }
        }

        public static JsonDocument Json(string file, params string[] args)
        {
            string o = Run(file, args);
            if (string.IsNullOrWhiteSpace(o)) return null;
            try { return JsonDocument.Parse(o); } catch { return null; }
        }

        public static string Str(this JsonElement e, string name)
        {
            JsonElement v;
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out v)) return null;
            return v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind == JsonValueKind.Null ? null : v.ToString();
        }

        public static int Int(this JsonElement e, string name, int def = -1)
        {
            string s = e.Str(name); int i;
            return s != null && int.TryParse(s, out i) ? i : def;
        }

        public static JsonElement Obj(this JsonElement e, string name)
        {
            JsonElement v;
            return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out v) ? v : default(JsonElement);
        }
    }

    // ------------------------------------------------------------------ libpulse-simple
    static class Pulse
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct SampleSpec { public int format; public uint rate; public byte channels; }

        [StructLayout(LayoutKind.Sequential)]
        public struct BufferAttr { public uint maxlength, tlength, prebuf, minreq, fragsize; }

        public const int PLAYBACK = 1, RECORD = 2, FLOAT32LE = 5;
        public const uint DEFAULT = uint.MaxValue;

        [DllImport("libpulse-simple.so.0")]
        public static extern IntPtr pa_simple_new(string server, string name, int dir, string dev, string streamName,
            ref SampleSpec ss, IntPtr map, ref BufferAttr attr, out int error);
        [DllImport("libpulse-simple.so.0")] public static extern void pa_simple_free(IntPtr s);
        [DllImport("libpulse-simple.so.0")] public static extern int pa_simple_write(IntPtr s, float[] data, UIntPtr bytes, out int error);
        [DllImport("libpulse-simple.so.0")] public static extern int pa_simple_read(IntPtr s, [Out] float[] data, UIntPtr bytes, out int error);
        [DllImport("libpulse.so.0")] static extern IntPtr pa_strerror(int error);

        public static string Error(int e)
        {
            try { return Marshal.PtrToStringUTF8(pa_strerror(e)) ?? ("error " + e); } catch { return "error " + e; }
        }

        // 48 kHz stereo float. latencyMs is how much audio the server keeps queued (playback) or hands over at once (record).
        public static IntPtr Open(int dir, string device, string streamName, int latencyMs)
        {
            var ss = new SampleSpec { format = FLOAT32LE, rate = Audio.RATE, channels = Audio.CHANNELS };
            uint bytes = (uint)(Audio.RATE * latencyMs / 1000 * Audio.CHANNELS * 4);
            var attr = new BufferAttr { maxlength = DEFAULT, tlength = bytes, prebuf = DEFAULT, minreq = DEFAULT, fragsize = bytes };
            int err;
            IntPtr s = pa_simple_new(null, "App to Mic", dir, string.IsNullOrEmpty(device) ? null : device, streamName, ref ss, IntPtr.Zero, ref attr, out err);
            if (s == IntPtr.Zero) throw new Exception("Couldn't open the audio device: " + Error(err));
            return s;
        }
    }

    // ------------------------------------------------------------------ devices, apps, virtual microphones
    static class Audio
    {
        public const int RENDER = 0, CAPTURE = 1;
        public const int RATE = 48000, CHANNELS = 2;
        public const string CableSink = "apptomic", CableSource = "apptomic_mic";

        // PipeWire schedules its own audio threads; ours only need to wake up on time.
        public static void BoostThread()
        {
            try { Thread.CurrentThread.Priority = ThreadPriority.Highest; } catch { }
        }

        public static List<DeviceInfo> GetDevices(int flow)
        {
            var list = new List<DeviceInfo>();
            using (var doc = Sh.Json("pactl", "-f", "json", "list", flow == RENDER ? "sinks" : "sources"))
            {
                if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Array) return list;
                foreach (var d in doc.RootElement.EnumerateArray())
                {
                    string name = d.Str("name");
                    if (string.IsNullOrEmpty(name)) continue;
                    // a ".monitor" source is what a playback device is playing, not a microphone
                    if (flow == CAPTURE && name.EndsWith(".monitor", StringComparison.Ordinal)) continue;
                    list.Add(new DeviceInfo { Id = name, Name = d.Str("description") ?? name });
                }
            }
            return list;
        }

        public static string GetDefaultDeviceId(int flow)
        {
            string o = Sh.Run("pactl", flow == RENDER ? "get-default-sink" : "get-default-source");
            return o == null ? "" : o.Trim();
        }

        // our own virtual devices: "apptomic", "apptomic_mic", "apptomic2", "apptomic.monitor", …
        public static bool IsOurs(string device) { return device != null && device.StartsWith(CableSink, StringComparison.Ordinal); }

        // The microphone other apps normally get. On a machine with no real microphone the desktop may make our
        // virtual one the default; recording that would feed our output back into itself, so it's never returned:
        // the first real microphone is, or "" when there is none.
        public static string RealDefaultSource()
        {
            string def = GetDefaultDeviceId(CAPTURE);
            if (def.Length > 0 && !def.StartsWith("@") && !IsOurs(def)) return def;   // "@DEFAULT_SOURCE@": the server knows none
            var real = GetDevices(CAPTURE).FirstOrDefault(d => !IsOurs(d.Id));
            return real == null ? "" : real.Id;
        }

        // The playback side of the virtual microphone (created on first use). What is played into it
        // comes out of the "AppToMic-Microphone" that other apps can pick as their mic.
        public static DeviceInfo FindCableInput()
        {
            try
            {
                var devs = GetDevices(RENDER);
                var d = devs.FirstOrDefault(x => x.Id == CableSink);
                if (d != null) return d;
                if (!CreateCable(CableSink, CableSource, "AppToMic")) return null;
                return GetDevices(RENDER).FirstOrDefault(x => x.Id == CableSink);
            }
            catch { return null; }
        }

        // ---- virtual cables. The first one ("apptomic") always exists; more can be added for "App output" nodes.
        // They disappear when the audio server restarts, so their names are kept in cables.txt and recreated on start.
        static readonly string CablesFile = Path.Combine(AppPaths.Config, "cables.txt");
        public static string SourceOf(string sink) { return sink + "_mic"; }
        static string LabelOf(string sink) { return sink == CableSink ? "AppToMic" : "AppToMic-" + sink.Substring(CableSink.Length); }

        public static List<string> CableNames()
        {
            var names = new List<string> { CableSink };
            try
            {
                if (File.Exists(CablesFile))
                    foreach (var l in File.ReadAllLines(CablesFile))
                    {
                        string n = l.Trim();
                        if (n.StartsWith(CableSink, StringComparison.Ordinal) && n.All(ch => char.IsLetterOrDigit(ch)) && !names.Contains(n)) names.Add(n);
                    }
            }
            catch { }
            return names;
        }

        static void SaveCableNames(List<string> names)
        {
            try { Directory.CreateDirectory(AppPaths.Config); File.WriteAllLines(CablesFile, names); } catch { }
        }

        // Create whichever cables are missing. Returns false if one couldn't be made (no PipeWire / PulseAudio server?).
        public static bool EnsureCables()
        {
            bool ok = true;
            var have = new HashSet<string>(GetDevices(RENDER).Select(d => d.Id));
            foreach (var n in CableNames())
                if (!have.Contains(n) && !CreateCable(n, SourceOf(n), LabelOf(n))) ok = false;
            return ok;
        }

        public static string AddCable()
        {
            var names = CableNames();
            int i = 2; while (names.Contains(CableSink + i)) i++;
            string name = CableSink + i;
            if (!CreateCable(name, SourceOf(name), LabelOf(name))) return null;
            names.Add(name); SaveCableNames(names);
            return name;
        }

        public static void RemoveCable(string sink)
        {
            if (sink == CableSink) return;
            string o = Sh.Run("pactl", "list", "short", "modules") ?? "";
            foreach (var line in o.Split('\n'))
            {
                var parts = line.Split('\t');
                if (parts.Length < 3) continue;
                var args = parts[2].Split(' ');
                if (args.Contains("sink_name=" + sink) || args.Contains("source_name=" + SourceOf(sink))) Sh.Run("pactl", "unload-module", parts[0]);
            }
            var names = CableNames(); names.Remove(sink); SaveCableNames(names);
        }

        // Every cable that currently exists: Key "sink|source" (we play into the sink, an app records the source).
        public static List<Option> CablePairs()
        {
            var sinks = GetDevices(RENDER); var sources = GetDevices(CAPTURE);
            var list = new List<Option>();
            foreach (var n in CableNames())
                if (sinks.Any(d => d.Id == n) && sources.Any(d => d.Id == SourceOf(n)))
                    list.Add(new Option(n + "|" + SourceOf(n), LabelOf(n)));
            return list;
        }

        // ---- apps that are recording (using a microphone)
        public class RecStream
        {
            public int Index, Pid, SourceIndex; public string Binary, Name;
        }

        public static List<RecStream> GetRecorders()
        {
            var list = new List<RecStream>();
            int self = Environment.ProcessId;
            using (var doc = Sh.Json("pactl", "-f", "json", "list", "source-outputs"))
            {
                if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Array) return list;
                foreach (var s in doc.RootElement.EnumerateArray())
                {
                    var p = s.Obj("properties");
                    var r = new RecStream
                    {
                        Index = s.Int("index"), SourceIndex = s.Int("source"),
                        Pid = p.Int("application.process.id", 0),
                        Binary = p.Str("application.process.binary") ?? "",
                        Name = p.Str("application.name") ?? ""
                    };
                    if (r.Pid == self || r.Name == "App to Mic" || r.Binary == "pw-record" || r.Binary == "pw-cat") continue;
                    if (r.Binary.Length == 0) r.Binary = r.Name;
                    if (r.Binary.Length == 0) continue;
                    list.Add(r);
                }
            }
            return list;
        }

        static int SourceIndex(string name)
        {
            using (var doc = Sh.Json("pactl", "-f", "json", "list", "sources"))
            {
                if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Array) return -1;
                foreach (var d in doc.RootElement.EnumerateArray()) if (d.Str("name") == name) return d.Int("index");
            }
            return -1;
        }

        static readonly Dictionary<int, int> movedFrom = new Dictionary<int, int>();   // recording stream → the source it was on

        // Make every recording stream of a program use `source` as its microphone (null: back to the default one).
        // Returns how many streams the program has.
        public static int SetAppMicrophone(string binary, string source)
        {
            var recs = GetRecorders().Where(r => string.Equals(r.Binary, binary, StringComparison.OrdinalIgnoreCase)).ToList();
            if (recs.Count == 0) return 0;
            if (source == null)
            {
                // back to the normal microphone; with no real one, to where each stream was before we moved it
                string normal = RealDefaultSource();
                foreach (var r in recs)
                {
                    int was;
                    lock (movedFrom) { if (!movedFrom.TryGetValue(r.Index, out was)) was = -1; movedFrom.Remove(r.Index); }
                    string to = normal.Length > 0 ? normal : was >= 0 ? was.ToString() : "@DEFAULT_SOURCE@";
                    Sh.Run("pactl", "move-source-output", r.Index.ToString(), to);
                }
                return recs.Count;
            }
            int want = SourceIndex(source);
            foreach (var r in recs)
            {
                if (r.SourceIndex == want) continue;
                lock (movedFrom) movedFrom[r.Index] = r.SourceIndex;
                Sh.Run("pactl", "move-source-output", r.Index.ToString(), source);
            }
            return recs.Count;
        }

        // A null sink plus a source fed from it. Lives until the audio server restarts (it is recreated on start).
        public static bool CreateCable(string sink, string source, string label)
        {
            int code;
            Sh.Run(out code, "pactl", "load-module", "module-null-sink", "sink_name=" + sink,
                "sink_properties=device.description=" + label + "-Output", "channel_map=front-left,front-right", "rate=" + RATE);
            if (code != 0) return false;
            Sh.Run(out code, "pactl", "load-module", "module-remap-source", "master=" + sink + ".monitor", "source_name=" + source,
                "source_properties=device.description=" + label + "-Microphone", "channel_map=front-left,front-right");
            return code == 0;
        }

        // One stream an app is playing.
        public class AppStream
        {
            public int Index, Pid; public string Binary, Name, Media; public bool Corked;
            public int Volume = -1;   // raw volume of its first channel (65536 = 100 %), -1 if unknown
        }

        public static List<AppStream> GetAppStreams()
        {
            var list = new List<AppStream>();
            int self = Environment.ProcessId;
            using (var doc = Sh.Json("pactl", "-f", "json", "list", "sink-inputs"))
            {
                if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Array) return list;
                foreach (var s in doc.RootElement.EnumerateArray())
                {
                    var p = s.Obj("properties");
                    var a = new AppStream
                    {
                        Index = s.Int("index"),
                        Pid = p.Int("application.process.id", 0),
                        Binary = p.Str("application.process.binary") ?? "",
                        Name = p.Str("application.name") ?? "",
                        Media = p.Str("media.name") ?? "",
                        Corked = string.Equals(s.Str("corked"), "true", StringComparison.OrdinalIgnoreCase)
                    };
                    var vol = s.Obj("volume");
                    if (vol.ValueKind == JsonValueKind.Object)
                        foreach (var ch in vol.EnumerateObject()) { a.Volume = ch.Value.Int("value"); break; }
                    if (a.Pid == self || a.Name == "App to Mic") continue;   // our own outputs
                    if (a.Binary.Length == 0) a.Binary = a.Name;
                    if (a.Binary.Length == 0) continue;
                    list.Add(a);
                }
            }
            return list;
        }

        // One entry per program that has an audio stream open.
        public static List<AppItem> FindApps()
        {
            var items = new List<AppItem>();
            foreach (var g in GetAppStreams().GroupBy(s => s.Binary, StringComparer.OrdinalIgnoreCase))
            {
                var best = g.OrderBy(s => s.Corked).First();
                items.Add(new AppItem
                {
                    ExeName = g.Key,
                    Pid = best.Pid,
                    Playing = !best.Corked,
                    Label = best.Name.Length > 0 ? best.Name : g.Key,
                    Title = best.Media.Length > 0 ? best.Media : null
                });
            }
            return items.OrderByDescending(i => i.Playing).ThenBy(i => i.Label, StringComparer.OrdinalIgnoreCase).ToList();
        }

        // Raw volume (65536 = 100 %) of one app stream; the Linux counterpart of Windows' per-app session volume.
        public static void SetStreamVolume(int index, int raw)
        {
            Sh.Run("pactl", "set-sink-input-volume", index.ToString(), Math.Max(0, raw).ToString());
        }
    }

    // ------------------------------------------------------------------ capture thread (an app or a microphone)
    class CaptureWorker
    {
        public readonly Ring Ring = new Ring(Audio.RATE);
        public volatile string Error;
        public volatile float Boost = 1;   // app capture: undoes the volume reduction used to keep the app out of your headphones
        public volatile string Binary;     // app capture: also follow this program name (its process id changes when it restarts)
        readonly int pid; readonly string deviceId;
        Thread thread, linker; volatile bool stop;
        Process child;
        static int serial;

        public CaptureWorker(int pid, string deviceId) { this.pid = pid; this.deviceId = deviceId; }

        public void Start()
        {
            thread = new Thread(pid > 0 ? (ThreadStart)RunApp : RunDevice) { IsBackground = true, Name = "capture" };
            thread.Start();
        }

        public void Stop()
        {
            stop = true;
            var c = child;
            if (c != null) try { c.Kill(); } catch { }
            if (thread != null) thread.Join(2000);
            if (linker != null) linker.Join(2000);
        }

        void RunDevice()
        {
            Audio.BoostThread();
            IntPtr s = IntPtr.Zero;
            try
            {
                s = Pulse.Open(Pulse.RECORD, deviceId, "Microphone", 10);
                float[] f = new float[Engine.BLOCK * 2];
                while (!stop)
                {
                    int err;
                    if (Pulse.pa_simple_read(s, f, (UIntPtr)(f.Length * 4), out err) < 0) throw new Exception(Pulse.Error(err));
                    Ring.Write(f, Engine.BLOCK);
                }
            }
            catch (Exception e) { if (!stop) Error = e.Message; }
            finally { if (s != IntPtr.Zero) Pulse.pa_simple_free(s); }
        }

        // pw-record makes a capture node that is connected to nothing; the linker thread then wires
        // every stream of the app into it. The app keeps playing wherever it was playing.
        void RunApp()
        {
            Audio.BoostThread();
            string node = "apptomic-capture-" + Environment.ProcessId + "-" + Interlocked.Increment(ref serial);
            try
            {
                var psi = new ProcessStartInfo("pw-record") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                foreach (var a in new[] { "--target", "0", "--rate", Audio.RATE.ToString(), "--channels", "2", "--format", "f32", "--raw",
                    "--latency", "10ms", "-P", "{ node.name=" + node + " node.description=\"App to Mic capture\" media.name=\"App to Mic capture\" }", "-" })
                    psi.ArgumentList.Add(a);
                child = Process.Start(psi);
                child.ErrorDataReceived += (s, e) => { };
                child.BeginErrorReadLine();
                linker = new Thread(() => LinkLoop(node)) { IsBackground = true, Name = "capture-link" };
                linker.Start();

                var stream = child.StandardOutput.BaseStream;
                byte[] b = new byte[Engine.BLOCK * 8];
                float[] f = new float[Engine.BLOCK * 2];
                int have = 0;
                while (!stop)
                {
                    int got = stream.Read(b, have, b.Length - have);
                    if (got <= 0) break;
                    have += got;
                    int frames = have / 8;
                    if (frames == 0) continue;
                    Buffer.BlockCopy(b, 0, f, 0, frames * 8);
                    int rest = have - frames * 8;
                    if (rest > 0) Buffer.BlockCopy(b, frames * 8, b, 0, rest);
                    have = rest;
                    float g = Boost;
                    if (g != 1)
                    {
                        // A turned-down app can't exceed AppMute.Level. Louder means a stream that
                        // hasn't been turned down yet: don't boost it (that would be deafening).
                        float pk = 0; int n = frames * 2;
                        for (int i = 0; i < n; i++) { float a = Math.Abs(f[i]); if (a > pk) pk = a; }
                        if (pk > AppMute.Level * 1.5f) g = 1;
                        for (int i = 0; i < n; i++) f[i] *= g;
                    }
                    Ring.Write(f, frames);
                }
                if (!stop) Error = "The capture stopped (is PipeWire running?).";
            }
            catch (Exception e) { if (!stop) Error = e is System.ComponentModel.Win32Exception ? "pw-record wasn't found. Install the pipewire package." : e.Message; }
            finally
            {
                var c = child; child = null;
                if (c != null) { try { if (!c.HasExited) c.Kill(); } catch { } c.Dispose(); }
            }
        }

        void LinkLoop(string node)
        {
            while (!stop)
            {
                try { LinkOnce(node); } catch { }
                for (int i = 0; i < 10 && !stop; i++) Thread.Sleep(100);
            }
        }

        void LinkOnce(string node)
        {
            using (var doc = Sh.Json("pw-dump"))
            {
                if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Array) return;
                int me = -1; string bin = Binary;
                var sources = new HashSet<int>();
                foreach (var o in doc.RootElement.EnumerateArray())
                {
                    if (o.Str("type") != "PipeWire:Interface:Node") continue;
                    var p = o.Obj("info").Obj("props");
                    if (p.Str("node.name") == node) { me = o.Int("id"); continue; }
                    if (p.Str("media.class") != "Stream/Output/Audio") continue;
                    if (p.Int("application.process.id", 0) == pid ||
                        (!string.IsNullOrEmpty(bin) && string.Equals(p.Str("application.process.binary"), bin, StringComparison.OrdinalIgnoreCase)))
                        sources.Add(o.Int("id"));
                }
                if (me < 0 || sources.Count == 0) return;

                var mine = new Dictionary<string, int>();                 // channel -> our input port
                var theirs = new List<KeyValuePair<int, string>>();      // an app's output port, its channel
                var linked = new HashSet<long>();
                foreach (var o in doc.RootElement.EnumerateArray())
                {
                    string type = o.Str("type");
                    var info = o.Obj("info");
                    if (type == "PipeWire:Interface:Port")
                    {
                        var p = info.Obj("props");
                        int owner = p.Int("node.id");
                        string ch = p.Str("audio.channel") ?? "";
                        string dir = info.Str("direction");
                        if (owner == me && dir == "input") mine[ch] = o.Int("id");
                        else if (sources.Contains(owner) && dir == "output") theirs.Add(new KeyValuePair<int, string>(o.Int("id"), ch));
                    }
                    else if (type == "PipeWire:Interface:Link")
                        linked.Add(((long)info.Int("output-port-id") << 32) | (uint)info.Int("input-port-id"));
                }
                foreach (var t in theirs)
                {
                    // stereo goes left to left and right to right; anything else (mono, surround extras) goes to both
                    var targets = new List<int>();
                    int port;
                    if ((t.Value == "FL" || t.Value == "FR") && mine.TryGetValue(t.Value, out port)) targets.Add(port);
                    else if (t.Value == "MONO" || t.Value == "FC" || t.Value == "") targets.AddRange(mine.Values);
                    foreach (int to in targets)
                        if (!linked.Contains(((long)t.Key << 32) | (uint)to))
                            Sh.Run("pw-link", t.Key.ToString(), to.ToString());
                }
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
            thread.Start();
        }

        public void Stop() { stop = true; if (thread != null) thread.Join(2000); }

        void Run()
        {
            Audio.BoostThread();
            IntPtr s = IntPtr.Zero;
            // The first output to open becomes the clock: the server only takes a block when the device
            // needs one, so a blocking write paces the whole graph.
            bool master = Engine.TryClaimClock(this);
            try
            {
                const int latencyMs = 40;
                s = Pulse.Open(Pulse.PLAYBACK, deviceId, "Output", latencyMs);
                BufFrames = Audio.RATE * latencyMs / 1000;
                const int B = Engine.BLOCK;
                float[] f = new float[B * 2];
                bool primed = false;
                int prime = B * 2, maxQueue = Audio.RATE * 60 / 1000;
                while (!stop)
                {
                    if (!master) master = Engine.TryClaimClock(this);   // previous clock output went away
                    int n;
                    if (master)
                    {
                        for (int guard = 0; Ring.Count < B && !stop && guard < 20; guard++) Engine.ProduceBlock();
                        n = Ring.Read(f, B);
                    }
                    else
                    {
                        int queued = Ring.Count;
                        if (queued > maxQueue) { Ring.Skip(queued - prime); queued = prime; Skips++; }   // drifted behind: catch up
                        if (!primed && queued >= prime) primed = true;
                        n = primed ? Ring.Read(f, B) : 0;
                        if (primed && n == 0) { Underruns++; primed = false; }
                    }
                    Events++; if (n < B) Short++;
                    if (n < B) Array.Clear(f, n * 2, (B - n) * 2);   // silence keeps the device (and this loop) on time
                    int err;
                    if (Pulse.pa_simple_write(s, f, (UIntPtr)(B * 8), out err) < 0) throw new Exception(Pulse.Error(err));
                }
            }
            catch (Exception e) { if (!stop) Error = e.Message; }
            finally
            {
                Engine.ReleaseClock(this);
                if (s != IntPtr.Zero) Pulse.pa_simple_free(s);
            }
        }
    }
}
