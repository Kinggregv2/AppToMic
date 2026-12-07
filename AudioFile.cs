// Audio file input: MP3, WAV, M4A/AAC, WMA, FLAC… decoded with Windows' own Media Foundation decoders
// (nothing downloaded), converted to 48 kHz stereo and played into the graph.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace AppToMic
{
    // ---------------------------------------------------------------- Media Foundation interop (only what's needed;
    // the placeholder methods keep each interface's method order right)
    [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFAttributes
    {
        void GetItem(); void GetItemType(); void CompareItem(); void Compare();
        void GetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid key, out int value);
        void GetUINT64(); void GetDouble(); void GetGUID(); void GetStringLength(); void GetString(); void GetAllocatedString();
        void GetBlobSize(); void GetBlob(); void GetAllocatedBlob(); void GetUnknown(); void SetItem(); void DeleteItem(); void DeleteAllItems();
        void SetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid key, int value);
        void SetUINT64(); void SetDouble();
        void SetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid key, [In, MarshalAs(UnmanagedType.LPStruct)] Guid value);
        void SetString(); void SetBlob(); void SetUnknown(); void LockStore(); void UnlockStore(); void GetCount(); void GetItemByIndex(); void CopyAllItems();
    }

    [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFMediaType
    {
        void GetItem(); void GetItemType(); void CompareItem(); void Compare();
        void GetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid key, out int value);
        void GetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid key, out long value);
        void GetDouble(); void GetGUID(); void GetStringLength(); void GetString(); void GetAllocatedString();
        void GetBlobSize(); void GetBlob(); void GetAllocatedBlob(); void GetUnknown(); void SetItem(); void DeleteItem(); void DeleteAllItems();
        void SetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid key, int value);
        void SetUINT64(); void SetDouble();
        void SetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid key, [In, MarshalAs(UnmanagedType.LPStruct)] Guid value);
        void SetString(); void SetBlob(); void SetUnknown(); void LockStore(); void UnlockStore(); void GetCount(); void GetItemByIndex(); void CopyAllItems();
        void GetMajorType(); void IsCompressedFormat(); void IsEqual(); void GetRepresentation(); void FreeRepresentation();
    }

    [ComImport, Guid("045FA593-8799-42b8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFMediaBuffer
    {
        void Lock(out IntPtr buffer, out int maxLength, out int currentLength);
        void Unlock();
        void GetCurrentLength(out int length);
        void SetCurrentLength(int length);
        void GetMaxLength(out int length);
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFSample
    {
        void GetItem(); void GetItemType(); void CompareItem(); void Compare(); void GetUINT32(); void GetUINT64(); void GetDouble(); void GetGUID();
        void GetStringLength(); void GetString(); void GetAllocatedString(); void GetBlobSize(); void GetBlob(); void GetAllocatedBlob(); void GetUnknown();
        void SetItem(); void DeleteItem(); void DeleteAllItems(); void SetUINT32(); void SetUINT64(); void SetDouble(); void SetGUID(); void SetString();
        void SetBlob(); void SetUnknown(); void LockStore(); void UnlockStore(); void GetCount(); void GetItemByIndex(); void CopyAllItems();
        void GetSampleFlags(); void SetSampleFlags(); void GetSampleTime(); void SetSampleTime(); void GetSampleDuration(); void SetSampleDuration();
        void GetBufferCount(); void GetBufferByIndex();
        void ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
    }

    [ComImport, Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFSourceReader
    {
        void GetStreamSelection(int streamIndex, out bool selected);
        void SetStreamSelection(int streamIndex, bool selected);
        void GetNativeMediaType(int streamIndex, int typeIndex, out IMFMediaType mediaType);
        void GetCurrentMediaType(int streamIndex, out IMFMediaType mediaType);
        void SetCurrentMediaType(int streamIndex, IntPtr reserved, IMFMediaType mediaType);
        void SetCurrentPosition();
        void ReadSample(int streamIndex, int controlFlags, out int actualStreamIndex, out int streamFlags, out long timestamp, out IMFSample sample);
    }

    static class MediaFile
    {
        [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)] static extern void MFStartup(int version, int flags);
        [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)] static extern void MFCreateMediaType(out IMFMediaType type);
        [DllImport("mfreadwrite.dll", ExactSpelling = true, PreserveSig = false)]
        static extern void MFCreateSourceReaderFromURL([MarshalAs(UnmanagedType.LPWStr)] string url, IntPtr attributes, out IMFSourceReader reader);

        static readonly Guid MT_MAJOR = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f"), MT_SUB = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        static readonly Guid AUDIO = new Guid("73647561-0000-0010-8000-00AA00389B71"), FLOAT = new Guid("00000003-0000-0010-8000-00AA00389B71");
        static readonly Guid CHANNELS = new Guid("37e48bf5-645e-4c5b-89de-ada9e29b696a"), RATE = new Guid("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
        const int FIRST_AUDIO = unchecked((int)0xFFFFFFFD), END_OF_STREAM = 2;
        static bool started;

        // Decodes the whole file to 48 kHz interleaved stereo floats. Run it on an MTA thread.
        public static float[] Decode(string path, Action<double> progressSeconds)
        {
            if (!started) { MFStartup(0x00020070, 0); started = true; }
            IMFSourceReader r;
            MFCreateSourceReaderFromURL(path, IntPtr.Zero, out r);
            try
            {
                r.SetStreamSelection(-2 /* all streams */, false);
                r.SetStreamSelection(FIRST_AUDIO, true);
                IMFMediaType want; MFCreateMediaType(out want);
                want.SetGUID(MT_MAJOR, AUDIO); want.SetGUID(MT_SUB, FLOAT);
                r.SetCurrentMediaType(FIRST_AUDIO, IntPtr.Zero, want);
                IMFMediaType got; r.GetCurrentMediaType(FIRST_AUDIO, out got);
                int ch, rate; got.GetUINT32(CHANNELS, out ch); got.GetUINT32(RATE, out rate);
                Marshal.ReleaseComObject(want); Marshal.ReleaseComObject(got);

                // read everything as stereo at the file's own rate
                var native = new List<float>(rate * 2 * 60);
                var tmp = new float[0];
                while (true)
                {
                    int idx, flags; long ts; IMFSample s;
                    r.ReadSample(FIRST_AUDIO, 0, out idx, out flags, out ts, out s);
                    if (s != null)
                    {
                        IMFMediaBuffer b; s.ConvertToContiguousBuffer(out b);
                        IntPtr p; int max, len; b.Lock(out p, out max, out len);
                        int n = len / 4;
                        if (tmp.Length < n) tmp = new float[n];
                        Marshal.Copy(p, tmp, 0, n);
                        b.Unlock();
                        Marshal.ReleaseComObject(b); Marshal.ReleaseComObject(s);
                        for (int i = 0; i + ch <= n; i += ch)
                        {
                            if (ch == 1) { native.Add(tmp[i]); native.Add(tmp[i]); }
                            else { native.Add(tmp[i]); native.Add(tmp[i + 1]); }   // extra channels (surround) are left out
                        }
                        if (progressSeconds != null) progressSeconds(native.Count / 2.0 / rate);
                    }
                    if ((flags & END_OF_STREAM) != 0) break;
                }
                return Resample(native, rate);
            }
            finally { Marshal.ReleaseComObject(r); }
        }

        // cubic (Catmull-Rom) resampling of interleaved stereo to 48 kHz
        static float[] Resample(List<float> src, int rate)
        {
            int frames = src.Count / 2;
            if (rate == Audio.RATE) return src.ToArray();
            double step = rate / (double)Audio.RATE;
            int outFrames = (int)(frames / step);
            var o = new float[outFrames * 2];
            for (int i = 0; i < outFrames; i++)
            {
                double x = i * step; int i1 = (int)x; double t = x - i1;
                for (int c = 0; c < 2; c++)
                {
                    float y0 = src[Math.Max(0, i1 - 1) * 2 + c], y1 = src[i1 * 2 + c];
                    float y2 = src[Math.Min(frames - 1, i1 + 1) * 2 + c], y3 = src[Math.Min(frames - 1, i1 + 2) * 2 + c];
                    double a = -0.5 * y0 + 1.5 * y1 - 1.5 * y2 + 0.5 * y3, bb = y0 - 2.5 * y1 + 2 * y2 - 0.5 * y3, cc = -0.5 * y0 + 0.5 * y2;
                    o[2 * i + c] = (float)(((a * t + bb) * t + cc) * t + y1);
                }
            }
            return o;
        }
    }

    // ---------------------------------------------------------------- the node
    class AudioFileNode : Node
    {
        readonly Param file, playing, loop;
        volatile float[] audio;          // 48 kHz stereo, decoded
        string loadedPath = "";
        int pos;                          // frame position
        volatile bool loading;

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
            using (var d = new OpenFileDialog
            {
                Title = "Choose an audio file",
                Filter = "Audio files|*.mp3;*.wav;*.m4a;*.aac;*.wma;*.flac;*.ogg;*.mp4|All files|*.*",
            })
            {
                if (file.Key.Length > 0) try { d.InitialDirectory = Path.GetDirectoryName(file.Key); } catch { }
                if (d.ShowDialog() != DialogResult.OK) return;
                file.Key = d.FileName;
                pos = 0;
                Load();
            }
        }

        void Load()
        {
            string path = file.Key.Trim();
            if (path == loadedPath && audio != null) return;
            loadedPath = path; audio = null; pos = 0;
            if (path.Length == 0) { Info = null; Error = null; return; }
            if (!File.Exists(path)) { Error = "File not found: " + Path.GetFileName(path); return; }
            Error = null; loading = true; Info = "Loading " + Path.GetFileName(path) + "…";
            var th = new Thread(() =>
            {
                try
                {
                    var a = MediaFile.Decode(path, s => { Info = "Loading " + Path.GetFileName(path) + "… " + Time(s); });
                    if (loadedPath == path) audio = a;
                }
                catch (Exception e) { if (loadedPath == path) Error = "Can't read this file (" + e.Message.Trim() + ")"; }
                finally { loading = false; }
            }) { IsBackground = true, Name = "audio-file" };
            th.SetApartmentState(ApartmentState.MTA);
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
