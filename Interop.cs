// Windows Core Audio (WASAPI) interop + device/app discovery.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace AppToMic
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        void GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        void GetCount(out int count);
        void Item(int index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        void Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        void OpenPropertyStore(int access, out IPropertyStore props);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetState(out int state);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropertyKey { public Guid fmtid; public int pid; }

    [StructLayout(LayoutKind.Sequential)]
    struct PropVariant { public short vt; short r1, r2, r3; public IntPtr p; IntPtr p2; }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        void GetCount(out int count);
        void GetAt(int index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        void Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        void GetBufferSize(out uint frames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out uint padding);
        void IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        void GetMixFormat(out IntPtr format);
        void GetDevicePeriod(out long defaultPeriod, out long minPeriod);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr handle);
        void GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        void GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        void ReleaseBuffer(uint frames);
        void GetNextPacketSize(out uint frames);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioRenderClient
    {
        void GetBuffer(uint frames, out IntPtr data);
        void ReleaseBuffer(uint frames, uint flags);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        void GetAudioSessionControl(IntPtr guid, int flags, out IntPtr control);
        void GetSimpleAudioVolume(IntPtr guid, int flags, out IntPtr volume);
        void GetSessionEnumerator(out IAudioSessionEnumerator enumerator);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        void GetCount(out int count);
        void GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        void GetState(out int state);
        void GetDisplayName(out IntPtr name);
        void SetDisplayName();
        void GetIconPath();
        void SetIconPath();
        void GetGroupingParam();
        void SetGroupingParam();
        void RegisterAudioSessionNotification();
        void UnregisterAudioSessionNotification();
        void GetSessionIdentifier();
        void GetSessionInstanceIdentifier();
        void GetProcessId(out uint pid);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISimpleAudioVolume
    {
        void SetMasterVolume(float level, ref Guid context);
        void GetMasterVolume(out float level);
        void SetMute(int mute, ref Guid context);
        void GetMute(out int mute);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateAudioInterfaceAsyncOperation
    {
        void GetActivateResult(out int hr, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation op);
    }

    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAgileObject { }

    [ComVisible(true)]
    public class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEvent Done = new ManualResetEvent(false);
        public int Hr;
        public object Result;
        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation op)
        {
            try { op.GetActivateResult(out Hr, out Result); }
            catch (Exception e) { Hr = Marshal.GetHRForException(e); }
            Done.Set();
        }
    }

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

    static class Audio
    {
        public static Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        public static Guid IID_CaptureClient = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
        public static Guid IID_RenderClient = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
        public static Guid IID_SessionManager2 = new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
        const int CLSCTX_ALL = 23;
        public const int RENDER = 0, CAPTURE = 1;

        public const int RATE = 48000, CHANNELS = 2;
        public const int LOOPBACK = 0x00020000, EVENTCALLBACK = 0x00040000;
        public const int AUTOCONVERTPCM = unchecked((int)0x80000000), SRC_DEFAULT_QUALITY = 0x08000000;

        [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
        static extern void ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid riid,
            IntPtr activationParams, IActivateAudioInterfaceCompletionHandler handler, out IActivateAudioInterfaceAsyncOperation op);

        [DllImport("ole32.dll")]
        static extern int PropVariantClear(ref PropVariant pv);

        [DllImport("avrt.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr AvSetMmThreadCharacteristics(string task, ref int index);

        // Ask Windows to schedule the calling thread like other pro audio software.
        public static void BoostThread()
        {
            try { int i = 0; AvSetMmThreadCharacteristics("Pro Audio", ref i); } catch { }
        }

        static IMMDeviceEnumerator NewEnumerator() { return (IMMDeviceEnumerator)new MMDeviceEnumeratorCom(); }

        // 48 kHz, stereo, 16-bit PCM (Windows converts to/from each device's own format)
        public static IntPtr MakeFormat()
        {
            IntPtr f = Marshal.AllocHGlobal(18);
            Marshal.WriteInt16(f, 0, 1);
            Marshal.WriteInt16(f, 2, CHANNELS);
            Marshal.WriteInt32(f, 4, RATE);
            Marshal.WriteInt32(f, 8, RATE * CHANNELS * 2);
            Marshal.WriteInt16(f, 12, CHANNELS * 2);
            Marshal.WriteInt16(f, 14, 16);
            Marshal.WriteInt16(f, 16, 0);
            return f;
        }

        // 32-bit float stereo: used for app capture so a nearly-silent (volume-lowered) app can be boosted back losslessly
        public static IntPtr MakeFloatFormat()
        {
            IntPtr f = Marshal.AllocHGlobal(18);
            Marshal.WriteInt16(f, 0, 3);   // WAVE_FORMAT_IEEE_FLOAT
            Marshal.WriteInt16(f, 2, CHANNELS);
            Marshal.WriteInt32(f, 4, RATE);
            Marshal.WriteInt32(f, 8, RATE * CHANNELS * 4);
            Marshal.WriteInt16(f, 12, CHANNELS * 4);
            Marshal.WriteInt16(f, 14, 32);
            Marshal.WriteInt16(f, 16, 0);
            return f;
        }

        public static List<DeviceInfo> GetDevices(int flow)
        {
            var list = new List<DeviceInfo>();
            IMMDeviceCollection coll;
            NewEnumerator().EnumAudioEndpoints(flow, 1 /*active*/, out coll);
            int n; coll.GetCount(out n);
            var nameKey = new PropertyKey { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
            for (int i = 0; i < n; i++)
            {
                IMMDevice d; coll.Item(i, out d);
                var info = new DeviceInfo();
                d.GetId(out info.Id);
                info.Name = info.Id;
                try
                {
                    IPropertyStore ps; d.OpenPropertyStore(0, out ps);
                    PropVariant pv; ps.GetValue(ref nameKey, out pv);
                    if (pv.vt == 31) info.Name = Marshal.PtrToStringUni(pv.p);
                    PropVariantClear(ref pv);
                }
                catch { }
                list.Add(info);
            }
            return list;
        }

        public static string GetDefaultDeviceId(int flow)
        {
            IMMDevice d; NewEnumerator().GetDefaultAudioEndpoint(flow, 0, out d);
            string id; d.GetId(out id); return id;
        }

        public static DeviceInfo FindCableInput()
        {
            try
            {
                var devs = GetDevices(RENDER);
                return devs.FirstOrDefault(d => d.Name.IndexOf("CABLE Input", StringComparison.OrdinalIgnoreCase) >= 0)
                    ?? devs.FirstOrDefault(d => d.Name.IndexOf("CABLE", StringComparison.OrdinalIgnoreCase) >= 0);
            }
            catch { return null; }
        }

        // pid -> true if that process is currently playing sound
        public static Dictionary<int, bool> GetSessionPids()
        {
            var result = new Dictionary<int, bool>();
            IMMDeviceCollection coll;
            NewEnumerator().EnumAudioEndpoints(RENDER, 1, out coll);
            int n; coll.GetCount(out n);
            for (int i = 0; i < n; i++)
            {
                try
                {
                    IMMDevice d; coll.Item(i, out d);
                    object o; d.Activate(ref IID_SessionManager2, CLSCTX_ALL, IntPtr.Zero, out o);
                    IAudioSessionEnumerator se; ((IAudioSessionManager2)o).GetSessionEnumerator(out se);
                    int c; se.GetCount(out c);
                    for (int j = 0; j < c; j++)
                    {
                        object s; se.GetSession(j, out s);
                        var ctl = (IAudioSessionControl2)s;
                        uint pid; ctl.GetProcessId(out pid);
                        int state; ctl.GetState(out state);
                        if (pid == 0) continue;
                        bool prev;
                        result[(int)pid] = (result.TryGetValue((int)pid, out prev) && prev) || state == 1;
                    }
                }
                catch { }
            }
            return result;
        }

        // Every audio session (on every output device) whose process has one of these exe names.
        public static List<ISimpleAudioVolume> SessionsOf(ICollection<string> exeNames)
        {
            var result = new List<ISimpleAudioVolume>();
            var names = new Dictionary<int, string>();
            IMMDeviceCollection coll;
            NewEnumerator().EnumAudioEndpoints(RENDER, 1, out coll);
            int n; coll.GetCount(out n);
            for (int i = 0; i < n; i++)
            {
                try
                {
                    IMMDevice d; coll.Item(i, out d);
                    object o; d.Activate(ref IID_SessionManager2, CLSCTX_ALL, IntPtr.Zero, out o);
                    IAudioSessionEnumerator se; ((IAudioSessionManager2)o).GetSessionEnumerator(out se);
                    int c; se.GetCount(out c);
                    for (int j = 0; j < c; j++)
                    {
                        object s; se.GetSession(j, out s);
                        uint pid; ((IAudioSessionControl2)s).GetProcessId(out pid);
                        if (pid == 0) continue;
                        string name;
                        if (!names.TryGetValue((int)pid, out name))
                        {
                            try { name = Process.GetProcessById((int)pid).ProcessName; } catch { name = ""; }
                            names[(int)pid] = name;
                        }
                        if (exeNames.Any(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase)))
                            result.Add((ISimpleAudioVolume)s);
                    }
                }
                catch { }
            }
            return result;
        }

        // One entry per program (exe name), pointing at the process that actually plays its audio.
        public static List<AppItem> FindApps()
        {
            var sessions = new Dictionary<int, bool>();
            try { sessions = GetSessionPids(); } catch { }
            int self = Process.GetCurrentProcess().Id;
            var items = new List<AppItem>();
            foreach (var g in Process.GetProcesses().Where(p => p.Id > 4 && p.Id != self).GroupBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase))
            {
                var procs = g.ToList();
                var withSession = procs.Where(p => sessions.ContainsKey(p.Id)).OrderByDescending(p => sessions[p.Id]).FirstOrDefault();
                Process windowed = null;
                foreach (var p in procs)
                {
                    try { if (p.MainWindowHandle != IntPtr.Zero && p.MainWindowTitle.Length > 0) { windowed = p; break; } } catch { }
                }
                if (withSession == null && windowed == null) continue;
                var target = withSession ?? windowed;
                var item = new AppItem
                {
                    ExeName = g.Key,
                    Pid = target.Id,
                    Playing = withSession != null && sessions[withSession.Id],
                    Label = g.Key,
                    Title = windowed != null ? windowed.MainWindowTitle : null
                };
                try
                {
                    var desc = (windowed ?? target).MainModule.FileVersionInfo.FileDescription;
                    if (!string.IsNullOrWhiteSpace(desc)) item.Label = desc.Trim();
                }
                catch { }
                items.Add(item);
            }
            return items.OrderByDescending(i => i.Playing).ThenBy(i => i.Label, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static IAudioClient OpenDevice(string deviceId)
        {
            IMMDevice d; NewEnumerator().GetDevice(deviceId, out d);
            object o; d.Activate(ref IID_IAudioClient, CLSCTX_ALL, IntPtr.Zero, out o);
            return (IAudioClient)o;
        }

        // Captures everything a process (and its child processes) plays. Windows 10 2004+.
        public static IAudioClient OpenProcessLoopback(int pid)
        {
            IntPtr prm = Marshal.AllocHGlobal(12);
            IntPtr pv = Marshal.AllocHGlobal(24);
            try
            {
                Marshal.WriteInt32(prm, 0, 1);   // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
                Marshal.WriteInt32(prm, 4, pid);
                Marshal.WriteInt32(prm, 8, 0);   // PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
                for (int i = 0; i < 24; i++) Marshal.WriteByte(pv, i, 0);
                Marshal.WriteInt16(pv, 0, 65);   // VT_BLOB
                Marshal.WriteInt32(pv, 8, 12);
                Marshal.WriteIntPtr(pv, IntPtr.Size == 8 ? 16 : 12, prm);

                var h = new ActivationHandler();
                Guid iid = IID_IAudioClient;
                IActivateAudioInterfaceAsyncOperation op;
                ActivateAudioInterfaceAsync("VAD\\Process_Loopback", ref iid, pv, h, out op);
                if (!h.Done.WaitOne(5000)) throw new TimeoutException("Windows didn't respond when starting the capture.");
                GC.KeepAlive(op);
                if (h.Hr < 0) Marshal.ThrowExceptionForHR(h.Hr);
                return (IAudioClient)h.Result;
            }
            finally { Marshal.FreeHGlobal(prm); Marshal.FreeHGlobal(pv); }
        }

        public static object Service(IAudioClient c, Guid iid)
        {
            object o; c.GetService(ref iid, out o); return o;
        }
    }
}
