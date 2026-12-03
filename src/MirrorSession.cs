using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MirrorDock
{
    // One live mirror of one phone, using MirrorDock's own phone engine.
    class MirrorSession
    {
        public string Serial, Name;
        public Options Opts;
        public MirrorWindow Win;
        public System.Windows.Forms.Form Bar;   // control mode bar (mirror windows have their button bar built in)
        public int DevW, DevH;
        public DateTime Started;
        public string LastError;
        public volatile bool Stopping;
        public bool H264 { get; private set; }
        public bool AudioOn { get; private set; }

        public event Action<MirrorSession, string> Line;
        public event Action<MirrorSession, bool> Ended;        // bool = dropped unexpectedly
        public event Action<MirrorSession, string> PhoneClipboard;
        public string ScreenSpec;     // null = mirror the phone; "app:WxH/dpi:pkg" or "desktop:WxH/dpi" = its own screen
        public string SessionKey { get { return ScreenSpec == null ? Serial : Serial + "#" + ScreenSpec; } }
        public bool IsExtraScreen { get { return ScreenSpec != null; } }
        public bool IsDisplay { get { return ScreenSpec != null && ScreenSpec.StartsWith("display:"); } }   // glasses / TV / monitor plugged into the phone
        public bool CropRight { get { return IsDisplay && ScreenSpec.EndsWith(":right"); } }   // PC shows only the right half (one eye of XREAL glasses)
        public bool IsControl { get { return ScreenSpec == "control"; } }   // control mode: no video, the phone gets a mouse + keyboard
        public bool RealKeyboard;          // mirror window sends keys as a real keyboard (games, shortcuts)
        public double CurrentMbps;         // shown in the button bar; changes with auto quality
        public event Action<MirrorSession> RecordingChanged;

        Process engine;
        TcpClient videoSock, controlSock, audioSock;
        NetworkStream ctrl;
        readonly object ctrlLock = new object();
        int port;
        string socketName;
        bool touchesChanged, stayOnChanged, ended, rotated;
        AudioPlayer player;

        // recording
        readonly object recLock = new object();
        Mp4Writer recorder;
        AacEncoder aac;
        Mp4Writer aacFor;
        byte[] lastConfig;
        int frameW, frameH;
        public string RecordingPath { get { lock (recLock) return recorder == null ? null : recorder.Path; } }

        const string RemoteJar = "/data/local/tmp/mirrordock.jar";

        public static string ShotsDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "MirrorDock"); }
        }
        public static string VideosDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "MirrorDock"); }
        }

        public bool Running { get { return !ended && Started != DateTime.MinValue; } }

        // ------------------------------------------------------------ start
        public async Task Start(bool forceJpeg)
        {
            Started = DateTime.Now;
            Say("Sending engine to phone...");
            await PushEngine(Serial);
            lock (live) live.Add(this);
            ProcResult r;

            socketName = "mirrordock_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            port = 27200 + new Random().Next(0, 700);
            r = await Adb.Run("-s " + Serial + " forward tcp:" + port + " localabstract:" + socketName);
            if (r.Code != 0) throw new Exception(Friendly(r.All));

            if (Opts.ShowTouches && !Opts.ViewOnly) { await Adb.Run("-s " + Serial + " shell settings put system show_touches 1"); touchesChanged = true; }
            if (Opts.StayAwake && !Opts.ViewOnly) { await Adb.Run("-s " + Serial + " shell svc power stayon true"); stayOnChanged = true; }

            AudioOn = Opts.Audio && !IsControl;
            CurrentMbps = 0; double.TryParse(Opts.BitRate, out CurrentMbps);
            AutoQuality = Opts.AutoQuality;
            string codec = forceJpeg || Opts.Codec == "jpeg" ? "jpeg" : "h264";
            string args = "-s " + Serial + " shell CLASSPATH=" + RemoteJar + " app_process / com.mirrordock.Server " +
                          socketName + " " + Opts.MaxSize + " " + Opts.Quality + " " + Opts.MaxFps + " " + codec + " " +
                          Opts.BitRate + " " + (AudioOn ? "1" : "0") + " " + (ScreenSpec == null ? "none" : CropRight ? ScreenSpec.Substring(0, ScreenSpec.Length - 6) : ScreenSpec) + " " +
                          (Opts.Notifications && ScreenSpec == null ? "1" : "0");
            engine = Process.Start(Adb.Hidden(Adb.AdbPath, args));
            engine.EnableRaisingEvents = true;
            engine.OutputDataReceived += (s, e) => EngineLine(e.Data);
            engine.ErrorDataReceived += (s, e) => EngineLine(e.Data);
            engine.BeginOutputReadLine();
            engine.BeginErrorReadLine();

            await Task.Run(() => ConnectSockets());
            Say("Connected (" + (H264 ? "H.264" : "JPEG") + (AudioOn ? ", sound on" : "") + ").");
        }

        // Phones that already got this run's engine. Pushing again would rewrite the file under an engine that is
        // still running from it (main mirror + glasses window, app windows), which can kill that engine later.
        static readonly System.Collections.Generic.HashSet<string> pushed = new System.Collections.Generic.HashSet<string>();

        public static async Task PushEngine(string serial)
        {
            lock (pushed) if (pushed.Contains(serial) && AnyRunning(serial)) return;
            string jar = ExtractEngine();
            ProcResult r = await Adb.Run("-s " + serial + " push \"" + jar + "\" " + RemoteJar, 30000);
            if (r.Code != 0) throw new Exception(Friendly(r.All));
            lock (pushed) pushed.Add(serial);
        }

        static readonly System.Collections.Generic.List<MirrorSession> live = new System.Collections.Generic.List<MirrorSession>();
        static bool AnyRunning(string serial) { lock (live) return live.Exists(s => s.Serial == serial && s.Running); }

        static string ExtractEngine()
        {
            Directory.CreateDirectory(AppSettings.Dir);
            string path = Path.Combine(AppSettings.Dir, "mirrordock-server.jar");
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("mirrordock-server.jar"))
            {
                if (s == null) throw new Exception("The phone engine is missing from this build.");
                var bytes = new byte[s.Length];
                s.Read(bytes, 0, bytes.Length);
                bool same = File.Exists(path) && new FileInfo(path).Length == bytes.Length;
                if (same) { byte[] old = File.ReadAllBytes(path); for (int i = 0; i < old.Length && same; i++) same = old[i] == bytes[i]; }
                if (!same) File.WriteAllBytes(path, bytes);
            }
            return path;
        }

        void ConnectSockets()
        {
            // adb accepts the TCP connection before the engine listens, so retry until the hello arrives.
            for (int i = 0; i < 60; i++)
            {
                if (Stopping) throw new Exception("Stopped.");
                if (engine.HasExited) throw new Exception(LastError ?? "The phone engine stopped right away. Click Show log for details.");
                try
                {
                    var v = new TcpClient { NoDelay = true };
                    v.Connect("127.0.0.1", port);
                    v.ReceiveTimeout = 1500;
                    var hello = new byte[5];
                    int got = 0;
                    var st = v.GetStream();
                    while (got < 5) { int n = st.Read(hello, got, 5 - got); if (n <= 0) break; got += n; }
                    if (got == 5 && Encoding.ASCII.GetString(hello, 0, 4) == "MDK2")
                    {
                        v.ReceiveTimeout = 0;
                        H264 = hello[4] == 1;
                        videoSock = v;
                        controlSock = new TcpClient { NoDelay = true };
                        controlSock.Connect("127.0.0.1", port);
                        ctrl = controlSock.GetStream();
                        if (AudioOn)
                        {
                            audioSock = new TcpClient { NoDelay = true };
                            audioSock.Connect("127.0.0.1", port);
                        }
                        StartBackground(ReadControl, "control");
                        if (AudioOn) StartBackground(ReadAudio, "audio");
                        return;
                    }
                    v.Close();
                }
                catch (IOException) { }
                catch (SocketException) { }
                Thread.Sleep(150);
            }
            throw new Exception(LastError ?? "The phone engine didn't answer. Click Show log for details.");
        }

        static void StartBackground(ThreadStart fn, string name)
        {
            var t = new Thread(fn) { IsBackground = true, Name = name };
            t.Start();
        }

        // ------------------------------------------------------------ video
        // Runs on its own thread (started by MirrorWindow). Each decoded frame is resized here to the size the window shows it at
        // (targetSize gets the full frame size), so the window only copies it. present() takes the frame and returns one to reuse.
        public void ReadVideo(Func<Bitmap, Bitmap> present, Func<int, int, Size> targetSize)
        {
            H264Decoder dec = null;
            Bitmap spare = null, full = null;
            var scaler = new Scaler();
            string failure = null;
            try
            {
                var st = new BufferedStream(videoSock.GetStream(), 1 << 16);
                var head = new byte[29];
                byte[] data = new byte[1 << 20];
                byte[] pendingConfig = null;
                if (H264) dec = new H264Decoder();
                while (!Stopping)
                {
                    ReadFully(st, head, 29);
                    int len = BE(head, 0);
                    DevW = BE(head, 4); DevH = BE(head, 8);
                    int fw = BE(head, 12), fh = BE(head, 16);
                    long pts = ((long)BE(head, 20) << 32) | (uint)BE(head, 24);
                    int flags = head[28];
                    if (len <= 0 || len > 64000000) throw new IOException("Bad frame");
                    if (data.Length < len) data = new byte[len * 2];
                    ReadFully(st, data, len);
                    bool behind = (flags & 1) == 0 && TrackLag(pts);
                    if ((flags & 1) == 0) Stats(len, behind);

                    if (!H264)
                    {
                        Bitmap jpg;
                        using (var ms = new MemoryStream(data, 0, len))
                        using (var img = Image.FromStream(ms, false, false))
                        {
                            jpg = new Bitmap(img.Width, img.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                            using (var g = Graphics.FromImage(jpg)) g.DrawImageUnscaled(img, 0, 0);
                        }
                        spare = present(scaler.Resize(jpg, targetSize(jpg.Width, jpg.Height), spare));
                        jpg.Dispose();
                        continue;
                    }

                    if ((flags & 1) != 0)
                    {
                        pendingConfig = new byte[len];
                        Buffer.BlockCopy(data, 0, pendingConfig, 0, len);
                        OnConfig(pendingConfig, fw, fh);
                        continue;
                    }
                    byte[] feed = data; int feedLen = len;
                    if (pendingConfig != null)
                    {   // give the decoder SPS/PPS together with the first frame after them
                        feed = new byte[pendingConfig.Length + len];
                        Buffer.BlockCopy(pendingConfig, 0, feed, 0, pendingConfig.Length);
                        Buffer.BlockCopy(data, 0, feed, pendingConfig.Length, len);
                        feedLen = feed.Length;
                        pendingConfig = null;
                    }
                    Record(data, len, pts, (flags & 2) != 0);
                    if (behind && (flags & 2) == 0)
                    {
                        Bitmap skipped = dec.Decode(feed, feedLen, fw, fh, full);
                        if (skipped != null && skipped != full) { if (full != null) full.Dispose(); full = skipped; }
                        continue;
                    }   // catch up: decode but don't draw
                    Bitmap frame = dec.Decode(feed, feedLen, fw, fh, full);
                    if (frame != null)
                    {
                        if (full != null && full != frame) full.Dispose();   // frame size changed (rotation)
                        full = frame;   // the decoder keeps writing into this one
                        spare = present(scaler.Resize(full, targetSize(full.Width, full.Height), spare));
                    }
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                failure = ex.Message;
                Say("ERROR: video: " + ex);
            }
            finally
            {
                if (dec != null) dec.Dispose();
                if (spare != null) spare.Dispose();
                if (full != null) full.Dispose();
                scaler.Dispose();
            }
            if (failure != null && H264 && !Stopping)
            {
                LastError = "Windows couldn't decode H.264 video here (" + failure + "). Switching to compatibility mode.";
                NeedsJpeg = true;
            }
            Finish(!Stopping);
        }

        public bool NeedsJpeg;

        static void ReadFully(Stream s, byte[] b, int n)
        {
            int got = 0;
            while (got < n) { int r = s.Read(b, got, n - got); if (r <= 0) throw new IOException("closed"); got += r; }
        }

        static int BE(byte[] b, int o) { return (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3]; }

        // ------------------------------------------------------------ recording
        void OnConfig(byte[] config, int w, int h)
        {
            lock (recLock)
            {
                bool sizeChanged = lastConfig != null && (w != frameW || h != frameH);
                lastConfig = config; frameW = w; frameH = h;
                if (recorder != null && sizeChanged)
                {   // phone rotated: finish this file and continue in a new one
                    string next = NewRecordingPath();
                    CloseRecorder();
                    OpenRecorder(next);
                }
            }
        }

        void Record(byte[] data, int len, long pts, bool key)
        {
            lock (recLock) { if (recorder != null) recorder.AddVideo(data, len, pts, key); }
        }

        public bool CanRecord { get { return H264; } }
        public bool Recording { get { lock (recLock) return recorder != null; } }

        public string ToggleRecording()
        {
            if (!H264) throw new Exception("Recording needs H.264 video. Turn off compatibility mode.");
            string done = null;
            lock (recLock)
            {
                if (recorder != null) { done = recorder.Path; CloseRecorder(); }
                else
                {
                    if (lastConfig == null) throw new Exception("Video hasn't started yet. Try again in a second.");
                    OpenRecorder(NewRecordingPath());
                }
            }
            if (RecordingChanged != null) RecordingChanged(this);
            return done;
        }

        string NewRecordingPath()
        {
            Directory.CreateDirectory(VideosDir);
            return Path.Combine(VideosDir, AppSettings.SafeName(Name).Replace(' ', '_') + "_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss") + ".mp4");
        }

        void OpenRecorder(string path)
        {
            recorder = new Mp4Writer(path, lastConfig, frameW, frameH);
            Send(new byte[] { 8 }); // ask the phone for a keyframe so the file starts right away
            Say("Recording to " + path);
        }

        void CloseRecorder()
        {
            if (recorder == null) return;
            try { recorder.Close(); Say("Saved " + recorder.Path + " (" + recorder.FrameCount + " frames" + (recorder.HasAudio ? ", with sound" : "") + ")"); }
            catch (Exception ex) { Say("ERROR: couldn't finish recording: " + ex.Message); }
            recorder = null;
        }

        // ------------------------------------------------------------ audio + clipboard from phone
        void ReadAudio()
        {
            try
            {
                var st = audioSock.GetStream();
                var hello = new byte[5];
                ReadFully(st, hello, 5);
                if (hello[4] != 1) { Say("Sound isn't available on this phone (needs Android 11+)."); return; }
                try { player = new AudioPlayer(); } catch (Exception ex) { Say("ERROR: " + ex.Message); }
                var lenBuf = new byte[4];
                var buf = new byte[65536];
                while (!Stopping)
                {
                    ReadFully(st, lenBuf, 4);
                    int n = BE(lenBuf, 0);
                    if (n <= 0 || n > buf.Length) throw new IOException("bad audio");
                    ReadFully(st, buf, n);
                    if (player != null && !Muted) player.Play(buf, n);
                    lock (recLock)
                    {
                        // The AAC encoder is created, used and released only on this thread (COM objects dislike thread hopping).
                        if (recorder != aacFor)
                        {
                            if (aac != null) { aac.Dispose(); aac = null; }
                            aacFor = recorder;
                            if (recorder != null)
                            {
                                try { aac = new AacEncoder(); }
                                catch (Exception ex) { Say("Recording without sound: " + ex.Message); }
                            }
                        }
                        if (recorder != null && aac != null && !recorder.WaitingForKeyframe)
                        {
                            Mp4Writer rw = recorder;
                            aac.Encode(buf, n, (frame, len) => rw.AddAudio(frame, len));
                        }
                    }
                }
            }
            catch (Exception ex) { if (!Stopping && !(ex is IOException) && !(ex is ObjectDisposedException)) Say("ERROR: sound: " + ex.Message); }
            finally
            {
                if (player != null) { player.Dispose(); player = null; }
                if (aac != null) { aac.Dispose(); aac = null; }
            }
        }

        public bool Muted;

        void ReadControl()
        {
            try
            {
                var st = controlSock.GetStream();
                var lenBuf = new byte[4];
                var type = new byte[1];
                while (!Stopping)
                {
                    ReadFully(st, type, 1);
                    if (type[0] == 1)
                    {
                        string text = ReadString(st, lenBuf);
                        lastFromPhone = text;
                        if (PhoneClipboard != null) PhoneClipboard(this, text);
                    }
                    else if (type[0] == 2)
                    {
                        string pkg = ReadString(st, lenBuf), app = ReadString(st, lenBuf), title = ReadString(st, lenBuf), text = ReadString(st, lenBuf);
                        if (PhoneNotification != null) PhoneNotification(this, app, title, text);
                    }
                    else break;
                }
            }
            catch (Exception) { }
        }

        static string ReadString(Stream st, byte[] lenBuf)
        {
            ReadFully(st, lenBuf, 4);
            int n = BE(lenBuf, 0);
            if (n < 0 || n > 8000000) throw new IOException("bad message");
            var b = new byte[n];
            ReadFully(st, b, n);
            return Encoding.UTF8.GetString(b);
        }

        public event Action<MirrorSession, string, string, string> PhoneNotification;  // app, title, text

        // ------------------------------------------------------------ game controllers (virtual Xbox pads on the phone)
        readonly bool[] padCreated = new bool[4];

        public void GamepadState(int idx, bool connected, byte[] report13)
        {
            if (idx < 0 || idx > 3 || Opts.ViewOnly) return;
            if (!connected) { if (padCreated[idx]) { padCreated[idx] = false; Send(new byte[] { 11, (byte)idx }); } return; }
            if (!padCreated[idx]) { padCreated[idx] = true; Send(new byte[] { 9, (byte)idx }); }
            var b = new byte[15];
            b[0] = 10; b[1] = (byte)idx;
            Buffer.BlockCopy(report13, 0, b, 2, 13);
            Send(b);
        }

        public void ReleaseGamepads() { for (int i = 0; i < 4; i++) GamepadState(i, false, null); }

        // ------------------------------------------------------------ virtual mouse / keyboard (control mode, real keyboard)
        public const int MouseSlot = 4, KeyboardSlot = 5;
        readonly bool[] inputCreated = new bool[6];

        public void InputReport(int slot, byte[] report)
        {
            if (Opts.ViewOnly) return;
            if (!inputCreated[slot]) { inputCreated[slot] = true; Send(new byte[] { 12, (byte)slot }); }
            var b = new byte[3 + report.Length];
            b[0] = 13; b[1] = (byte)slot; b[2] = (byte)report.Length;
            Buffer.BlockCopy(report, 0, b, 3, report.Length);
            Send(b);
        }

        public void ReleaseInput(int slot) { if (inputCreated[slot]) { inputCreated[slot] = false; Send(new byte[] { 11, (byte)slot }); } }

        // ------------------------------------------------------------ lag tracking + auto quality
        readonly Stopwatch clock = Stopwatch.StartNew();
        long minOffset = long.MaxValue, periodMin = long.MaxValue, periodStart, windowStart;
        long curSecMin = long.MaxValue, prevSecMin = long.MaxValue, secStart;
        int windowFrames, windowBehind, calmWindows, holdSeconds;
        double lateAtCut = -1, beforeCut;   // how late frames were when we last cut quality, and the quality before it
        DateTime holdUntil;
        public bool AutoQuality = true;

        // True when frames arrive late (Wi-Fi congestion or a slow PC): then frames are decoded but not drawn until we catch up.
        bool TrackLag(long ptsUs)
        {
            long now = clock.ElapsedTicks * 1000000L / Stopwatch.Frequency;
            long off = now - ptsUs;
            if (off < minOffset) minOffset = off;
            if (off < periodMin) periodMin = off;
            if (now - periodStart > 30000000L) { if (periodMin != long.MaxValue) minOffset = periodMin; periodMin = long.MaxValue; periodStart = now; }   // follow slow clock drift
            // Short-term baseline: the quickest frame of the last 1-2 seconds. A detailed scene (ground instead of sky)
            // makes every frame a bit slower to encode and send; that steady extra delay becomes the new normal here.
            // Before, it counted as "late" against the sky's best and nearly every frame was skipped (a stutter).
            if (off < curSecMin) curSecMin = off;
            if (now - secStart > 1000000L) { prevSecMin = curSecMin; curSecMin = long.MaxValue; secStart = now; }
            long recent = Math.Min(prevSecMin, curSecMin);
            bool spike = recent != long.MaxValue && off - recent > 150000;       // a sudden hiccup: skip ahead
            bool farBehind = off - minOffset > 1000000;                        // a real backlog of more than a second
            if (IsDisplay) spike = false;   // glasses preview: smooth beats 100 ms fresher; only a real backlog is skipped
            bool behind = spike || farBehind || (videoSock != null && videoSock.Available > 256 * 1024);
            windowFrames++; if (behind) windowBehind++;
            if (now - windowStart > 2000000L) { AdjustQuality(); windowStart = now; windowFrames = 0; windowBehind = 0; }
            return behind;
        }

        // Every 30 s for a glasses / external screen session: frames received, how many were skipped as late, average size.
        // Written to the log to tell a starved encoder (few frames) from late frames (many skipped).
        int statFrames, statSkipped; long statBytes, statMaxGap, statLastArrival; DateTime statStart = DateTime.Now;
        void Stats(int len, bool behind)
        {
            if (!IsDisplay) return;
            long now = clock.ElapsedTicks * 1000L / Stopwatch.Frequency;
            if (statLastArrival > 0) statMaxGap = Math.Max(statMaxGap, now - statLastArrival);
            statLastArrival = now;
            statFrames++; statBytes += len; if (behind) statSkipped++;
            double secs = (DateTime.Now - statStart).TotalSeconds;
            if (secs < 30) return;
            Say(string.Format("Glasses stream: {0:0} fps received, {1} skipped as late, {2:0} KB per frame, longest gap {3} ms",
                statFrames / secs, statSkipped, statBytes / 1024.0 / Math.Max(1, statFrames), statMaxGap));
            statFrames = statSkipped = 0; statBytes = 0; statMaxGap = 0; statStart = DateTime.Now;
        }

        void AdjustQuality()
        {
            // Not for glasses: cutting their bitrate made the encoder drop frames on detailed scenes (30 KB frames).
            if (!AutoQuality || !H264 || IsExtraScreen || windowFrames == 0) return;
            // USB has bandwidth to spare: late frames there come from the phone or the PC, and a lower
            // bitrate only makes the picture worse. Only Wi-Fi phones (serial "ip:port") get turned down.
            if (Serial == null || !Serial.Contains(":")) return;
            double max; if (!double.TryParse(Opts.BitRate, out max)) return;
            double cur = CurrentMbps > 0 ? CurrentMbps : max;
            double next = cur;
            double late = (double)windowBehind / windowFrames;
            bool phoneBusy = false;
            if (DateTime.Now < holdUntil) return;   // we found the lag comes from the phone: leave quality alone for now
            if (late > 0.2)
            {
                calmWindows = 0;
                if (lateAtCut >= 0 && late > lateAtCut * 0.7)
                {   // the last cut didn't make frames less late: the phone is busy (a game, the encoder), not the
                    // connection. A lower bitrate only blurs the picture, so put it back and stop cutting for a while.
                    next = Math.Min(max, beforeCut);
                    phoneBusy = true;
                    holdSeconds = Math.Min(300, holdSeconds == 0 ? 60 : holdSeconds * 2);
                    holdUntil = DateTime.Now.AddSeconds(holdSeconds);
                    lateAtCut = -1;
                }
                else
                {
                    lateAtCut = late; beforeCut = cur;
                    next = Math.Max(1.5, Math.Round(cur * 0.7, 1));
                }
            }
            else
            {
                lateAtCut = -1;
                if (windowBehind == 0 && ++calmWindows >= 5 && cur < max) { next = Math.Min(max, Math.Round(cur * 1.25, 1)); calmWindows = 0; }
            }
            if (Math.Abs(next - cur) < 0.05) return;
            CurrentMbps = next;
            int bps = (int)(next * 1000000);
            Send(new byte[] { 14, (byte)(bps >> 24), (byte)(bps >> 16), (byte)(bps >> 8), (byte)bps });
            if (phoneBusy) Say("Lag is coming from the phone (busy), not the connection: keeping quality at " + next.ToString("0.#") + " Mbps");
            else Say((next < cur ? "Connection slow: lowering quality to " : "Connection good: raising quality to ") + next.ToString("0.#") + " Mbps");
        }

        string lastFromPhone;

        // ------------------------------------------------------------ input to phone
        void Send(byte[] msg)
        {
            if (ctrl == null || Opts.ViewOnly) return;
            lock (ctrlLock)
            {
                try { ctrl.Write(msg, 0, msg.Length); } catch { }
            }
        }

        static void PutInt(byte[] b, int o, int v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }

        public void Touch(int action, int x, int y)
        {
            var b = new byte[10];
            b[0] = 1; b[1] = (byte)action; PutInt(b, 2, x); PutInt(b, 6, y);
            Send(b);
        }

        public void Pinch(int action, int x, int y)
        {
            var b = new byte[18];
            b[0] = 7; b[1] = (byte)action; PutInt(b, 2, x); PutInt(b, 6, y); PutInt(b, 10, DevW / 2); PutInt(b, 14, DevH / 2);
            Send(b);
        }

        public void KeyEvent(bool down, int code, int meta)
        {
            var b = new byte[10];
            b[0] = 2; b[1] = (byte)(down ? 0 : 1); PutInt(b, 2, code); PutInt(b, 6, meta);
            Send(b);
        }

        public void Key(int code) { KeyEvent(true, code, 0); KeyEvent(false, code, 0); }

        public void Text(string s)
        {
            if (string.IsNullOrEmpty(s)) return;
            byte[] t = Encoding.UTF8.GetBytes(s);
            if (t.Length > 60000) { SetPhoneClipboard(s, true); return; }
            var b = new byte[3 + t.Length];
            b[0] = 3; b[1] = (byte)(t.Length >> 8); b[2] = (byte)t.Length;
            Buffer.BlockCopy(t, 0, b, 3, t.Length);
            Send(b);
        }

        // Puts text on the phone's clipboard (and pastes it if asked).
        public void SetPhoneClipboard(string s, bool paste)
        {
            if (s == null) return;
            if (!paste && s == lastFromPhone) return;  // came from the phone in the first place
            lastFromPhone = s;
            byte[] t = Encoding.UTF8.GetBytes(s);
            var b = new byte[6 + t.Length];
            b[0] = 6; PutInt(b, 1, t.Length);
            Buffer.BlockCopy(t, 0, b, 5, t.Length);
            b[5 + t.Length] = (byte)(paste ? 1 : 0);
            Send(b);
        }

        public void Scroll(int x, int y, float h, float v)
        {
            var b = new byte[17];
            b[0] = 4; PutInt(b, 1, x); PutInt(b, 5, y);
            PutInt(b, 9, BitConverter.ToInt32(BitConverter.GetBytes(h), 0)); PutInt(b, 13, BitConverter.ToInt32(BitConverter.GetBytes(v), 0));
            Send(b);
        }

        public void ScreenPower(bool on) { Send(new byte[] { 5, (byte)(on ? 2 : 0) }); }

        public void Notifications() { Adb.Run("-s " + Serial + " shell cmd statusbar expand-notifications"); }

        public async void Rotate()
        {
            rotated = !rotated;
            await Adb.Run("-s " + Serial + " shell settings put system accelerometer_rotation 0");
            await Adb.Run("-s " + Serial + " shell settings put system user_rotation " + (rotated ? "1" : "0"));
        }

        // ------------------------------------------------------------ stop
        public void Stop()
        {
            if (Stopping) return;
            Stopping = true;
            if (Opts.PowerOffOnClose && !Opts.ViewOnly) Key(26);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(150);
                Close();
                Finish(false);
            });
        }

        void Close()
        {
            lock (recLock) CloseRecorder();
            try { if (controlSock != null) controlSock.Close(); } catch { }
            try { if (videoSock != null) videoSock.Close(); } catch { }
            try { if (audioSock != null) audioSock.Close(); } catch { }
            try { if (engine != null && !engine.WaitForExit(1500)) engine.Kill(); } catch { }
        }

        void Finish(bool dropped)
        {
            lock (this) { if (ended) return; ended = true; }
            Close();
            if (port != 0) Adb.Run("-s " + Serial + " forward --remove tcp:" + port);
            if (touchesChanged) Adb.Run("-s " + Serial + " shell settings put system show_touches 0");
            if (stayOnChanged) Adb.Run("-s " + Serial + " shell svc power stayon false");
            if (rotated) Adb.Run("-s " + Serial + " shell settings put system user_rotation 0");
            if (dropped && LastError == null) LastError = "The phone disconnected.";
            if (RecordingChanged != null) RecordingChanged(this);
            lock (live) live.Remove(this);
            if (Ended != null) Ended(this, dropped);
        }

        // ------------------------------------------------------------ log
        void EngineLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            text = text.TrimEnd();
            if (text.StartsWith("ERROR") && !text.Contains("sound") && !text.Contains("screen off")) LastError = Friendly(text);
            Say(text);
        }

        void Say(string text) { if (Line != null) Line(this, text); }

        public static string Friendly(string line)
        {
            string l = line.ToLowerInvariant();
            if (l.Contains("unauthorized"))
                return "The phone hasn't allowed this PC yet. Unlock it and tap Allow on the USB debugging popup.";
            if (l.Contains("device") && l.Contains("not found"))
                return "Phone not found. Check the cable, or reconnect over Wi-Fi.";
            if (l.Contains("offline"))
                return "The phone is offline. Unplug it and plug it back in.";
            if (l.Contains("securityexception") || l.Contains("permission denial"))
                return "The phone blocked screen capture. Some phones need 'USB debugging (Security settings)' turned on in Developer options.";
            if (l.Contains("input injection unavailable"))
                return "The phone won't accept taps from the PC. View-only mirroring still works.";
            if (l.Contains("h.264 encoder failed"))
                return "The phone's video encoder failed. Try a lower resolution, or turn on compatibility mode.";
            if (l.StartsWith("error"))
                return line.Substring(line.IndexOf(':') + 1).Trim();
            return line.Trim();
        }
    }
}
