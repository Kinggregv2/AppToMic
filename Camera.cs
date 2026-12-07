// Camera input: any camera Windows knows (USB webcams, built-in cameras, and Android phones in their
// "USB webcam" mode, Android 14+), read with Windows' own Media Foundation. Nothing is downloaded.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace AppToMic
{
    [ComImport, Guid("7FEE9E9A-4A89-47a6-899C-B6A53A70FB67"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFActivate
    {
        void GetItem(); void GetItemType(); void CompareItem(); void Compare(); void GetUINT32(); void GetUINT64(); void GetDouble(); void GetGUID();
        void GetStringLength(); void GetString();
        [PreserveSig] int GetAllocatedString([In, MarshalAs(UnmanagedType.LPStruct)] Guid key, out IntPtr value, out int length);
        void GetBlobSize(); void GetBlob(); void GetAllocatedBlob(); void GetUnknown(); void SetItem(); void DeleteItem(); void DeleteAllItems();
        void SetUINT32(); void SetUINT64(); void SetDouble(); void SetGUID(); void SetString(); void SetBlob(); void SetUnknown();
        void LockStore(); void UnlockStore(); void GetCount(); void GetItemByIndex(); void CopyAllItems();
        [PreserveSig] int ActivateObject([In, MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr obj);
        [PreserveSig] int ShutdownObject();
        [PreserveSig] int DetachObject();
    }

    static class Cameras
    {
        [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)] static extern void MFStartup(int version, int flags);
        [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)] static extern void MFCreateAttributes(out IMFAttributes attributes, int size);
        [DllImport("mf.dll", ExactSpelling = true)] static extern int MFEnumDeviceSources(IMFAttributes attributes, out IntPtr devices, out int count);

        static readonly Guid SOURCE_TYPE = new Guid("c60ac5fe-252a-478f-a0ef-bc8fa5f7cad3"), VIDCAP = new Guid("8ac3587a-4ae7-42d8-99e0-0a6013eef90f");
        static readonly Guid FRIENDLY_NAME = new Guid("60d0e559-52f8-4fa2-bbce-acdb34a8ec01"), SYMBOLIC_LINK = new Guid("58f0aad8-22bf-4f8a-bb3d-d2c4978c6e2f");
        static bool started;

        public class Device { public string Name, Link; public IMFActivate Activate; }

        static string Str(IMFActivate a, Guid key)
        {
            IntPtr p; int n;
            if (a.GetAllocatedString(key, out p, out n) < 0 || p == IntPtr.Zero) return "";
            try { return Marshal.PtrToStringUni(p, n); } finally { Marshal.FreeCoTaskMem(p); }
        }

        // every camera; release the ones you don't keep with Release()
        public static List<Device> List()
        {
            if (!started) { MFStartup(0x00020070, 0); started = true; }
            var list = new List<Device>();
            IMFAttributes attrs; MFCreateAttributes(out attrs, 1);
            attrs.SetGUID(SOURCE_TYPE, VIDCAP);
            IntPtr arr; int count;
            try
            {
                if (MFEnumDeviceSources(attrs, out arr, out count) < 0) return list;
                for (int i = 0; i < count; i++)
                {
                    var a = (IMFActivate)Marshal.GetObjectForIUnknown(Marshal.ReadIntPtr(arr, i * IntPtr.Size));
                    Marshal.Release(Marshal.ReadIntPtr(arr, i * IntPtr.Size));
                    list.Add(new Device { Activate = a, Name = Str(a, FRIENDLY_NAME), Link = Str(a, SYMBOLIC_LINK) });
                }
                Marshal.FreeCoTaskMem(arr);
            }
            finally { Marshal.ReleaseComObject(attrs); }
            return list;
        }

        public static void Release(IEnumerable<Device> devs) { foreach (var d in devs) try { Marshal.ReleaseComObject(d.Activate); } catch { } }
    }

    // ================================================================== camera input
    class CameraNode : Node
    {
        [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)] static extern void MFCreateMediaType(out IMFMediaType type);
        [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)] static extern void MFCreateAttributes(out IMFAttributes attributes, int size);
        [DllImport("mfreadwrite.dll", ExactSpelling = true, PreserveSig = false)]
        static extern void MFCreateSourceReaderFromMediaSource(IntPtr source, IMFAttributes attributes, out IMFSourceReader reader);

        static readonly Guid IID_MediaSource = new Guid("279a808d-aec7-40c8-9c6b-a6b492c78a66");
        static readonly Guid ADVANCED_PROCESSING = new Guid("0f81da2c-b537-4672-a8b2-a681b17307a3");
        static readonly Guid MT_MAJOR = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f"), MT_SUB = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        static readonly Guid VIDEO = new Guid("73646976-0000-0010-8000-00AA00389B71"), NV12 = new Guid("3231564E-0000-0010-8000-00AA00389B71");
        static readonly Guid FRAME_SIZE = new Guid("1652c33d-d6b2-4012-b834-72030849a37d"), FRAME_RATE = new Guid("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
        static readonly Guid STRIDE = new Guid("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
        const int FIRST_VIDEO = unchecked((int)0xFFFFFFFC), ALL = unchecked((int)0xFFFFFFFE);

        delegate int ShutdownFn(IntPtr self);

        readonly Param cam, quality, mirror;
        Thread thread; volatile bool stop;
        volatile IntPtr liveSource;
        readonly VideoFrame[] pool = new VideoFrame[4]; int next;

        public CameraNode()
        {
            HasInput = false; OutKind = PortKind.Video;
            cam = Choice("Camera", CameraList, "", "(click to pick a camera)");
            cam.OnChanged = Restart;
            quality = Choice("Quality", () => new List<Option> {
                new Option("0", "Best the camera has"), new Option("2160", "Up to 4K"), new Option("1080", "Up to 1080p"),
                new Option("720", "Up to 720p"), new Option("480", "Up to 480p") }, "1080", "Up to 1080p");
            quality.OnChanged = Restart;
            mirror = Toggle("Mirror (flip left/right)", false);
        }

        public override string SourceMeta { get { return "Camera: " + cam.Label; } }
        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }

        static List<Option> CameraList()
        {
            var devs = Cameras.List();
            try
            {
                var o = devs.Select(d => new Option(d.Link, d.Name)).ToList();
                if (o.Count == 0) o.Add(new Option("", "(no camera found: plug one in, or set your Android phone's USB mode to Webcam)"));
                return o;
            }
            finally { Cameras.Release(devs); }
        }

        public override void Start() { Restart(); }
        public override void Stop()
        {
            stop = true;
            var t = thread; thread = null;
            ShutdownSource();   // unblocks a read that's waiting for the camera
            if (t != null) t.Join(2000);
        }

        void ShutdownSource()
        {
            var s = liveSource;
            if (s == IntPtr.Zero) return;
            try
            {
                IntPtr fn = Marshal.ReadIntPtr(Marshal.ReadIntPtr(s), 12 * IntPtr.Size);   // IMFMediaSource::Shutdown
                ((ShutdownFn)Marshal.GetDelegateForFunctionPointer(fn, typeof(ShutdownFn)))(s);
            }
            catch { }
        }

        void Restart()
        {
            Stop();
            if (!Engine.Running) return;
            if (cam.Key == "") { Error = "Pick a camera"; return; }
            Error = null; Info = "Opening the camera…"; stop = false;
            thread = new Thread(Run) { IsBackground = true, Name = "camera" };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        void Run()
        {
            while (!stop)
            {
                string problem = RunOnce();
                if (stop) break;
                Error = problem;
                for (int i = 0; i < 30 && !stop; i++) Thread.Sleep(100);   // unplugged or busy: try again in 3 s
            }
        }

        // opens the camera and reads until stopped; returns why it stopped
        string RunOnce()
        {
            var devs = Cameras.List();
            IntPtr source = IntPtr.Zero; IMFSourceReader r = null;
            try
            {
                var dev = devs.FirstOrDefault(d => d.Link == cam.Key) ?? devs.FirstOrDefault(d => d.Name == cam.Label);
                if (dev == null) return "Camera not connected: " + cam.Label;
                if (dev.Activate.ActivateObject(IID_MediaSource, out source) < 0 || source == IntPtr.Zero)
                    return "Can't open the camera (in use by another app, or blocked in Windows Settings → Privacy → Camera)";
                liveSource = source;
                IMFAttributes attrs; MFCreateAttributes(out attrs, 1);
                attrs.SetUINT32(ADVANCED_PROCESSING, 1);   // lets Windows decode and convert whatever the camera sends
                MFCreateSourceReaderFromMediaSource(source, attrs, out r);
                Marshal.ReleaseComObject(attrs);
                r.SetStreamSelection(ALL, false); r.SetStreamSelection(FIRST_VIDEO, true);

                // pick the camera's own mode: biggest picture within the quality limit, then the smoothest (up to 60 fps)
                int limit = int.Parse(quality.Key);
                IMFMediaType best = null; long bestScore = -1;
                for (int i = 0; ; i++)
                {
                    IMFMediaType t;
                    try { r.GetNativeMediaType(FIRST_VIDEO, i, out t); } catch { break; }
                    long size = 0, rate = 0;
                    try { t.GetUINT64(FRAME_SIZE, out size); } catch { }
                    try { t.GetUINT64(FRAME_RATE, out rate); } catch { }
                    int w = (int)(size >> 32), h = (int)(size & 0xffffffff);
                    double fps = (rate & 0xffffffff) == 0 ? 0 : (rate >> 32) / (double)(rate & 0xffffffff);
                    if (limit > 0 && h > limit) { Marshal.ReleaseComObject(t); continue; }
                    long score = (long)w * h * 100 + (long)Math.Min(fps, 60);
                    if (score > bestScore) { if (best != null) Marshal.ReleaseComObject(best); best = t; bestScore = score; }
                    else Marshal.ReleaseComObject(t);
                }
                if (best != null) { try { r.SetCurrentMediaType(FIRST_VIDEO, IntPtr.Zero, best); } catch { } Marshal.ReleaseComObject(best); }

                IMFMediaType want; MFCreateMediaType(out want);
                want.SetGUID(MT_MAJOR, VIDEO); want.SetGUID(MT_SUB, NV12);
                try { r.SetCurrentMediaType(FIRST_VIDEO, IntPtr.Zero, want); }
                catch (Exception e) { return "The camera's picture format isn't supported (" + e.Message.Trim() + ")"; }
                finally { Marshal.ReleaseComObject(want); }

                IMFMediaType cur; r.GetCurrentMediaType(FIRST_VIDEO, out cur);
                long fs; cur.GetUINT64(FRAME_SIZE, out fs);
                int fw = (int)(fs >> 32), fh = (int)(fs & 0xffffffff), stride = fw;
                try { int s; cur.GetUINT32(STRIDE, out s); stride = Math.Abs(s); } catch { }
                Marshal.ReleaseComObject(cur);

                Error = null;
                var raw = new byte[0];
                var clock = System.Diagnostics.Stopwatch.StartNew(); int count = 0; double fpsShown = 0;
                while (!stop)
                {
                    int idx, flags; long ts; IMFSample smp;
                    r.ReadSample(FIRST_VIDEO, 0, out idx, out flags, out ts, out smp);
                    if ((flags & 2) != 0) return "The camera stopped (unplugged?)";
                    if (smp == null) continue;
                    try
                    {
                        if (!Enabled) continue;
                        IMFMediaBuffer b; smp.ConvertToContiguousBuffer(out b);
                        IntPtr p; int max, len; b.Lock(out p, out max, out len);
                        var f = pool[next];
                        if (f == null || f.W != fw || f.H != fh) pool[next] = f = new VideoFrame(fw, fh);
                        next = (next + 1) % pool.Length;
                        if (raw.Length < len) raw = new byte[len];
                        MediaPlayer.Nv12ToBgra(p, len, fw, fh, stride, raw, f);
                        b.Unlock(); Marshal.ReleaseComObject(b);
                        if (mirror.On) Frames.FlipH(f);
                        EmitFrame(f, SourceMeta);
                        count++;
                        if (clock.ElapsedMilliseconds >= 1000) { fpsShown = count * 1000.0 / clock.ElapsedMilliseconds; count = 0; clock.Restart(); }
                        Info = fw + "×" + fh + " · " + fpsShown.ToString("0") + " fps";
                    }
                    finally { Marshal.ReleaseComObject(smp); }
                }
                return null;
            }
            catch (Exception e) { return stop ? null : "Camera: " + e.Message.Trim(); }
            finally
            {
                if (r != null) try { Marshal.ReleaseComObject(r); } catch { }
                ShutdownSource(); liveSource = IntPtr.Zero;
                if (source != IntPtr.Zero) Marshal.Release(source);
                foreach (var d in devs) try { d.Activate.ShutdownObject(); } catch { }
                Cameras.Release(devs);
            }
        }
    }
}
