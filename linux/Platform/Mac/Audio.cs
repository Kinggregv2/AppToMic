// macOS audio backend: Core Audio, called directly (no extra programs or drivers of our own).
//   devices (mic in, speakers / virtual mic out) : Audio Queues, which also convert to and from 48 kHz stereo
//   one app's audio                              : a process tap (macOS 14.4+) in a private aggregate device
//   the virtual microphone                       : BlackHole (existential.audio), the Mac counterpart of VB-CABLE:
//                                                  Audio Nodes plays into it, other apps pick it as their microphone
// Built instead of Platform/Audio.cs when the target is macOS (see AppToMic.csproj); same classes and methods.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace AppToMic
{
    // ------------------------------------------------------------------ Core Audio / Core Foundation / Objective-C
    static class CA
    {
        const string CoreAudio = "/System/Library/Frameworks/CoreAudio.framework/CoreAudio";
        const string Toolbox = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";
        const string CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        const string ObjC = "/usr/lib/libobjc.A.dylib";

        public static uint Code(string s) { return ((uint)s[0] << 24) | ((uint)s[1] << 16) | ((uint)s[2] << 8) | s[3]; }

        public const uint SystemObject = 1;   // kAudioObjectSystemObject
        public static readonly uint Global = Code("glob"), Input = Code("inpt"), Output = Code("outp");

        [StructLayout(LayoutKind.Sequential)]
        public struct Address { public uint Selector, Scope, Element; }

        [StructLayout(LayoutKind.Sequential)]
        public struct Format   // AudioStreamBasicDescription
        {
            public double SampleRate;
            public uint FormatID, FormatFlags, BytesPerPacket, FramesPerPacket, BytesPerFrame, ChannelsPerFrame, BitsPerChannel, Reserved;
        }

        // 48 kHz, stereo, 32-bit float, interleaved: what the graph works in
        public static Format Float48()
        {
            return new Format { SampleRate = Audio.RATE, FormatID = Code("lpcm"), FormatFlags = 1 | 8 /* float, packed */,
                BytesPerPacket = 8, FramesPerPacket = 1, BytesPerFrame = 8, ChannelsPerFrame = 2, BitsPerChannel = 32 };
        }

        [DllImport(CoreAudio)] public static extern int AudioObjectGetPropertyDataSize(uint obj, ref Address a, uint qSize, IntPtr q, out uint size);
        [DllImport(CoreAudio)] public static extern int AudioObjectGetPropertyData(uint obj, ref Address a, uint qSize, IntPtr q, ref uint size, IntPtr data);
        [DllImport(CoreAudio)] public static extern int AudioHardwareCreateProcessTap(IntPtr description, out uint tap);
        [DllImport(CoreAudio)] public static extern int AudioHardwareDestroyProcessTap(uint tap);
        [DllImport(CoreAudio)] public static extern int AudioHardwareCreateAggregateDevice(IntPtr description, out uint device);
        [DllImport(CoreAudio)] public static extern int AudioHardwareDestroyAggregateDevice(uint device);

        public delegate int IOProc(uint device, IntPtr now, IntPtr input, IntPtr inputTime, IntPtr output, IntPtr outputTime, IntPtr client);
        [DllImport(CoreAudio)] public static extern int AudioDeviceCreateIOProcID(uint device, IOProc proc, IntPtr client, out IntPtr id);
        [DllImport(CoreAudio)] public static extern int AudioDeviceDestroyIOProcID(uint device, IntPtr id);
        [DllImport(CoreAudio)] public static extern int AudioDeviceStart(uint device, IntPtr id);
        [DllImport(CoreAudio)] public static extern int AudioDeviceStop(uint device, IntPtr id);

        public delegate void InputCallback(IntPtr user, IntPtr queue, IntPtr buffer, IntPtr startTime, uint packets, IntPtr descriptions);
        public delegate void OutputCallback(IntPtr user, IntPtr queue, IntPtr buffer);
        [DllImport(Toolbox)] public static extern int AudioQueueNewInput(ref Format f, InputCallback cb, IntPtr user, IntPtr runLoop, IntPtr mode, uint flags, out IntPtr queue);
        [DllImport(Toolbox)] public static extern int AudioQueueNewOutput(ref Format f, OutputCallback cb, IntPtr user, IntPtr runLoop, IntPtr mode, uint flags, out IntPtr queue);
        [DllImport(Toolbox)] public static extern int AudioQueueAllocateBuffer(IntPtr queue, uint bytes, out IntPtr buffer);
        [DllImport(Toolbox)] public static extern int AudioQueueEnqueueBuffer(IntPtr queue, IntPtr buffer, uint descriptions, IntPtr d);
        [DllImport(Toolbox)] public static extern int AudioQueueStart(IntPtr queue, IntPtr startTime);
        [DllImport(Toolbox)] public static extern int AudioQueueStop(IntPtr queue, [MarshalAs(UnmanagedType.I1)] bool immediate);
        [DllImport(Toolbox)] public static extern int AudioQueueDispose(IntPtr queue, [MarshalAs(UnmanagedType.I1)] bool immediate);
        [DllImport(Toolbox)] public static extern int AudioQueueSetProperty(IntPtr queue, uint id, ref IntPtr value, uint size);

        // AudioQueueBuffer: capacity (uint), data (pointer), size in bytes (uint), …
        public static IntPtr BufData(IntPtr b) { return Marshal.ReadIntPtr(b, 8); }
        public static int BufBytes(IntPtr b) { return Marshal.ReadInt32(b, 16); }
        public static void SetBufBytes(IntPtr b, int n) { Marshal.WriteInt32(b, 16, n); }

        [DllImport(CF)] static extern IntPtr CFStringCreateWithCString(IntPtr alloc, [MarshalAs(UnmanagedType.LPUTF8Str)] string s, uint encoding);
        [DllImport(CF)] static extern long CFStringGetLength(IntPtr s);
        [DllImport(CF)] [return: MarshalAs(UnmanagedType.I1)] static extern bool CFStringGetCString(IntPtr s, byte[] buffer, long size, uint encoding);   // Boolean: one byte
        [DllImport(CF)] public static extern void CFRelease(IntPtr o);
        [DllImport(CF)] static extern IntPtr CFDictionaryCreateMutable(IntPtr alloc, long capacity, IntPtr keyCallbacks, IntPtr valueCallbacks);
        [DllImport(CF)] static extern void CFDictionarySetValue(IntPtr d, IntPtr key, IntPtr value);
        [DllImport(CF)] static extern IntPtr CFArrayCreate(IntPtr alloc, IntPtr[] values, long count, IntPtr callbacks);
        const uint UTF8 = 0x08000100;

        static IntPtr cf;
        static IntPtr CFSymbol(string name)   // the address of an exported constant
        {
            if (cf == IntPtr.Zero) cf = NativeLibrary.Load(CF);
            return NativeLibrary.GetExport(cf, name);
        }

        public static IntPtr Str(string s) { return CFStringCreateWithCString(IntPtr.Zero, s, UTF8); }
        public static string Text(IntPtr s)
        {
            if (s == IntPtr.Zero) return "";
            long n = CFStringGetLength(s) * 4 + 1;
            var b = new byte[n];
            if (!CFStringGetCString(s, b, n, UTF8)) return "";
            int end = global::System.Array.IndexOf(b, (byte)0);
            return Encoding.UTF8.GetString(b, 0, end < 0 ? b.Length : end);
        }
        public static IntPtr True { get { return Marshal.ReadIntPtr(CFSymbol("kCFBooleanTrue")); } }
        public static IntPtr False { get { return Marshal.ReadIntPtr(CFSymbol("kCFBooleanFalse")); } }

        // a CFDictionary of string keys; the values are retained by it (release the parts after making it)
        public static IntPtr Dict(params KeyValuePair<string, IntPtr>[] items)
        {
            var d = CFDictionaryCreateMutable(IntPtr.Zero, 0, CFSymbol("kCFTypeDictionaryKeyCallBacks"), CFSymbol("kCFTypeDictionaryValueCallBacks"));
            foreach (var kv in items) { var k = Str(kv.Key); CFDictionarySetValue(d, k, kv.Value); CFRelease(k); }
            return d;
        }
        public static IntPtr CFList(params IntPtr[] values) { return CFArrayCreate(IntPtr.Zero, values, values.Length, CFSymbol("kCFTypeArrayCallBacks")); }
        public static KeyValuePair<string, IntPtr> KV(string k, IntPtr v) { return new KeyValuePair<string, IntPtr>(k, v); }

        // ---- properties
        public static bool Has(uint obj, uint selector, uint scope, out uint size)
        {
            var a = new Address { Selector = selector, Scope = scope, Element = 0 };
            return AudioObjectGetPropertyDataSize(obj, ref a, 0, IntPtr.Zero, out size) == 0;
        }

        public static byte[] Get(uint obj, uint selector, uint scope = 0, byte[] qualifier = null)
        {
            if (scope == 0) scope = Global;
            var a = new Address { Selector = selector, Scope = scope, Element = 0 };
            uint size;
            GCHandle q = qualifier != null ? GCHandle.Alloc(qualifier, GCHandleType.Pinned) : default(GCHandle);
            try
            {
                IntPtr qp = qualifier != null ? q.AddrOfPinnedObject() : IntPtr.Zero;
                uint qs = qualifier != null ? (uint)qualifier.Length : 0;
                if (AudioObjectGetPropertyDataSize(obj, ref a, qs, qp, out size) != 0) return null;
                var data = new byte[Math.Max(size, 1)];
                var h = GCHandle.Alloc(data, GCHandleType.Pinned);
                try { if (AudioObjectGetPropertyData(obj, ref a, qs, qp, ref size, h.AddrOfPinnedObject()) != 0) return null; }
                finally { h.Free(); }
                if (size < data.Length) global::System.Array.Resize(ref data, (int)size);
                return data;
            }
            finally { if (qualifier != null) q.Free(); }
        }

        public static uint[] Ids(uint obj, uint selector)
        {
            var b = Get(obj, selector);
            if (b == null) return new uint[0];
            var ids = new uint[b.Length / 4];
            Buffer.BlockCopy(b, 0, ids, 0, ids.Length * 4);
            return ids;
        }

        public static uint UInt(uint obj, uint selector, uint scope = 0)
        {
            var b = Get(obj, selector, scope);
            return b != null && b.Length >= 4 ? BitConverter.ToUInt32(b, 0) : 0;
        }

        public static string StringProp(uint obj, uint selector, uint scope = 0)
        {
            var b = Get(obj, selector, scope);
            if (b == null || b.Length < IntPtr.Size) return null;
            IntPtr s = IntPtr.Size == 8 ? new IntPtr(BitConverter.ToInt64(b, 0)) : new IntPtr(BitConverter.ToInt32(b, 0));
            try { return Text(s); } finally { if (s != IntPtr.Zero) CFRelease(s); }
        }

        public static string Error(string what, int status)
        {
            // a four-letter code when it is one, else the number
            var c = new[] { (char)((status >> 24) & 255), (char)((status >> 16) & 255), (char)((status >> 8) & 255), (char)(status & 255) };
            string code = c.All(ch => ch >= 32 && ch < 127) ? "'" + new string(c) + "'" : status.ToString();
            return what + " failed (Core Audio " + code + ")";
        }

        // ---- Objective-C, for the one Core Audio part that is an Objective-C class (CATapDescription)
        [DllImport(ObjC)] public static extern IntPtr objc_getClass(string name);
        [DllImport(ObjC)] public static extern IntPtr sel_registerName(string name);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern IntPtr Send(IntPtr o, IntPtr sel);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern IntPtr Send(IntPtr o, IntPtr sel, IntPtr a);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern IntPtr SendUInt(IntPtr o, IntPtr sel, uint a);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern IntPtr SendLong(IntPtr o, IntPtr sel, long a);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern IntPtr SendBool(IntPtr o, IntPtr sel, byte a);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern IntPtr SendArray(IntPtr o, IntPtr sel, IntPtr[] objects, ulong count);
        [DllImport(ObjC)] public static extern IntPtr objc_autoreleasePoolPush();
        [DllImport(ObjC)] public static extern void objc_autoreleasePoolPop(IntPtr pool);
        public static IntPtr Sel(string s) { return sel_registerName(s); }
        public static IntPtr Class(string s) { return objc_getClass(s); }
    }

    // ------------------------------------------------------------------ devices, apps, virtual microphones
    static class Audio
    {
        public const int RENDER = 0, CAPTURE = 1;
        public const int RATE = 48000, CHANNELS = 2;
        // BlackHole's 2-channel device (its playback and its microphone are one device, with this id)
        public const string CableSink = "BlackHole2ch_UID", CableSource = "BlackHole2ch_UID";

        public static void BoostThread()
        {
            try { Thread.CurrentThread.Priority = ThreadPriority.Highest; } catch { }
        }

        static readonly uint Devices = CA.Code("dev#"), Streams = CA.Code("stm#"), Uid = CA.Code("uid "), Name = CA.Code("lnam"),
            DefaultIn = CA.Code("dIn "), DefaultOut = CA.Code("dOut"), Translate = CA.Code("uidd");

        public static List<DeviceInfo> GetDevices(int flow)
        {
            var list = new List<DeviceInfo>();
            try
            {
                uint scope = flow == RENDER ? CA.Output : CA.Input;
                foreach (uint d in CA.Ids(CA.SystemObject, Devices))
                {
                    uint size;
                    if (!CA.Has(d, Streams, scope, out size) || size == 0) continue;   // no streams this way round
                    string uid = CA.StringProp(d, Uid);
                    if (string.IsNullOrEmpty(uid) || uid.StartsWith("AppToMic-tap-", StringComparison.Ordinal)) continue;
                    list.Add(new DeviceInfo { Id = uid, Name = CA.StringProp(d, Name) ?? uid });
                }
            }
            catch { }
            return list;
        }

        static string UidOf(uint device) { return device == 0 ? "" : CA.StringProp(device, Uid) ?? ""; }

        public static string GetDefaultDeviceId(int flow)
        {
            try { return UidOf(CA.UInt(CA.SystemObject, flow == RENDER ? DefaultOut : DefaultIn)); } catch { return ""; }
        }

        // virtual cables (BlackHole, Loopback, …): their microphone hears what Audio Nodes plays into them
        public static bool IsOurs(string device)
        {
            return device != null && (device.IndexOf("BlackHole", StringComparison.OrdinalIgnoreCase) >= 0
                || device.IndexOf("Loopback", StringComparison.OrdinalIgnoreCase) >= 0 || device.IndexOf("VB-Cable", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        // The microphone other apps normally get, never a virtual cable (that would feed our output back in).
        public static string RealDefaultSource()
        {
            string def = GetDefaultDeviceId(CAPTURE);
            if (def.Length > 0 && !IsOurs(def) && !IsOurs(NameOf(def, CAPTURE))) return def;
            var real = GetDevices(CAPTURE).FirstOrDefault(d => !IsOurs(d.Id) && !IsOurs(d.Name));
            return real == null ? "" : real.Id;
        }

        static string NameOf(string uid, int flow)
        {
            var d = GetDevices(flow).FirstOrDefault(x => x.Id == uid);
            return d == null ? uid : d.Name;
        }

        // ---- virtual cables. macOS has no way for an app to make audio devices, so they are BlackHole's
        // (installed once, like VB-CABLE on Windows). Every device that both plays and records counts.
        public static DeviceInfo FindCableInput(bool create = true)
        {
            var outs = GetDevices(RENDER);
            return outs.FirstOrDefault(x => x.Id == CableSink) ?? outs.FirstOrDefault(x => IsOurs(x.Id) || IsOurs(x.Name));
        }

        public const string CableHint = "No virtual microphone: install BlackHole (free, existential.audio, or: brew install blackhole-2ch), then restart Audio Nodes";

        public static string SourceOf(string sink) { return sink; }
        public static string LabelOf(string sink)
        {
            var d = GetDevices(RENDER).FirstOrDefault(x => x.Id == sink);
            return d != null ? d.Name : sink == CableSink ? "BlackHole 2ch" : sink;
        }
        // what other apps pick as their microphone to hear this cable
        public static string VirtualMicName(string sink) { return LabelOf(sink); }

        public static List<string> CableNames() { return CablePairs().Select(o => o.Key.Split('|')[0]).ToList(); }
        public static string CleanLabel(string label) { return label; }
        public static string LabelProblem(string label, string forSink = null) { return "Cables can't be renamed on macOS"; }
        public static bool EnsureCables() { return FindCableInput(false) != null; }
        public static string AddCable(string label = null) { return null; }
        public static bool RenameCable(string sink, string label) { return false; }
        public static void RemoveCable(string sink) { }

        // Every virtual cable: Key "uid|uid" (we play into it, an app records it), the device's name.
        public static List<Option> CablePairs()
        {
            var ins = GetDevices(CAPTURE);
            return GetDevices(RENDER).Where(d => (IsOurs(d.Id) || IsOurs(d.Name)) && ins.Any(i => i.Id == d.Id))
                                     .Select(d => new Option(d.Id + "|" + d.Id, d.Name)).ToList();
        }

        // ---- apps with sound (macOS 14.4+: Core Audio lists the processes that play or record)
        static readonly uint Processes = CA.Code("prs#"), Pid = CA.Code("ppid"), Bundle = CA.Code("pbid"),
            RunningIn = CA.Code("piri"), RunningOut = CA.Code("piro"), PidToProcess = CA.Code("id2p");

        public class AudioProcess { public uint Object; public int Pid; public string Bundle, App, Name; public bool In, Out; }

        // "com.hnc.Discord.helper.Renderer" → "com.hnc.Discord": an app's helper processes count as the app
        static string AppKey(string bundle, string name)
        {
            if (string.IsNullOrEmpty(bundle)) return name;
            return Regex.Replace(bundle, @"\.helper.*$", "", RegexOptions.IgnoreCase);
        }

        public static List<AudioProcess> AudioProcesses()
        {
            var list = new List<AudioProcess>();
            int self = Environment.ProcessId;
            try
            {
                foreach (uint o in CA.Ids(CA.SystemObject, Processes))
                {
                    var p = new AudioProcess { Object = o, Pid = (int)CA.UInt(o, Pid), Bundle = CA.StringProp(o, Bundle) ?? "",
                        In = CA.UInt(o, RunningIn) != 0, Out = CA.UInt(o, RunningOut) != 0 };
                    if (p.Pid == self || p.Pid <= 0) continue;
                    try { p.Name = Process.GetProcessById(p.Pid).ProcessName; } catch { p.Name = ""; }
                    if (p.Name.Length == 0) p.Name = p.Bundle.Split('.').LastOrDefault() ?? p.Pid.ToString();
                    p.App = AppKey(p.Bundle, p.Name);
                    list.Add(p);
                }
            }
            catch { }
            return list;
        }

        static string Label(IEnumerable<AudioProcess> group)
        {
            var main = group.FirstOrDefault(p => p.Bundle == p.App) ?? group.First();
            string n = main.Name;
            int h = n.IndexOf(" Helper", StringComparison.Ordinal);
            return h > 0 ? n.Substring(0, h) : n;
        }

        public class RecStream { public int Index, Pid, SourceIndex; public string Binary, Name; }

        public static List<RecStream> GetRecorders()
        {
            return AudioProcesses().Where(p => p.In).GroupBy(p => p.App)
                .Select(g => new RecStream { Pid = g.First().Pid, Binary = g.Key, Name = Label(g) }).ToList();
        }

        // macOS doesn't let one app change another app's microphone: the App output node asks you to pick the cable
        // in the app itself. -1 = "not possible here".
        public static int SetAppMicrophone(string binary, string source) { return -1; }

        public class AppStream
        {
            public int Index, Pid; public string Binary, Name, Media; public bool Corked;
            public int Volume = -1;
        }

        // per-app volumes don't exist on macOS (a process tap mutes an app instead, see CaptureWorker)
        public static List<AppStream> GetAppStreams() { return new List<AppStream>(); }
        public static void SetStreamVolume(int index, int raw) { }

        // only apps playing or recording right now: Core Audio also lists every system service that ever opened a device
        public static List<AppItem> FindApps()
        {
            return AudioProcesses().GroupBy(p => p.App).Where(g => g.Any(p => p.Out || p.In))
                .Select(g => new AppItem { ExeName = g.Key, Pid = g.First().Pid, Playing = g.Any(p => p.Out), Label = Label(g) })
                .OrderByDescending(i => i.Playing).ThenBy(i => i.Label, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static bool CanCaptureApps
        {
            get { uint size; return CA.Has(CA.SystemObject, Processes, CA.Global, out size) && CA.Class("CATapDescription") != IntPtr.Zero; }
        }
    }

    // ------------------------------------------------------------------ recording (a microphone, or one app)
    class CaptureWorker
    {
        public readonly Ring Ring = new Ring(Audio.RATE);
        public volatile string Error;
        public volatile float Boost = 1;   // set (≠ 1) when the app should be muted for you while it's captured
        public volatile string Binary;     // app capture: the app (its processes come and go)
        readonly int pid; readonly string deviceId;
        Thread thread; volatile bool stop;

        public CaptureWorker(int pid, string deviceId) { this.pid = pid; this.deviceId = deviceId; }

        public void Start()
        {
            thread = new Thread(pid > 0 ? (ThreadStart)RunApp : RunDevice) { IsBackground = true, Name = "capture" };
            thread.Start();
        }

        public void Stop() { stop = true; if (thread != null) thread.Join(3000); }

        // ---- a microphone, through an input Audio Queue (it converts the device's format to 48 kHz stereo float)
        CA.InputCallback inputCb;   // kept alive while the queue may call it

        void RunDevice()
        {
            IntPtr q = IntPtr.Zero, uid = IntPtr.Zero;
            try
            {
                var f = CA.Float48();
                var block = new float[Engine.BLOCK * 2];
                inputCb = (user, queue, buf, time, packets, desc) =>
                {
                    int bytes = CA.BufBytes(buf), frames = bytes / 8;
                    if (frames > 0)
                    {
                        if (block.Length < frames * 2) block = new float[frames * 2];
                        Marshal.Copy(CA.BufData(buf), block, 0, frames * 2);
                        Ring.Write(block, frames);
                    }
                    if (!stop) CA.AudioQueueEnqueueBuffer(queue, buf, 0, IntPtr.Zero);
                };
                int st = CA.AudioQueueNewInput(ref f, inputCb, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out q);
                if (st != 0) throw new Exception(CA.Error("Opening the microphone", st));
                if (!string.IsNullOrEmpty(deviceId))
                {
                    uid = CA.Str(deviceId);
                    st = CA.AudioQueueSetProperty(q, CA.Code("aqcd"), ref uid, (uint)IntPtr.Size);
                    if (st != 0) throw new Exception(CA.Error("Choosing the microphone", st));
                }
                for (int i = 0; i < 4; i++)
                {
                    IntPtr b;
                    if (CA.AudioQueueAllocateBuffer(q, (uint)(Engine.BLOCK * 8), out b) == 0) CA.AudioQueueEnqueueBuffer(q, b, 0, IntPtr.Zero);
                }
                st = CA.AudioQueueStart(q, IntPtr.Zero);
                if (st != 0) throw new Exception(CA.Error("Starting the microphone", st) + " (is Audio Nodes allowed to use the microphone? System Settings → Privacy & Security → Microphone)");
                while (!stop) Thread.Sleep(50);
            }
            catch (Exception e) { if (!stop) Error = e.Message; }
            finally
            {
                if (q != IntPtr.Zero) { CA.AudioQueueStop(q, true); CA.AudioQueueDispose(q, true); }
                if (uid != IntPtr.Zero) CA.CFRelease(uid);
            }
        }

        // ---- one app: a process tap on all its processes, read through a private aggregate device. "Mute in my
        // headphones" is the tap's own "muted while tapped" (Boost ≠ 1), so nothing has to be turned down or up.
        CA.IOProc ioProc;
        double srcRate = Audio.RATE, pos;   // resampling from the tap's rate to 48 kHz
        float lastL, lastR;
        float[] conv = new float[0];

        void RunApp()
        {
            if (!Audio.CanCaptureApps) { Error = "Capturing an app needs macOS 14.4 or newer"; return; }
            uint tap = 0, agg = 0; IntPtr proc = IntPtr.Zero;
            string tapped = null; bool muted = false;
            try
            {
                while (!stop)
                {
                    // which processes are the app (they come and go: helpers, restarts); remake the tap when that changes
                    string app = Binary;
                    var objs = Audio.AudioProcesses().Where(p => p.Pid == pid || (!string.IsNullOrEmpty(app) && p.App == app)).Select(p => p.Object).OrderBy(x => x).ToList();
                    string key = string.Join(",", objs) + (Boost != 1 ? "+mute" : "");
                    if (key != tapped || Error != null)
                    {
                        Close(ref tap, ref agg, ref proc);
                        tapped = key;
                        if (objs.Count == 0) { Error = null; for (int i = 0; i < 20 && !stop; i++) Thread.Sleep(100); continue; }
                        muted = Boost != 1;
                        string why = Open(objs, muted, out tap, out agg, out proc);
                        Error = why;
                    }
                    for (int i = 0; i < 20 && !stop; i++) Thread.Sleep(100);
                }
            }
            catch (Exception e) { if (!stop) Error = e.Message; }
            finally { Close(ref tap, ref agg, ref proc); }
        }

        string Open(List<uint> processes, bool mute, out uint tap, out uint agg, out IntPtr proc)
        {
            tap = 0; agg = 0; proc = IntPtr.Zero;
            IntPtr pool = CA.objc_autoreleasePoolPush();   // this thread has none of its own
            try { return OpenTap(processes, mute, out tap, out agg, out proc); }
            finally { CA.objc_autoreleasePoolPop(pool); }
        }

        string OpenTap(List<uint> processes, bool mute, out uint tap, out uint agg, out IntPtr proc)
        {
            tap = 0; agg = 0; proc = IntPtr.Zero;
            // CATapDescription(stereoMixdownOfProcesses: [process objects]), private, muted while tapped if asked
            var numbers = processes.Select(o => CA.SendUInt(CA.Class("NSNumber"), CA.Sel("numberWithUnsignedInt:"), o)).ToArray();
            IntPtr arr = CA.SendArray(CA.Class("NSArray"), CA.Sel("arrayWithObjects:count:"), numbers, (ulong)numbers.Length);
            IntPtr desc = CA.Send(CA.Send(CA.Class("CATapDescription"), CA.Sel("alloc")), CA.Sel("initStereoMixdownOfProcesses:"), arr);
            if (desc == IntPtr.Zero) return "Capturing an app needs macOS 14.4 or newer";
            CA.SendBool(desc, CA.Sel("setPrivate:"), 1);
            CA.SendLong(desc, CA.Sel("setMuteBehavior:"), mute ? 2 : 0);   // CATapMutedWhenTapped / CATapUnmuted
            try
            {
                int st = CA.AudioHardwareCreateProcessTap(desc, out tap);
                if (st != 0) return CA.Error("Capturing the app", st) + " (allow Audio Nodes under System Settings → Privacy & Security → Screen & System Audio Recording)";
                string tapUid = CA.Text(CA.Send(CA.Send(desc, CA.Sel("UUID")), CA.Sel("UUIDString")));

                // the tap's format: the rate it delivers at
                var fmt = CA.Get(tap, CA.Code("tfmt"));
                if (fmt != null && fmt.Length >= 8) srcRate = BitConverter.ToDouble(fmt, 0);
                if (srcRate <= 0) srcRate = Audio.RATE;

                // a private aggregate device made of the default output device plus the tap
                string outUid = Audio.GetDefaultDeviceId(Audio.RENDER);
                IntPtr sOut = CA.Str(outUid), sTap = CA.Str(tapUid), sName = CA.Str("Audio Nodes capture"), sUid = CA.Str("AppToMic-tap-" + Guid.NewGuid().ToString("N"));
                IntPtr sub = CA.Dict(CA.KV("uid", sOut)), subs = CA.CFList(sub);
                IntPtr tapDict = CA.Dict(CA.KV("uid", sTap), CA.KV("drift", CA.True)), taps = CA.CFList(tapDict);
                IntPtr d = CA.Dict(CA.KV("name", sName), CA.KV("uid", sUid), CA.KV("master", sOut), CA.KV("private", CA.True),
                    CA.KV("stacked", CA.False), CA.KV("tapautostart", CA.True), CA.KV("subdevices", subs), CA.KV("taps", taps));
                st = CA.AudioHardwareCreateAggregateDevice(d, out agg);
                foreach (var o in new[] { d, taps, tapDict, subs, sub, sUid, sName, sTap, sOut }) CA.CFRelease(o);
                if (st != 0) return CA.Error("Capturing the app (aggregate device)", st);

                ioProc = Receive;
                st = CA.AudioDeviceCreateIOProcID(agg, ioProc, IntPtr.Zero, out proc);
                if (st != 0) return CA.Error("Capturing the app (reader)", st);
                pos = 0;
                st = CA.AudioDeviceStart(agg, proc);
                if (st != 0) return CA.Error("Capturing the app (start)", st);
                return null;
            }
            finally { CA.Send(desc, CA.Sel("release")); }
        }

        void Close(ref uint tap, ref uint agg, ref IntPtr proc)
        {
            if (agg != 0 && proc != IntPtr.Zero) { CA.AudioDeviceStop(agg, proc); CA.AudioDeviceDestroyIOProcID(agg, proc); }
            if (agg != 0) CA.AudioHardwareDestroyAggregateDevice(agg);
            if (tap != 0) CA.AudioHardwareDestroyProcessTap(tap);
            tap = 0; agg = 0; proc = IntPtr.Zero;
        }

        // Called on Core Audio's thread with the tap's audio: an AudioBufferList of float buffers, interleaved (one
        // buffer, 2 channels) or one buffer per channel. Resampled to 48 kHz and written to the ring.
        int Receive(uint device, IntPtr now, IntPtr input, IntPtr inputTime, IntPtr output, IntPtr outputTime, IntPtr client)
        {
            try
            {
                if (input == IntPtr.Zero) return 0;
                int nb = Marshal.ReadInt32(input);
                if (nb <= 0) return 0;
                // AudioBuffer: channels (uint), bytes (uint), data (pointer); the list starts 8 bytes in
                int ch0 = Marshal.ReadInt32(input, 8), bytes0 = Marshal.ReadInt32(input, 12);
                IntPtr data0 = Marshal.ReadIntPtr(input, 16), data1 = nb > 1 ? Marshal.ReadIntPtr(input, 32) : IntPtr.Zero;
                int frames = nb > 1 ? bytes0 / 4 : bytes0 / 4 / Math.Max(1, ch0);
                if (frames <= 0) return 0;
                if (conv.Length < frames * 2) conv = new float[frames * 2];
                var l = new float[frames]; var r = new float[frames];
                if (nb > 1)
                {
                    Marshal.Copy(data0, l, 0, frames);
                    if (data1 != IntPtr.Zero) Marshal.Copy(data1, r, 0, frames); else Array.Copy(l, r, frames);
                }
                else
                {
                    var all = new float[frames * ch0];
                    Marshal.Copy(data0, all, 0, all.Length);
                    for (int i = 0; i < frames; i++) { l[i] = all[i * ch0]; r[i] = ch0 > 1 ? all[i * ch0 + 1] : all[i * ch0]; }
                }
                // linear resampling to 48 kHz (usually the tap already runs at 48 kHz: then this is a plain copy)
                if (Math.Abs(srcRate - Audio.RATE) < 1)
                {
                    for (int i = 0; i < frames; i++) { conv[2 * i] = l[i]; conv[2 * i + 1] = r[i]; }
                    Ring.Write(conv, frames);
                    return 0;
                }
                double step = srcRate / Audio.RATE;
                var outBuf = new List<float>(frames * 3);
                while (pos < frames)
                {
                    int i = (int)Math.Floor(pos); double t = pos - i;
                    float al = i - 1 < 0 ? lastL : l[i - 1], ar = i - 1 < 0 ? lastR : r[i - 1];
                    float bl = l[Math.Min(i, frames - 1)], br = r[Math.Min(i, frames - 1)];
                    outBuf.Add((float)(al + (bl - al) * t)); outBuf.Add((float)(ar + (br - ar) * t));
                    pos += step;
                }
                pos -= frames;
                lastL = l[frames - 1]; lastR = r[frames - 1];
                var o2 = outBuf.ToArray();
                Ring.Write(o2, o2.Length / 2);
            }
            catch { }
            return 0;
        }
    }

    // ------------------------------------------------------------------ playback (the virtual microphone or speakers)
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

        public void Stop() { stop = true; if (thread != null) thread.Join(3000); }

        CA.OutputCallback outputCb;
        bool master, primed;

        // The output Audio Queue asks for a block whenever the device needs one; the first output becomes the clock
        // that runs the whole graph (like the blocking write on Linux).
        void Fill(IntPtr queue, IntPtr buf)
        {
            const int B = Engine.BLOCK;
            var f = fillBuf;
            int n;
            if (!master) master = Engine.TryClaimClock(this);
            if (master)
            {
                for (int guard = 0; Ring.Count < B && !stop && guard < 20; guard++) Engine.ProduceBlock();
                n = Ring.Read(f, B);
            }
            else
            {
                int prime = B * 2, maxQueue = Audio.RATE * 60 / 1000, queued = Ring.Count;
                if (queued > maxQueue) { Ring.Skip(queued - prime); Skips++; }
                if (!primed && Ring.Count >= prime) primed = true;
                n = primed ? Ring.Read(f, B) : 0;
                if (primed && n == 0) { Underruns++; primed = false; }
            }
            Events++; if (n < B) Short++;
            if (n < B) Array.Clear(f, n * 2, (B - n) * 2);
            Marshal.Copy(f, 0, CA.BufData(buf), B * 2);
            CA.SetBufBytes(buf, B * 8);
            if (!stop) CA.AudioQueueEnqueueBuffer(queue, buf, 0, IntPtr.Zero);
        }
        readonly float[] fillBuf = new float[Engine.BLOCK * 2];

        void Run()
        {
            IntPtr q = IntPtr.Zero, uid = IntPtr.Zero;
            try
            {
                var f = CA.Float48();
                outputCb = (user, queue, buf) => { try { Fill(queue, buf); } catch (Exception e) { Error = e.Message; } };
                int st = CA.AudioQueueNewOutput(ref f, outputCb, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out q);
                if (st != 0) throw new Exception(CA.Error("Opening the output", st));
                if (!string.IsNullOrEmpty(deviceId))
                {
                    uid = CA.Str(deviceId);
                    st = CA.AudioQueueSetProperty(q, CA.Code("aqcd"), ref uid, (uint)IntPtr.Size);
                    if (st != 0) throw new Exception(CA.Error("Choosing the output device", st));
                }
                BufFrames = Engine.BLOCK * 3;
                for (int i = 0; i < 3; i++)   // three 10 ms blocks queued: about 30 ms of latency
                {
                    IntPtr b;
                    if (CA.AudioQueueAllocateBuffer(q, (uint)(Engine.BLOCK * 8), out b) != 0) continue;
                    Array.Clear(fillBuf, 0, fillBuf.Length);
                    Marshal.Copy(fillBuf, 0, CA.BufData(b), fillBuf.Length);
                    CA.SetBufBytes(b, Engine.BLOCK * 8);
                    CA.AudioQueueEnqueueBuffer(q, b, 0, IntPtr.Zero);
                }
                st = CA.AudioQueueStart(q, IntPtr.Zero);
                if (st != 0) throw new Exception(CA.Error("Starting the output", st));
                while (!stop) Thread.Sleep(50);
            }
            catch (Exception e) { if (!stop) Error = e.Message; }
            finally
            {
                if (q != IntPtr.Zero) { CA.AudioQueueStop(q, true); CA.AudioQueueDispose(q, true); }
                if (uid != IntPtr.Zero) CA.CFRelease(uid);
                Engine.ReleaseClock(this);
            }
        }
    }
}
