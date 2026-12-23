using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Threading;

namespace KinectMoCap
{
    /// 回放录制的原始数据。骨骼识别和拼接会重新计算，所以以后算法改进了，旧录制也能用上。
    /// 能打开三种文件夹：这个程序录的、Mac 版录的、只有微软镜头参数（sdk_calibration.json）的。每个深度帧送出一帧，配上设备时间最近的彩色画面。
    sealed class Playback : ISource
    {
        public readonly string Folder;
        public Calibration Calibration { get; }
        public string Title => "回放 · " + Path.GetFileName(Folder);
        public Action<Frame> OnFrame { get; set; }
        public Action<SourceStatus> OnStatus { get; set; }
        /// 用不上：回放时只录骨骼和画面，原始数据在被回放的那次录制里已经有了
        public IRawSink Sink { get; set; }
        public bool Loop = true;
        /// 当前播到第几秒，在播放线程上回调
        public Action<double> OnPosition;

        struct C { public uint Ticks; public double Time; public long Off; public int Len; public float Exposure, Gain, Gamma; }
        struct D { public long At; public uint Ticks; public double Time; public bool HasIR; public int Color; public long Index, Line; public int IndexLen, LineLen; }
        struct L { public long Off; public int Len; public double Time; public uint Ticks; public bool Timed; }
        readonly C[] color; readonly D[] depth;
        readonly bool macBodies;                                    // 骨架来自 Mac 版的 bodies.jsonl（没有 sdk_bodies.jsonl 时）
        readonly IJpeg jpeg; readonly Pictures pictures;

        // 文件只在 io 锁里读；Stop 时关掉，要用时再打开
        readonly object io = new object();
        FileStream dh, ih, xh, bh; byte[] scratch = new byte[K2.DepthCount * 2], packed = new byte[1 << 16];

        readonly object gate = new object();
        int pos, gen, showAt = -1, showLeft, shown; double base_, showNext; bool running, paused; Thread thread;
        int last = -1000, served;                                   // 只在播放线程上用

        public double Duration => depth[depth.Length - 1].Time - depth[0].Time;
        public int Count => depth.Length;
        public bool IsPaused { get { lock (gate) return paused; } }
        /// 画面上是第几帧
        public int Shown { get { lock (gate) return shown; } }

        /// 打不开时抛出异常，Message 是给用户看的中文
        public Playback(string folder, IJpeg jpeg)
        {
            Folder = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); this.jpeg = jpeg;
            object session = null;
            try { session = Json.Parse(Read(At(RecFile.Session))); } catch (Exception) { }
            if (Json.Str(Json.Get(session, "format")) != "Kinect-MoCap") throw new IOException("这个文件夹不是一次录制。请选里面以日期和时间命名的那个文件夹，例如 2026-01-01_20-00-00。");
            if (Json.Str(Json.Get(session, "scope")) == "skeleton") throw new IOException("这次录制只存了骨骼和画面，没有原始数据，不能回放。可以直接打开里面的“画面.mp4”。");
            Calibration = FindCalibration(session);

            // 录制若意外中断，索引和数据可能差最后几帧，只用两边都完整的部分
            long cSize = Size(RecFile.Color), dFrames = Size(RecFile.Depth) / (K2.DepthCount * 2), irFrames = Size(RecFile.Ir) / (K2.DepthCount * 2);
            var cs = new List<C>(); var ds = new List<D>(); var inv = CultureInfo.InvariantCulture;
            foreach (string[] r in Rows(RecFile.ColorIndex))
            {
                uint t; double h; long o; int n; float e, g, m;
                if (r.Length < 9 || !uint.TryParse(r[1], NumberStyles.None, inv, out t) || !double.TryParse(r[3], NumberStyles.Float, inv, out h)
                    || !long.TryParse(r[4], NumberStyles.None, inv, out o) || !int.TryParse(r[5], NumberStyles.None, inv, out n) || n <= 0 || o + n > cSize) continue;
                cs.Add(new C { Ticks = t, Time = h, Off = o, Len = n, Exposure = float.TryParse(r[6], NumberStyles.Float, inv, out e) ? e : 0, Gain = float.TryParse(r[7], NumberStyles.Float, inv, out g) ? g : 0, Gamma = float.TryParse(r[8], NumberStyles.Float, inv, out m) ? m : 0 });
            }
            foreach (string[] r in Rows(RecFile.DepthIndex))
            {
                long i; uint t; double h;
                if (r.Length < 5 || !long.TryParse(r[0], NumberStyles.None, inv, out i) || i >= dFrames || !uint.TryParse(r[1], NumberStyles.None, inv, out t) || !double.TryParse(r[3], NumberStyles.Float, inv, out h)) continue;
                ds.Add(new D { At = i, Ticks = t, Time = h, HasIR = r[4] == "1" && i < irFrames, Color = -1, Index = -1, Line = -1 });
            }
            if (ds.Count == 0) throw new IOException(cs.Count == 0 ? "这个录制文件夹里没有可以回放的画面" : "录制里没有深度画面，不能回放");
            color = cs.ToArray(); depth = ds.ToArray();
            for (int i = 0; i < depth.Length; i++) depth[i].Color = NearestColor(depth[i]);

            // 人体分割图：按深度帧的设备时间对上
            long zSize = Size(RecFile.Index); var zs = new List<L>();
            foreach (string[] r in Rows(RecFile.IndexIndex))
            {
                uint t; long o; int n;
                if (r.Length >= 4 && uint.TryParse(r[1], NumberStyles.None, inv, out t) && long.TryParse(r[2], NumberStyles.None, inv, out o) && int.TryParse(r[3], NumberStyles.None, inv, out n) && n > 0 && o + n <= zSize)
                    zs.Add(new L { Off = o, Len = n, Ticks = t });
            }
            Pair(zs, (k, l) => { depth[k].Index = l.Off; depth[k].IndexLen = l.Len; });

            // 微软骨架：每个深度帧一行，按设备时间对上。Mac 的录制没有这个文件，用 bodies.jsonl 里时间最近的一行
            if (File.Exists(At(RecFile.SdkBodies))) Pair(Lines(RecFile.SdkBodies, false), (k, l) => { depth[k].Line = l.Off; depth[k].LineLen = l.Len; });
            else if (File.Exists(At(RecFile.Bodies))) { macBodies = true; MatchMac(Lines(RecFile.Bodies, true)); }
            pictures = new Pictures(this);
        }

        string At(string name) => Path.Combine(Folder, name);
        /// 文件正被 Excel 之类开着时也要读得到
        static string Read(string path) { using (var r = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8)) return r.ReadToEnd(); }
        long Size(string name) { try { var f = new FileInfo(At(name)); return f.Exists ? f.Length : 0; } catch (Exception) { return 0; } }

        IEnumerable<string[]> Rows(string name)
        {
            string text; try { text = Read(At(name)); } catch (Exception) { yield break; }
            string[] lines = text.Split('\n');
            for (int i = 1; i < lines.Length; i++) { string l = lines[i].TrimEnd('\r'); if (l.Length > 0) yield return l.Split(','); }
        }

        Calibration FindCalibration(object session)
        {
            object c = Json.Get(session, "calibration"); Calibration found = c == null ? null : CalibrationFile.Load(c);
            if (found != null) return found;
            try
            {
                // 文件夹里有微软给的镜头参数
                object s = Json.Parse(Read(At("sdk_calibration.json"))), d = Json.Get(s, "depth"); var samples = new List<float[]>();
                foreach (object p in Json.Arr(Json.Get(s, "cameraToColor"))) { List<object> a = Json.Arr(p); if (a != null && a.Count == 5) samples.Add(new[] { Json.F(a[0]), Json.F(a[1]), Json.F(a[2]), Json.F(a[3]), Json.F(a[4]) }); }
                return Calibration.FromSdk(Json.F(Json.Get(d, "fx")), Json.F(Json.Get(d, "fy")), Json.F(Json.Get(d, "cx")), Json.F(Json.Get(d, "cy")),
                    Json.F(Json.Get(d, "k2")), Json.F(Json.Get(d, "k4")), Json.F(Json.Get(d, "k6")), samples, Json.Str(Json.Get(s, "sensor")));
            }
            catch (Exception) { }
            // 都没有时，用这台传感器以前存下的那份
            var files = new List<string> { At("calibration.json") };
            try
            {
                string shelf = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Folder)) ?? "", "calibration"), name;
                var more = new List<string>();
                if (Directory.Exists(shelf)) foreach (string f in Directory.GetFiles(shelf, "*.json")) if (!(name = Path.GetFileName(f)).StartsWith("._", StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) more.Add(f);
                more.Sort(StringComparer.Ordinal); files.AddRange(more);
            }
            catch (Exception) { }
            foreach (string f in files)
            {
                try { Calibration k = CalibrationFile.Load(Json.Parse(Read(f))); if (k != null) return k; } catch (Exception) { }
            }
            return null;
        }

        /// 和这个深度帧同一时刻的彩色画面。先按电脑时间找到附近，再按设备时钟挑最近的：
        /// 录到一半重新连接过的话，设备时钟会从头走，不能直接拿它查找
        int NearestColor(D d)
        {
            int lo = 0, hi = color.Length;
            while (lo < hi) { int m = (lo + hi) / 2; if (color[m].Time < d.Time) lo = m + 1; else hi = m; }
            int best = -1, gap = int.MaxValue;
            for (int i = Math.Max(0, lo - 12); i < Math.Min(color.Length, lo + 12); i++) { int g = Clock.Gap(color[i].Ticks, d.Ticks); if (g < gap) { gap = g; best = i; } }
            return best >= 0 && gap < 800 && Math.Abs(color[best].Time - d.Time) < 1 ? best : -1;
        }

        /// 按文件里的次序把每一行配给设备时间相同的深度帧。中间缺了几行、或者设备时钟重新开始都不要紧
        void Pair(List<L> rows, Action<int, L> use)
        {
            int p = 0;
            for (int k = 0; k < depth.Length && p < rows.Count; k++)
                for (int j = p; j < Math.Min(rows.Count, p + 64); j++) if (rows[j].Ticks == depth[k].Ticks) { use(k, rows[j]); p = j + 1; break; }
        }

        /// Mac 的骨架一行对一张彩色画面，不是一个深度帧：找时间最近、相差不到 50 ms 的那行
        void MatchMac(List<L> rows)
        {
            for (int k = 0; k < depth.Length; k++)
            {
                D d = depth[k]; int lo = 0, hi = rows.Count;
                while (lo < hi) { int m = (lo + hi) / 2; if (rows[m].Time < d.Time) lo = m + 1; else hi = m; }
                int best = -1, gap = int.MaxValue;
                for (int i = Math.Max(0, lo - 12); i < Math.Min(rows.Count, lo + 12); i++) { int g = Clock.Gap(rows[i].Ticks, d.Ticks); if (g < gap && Math.Abs(rows[i].Time - d.Time) < 1) { gap = g; best = i; } }
                if (best >= 0 && gap <= 400) { depth[k].Line = rows[best].Off; depth[k].LineLen = rows[best].Len; }
            }
        }

        /// 记下每一行在文件里的位置和开头的设备时间，内容要用时再读。只看完整的行（以换行结尾）
        List<L> Lines(string name, bool mac)
        {
            var list = new List<L>(); var late = new List<int>();
            const int Peek = 160;
            try
            {
                using (var f = new FileStream(At(name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan))
                {
                    var buf = new byte[1 << 20]; long pos = 0, start = 0; int n;
                    while ((n = f.Read(buf, 0, buf.Length)) > 0)
                    {
                        for (int i = Array.IndexOf(buf, (byte)'\n', 0, n); i >= 0; i = i + 1 < n ? Array.IndexOf(buf, (byte)'\n', i + 1, n - i - 1) : -1)
                        {
                            var l = new L { Off = start, Len = (int)(pos + i - start) };
                            if (start >= pos && start + Peek <= pos + n) Head(ref l, buf, (int)(start - pos), Math.Min(Peek, l.Len), mac); else late.Add(list.Count);
                            list.Add(l); start = pos + i + 1;
                        }
                        pos += n;
                    }
                    // 开头跨在两块之间的几行，单独再读
                    var head = new byte[Peek];
                    foreach (int k in late)
                    {
                        L l = list[k]; f.Position = l.Off; int got = 0, m;
                        while (got < Math.Min(Peek, l.Len) && (m = f.Read(head, got, Math.Min(Peek, l.Len) - got)) > 0) got += m;
                        Head(ref l, head, 0, got, mac); list[k] = l;
                    }
                }
            }
            catch (IOException) { }
            list.RemoveAll(l => !l.Timed);
            return list;
        }
        static void Head(ref L l, byte[] b, int at, int n, bool mac)
        {
            string s = Encoding.ASCII.GetString(b, at, n); uint t; double h;
            l.Timed = mac ? (Field(s, "\"depthTicks\":", out t) || Field(s, "\"colorTicks\":", out t)) && Field(s, "{\"t\":", out h) : Field(s, "\"depthTicks\":", out t);
            if (!l.Timed) return;
            l.Ticks = t; if (mac) { Field(s, "{\"t\":", out h); l.Time = h; }
        }
        static bool Field(string s, string key, out uint v) { v = 0; string x = Value(s, key); return x != null && uint.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out v); }
        static bool Field(string s, string key, out double v) { v = 0; string x = Value(s, key); return x != null && double.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out v); }
        static string Value(string s, string key)
        {
            int i = s.IndexOf(key, StringComparison.Ordinal); if (i < 0) return null; i += key.Length;
            int e = i; while (e < s.Length && s[e] != ',' && s[e] != '}') e++;
            return e < s.Length ? s.Substring(i, e - i) : null;
        }

        // ───────────── 读一帧 ─────────────

        /// 直接读一帧，测试用
        public Frame Read(int i) { Frame f = Make(i); if (f != null) { f.Index = i; f.Time = Clock.Now; } return f; }

        Frame Make(int i)
        {
            D d = depth[i]; var f = new Frame { DepthTicks = d.Ticks };
            lock (io)
            {
                try
                {
                    if (dh == null) Open();
                    f.Depth = Words(dh, d.At); if (f.Depth == null) return null;
                    if (d.HasIR && ih != null) f.Infrared = Words(ih, d.At);
                    if (d.Index >= 0 && xh != null) f.BodyIndex = Inflate(d.Index, d.IndexLen);
                    if (d.Line >= 0 && bh != null) Skeletons(Text(d.Line, d.LineLen), f);
                }
                catch (IOException) { return null; }
            }
            if (d.Color >= 0)
            {
                C c = color[d.Color];
                f.ColorTicks = c.Ticks; f.Exposure = c.Exposure; f.Gain = c.Gain; f.Gamma = c.Gamma; f.Color = pictures.Get(d.Color);
            }
            return f;
        }

        void Open()
        {
            Func<string, FileStream> open = n => File.Exists(At(n)) ? new FileStream(At(n), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096) : null;
            dh = open(RecFile.Depth); ih = open(RecFile.Ir); xh = open(RecFile.Index); bh = open(macBodies ? RecFile.Bodies : RecFile.SdkBodies);
            if (dh == null) throw new IOException("depth");
        }
        void Close() { lock (io) { foreach (FileStream s in new[] { dh, ih, xh, bh }) if (s != null) s.Dispose(); dh = ih = xh = bh = null; } }

        static bool Fill(FileStream s, long at, byte[] into, int n)
        {
            s.Position = at; int got = 0, m;
            while (got < n && (m = s.Read(into, got, n - got)) > 0) got += m;
            return got == n;
        }
        ushort[] Words(FileStream s, long frame)
        {
            int n = K2.DepthCount * 2; if (!Fill(s, frame * n, scratch, n)) return null;
            var a = new ushort[K2.DepthCount]; Buffer.BlockCopy(scratch, 0, a, 0, n); return a;
        }
        byte[] Inflate(long at, int n)
        {
            if (packed.Length < n) packed = new byte[n];
            if (!Fill(xh, at, packed, n)) return null;
            var map = new byte[K2.DepthCount]; int got = 0, m;
            try
            {
                using (var z = new DeflateStream(new MemoryStream(packed, 0, n, false), CompressionMode.Decompress))
                    while (got < map.Length && (m = z.Read(map, got, map.Length - got)) > 0) got += m;
            }
            catch (InvalidDataException) { return null; }
            return got == map.Length ? map : null;
        }
        string Text(long at, int n)
        {
            if (packed.Length < n) packed = new byte[n];
            return Fill(bh, at, packed, n) ? Encoding.UTF8.GetString(packed, 0, n) : null;
        }

        /// 一行骨架 JSON → 微软格式的人和地面。Mac 的行里还有共同 avatar，不要它
        void Skeletons(string line, Frame f)
        {
            if (line == null) return;
            object o; try { o = Json.Parse(line); } catch (FormatException) { return; }
            List<object> floor = Json.Arr(Json.Get(o, "floor"));
            if (floor != null && floor.Count == 4)
            {
                var g = new Vector4(Json.F(floor[0]), Json.F(floor[1]), Json.F(floor[2]), Json.F(floor[3]));
                if (Util.Finite(g.X) && Util.Finite(g.Y) && Util.Finite(g.Z) && Util.Finite(g.W) && g != Vector4.Zero) f.Floor = g;
            }
            List<object> people = Json.Arr(Json.Get(o, "bodies")); if (people == null) return;
            foreach (object p in people)
            {
                string role = Json.Str(Json.Get(p, "role"));
                if (role == "shared") continue;
                var b = new RawBody(); object id = Json.Get(p, "trackingId"); ulong u;
                if (id is string) b.Id = ulong.TryParse((string)id, NumberStyles.None, CultureInfo.InvariantCulture, out u) ? u : 0;
                else b.Id = unchecked((ulong)(long)Json.Num(id, 0));
                b.Seat = (int)Json.Num(Json.Get(p, "bodyIndex"), 0); if (b.Seat < 0 || b.Seat >= K2.MaxBodies) continue;       // 文件被改坏了
                b.HandLeft = (Hand)(int)Json.Num(Json.Get(p, "handLeft"), 0); b.HandRight = (Hand)(int)Json.Num(Json.Get(p, "handRight"), 0);
                b.HandLeftConfidence = Json.Num(Json.Get(p, "handLeftConfidence"), 0) >= 0.5 ? 1 : 0; b.HandRightConfidence = Json.Num(Json.Get(p, "handRightConfidence"), 0) >= 0.5 ? 1 : 0;
                List<object> lean = Json.Arr(Json.Get(p, "lean")); if (lean != null && lean.Count == 2) b.Lean = new Vector2(Json.F(lean[0]), Json.F(lean[1]));
                b.ClippedEdges = (int)Json.Num(Json.Get(p, "clippedEdges"), 0);
                List<object> joints = Json.Arr(Json.Get(p, "joints"));
                if (joints != null) foreach (object j in joints)
                {
                    int k = (int)Json.Num(Json.Get(j, "j"), -1); if (k < 0 || k >= K2.Joints) continue;
                    List<object> v = Json.Arr(Json.Get(j, "p")), q = Json.Arr(Json.Get(j, "q"));
                    b.State[k] = (Seen)(int)Json.Num(Json.Get(j, "s"), 0);
                    if (v != null && v.Count == 3) b.Position[k] = new Vector3(Json.F(v[0]), Json.F(v[1]), Json.F(v[2]));
                    if (q != null && q.Count == 4) b.Orientation[k] = new Quaternion(Json.F(q[0]), Json.F(q[1]), Json.F(q[2]), Json.F(q[3]));
                    Vector3 at = b.Position[k];
                    if (!(Util.Finite(at.X) && Util.Finite(at.Y) && Util.Finite(at.Z))) { b.Position[k] = new Vector3(float.NaN); b.State[k] = Seen.None; }     // Mac 上只有画面位置、没有三维坐标的关节
                }
                f.Bodies.Add(b);
            }
        }

        // ───────────── 播放 ─────────────

        public void Start()
        {
            lock (gate) { if (running) return; running = true; }
            var tell = OnStatus; if (tell != null) tell(new SourceStatus(SourceState.Running));
            pictures.Begin();
            Restart(0);
            var t = new Thread(Run) { IsBackground = true, Name = "回放", Priority = ThreadPriority.AboveNormal };
            lock (gate) thread = t;
            t.Start();
        }

        public void Stop()
        {
            Thread t; lock (gate) { running = false; gen++; t = thread; thread = null; Monitor.PulseAll(gate); }
            if (t != null && t != Thread.CurrentThread) t.Join();
            pictures.End(); Close();
        }

        public void TogglePause()
        {
            // 暂停时记住画面上的那一帧，之后单步从它算起
            bool p; int i; lock (gate) { paused = !paused; p = paused; if (p) pos = shown; i = pos; }
            if (!p) Restart(i);
        }
        public void Seek(double seconds)
        {
            double t = depth[0].Time + seconds; int lo = 0, hi = depth.Length;
            while (lo < hi) { int m = (lo + hi) / 2; if (depth[m].Time < t) lo = m + 1; else hi = m; }
            int i = Math.Min(lo, depth.Length - 1);
            if (IsPaused) Show(i); else Restart(i);
        }
        /// 暂停并前进或后退几帧
        public void Step(int n) { int i; lock (gate) { if (!paused) { paused = true; pos = shown; } gen++; i = Math.Min(Math.Max(0, pos + n), depth.Length - 1); } Show(i); }

        /// 暂停时显示某一帧。跳到远处的话同一帧多送几次，骨架才稳得下来
        void Show(int i) { lock (gate) { pos = i; showAt = i; showLeft = -1; showNext = 0; Monitor.PulseAll(gate); } }

        void Restart(int i) { lock (gate) { pos = i; gen++; base_ = Clock.Now - depth[i].Time; showAt = -1; Monitor.PulseAll(gate); } }

        static int Ms(double s) => Math.Max(1, (int)Math.Ceiling(s * 1000));

        void Run()
        {
            for (;;)
            {
                int k, g; bool play;
                lock (gate)
                {
                    for (;;)
                    {
                        if (!running) return;
                        double now = Clock.Now;
                        if (showAt >= 0)
                        {
                            if (showLeft < 0) showLeft = Math.Abs(showAt - last) > 15 ? 6 : 1;
                            if (now >= showNext) { k = showAt; play = false; if (--showLeft == 0) showAt = -1; else showNext = now + 0.045; break; }
                            Monitor.Wait(gate, Ms(showNext - now)); continue;
                        }
                        if (!paused)
                        {
                            double wait = base_ + depth[pos].Time - now;
                            if (wait > 0.001) { Monitor.Wait(gate, Ms(wait)); continue; }
                            // 处理跟不上时跳到当前该播的帧，保持原速
                            k = pos; while (k + 1 < depth.Length && base_ + depth[k + 1].Time <= now) k++;
                            play = true; break;
                        }
                        Monitor.Wait(gate);
                    }
                    g = gen;
                }
                Emit(k);
                if (!play) continue;
                bool ended = false;
                lock (gate)
                {
                    if (g != gen) continue;
                    pos = paused ? k : k + 1;
                    if (pos >= depth.Length) { pos = 0; if (Loop) base_ = Clock.Now + 0.03 - depth[0].Time; else { paused = true; ended = true; } }
                }
                if (ended) { var tell = OnStatus; if (tell != null) tell(new SourceStatus(SourceState.Ended)); }
            }
        }

        void Emit(int i)
        {
            Frame f = Make(i);
            // 先请后台把接下来要用的彩色画面解出来
            int a = -1, b = -1, now = depth[i].Color;
            for (int k = i + 1; k < Math.Min(depth.Length, i + 6) && b < 0; k++) { int c = depth[k].Color; if (c >= 0 && c != now && c != a) { if (a < 0) a = c; else b = c; } }
            pictures.Want(a, b);
            if (f == null) return;
            f.Time = Clock.Now; f.Index = served++;
            f.Cut = i < last - 3 || i > last + 15; last = i; lock (gate) shown = i;
            var at = OnPosition; if (at != null) at(depth[i].Time - depth[0].Time);
            var take = OnFrame; if (take != null) take(f); else f.Dispose();
        }

        /// 彩色画面解码，结果按彩色帧的编号留几张。解码一张在普通电脑上要 10–20 ms，所以播放时提前在后台解好下一张。
        /// 按编号取图，跳转以后不会拿到别处的画面
        sealed class Pictures
        {
            const int Keep = 4;
            readonly Playback owner; readonly object gate = new object();
            readonly List<KeyValuePair<int, ColorImage>> ready = new List<KeyValuePair<int, ColorImage>>();     // 先解出来的在前；值为 null = 数据坏了
            readonly HashSet<int> busy = new HashSet<int>();
            int wantA = -1, wantB = -1; bool on; Thread worker; FileStream file;

            public Pictures(Playback owner) { this.owner = owner; }

            public void Begin()
            {
                lock (gate) { if (on) return; on = true; worker = new Thread(Work) { IsBackground = true, Name = "回放·解码" }; worker.Start(); }
            }
            public void End()
            {
                Thread t; lock (gate) { on = false; t = worker; worker = null; wantA = wantB = -1; Monitor.PulseAll(gate); }
                if (t != null) t.Join();
                lock (gate) { foreach (var p in ready) if (p.Value != null) p.Value.Release(); ready.Clear(); }
                lock (owner.io) { if (file != null) file.Dispose(); file = null; }
            }
            public void Want(int a, int b) { lock (gate) { wantA = a; wantB = b; Monitor.PulseAll(gate); } }

            int Find(int i) { for (int k = 0; k < ready.Count; k++) if (ready[k].Key == i) return k; return -1; }

            /// 这一张画面，已经替调用者算了一次使用；数据坏了返回 null
            public ColorImage Get(int i)
            {
                lock (gate)
                {
                    for (;;)
                    {
                        int k = Find(i); if (k >= 0) { ColorImage c = ready[k].Value; return c == null ? null : c.Keep(); }
                        if (busy.Add(i)) break;
                        Monitor.Wait(gate);                                 // 后台正在解这一张，等它
                    }
                }
                ColorImage got = Decode(i);
                lock (gate) { busy.Remove(i); Store(i, got); Monitor.PulseAll(gate); return got == null ? null : got.Keep(); }
            }

            void Work()
            {
                for (;;)
                {
                    int i;
                    lock (gate)
                    {
                        for (;;)
                        {
                            if (!on) return;
                            i = wantA >= 0 && Find(wantA) < 0 && !busy.Contains(wantA) ? wantA : wantB >= 0 && Find(wantB) < 0 && !busy.Contains(wantB) ? wantB : -1;
                            if (i >= 0) break;
                            Monitor.Wait(gate);
                        }
                        busy.Add(i);
                    }
                    ColorImage got = Decode(i);
                    lock (gate) { busy.Remove(i); Store(i, got); Monitor.PulseAll(gate); }
                }
            }

            /// 放进缓存（缓存持有一次使用）；超过几张时先丢不需要的、最早的
            void Store(int i, ColorImage c)
            {
                if (Find(i) >= 0) { if (c != null) c.Release(); return; }
                ready.Add(new KeyValuePair<int, ColorImage>(i, c));
                for (int k = 0; ready.Count > Keep && k < ready.Count - 1; )
                {
                    int key = ready[k].Key;
                    if (key == wantA || key == wantB) { k++; continue; }
                    if (ready[k].Value != null) ready[k].Value.Release();
                    ready.RemoveAt(k);
                }
            }

            ColorImage Decode(int i)
            {
                C c = owner.color[i]; byte[] data = new byte[c.Len];
                lock (owner.io)
                {
                    try
                    {
                        if (file == null) file = new FileStream(owner.At(RecFile.Color), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
                        if (!Fill(file, c.Off, data, c.Len)) return null;
                    }
                    catch (IOException) { return null; }
                }
                ColorImage image = ColorImage.Rent();
                bool ok; try { ok = owner.jpeg.Decode(data, image); } catch (Exception) { ok = false; }
                if (ok) return image;
                image.Release(); return null;
            }
        }
    }
}
