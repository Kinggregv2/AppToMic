// Screen sharing on Wayland. Apps can't read the screen themselves there; they ask the desktop
// (xdg-desktop-portal, "ScreenCast"), the desktop shows its own "share which screen or window?" dialog, and
// the chosen picture then arrives as a PipeWire video stream whose node number we get back.
//   CreateSession → SelectSources → Start, each answered by a "Response" signal on a request object.
// The answer to Start carries a token that lets the next start reuse the choice without asking again.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Tmds.DBus.Protocol;

namespace AppToMic
{
    class ScreenCast : IDisposable
    {
        const string Service = "org.freedesktop.portal.Desktop", ObjPath = "/org/freedesktop/portal/desktop";
        const string Iface = "org.freedesktop.portal.ScreenCast";

        class Reply { public uint Code; public Dictionary<string, VariantValue> Results; }

        DBusConnection con;
        string sender, session;
        IDisposable closedWatch;
        static int counter;

        public uint Node;                 // the PipeWire node carrying the picture
        public volatile bool Closed;      // the user (or the desktop) ended the sharing
        public bool Cancelled;            // the user closed the dialog without choosing

        static string TokenFile { get { return Path.Combine(AppPaths.Config, "screencast-token"); } }

        public static void ForgetChoice() { try { File.Delete(TokenFile); } catch { } }

        // Asks the desktop for a screen or window. Blocks while the dialog is open; `cancel` aborts the wait.
        // Returns null with `error` set when it didn't work out.
        public static ScreenCast Open(bool cursor, Func<bool> cancel, out string error, out bool cancelled)
        {
            var c = new ScreenCast();
            cancelled = false;
            try
            {
                error = c.Begin(cursor, cancel);
                cancelled = c.Cancelled;
                if (error == null) return c;
            }
            catch (Exception e)
            {
                var inner = e is AggregateException && e.InnerException != null ? e.InnerException : e;
                error = inner.Message.Contains("ServiceUnknown") || inner.Message.Contains("not activatable")
                    ? "Screen sharing needs xdg-desktop-portal (KDE Plasma and GNOME come with it)"
                    : "Screen sharing isn't available (" + inner.Message.Trim() + ")";
            }
            c.Dispose();
            return null;
        }

        string Begin(bool cursor, Func<bool> cancel)
        {
            string address = DBusAddress.Session;
            if (string.IsNullOrEmpty(address)) return "Screen sharing isn't available (no desktop session bus)";
            con = new DBusConnection(address);
            if (!con.ConnectAsync().AsTask().Wait(5000)) return "Screen sharing isn't available (the session bus doesn't answer)";
            sender = (con.UniqueName ?? "").TrimStart(':').Replace('.', '_');

            string sessionToken = "apptomic" + Environment.ProcessId + "_" + Interlocked.Increment(ref counter);
            var r = Request("CreateSession", false, false, new Dictionary<string, VariantValue> { { "session_handle_token", sessionToken } }, 15000, cancel);
            if (r == null) return "The desktop's screen sharing service didn't answer (is xdg-desktop-portal installed?)";
            VariantValue v;
            if (r.Code != 0 || !r.Results.TryGetValue("session_handle", out v)) return "The desktop refused to start screen sharing";
            session = v.GetString();

            closedWatch = con.AddMatchAsync<bool>(
                new MatchRule { Type = MessageType.Signal, Interface = "org.freedesktop.portal.Session", Member = "Closed", Path = session },
                (Message m, object s) => true,
                (Exception ex, bool b, object rs, object hs) => { Closed = true; },
                ObserverFlags.None, null, null, false).AsTask().Result;

            var opts = new Dictionary<string, VariantValue>
            {
                { "types", (uint)3 },                      // 1 = screens, 2 = windows
                { "multiple", false },
                { "cursor_mode", (uint)(cursor ? 2 : 1) }, // 2 = the pointer is drawn into the picture, 1 = hidden
                { "persist_mode", (uint)2 }                // remember the choice until it's revoked
            };
            string token = null;
            try { if (File.Exists(TokenFile)) token = File.ReadAllText(TokenFile).Trim(); } catch { }
            if (!string.IsNullOrEmpty(token)) opts["restore_token"] = token;
            r = Request("SelectSources", true, false, opts, 15000, cancel);
            if (r == null) return "The desktop's screen sharing service didn't answer";
            if (r.Code != 0) return "The desktop refused the screen sharing request";

            // the desktop's own dialog is open during this one (unless the remembered choice is reused)
            r = Request("Start", true, true, new Dictionary<string, VariantValue>(), 600000, cancel);
            if (r == null) return "Nothing was picked to share";
            if (r.Code == 1) { Cancelled = true; return "Screen sharing was cancelled. Use \"Pick a screen or window…\" to choose one."; }
            if (r.Code != 0 || !r.Results.TryGetValue("streams", out v) || v.Count < 1) return "The desktop gave no picture to share";
            Node = v.GetItem(0).GetItem(0).GetUInt32();
            if (r.Results.TryGetValue("restore_token", out v))
                try { Directory.CreateDirectory(AppPaths.Config); File.WriteAllText(TokenFile, v.GetString()); } catch { }
            return null;
        }

        // One portal request: subscribes to its Response first, then makes the call. Null: no answer (or cancelled).
        Reply Request(string member, bool withSession, bool withParentWindow, Dictionary<string, VariantValue> options, int timeoutMs, Func<bool> cancel)
        {
            string token = "apptomic" + Environment.ProcessId + "_" + Interlocked.Increment(ref counter);
            string path = ObjPath + "/request/" + sender + "/" + token;
            options["handle_token"] = token;
            var done = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
            IDisposable sub = con.AddMatchAsync<Reply>(
                new MatchRule { Type = MessageType.Signal, Interface = "org.freedesktop.portal.Request", Member = "Response", Path = path },
                (Message m, object s) =>
                {
                    var rd = m.GetBodyReader();
                    var reply = new Reply { Code = rd.ReadUInt32(), Results = new Dictionary<string, VariantValue>() };
                    ArrayEnd end = rd.ReadDictionaryStart();
                    while (rd.HasNext(end)) { string k = rd.ReadString(); reply.Results[k] = rd.ReadVariantValue(); }
                    return reply;
                },
                (Exception ex, Reply v, object rs, object hs) => { if (ex != null) done.TrySetException(ex); else done.TrySetResult(v); },
                ObserverFlags.None, null, null, false).AsTask().Result;
            try
            {
                MessageBuffer msg;
                using (var w = con.GetMessageWriter())
                {
                    w.WriteMethodCallHeader(Service, ObjPath, Iface, member, (withSession ? "o" : "") + (withParentWindow ? "s" : "") + "a{sv}");
                    if (withSession) w.WriteObjectPath(session);
                    if (withParentWindow) w.WriteString("");
                    w.WriteDictionary(options);
                    msg = w.CreateMessage();
                }
                if (!con.CallMethodAsync(msg).Wait(15000)) return null;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < timeoutMs)
                {
                    if (done.Task.Wait(100)) return done.Task.Result;
                    if (cancel != null && cancel()) return null;
                }
                return null;
            }
            finally { sub.Dispose(); }
        }

        public void Dispose()
        {
            var c = con; con = null;
            if (c == null) return;
            try
            {
                if (session != null && !Closed)
                {
                    MessageBuffer msg;
                    using (var w = c.GetMessageWriter())
                    {
                        w.WriteMethodCallHeader(Service, session, "org.freedesktop.portal.Session", "Close");
                        msg = w.CreateMessage();
                    }
                    c.CallMethodAsync(msg).Wait(1000);
                }
            }
            catch { }
            try { if (closedWatch != null) closedWatch.Dispose(); } catch { }
            try { c.Dispose(); } catch { }
        }
    }
}
