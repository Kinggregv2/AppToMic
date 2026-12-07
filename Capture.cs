// Screen capture with Windows' Desktop Duplication (DXGI), the method OBS uses. The graphics card hands over
// each new desktop image, so it's fast, light on the CPU, goes up to the monitor's refresh rate, and also
// captures fullscreen games. Called through the raw COM tables (no extra libraries are needed).
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace AppToMic
{
    class DesktopDup : IDisposable
    {
        [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);
        [DllImport("d3d11.dll")]
        static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags, IntPtr levels, uint numLevels,
                                            uint sdk, out IntPtr device, out int level, out IntPtr context);

        // vtable slots (checked against the Windows SDK headers)
        const int FACTORY1_ENUMADAPTERS1 = 12, ADAPTER_ENUMOUTPUTS = 7, OUTPUT_GETDESC = 7, OUTPUT1_DUPLICATE = 22;
        const int DUP_ACQUIRE = 8, DUP_RELEASEFRAME = 14, DEVICE_CREATETEX2D = 5, TEX_GETDESC = 10;
        const int CTX_MAP = 14, CTX_UNMAP = 15, CTX_COPYRESOURCE = 47;
        const int WAIT_TIMEOUT = unchecked((int)0x887A0027), ACCESS_LOST = unchecked((int)0x887A0026);
        static Guid IID_Factory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        static Guid IID_Output1 = new Guid("00cddea8-939b-4b83-a340-a685226666cc");
        static Guid IID_Tex2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

        [StructLayout(LayoutKind.Sequential)]
        struct TexDesc { public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CPUAccessFlags, MiscFlags; }
        [StructLayout(LayoutKind.Sequential)] struct Mapped { public IntPtr Data; public uint RowPitch, DepthPitch; }

        delegate int EnumFn(IntPtr self, uint i, out IntPtr result);
        delegate int GetDescFn(IntPtr self, IntPtr desc);
        delegate int DuplicateFn(IntPtr self, IntPtr device, out IntPtr dup);
        delegate int AcquireFn(IntPtr self, uint timeout, IntPtr info, out IntPtr resource);
        delegate int ReleaseFrameFn(IntPtr self);
        delegate int CreateTexFn(IntPtr self, ref TexDesc desc, IntPtr init, out IntPtr tex);
        delegate void TexDescFn(IntPtr self, out TexDesc desc);
        delegate int MapFn(IntPtr self, IntPtr res, uint sub, int type, uint flags, out Mapped m);
        delegate void UnmapFn(IntPtr self, IntPtr res, uint sub);
        delegate void CopyFn(IntPtr self, IntPtr dst, IntPtr src);

        static T Fn<T>(IntPtr obj, int slot) where T : class
        {
            IntPtr fn = Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size);
            return (T)(object)Marshal.GetDelegateForFunctionPointer(fn, typeof(T));
        }
        static void Rel(ref IntPtr p) { if (p != IntPtr.Zero) { Marshal.Release(p); p = IntPtr.Zero; } }

        IntPtr device, context, dup, staging;
        AcquireFn acquire; ReleaseFrameFn releaseFrame; MapFn map; UnmapFn unmap; CopyFn copy;
        readonly IntPtr info = Marshal.AllocHGlobal(64);
        public readonly Rectangle Bounds;   // the monitor's place on the desktop
        int w, h;
        readonly VideoFrame[] pool = new VideoFrame[4]; int next;
        VideoFrame last;

        DesktopDup(Rectangle bounds) { Bounds = bounds; }

        // the monitor with this device name (Screen.DeviceName, e.g. \\.\DISPLAY1); null if Desktop Duplication
        // can't be used for it (then the caller falls back to the older copy-the-screen method)
        public static DesktopDup Open(string deviceName, out string why)
        {
            why = null;
            IntPtr factory = IntPtr.Zero;
            if (CreateDXGIFactory1(ref IID_Factory1, out factory) < 0) { why = "no DXGI"; return null; }
            try
            {
                var enumAdapters = Fn<EnumFn>(factory, FACTORY1_ENUMADAPTERS1);
                IntPtr adapter;
                for (uint a = 0; enumAdapters(factory, a, out adapter) >= 0; a++)
                {
                    try
                    {
                        var enumOutputs = Fn<EnumFn>(adapter, ADAPTER_ENUMOUTPUTS);
                        IntPtr output;
                        for (uint o = 0; enumOutputs(adapter, o, out output) >= 0; o++)
                        {
                            try
                            {
                                IntPtr desc = Marshal.AllocHGlobal(128);
                                try
                                {
                                    if (Fn<GetDescFn>(output, OUTPUT_GETDESC)(output, desc) < 0) continue;
                                    string name = Marshal.PtrToStringUni(desc, 32).TrimEnd('\0');
                                    if (!string.Equals(name, deviceName, StringComparison.OrdinalIgnoreCase)) continue;
                                    var r = Rectangle.FromLTRB(Marshal.ReadInt32(desc, 64), Marshal.ReadInt32(desc, 68), Marshal.ReadInt32(desc, 72), Marshal.ReadInt32(desc, 76));
                                    int rotation = Marshal.ReadInt32(desc, 84);
                                    if (rotation > 1) { why = "rotated monitor"; return null; }
                                    var d = new DesktopDup(r);
                                    if (!d.Init(adapter, output, out why)) { d.Dispose(); return null; }
                                    return d;
                                }
                                finally { Marshal.FreeHGlobal(desc); }
                            }
                            finally { Rel(ref output); }
                        }
                    }
                    finally { Rel(ref adapter); }
                }
                why = "monitor not found";
                return null;
            }
            finally { Rel(ref factory); }
        }

        bool Init(IntPtr adapter, IntPtr output, out string why)
        {
            why = null;
            int level;
            int hr = D3D11CreateDevice(adapter, 0 /* unknown: use the adapter given */, IntPtr.Zero, 0x20 /* BGRA */, IntPtr.Zero, 0, 7, out device, out level, out context);
            if (hr < 0) { why = "Direct3D 11 unavailable (0x" + hr.ToString("X8") + ")"; return false; }
            IntPtr output1;
            if (Marshal.QueryInterface(output, ref IID_Output1, out output1) < 0) { why = "Windows too old"; return false; }
            try
            {
                hr = Fn<DuplicateFn>(output1, OUTPUT1_DUPLICATE)(output1, device, out dup);
                if (hr < 0) { why = "duplication refused (0x" + hr.ToString("X8") + ")"; return false; }
            }
            finally { Rel(ref output1); }
            acquire = Fn<AcquireFn>(dup, DUP_ACQUIRE); releaseFrame = Fn<ReleaseFrameFn>(dup, DUP_RELEASEFRAME);
            map = Fn<MapFn>(context, CTX_MAP); unmap = Fn<UnmapFn>(context, CTX_UNMAP); copy = Fn<CopyFn>(context, CTX_COPYRESOURCE);
            return true;
        }

        // The newest desktop image (or the previous one if nothing changed). Throws when the duplication was
        // lost (resolution change, fullscreen switch, …): the caller opens a new one.
        public VideoFrame Grab()
        {
            IntPtr res;
            int hr = acquire(dup, 0, info, out res);
            if (hr == WAIT_TIMEOUT) return last;
            if (hr == ACCESS_LOST) throw new InvalidOperationException("display changed");
            if (hr < 0) { if (last != null) return last; throw new InvalidOperationException("capture error 0x" + hr.ToString("X8")); }
            try
            {
                // AccumulatedFrames == 0: only the mouse moved, the picture is unchanged
                if (Marshal.ReadInt32(info, 16) == 0 && last != null) return last;
                IntPtr tex;
                if (Marshal.QueryInterface(res, ref IID_Tex2D, out tex) < 0) return last;
                try
                {
                    TexDesc d; Fn<TexDescFn>(tex, TEX_GETDESC)(tex, out d);
                    if (staging == IntPtr.Zero || d.Width != w || d.Height != h)
                    {
                        Rel(ref staging);
                        w = (int)d.Width; h = (int)d.Height;
                        var sd = new TexDesc { Width = d.Width, Height = d.Height, MipLevels = 1, ArraySize = 1, Format = d.Format, SampleCount = 1,
                                               Usage = 3 /* staging */, CPUAccessFlags = 0x20000 /* read */ };
                        hr = Fn<CreateTexFn>(device, DEVICE_CREATETEX2D)(device, ref sd, IntPtr.Zero, out staging);
                        if (hr < 0) throw new InvalidOperationException("can't make a copy texture (0x" + hr.ToString("X8") + ")");
                    }
                    copy(context, staging, tex);
                }
                finally { Rel(ref tex); }
            }
            finally { Marshal.Release(res); releaseFrame(dup); }

            Mapped m;
            hr = map(context, staging, 0, 1 /* read */, 0, out m);
            if (hr < 0) return last;
            try
            {
                var f = pool[next];
                if (f == null || f.W != w || f.H != h) pool[next] = f = new VideoFrame(w, h);
                next = (next + 1) % pool.Length;
                int rowBytes = w * 4;
                for (int y = 0; y < h; y++) Marshal.Copy(m.Data + y * (int)m.RowPitch, f.Px, y * rowBytes, rowBytes);
                last = f;
            }
            finally { unmap(context, staging, 0); }
            return last;
        }

        public void Dispose()
        {
            Rel(ref staging); Rel(ref dup); Rel(ref context); Rel(ref device);
        }

        // ---- the mouse pointer isn't part of the duplicated image: draw it into the frame
        [DllImport("user32.dll")] static extern bool GetCursorInfo(ref CURSORINFO ci);
        [DllImport("user32.dll")] static extern bool DrawIconEx(IntPtr hdc, int x, int y, IntPtr icon, int w, int h, int step, IntPtr brush, int flags);
        [DllImport("user32.dll")] static extern bool GetIconInfo(IntPtr icon, out ICONINFO info);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
        [StructLayout(LayoutKind.Sequential)] struct CURSORINFO { public int cbSize, flags; public IntPtr hCursor; public Point pos; }
        [StructLayout(LayoutKind.Sequential)] struct ICONINFO { public bool fIcon; public int xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }

        // returns a copy of f with the pointer drawn on it (f itself may be shared, so it isn't changed)
        public static VideoFrame WithCursor(VideoFrame f, Rectangle area, VideoFrame into)
        {
            var ci = new CURSORINFO { cbSize = Marshal.SizeOf(typeof(CURSORINFO)) };
            if (!GetCursorInfo(ref ci) || (ci.flags & 1) == 0) return f;
            int x = (ci.pos.X - area.X) * f.W / Math.Max(1, area.Width), y = (ci.pos.Y - area.Y) * f.H / Math.Max(1, area.Height);
            if (x < -64 || y < -64 || x >= f.W || y >= f.H) return f;
            ICONINFO ii; int hx = 0, hy = 0;
            if (GetIconInfo(ci.hCursor, out ii))
            {
                hx = ii.xHotspot; hy = ii.yHotspot;
                if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
                if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
            }
            Buffer.BlockCopy(f.Px, 0, into.Px, 0, f.Px.Length);
            var pin = GCHandle.Alloc(into.Px, GCHandleType.Pinned);
            try
            {
                using (var bmp = new Bitmap(into.W, into.H, into.W * 4, PixelFormat.Format32bppRgb, pin.AddrOfPinnedObject()))
                using (var g = Graphics.FromImage(bmp))
                {
                    var hdc = g.GetHdc();
                    DrawIconEx(hdc, x - hx, y - hy, ci.hCursor, 0, 0, 0, IntPtr.Zero, 3);
                    g.ReleaseHdc(hdc);
                }
            }
            finally { pin.Free(); }
            return into;
        }
    }
}
