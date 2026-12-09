// Per-app audio devices: the same setting as Windows' "Settings → Sound → Volume mixer → app → Input/Output device".
// Windows has no public API for it; this uses the internal AudioPolicyConfig factory (as EarTrumpet does).
// Its interface ID changed in Windows 10 21H2; both layouts are handled.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AppToMic
{
    [ComImport, Guid("ab3d4648-e242-459f-b02f-541c70306324"), InterfaceType(ComInterfaceType.InterfaceIsIInspectable)]
    interface IAudioPolicyConfigFactory
    {
        int add_CtxVolumeChange(); int remove_CtxVolumeChanged(); int add_RingerVibrateStateChanged(); int remove_RingerVibrateStateChange();
        int SetVolumeGroupGainForId(); int GetVolumeGroupGainForId(); int GetActiveVolumeGroupForEndpointId(); int GetVolumeGroupsForEndpoint();
        int GetCurrentVolumeContext(); int SetVolumeGroupMuteForId(); int GetVolumeGroupMuteForId(); int SetRingerVibrateState(); int GetRingerVibrateState();
        int SetPreferredChatApplication(); int ResetPreferredChatApplication(); int GetPreferredChatApplication(); int GetCurrentChatApplications();
        int add_ChatContextChanged(); int remove_ChatContextChanged();
        [PreserveSig] int SetPersistedDefaultAudioEndpoint(uint processId, int flow, int role, IntPtr deviceId);
        [PreserveSig] int GetPersistedDefaultAudioEndpoint(uint processId, int flow, int role, out IntPtr deviceId);
        [PreserveSig] int ClearAllPersistedApplicationDefaultEndpoints();
    }

    [ComImport, Guid("2a59116d-6c4f-45e0-a74f-707e3fef9258"), InterfaceType(ComInterfaceType.InterfaceIsIInspectable)]
    interface IAudioPolicyConfigFactoryOld
    {
        int add_CtxVolumeChange(); int remove_CtxVolumeChanged(); int add_RingerVibrateStateChanged(); int remove_RingerVibrateStateChange();
        int SetVolumeGroupGainForId(); int GetVolumeGroupGainForId(); int GetActiveVolumeGroupForEndpointId(); int GetVolumeGroupsForEndpoint();
        int GetCurrentVolumeContext(); int SetVolumeGroupMuteForId(); int GetVolumeGroupMuteForId(); int SetRingerVibrateState(); int GetRingerVibrateState();
        int SetPreferredChatApplication(); int ResetPreferredChatApplication(); int GetPreferredChatApplication(); int GetCurrentChatApplications();
        int add_ChatContextChanged(); int remove_ChatContextChanged();
        [PreserveSig] int SetPersistedDefaultAudioEndpoint(uint processId, int flow, int role, IntPtr deviceId);
        [PreserveSig] int GetPersistedDefaultAudioEndpoint(uint processId, int flow, int role, out IntPtr deviceId);
        [PreserveSig] int ClearAllPersistedApplicationDefaultEndpoints();
    }

    static class AppDevices
    {
        [DllImport("combase.dll")] static extern int RoGetActivationFactory(IntPtr classId, ref Guid iid, out IntPtr factory);
        [DllImport("combase.dll", PreserveSig = false)] static extern void WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string s, int length, out IntPtr hstring);
        [DllImport("combase.dll", PreserveSig = false)] static extern void WindowsDeleteString(IntPtr hstring);
        [DllImport("combase.dll")] static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out int length);

        const string Token = @"\\?\SWD#MMDEVAPI#", CaptureSuffix = "#{2eef81be-33fa-4800-9670-1cd474972c3f}", RenderSuffix = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
        public const int Render = 0, Capture = 1;
        static object factory;

        static object Factory()
        {
            if (factory != null) return factory;
            IntPtr cls; WindowsCreateString("Windows.Media.Internal.AudioPolicyConfig", 40, out cls);
            try
            {
                // newer layout first, then the pre-21H2 one (the reported OS version can't be trusted without a manifest)
                foreach (var iid0 in new[] { typeof(IAudioPolicyConfigFactory).GUID, typeof(IAudioPolicyConfigFactoryOld).GUID })
                {
                    var iid = iid0; IntPtr p;
                    if (RoGetActivationFactory(cls, ref iid, out p) < 0 || p == IntPtr.Zero) continue;
                    var o = Marshal.GetObjectForIUnknown(p); Marshal.Release(p);
                    factory = iid0 == typeof(IAudioPolicyConfigFactory).GUID ? (object)(IAudioPolicyConfigFactory)o : (IAudioPolicyConfigFactoryOld)o;
                    break;
                }
                if (factory == null) throw new NotSupportedException("this Windows version doesn't offer per-app audio devices");
            }
            finally { WindowsDeleteString(cls); }
            return factory;
        }

        static int Set(uint pid, int flow, int role, IntPtr id)
        {
            var f = Factory();
            var n = f as IAudioPolicyConfigFactory;
            return n != null ? n.SetPersistedDefaultAudioEndpoint(pid, flow, role, id) : ((IAudioPolicyConfigFactoryOld)f).SetPersistedDefaultAudioEndpoint(pid, flow, role, id);
        }

        static int Get(uint pid, int flow, int role, out IntPtr id)
        {
            var f = Factory();
            var n = f as IAudioPolicyConfigFactory;
            return n != null ? n.GetPersistedDefaultAudioEndpoint(pid, flow, role, out id) : ((IAudioPolicyConfigFactoryOld)f).GetPersistedDefaultAudioEndpoint(pid, flow, role, out id);
        }

        // Make every running process of `exe` use device `mmDeviceId` (an IMMDevice id) as its default for `flow`.
        // null resets the app to the system default. Returns how many processes were set.
        public static int SetForApp(string exe, int flow, string mmDeviceId)
        {
            int done = 0;
            IntPtr h = IntPtr.Zero;
            if (mmDeviceId != null)
            {
                string full = Token + mmDeviceId + (flow == Capture ? CaptureSuffix : RenderSuffix);
                WindowsCreateString(full, full.Length, out h);
            }
            try
            {
                foreach (var p in Process.GetProcessesByName(exe))
                {
                    bool ok = true;
                    for (int role = 0; role <= 2; role++)   // console, multimedia, communications
                        if (Set((uint)p.Id, flow, role, h) < 0) ok = false;
                    if (ok) done++;
                }
            }
            finally { if (h != IntPtr.Zero) WindowsDeleteString(h); }
            return done;
        }

        // The device id an app's process currently has set for `flow` ("" if it follows the system default).
        public static string GetForProcess(int pid, int flow)
        {
            IntPtr h;
            if (Get((uint)pid, flow, 1, out h) < 0 || h == IntPtr.Zero) return "";
            int len; var p = WindowsGetStringRawBuffer(h, out len);
            var s = Marshal.PtrToStringUni(p, len);
            WindowsDeleteString(h);
            return s;
        }
    }

    // ================================================================== app output
    // Sends audio to one app as its microphone: the audio goes into a virtual cable, and the app's own
    // microphone is switched to that cable (Windows' per-app input device), so nothing has to be changed in the app.
    // Each app needs its own cable for separate audio. Off (green input) or removing the node puts the app's
    // microphone back to normal; so does the next start after a crash.
    class AppOutputNode : Node
    {
        public override string[] Needs { get { return new[] { "vbcable" }; } }
        static readonly string StateFile = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AudioNodes", "app-mics.txt");
        static readonly object fileLock = new object();
        static readonly List<AppOutputNode> live = new List<AppOutputNode>();
        readonly Param app, cable, vol;
        volatile RenderWorker worker;
        string appliedExe;      // app whose microphone we switched
        float g = 1;

        public AppOutputNode()
        {
            HasOutput = false;
            app = Choice("App", Apps, "", "(click to pick an app)");
            cable = Choice("Through", Cables, "", "(click to pick a virtual cable)");
            vol = F("Volume", -60, 12, 0, "dB", 1);
            app.OnChanged = Restart; cable.OnChanged = Restart;
            var first = Cables().FirstOrDefault();
            if (first != null) { cable.Key = first.Key; cable.Label = first.Label; }
        }

        // apps with a window or with sound, one entry per program
        static List<Option> Apps()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<Option>();
            int self = System.Diagnostics.Process.GetCurrentProcess().Id;
            foreach (var p in System.Diagnostics.Process.GetProcesses().OrderBy(x => x.ProcessName))
            {
                try
                {
                    if (p.Id == self || p.MainWindowHandle == IntPtr.Zero || string.IsNullOrEmpty(p.MainWindowTitle)) continue;
                    if (!seen.Add(p.ProcessName)) continue;
                    list.Add(new Option(p.ProcessName, p.ProcessName + " — " + (p.MainWindowTitle.Length > 40 ? p.MainWindowTitle.Substring(0, 40) + "…" : p.MainWindowTitle)));
                }
                catch { }
            }
            foreach (var a in Audio.FindApps()) if (seen.Add(a.ExeName)) list.Add(new Option(a.ExeName, a.ToString()));
            return list;
        }

        // virtual cables: each one has a playback end (we write into it) and a recording end (the app's mic)
        // named false: the drivers' own names, without the names given in Audio Nodes
        public static List<Option> CableList(bool named = true) { return PairCables(Audio.GetDevices(Audio.RENDER), Audio.GetDevices(Audio.CAPTURE), named); }
        static List<Option> Cables() { return PairCables(Audio.GetDevices(Audio.RENDER), Audio.GetDevices(Audio.CAPTURE)); }

        // ---- names you give cables inside Audio Nodes ("CABLE-A" → "Discord"). The drivers keep their own names in Windows.
        static readonly string NamesFile = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AudioNodes", "cable-names.txt");

        public static Dictionary<string, string> CableNames()
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (System.IO.File.Exists(NamesFile))
                    foreach (var line in System.IO.File.ReadAllLines(NamesFile))
                    {
                        int t = line.IndexOf('\t');
                        if (t > 0 && line.Length > t + 1) d[line.Substring(0, t)] = line.Substring(t + 1);
                    }
            }
            catch { }
            return d;
        }

        // name "" or null: back to the driver's own name
        public static void SetCableName(string cable, string name)
        {
            var d = CableNames();
            name = (name ?? "").Replace('\t', ' ').Trim();
            if (name.Length == 0) d.Remove(cable); else d[cable] = name;
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(NamesFile));
                System.IO.File.WriteAllLines(NamesFile, d.Select(kv => kv.Key + "\t" + kv.Value));
            }
            catch { }
        }

        public static string NameOf(string cable)
        {
            string n; return CableNames().TryGetValue(cable, out n) ? n + "  (" + cable + ")" : cable;
        }

        // Recognised naming styles:
        //   VB-Audio            "CABLE-A Input (VB-Audio Cable A)"  ↔ "CABLE-A Output (VB-Audio Cable A)"
        //   Virtual-Cables      "Speakers (Virtual Cable 03)"       ↔ "Microphone (Virtual Cable 03)"  (same device in brackets)
        //   Virtual Audio Cable "Line 1 (Virtual Audio Cable)"      ↔ "Line 1 (Virtual Audio Cable)"   (identical names)
        public static List<Option> PairCables(List<DeviceInfo> renders, List<DeviceInfo> caps, bool named = true)
        {
            var list = new List<Option>();
            var used = new HashSet<string>();
            Action<DeviceInfo, DeviceInfo, string> add = (r, c, label) =>
            {
                if (r == null || c == null || used.Contains(c.Id)) return;
                used.Add(c.Id); list.Add(new Option(r.Id + "|" + c.Id, label));
            };
            foreach (var r in renders)
            {
                int at = r.Name.IndexOf("Input", StringComparison.OrdinalIgnoreCase);
                if (at >= 0)
                {
                    string want = r.Name.Substring(0, at) + "Output" + r.Name.Substring(at + 5);
                    var c = caps.FirstOrDefault(x => string.Equals(x.Name, want, StringComparison.OrdinalIgnoreCase));
                    if (c != null) { add(r, c, (r.Name.Substring(0, at).Trim() + r.Name.Substring(at + 5)).Trim()); continue; }
                }
                string dev = Bracket(r.Name);
                if (dev != null && dev.StartsWith("Virtual Cable", StringComparison.OrdinalIgnoreCase))
                {
                    add(r, caps.FirstOrDefault(x => string.Equals(Bracket(x.Name), dev, StringComparison.OrdinalIgnoreCase)), dev);
                    continue;
                }
                if (r.Name.IndexOf("Virtual Audio Cable", StringComparison.OrdinalIgnoreCase) >= 0)
                    add(r, caps.FirstOrDefault(x => string.Equals(x.Name, r.Name, StringComparison.OrdinalIgnoreCase)), r.Name);
            }
            var names = named ? CableNames() : new Dictionary<string, string>();
            foreach (var o in list) { string n; if (names.TryGetValue(o.Label, out n)) o.Label = n + "  (" + o.Label + ")"; }
            return list.OrderBy(o => o.Label, StringComparer.OrdinalIgnoreCase).ToList();
        }

        // the device part of an endpoint name: "Speakers (Virtual Cable 03)" → "Virtual Cable 03"
        static string Bracket(string name)
        {
            int o = name.LastIndexOf('('), c = name.LastIndexOf(')');
            return o >= 0 && c > o ? name.Substring(o + 1, c - o - 1).Trim() : null;
        }
        string RenderId { get { int b = cable.Key.IndexOf('|'); return b < 0 ? "" : cable.Key.Substring(0, b); } }
        string CaptureId { get { int b = cable.Key.IndexOf('|'); return b < 0 ? "" : cable.Key.Substring(b + 1); } }

        public override bool BypassWhenOff { get { return false; } }
        public override void Start() { Restart(); }
        public override void Stop() { lock (live) live.Remove(this); var w = worker; worker = null; if (w != null) w.Stop(); Release(); }

        void Restart()
        {
            Stop();
            if (!Engine.Running) return;
            if (cable.Key == "") { Error = Cables().Count == 0 ? "No virtual cable installed" : "Pick a virtual cable"; return; }
            if (app.Key == "") { Error = "Pick an app"; return; }
            Error = null;
            lock (live) live.Add(this);
            var w = new RenderWorker(RenderId); w.Start(); worker = w;
            if (Enabled) Apply();
        }

        void Apply()
        {
            if (app.Key == "" || CaptureId == "") return;
            try
            {
                int n = AppDevices.SetForApp(app.Key, AppDevices.Capture, CaptureId);
                appliedExe = app.Key; Remember(app.Key, true);
                Info = n > 0 ? app.Key + "'s mic → " + cable.Label : "Waiting for " + app.Key + " to start…";
                lock (live)
                    if (live.Any(o => o != this && o.cable.Key == cable.Key && o.app.Key != app.Key))
                        Info = "Warning: another App output uses " + cable.Label + " too (both apps hear both)";
            }
            catch (Exception e) { Error = "Can't set " + app.Key + "'s mic: " + e.Message; }
        }

        void Release()
        {
            var exe = appliedExe; appliedExe = null;
            if (exe == null) return;
            try { AppDevices.SetForApp(exe, AppDevices.Capture, null); } catch { }
            Remember(exe, false);
        }

        // Called on the sound thread: switching an app's microphone talks to Windows' audio policy, which would make the
        // sound stutter there, so it is done on a worker thread (whatever the green input says by then).
        public override void OnEnableChanged(bool on)
        {
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (switching)
                {
                    if (worker == null) return;   // stopped meanwhile
                    if (Enabled) Apply(); else { Release(); Info = "Off: " + app.Key + " uses its normal mic"; }
                }
            });
        }
        readonly object switching = new object();

        public override void Watch()
        {
            var w = worker;
            if (w != null && w.Error != null) Error = w.Error;
            if (Enabled && worker != null) Apply();   // the app may have (re)started: switch its new processes too
            // a cable renamed in "Virtual cables" shows its new name here too
            var now = Cables().FirstOrDefault(c => c.Key == cable.Key);
            if (now != null && now.Label != cable.Label) cable.Label = now.Label;
        }

        public override void Process(float[] input, float[] output)
        {
            float target = Enabled ? Db(vol.Value) : 0, step = (target - g) / B;
            for (int i = 0; i < B; i++)
            {
                g += step;
                output[2 * i] = input[2 * i] * g; output[2 * i + 1] = input[2 * i + 1] * g;
            }
            g = target;
            var wk = worker;
            if (wk != null) wk.Ring.Write(output, B);
        }

        // apps whose mic we switched, so a crash doesn't leave them stuck on the cable
        static void Remember(string exe, bool add)
        {
            lock (fileLock)
            {
                try
                {
                    var set = new HashSet<string>(System.IO.File.Exists(StateFile) ? System.IO.File.ReadAllLines(StateFile) : new string[0], StringComparer.OrdinalIgnoreCase);
                    if (add ? set.Add(exe) : set.Remove(exe))
                    {
                        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(StateFile));
                        if (set.Count == 0) System.IO.File.Delete(StateFile); else System.IO.File.WriteAllLines(StateFile, set);
                    }
                }
                catch { }
            }
        }

        public static void RestoreLeftovers()
        {
            try
            {
                if (!System.IO.File.Exists(StateFile)) return;
                foreach (var exe in System.IO.File.ReadAllLines(StateFile)) try { AppDevices.SetForApp(exe, AppDevices.Capture, null); } catch { }
                System.IO.File.Delete(StateFile);
            }
            catch { }
        }
    }
}
