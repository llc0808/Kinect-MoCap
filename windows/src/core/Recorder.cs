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
    /// 录制目录里的文件名，录制和回放共用，和 Mac 版一样
    static class RecFile
    {
        public const string Session = "session.json", Color = "color.mjpg", ColorIndex = "color_index.csv", Depth = "depth.u16", Ir = "ir.u16", DepthIndex = "depth_index.csv",
            Bodies = "bodies.jsonl", BodiesCsv = "bodies.csv", Index = "bodyindex.z", IndexIndex = "bodyindex_index.csv", SdkBodies = "sdk_bodies.jsonl", Video = "画面.mp4";
    }
    enum RecordScope { Everything = 0, Skeleton = 1 }                       // 全部数据 / 只要骨骼和画面
    struct RecordStats
    {
        public double Seconds; public int ColorFrames, DepthFrames, BodyFrames, VideoFrames, Dropped, Gaps; public long Bytes;
        public string Error;                                                // 数据写不进磁盘；null = 正常
        public string VideoError;                                           // 只有画面视频出了问题，数据不受影响
    }

    /// 录制。原始数据直接来自驱动回调，与显示处理无关；写盘跟不上时宁可丢掉并计数，也不让相机等着。
    /// 线程：彩色画面由 2–3 个线程压成 JPEG，再由一个线程按原来的次序写盘；深度、骨骼一个线程；画面视频一个线程。
    sealed class Recorder : IRawSink
    {
        public readonly string Folder; public readonly RecordScope Scope;
        /// 各条队列最多积压多少字节（合计约 700 MB，未压缩的彩色画面按 8 MB 一张算），超过就丢掉这一帧并计数
        const long ColorLimit = 460L << 20, DataLimit = 140L << 20;
        /// 等着写进视频的画面最多几张
        const int VideoLimit = 12;

        sealed class Shot { public ColorImage Image; public RawMeta Meta; public byte[] Jpeg; public bool Done; public double Seconds; }
        sealed class Job { public long Bytes; public Action Run; }

        readonly IJpeg jpeg; readonly Func<string, IVideo> openVideo;
        readonly object gate = new object();
        readonly double start = Clock.Now;
        readonly Dictionary<string, object> meta;
        RecordStats stats, final; long written; int videoDrops; bool open = true, broken, stopping, stopped, videoOk = true;
        uint lastColorSeq, lastDepthSeq; bool anyColor, anyDepth;
        long colorBytes, dataBytes;
        readonly Queue<Shot> encoding = new Queue<Shot>(), writing = new Queue<Shot>(), filming = new Queue<Shot>();
        readonly Queue<Job> data = new Queue<Job>();
        readonly List<Thread> threads = new List<Thread>(); Thread videoThread;
        // 文件。彩色两个只由彩色写盘线程用，其余只由数据线程用
        readonly Appender color, colorIdx, depth, ir, depthIdx, index, indexIdx, bodies, table, sdk;
        // 只在数据线程上用
        byte[] depthBytes = new byte[0], zeros = new byte[0]; readonly MemoryStream packed = new MemoryStream();
        readonly StringBuilder json = new StringBuilder(64 << 10), rows = new StringBuilder(64 << 10), line = new StringBuilder(256);
        int indexCount; readonly bool fat; Calibration lens;                 // lens：已经写进说明的镜头参数，由 gate 保护

        /// video：给一个文件路径，返回写视频的东西；为 null 或者抛出异常时不录视频，其他照常
        public Recorder(string root, Calibration calibration, string source, RecordScope scope, IJpeg jpeg, Func<string, IVideo> video)
        {
            Scope = scope; this.jpeg = jpeg; openVideo = video; fat = Fat32(root); lens = calibration;
            DateTime now = DateTime.Now; string name = now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture), dir = Path.Combine(root, name);
            for (int n = 2; Directory.Exists(dir); n++) dir = Path.Combine(root, name + "_" + n);
            try
            {
                Directory.CreateDirectory(dir); Folder = dir;
                bodies = new Appender(this, RecFile.Bodies); table = new Appender(this, RecFile.BodiesCsv); sdk = new Appender(this, RecFile.SdkBodies);
                table.Line(Columns);
                if (scope == RecordScope.Everything)
                {
                    color = new Appender(this, RecFile.Color); colorIdx = new Appender(this, RecFile.ColorIndex);
                    depth = new Appender(this, RecFile.Depth); ir = new Appender(this, RecFile.Ir); depthIdx = new Appender(this, RecFile.DepthIndex);
                    index = new Appender(this, RecFile.Index); indexIdx = new Appender(this, RecFile.IndexIndex);
                    colorIdx.Line("frame,device_ticks,sequence,host_seconds,offset,bytes,exposure_ms,gain,gamma");
                    depthIdx.Line("frame,device_ticks,sequence,host_seconds,has_ir");
                    indexIdx.Line("frame,depth_ticks,offset,bytes");
                }
                Func<int, int, string, string, Dictionary<string, object>> image = (w, h, file, how) => new Dictionary<string, object> { { "width", w }, { "height", h }, { "file", file }, { "encoding", how } };
                meta = new Dictionary<string, object>
                {
                    { "format", "Kinect-MoCap" }, { "version", 1 }, { "source", source ?? "" }, { "complete", false },
                    { "started", now.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) },
                    { "scope", scope == RecordScope.Everything ? "everything" : "skeleton" },
                    { "color", image(K2.ColorW, K2.ColorH, RecFile.Color, "JPEG, re-encoded from SDK BGRA, concatenated") },
                    { "depth", image(K2.DepthW, K2.DepthH, RecFile.Depth, "uint16 little-endian, millimetres, 0 = invalid") },
                    { "infrared", image(K2.DepthW, K2.DepthH, RecFile.Ir, "uint16 little-endian") },
                    { "bodyIndex", image(K2.DepthW, K2.DepthH, RecFile.Index, "uint8 per pixel, zlib (raw deflate) per frame, 0-5 = body, 255 = none") },
                    { "timestampUnit", "device clock, 0.125 ms per tick" }, { "joints", new List<object>(Skeleton.Names) },
                    { "mirroredImage", calibration == null || calibration.Mirrored }
                };
                if (calibration != null) meta["calibration"] = CalibrationFile.Save(calibration);
                SaveMeta();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                foreach (Appender a in Files) a.Quietly();
                string why = Plain(e);
                throw new IOException(why == "磁盘已经满了" ? "录制文件夹建不起来：磁盘已经满了" : "录制文件夹建不起来（" + e.Message + "）", e);
            }
            Run(DataLoop, "录制·数据");
            if (scope == RecordScope.Everything)
            {
                Run(ColorLoop, "录制·彩色");
                for (int i = 0, n = Math.Max(2, Math.Min(3, Environment.ProcessorCount - 1)); i < n; i++) Run(EncodeLoop, "录制·JPEG");
            }
            if (video != null) { videoThread = new Thread(VideoLoop) { IsBackground = true, Name = "录制·视频" }; videoThread.Start(); }
        }

        void Run(ThreadStart loop, string name) { var t = new Thread(loop) { IsBackground = true, Name = name }; threads.Add(t); t.Start(); }
        IEnumerable<Appender> Files { get { foreach (Appender a in new[] { color, colorIdx, depth, ir, depthIdx, index, indexIdx, bodies, table, sdk }) if (a != null) yield return a; } }

        /// 整个替换 session.json：先写到旁边，再换过去，中途断电也不会只剩半个文件
        void SaveMeta()
        {
            string path = Path.Combine(Folder, RecFile.Session), temp = path + ".tmp";
            File.WriteAllText(temp, Json.Pretty(meta), new UTF8Encoding(false));
            if (!File.Exists(path)) { File.Move(temp, path); return; }
            try { File.Replace(temp, path, null); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is PlatformNotSupportedException) { File.Copy(temp, path, true); File.Delete(temp); }     // 有的 U 盘格式不支持整个替换
        }

        public RecordStats Status
        {
            get
            {
                lock (gate)
                {
                    RecordStats s = stats; s.Bytes = Interlocked.Read(ref written) + (long)s.VideoFrames * 66000;     // 视频按码率估算
                    if (open) s.Seconds = Clock.Now - start;
                    return s;
                }
            }
        }

        /// 写盘出了错：记下第一个，以后什么都不写了
        void Fail(Exception e)
        {
            lock (gate) { if (stats.Error == null) stats.Error = e is IOException || e is UnauthorizedAccessException ? Plain(e) : "录制出错了：" + e.Message; broken = true; }
        }
        string Plain(Exception e)
        {
            if (e is TooBig) return e.Message;
            int code = e.HResult & 0xFFFF;
            bool full = e is IOException && ((unchecked((uint)e.HResult) >> 16 == 0x8007 && (code == 0x70 || code == 0x27)) || e.HResult == 28);     // Windows 的磁盘满；28 是 Mac 上测试时的 ENOSPC
            return full ? "磁盘已经满了" : "硬盘可能断开了（" + e.Message + "）";
        }
        void Attempt(Action a) { try { a(); } catch (Exception e) { Fail(e); } }

        /// 这个盘是不是 FAT32 格式：一个文件最大 4 GB，全部数据录五分钟就到顶了
        public static bool Fat32(string folder)
        {
            try { string f = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))).DriveFormat; return f.StartsWith("FAT", StringComparison.OrdinalIgnoreCase); }
            catch (Exception) { return false; }                             // 网络上的文件夹查不到
        }
        sealed class TooBig : IOException { public TooBig(Exception e) : base("这个盘是 FAT32 格式，一个文件最大 4 GB，已经满了。请换一个 NTFS 或 exFAT 格式的盘再录。", e) { } }

        /// 镜头参数。开始录制时可能还没有从 Kinect 里读到，读到以后补进 session.json
        public void Calibrated(Calibration c)
        {
            lock (gate) { if (c == null || ReferenceEquals(c, lens)) return; lens = c; }
            Enqueue(0, () => { meta["calibration"] = CalibrationFile.Save(c); meta["mirroredImage"] = c.Mirrored; SaveMeta(); });
        }

        void Gap(ref uint last, ref bool any, uint seq)
        {
            if (any && seq > unchecked(last + 1) && unchecked(seq - last) < 10000) stats.Gaps += (int)(seq - last - 1);
            last = seq; any = true;
        }

        // ───────────── 原始数据（驱动线程） ─────────────

        public void Color(ColorImage image, RawMeta m)
        {
            if (color == null || image == null) return;
            lock (gate)
            {
                if (!open || broken) return;
                Gap(ref lastColorSeq, ref anyColor, m.Sequence);
                if (colorBytes + image.Pixels.Length > ColorLimit) { stats.Dropped++; return; }
                colorBytes += image.Pixels.Length;
                var s = new Shot { Image = image.Keep(), Meta = m };
                encoding.Enqueue(s); writing.Enqueue(s); Monitor.PulseAll(gate);
            }
        }

        public void Depth(ushort[] depth, ushort[] infrared, byte[] bodyIndex, string sdkBodies, RawMeta m)
        {
            bool raw = this.depth != null && depth != null;
            long n = (sdkBodies == null ? 0 : sdkBodies.Length) + (raw ? K2.DepthCount * 5 : 0);
            Enqueue(n, () =>
            {
                if (raw)
                {
                    line.Clear().Append(stats.DepthFrames).Append(',').Append(m.Ticks).Append(',').Append(m.Sequence).Append(',');
                    Printf.F(line, m.Time - start, 6); depthIdx.Line(line.Append(',').Append(infrared == null ? 0 : 1));
                    Raw(this.depth, depth); if (infrared != null) Raw(ir, infrared); else Zeros(ir, depth.Length * 2);
                    if (bodyIndex != null)
                    {
                        packed.SetLength(0);
                        using (var z = new DeflateStream(packed, CompressionLevel.Fastest, true)) z.Write(bodyIndex, 0, bodyIndex.Length);
                        line.Clear().Append(indexCount++).Append(',').Append(m.Ticks).Append(',').Append(index.Offset).Append(',').Append(packed.Length);
                        indexIdx.Line(line); index.Write(packed.GetBuffer(), 0, (int)packed.Length);
                    }
                    lock (gate) stats.DepthFrames++;
                }
                if (sdkBodies != null) sdk.Line(sdkBodies);
            }, m.Sequence);
        }

        /// 排队写一份数据。sequence：深度帧的序号，用来数传感器漏掉了几帧；不是深度帧时为 null
        void Enqueue(long bytes, Action job, uint? sequence = null)
        {
            lock (gate)
            {
                if (!open || broken) return;
                if (sequence != null) Gap(ref lastDepthSeq, ref anyDepth, sequence.Value);
                if (dataBytes + bytes > DataLimit) { stats.Dropped++; return; }
                dataBytes += bytes; data.Enqueue(new Job { Bytes = bytes, Run = job }); Monitor.PulseAll(gate);
            }
        }

        void Raw(Appender a, ushort[] v)
        {
            int n = v.Length * 2; if (depthBytes.Length < n) depthBytes = new byte[n];
            Buffer.BlockCopy(v, 0, depthBytes, 0, n); a.Write(depthBytes, 0, n);
        }
        void Zeros(Appender a, int n) { if (zeros.Length < n) zeros = new byte[n]; a.Write(zeros, 0, n); }

        // ───────────── 处理结果（处理线程） ─────────────

        /// 处理线程调用。canvas 要留着就自己 Keep
        public void Tracked(TrackedFrame f, Avatars a, ColorImage canvas)
        {
            double t = f.Sensor.Time - start;
            if (!(t >= 0)) return;
            // 只带走要写的几个数，不留住整帧
            var note = new Note { T = t, ColorTicks = f.Sensor.ColorTicks, DepthTicks = f.Sensor.Depth == null ? (uint?)null : f.Sensor.DepthTicks, Floor = f.Floor };
            var people = new List<Body>(f.Bodies.Count); foreach (Body b in f.Bodies) people.Add(b.Copy());
            var who = new Avatars { Ratio = a.Ratio, Shared = a.Shared == null ? null : a.Shared.Copy(), Upper = a.Upper, Lower = a.Lower };
            Enqueue(40000, () =>
            {
                int frame; lock (gate) frame = stats.BodyFrames++;
                Text(json.Clear(), rows.Clear(), note, people, who, frame);
                bodies.Line(json); table.Write(rows);
            });
            if (canvas == null) return;
            lock (gate)
            {
                if (videoThread == null || !videoOk || !open) return;
                if (filming.Count >= VideoLimit) { videoDrops++; return; }
                filming.Enqueue(new Shot { Image = canvas.Keep(), Seconds = t }); Monitor.PulseAll(gate);
            }
        }

        // ───────────── 后台线程 ─────────────

        /// 等下一件事；收尾时队列空了返回 false。每秒至少醒一次，好把缓冲写进磁盘
        bool Next<T>(Queue<T> q, Func<T, bool> ready, out T item) where T : class
        {
            item = null;
            lock (gate)
            {
                if (q.Count == 0 || !ready(q.Peek())) { if (!open && q.Count == 0) return false; Monitor.Wait(gate, 1000); }
                if (q.Count > 0 && ready(q.Peek())) item = q.Dequeue();
                return item != null || open || q.Count > 0;
            }
        }

        void DataLoop()
        {
            double flushed = Clock.Now; Job j;
            while (Next(data, x => true, out j))
            {
                if (j != null)
                {
                    bool skip; lock (gate) skip = broken;
                    if (!skip) Attempt(j.Run);
                    lock (gate) dataBytes -= j.Bytes;
                }
                if (Clock.Now - flushed >= 1) { flushed = Clock.Now; Attempt(() => { foreach (Appender a in Files) if (a != color && a != colorIdx) a.Flush(); }); }     // 突然断电最多丢一秒
            }
        }

        void EncodeLoop()
        {
            for (;;)
            {
                Shot s;
                lock (gate)
                {
                    while (encoding.Count == 0 && open) Monitor.Wait(gate);
                    if (encoding.Count == 0) return;
                    s = encoding.Dequeue();
                }
                bool skip; lock (gate) skip = broken;
                byte[] b = null;
                if (!skip) try { b = jpeg.Encode(s.Image); } catch (Exception) { b = null; }
                s.Image.Release(); s.Image = null;
                lock (gate)
                {
                    s.Jpeg = b; s.Done = true; colorBytes -= K2.ColorW * K2.ColorH * 4 - (b == null ? 0 : b.Length);
                    if (b == null && !skip) stats.Dropped++;
                    Monitor.PulseAll(gate);
                }
            }
        }

        void ColorLoop()
        {
            double flushed = Clock.Now; Shot s; var l = new StringBuilder(256);
            while (Next(writing, x => x.Done, out s))
            {
                if (s != null && s.Jpeg != null)
                {
                    bool skip; lock (gate) skip = broken;
                    if (!skip) Attempt(() =>
                    {
                        RawMeta m = s.Meta; int n; lock (gate) n = stats.ColorFrames;
                        l.Clear().Append(n).Append(',').Append(m.Ticks).Append(',').Append(m.Sequence).Append(',');
                        Printf.F(l, m.Time - start, 6); l.Append(',').Append(color.Offset).Append(',').Append(s.Jpeg.Length).Append(',');
                        Printf.F(l, m.Exposure, 3); l.Append(','); Printf.F(l, m.Gain, 3); l.Append(','); Printf.F(l, m.Gamma, 3);
                        colorIdx.Line(l); color.Write(s.Jpeg, 0, s.Jpeg.Length);
                        lock (gate) stats.ColorFrames++;
                    });
                    lock (gate) colorBytes -= s.Jpeg.Length;
                }
                if (Clock.Now - flushed >= 1) { flushed = Clock.Now; Attempt(() => { color.Flush(); colorIdx.Flush(); }); }
            }
        }

        void VideoLoop()
        {
            IVideo v = null; double last = -1; bool failed = false;
            try { v = openVideo(Path.Combine(Folder, RecFile.Video)); }
            catch (Exception e) { lock (gate) { stats.VideoError = "没有录下画面视频：" + e.Message; videoOk = false; } }
            if (v == null) lock (gate) videoOk = false;
            Shot s;
            while (Next(filming, x => true, out s))
            {
                if (s == null) continue;
                bool ok; lock (gate) ok = videoOk;
                if (ok && s.Seconds > last)
                {
                    bool added; try { added = v.Add(s.Image, s.Seconds); } catch (Exception) { added = false; }
                    lock (gate) { if (added) stats.VideoFrames++; else { failed = true; videoOk = false; if (stats.VideoError == null) stats.VideoError = "画面视频写不进去了"; } }
                    last = s.Seconds;
                }
                else lock (gate) videoDrops++;
                s.Image.Release();
            }
            if (v == null) return;
            string closed; try { closed = v.Close(); } catch (Exception e) { closed = e.Message; }
            bool empty; lock (gate) empty = stats.VideoFrames == 0 && !failed;
            if (empty) { try { File.Delete(Path.Combine(Folder, RecFile.Video)); } catch (Exception) { } return; }      // 一张画面都没有（例如回放暂停着就录）：不留空文件，也不算出错
            lock (gate) if (closed != null && (failed || stats.VideoError == null)) stats.VideoError = closed;          // 收尾时才知道具体原因
        }

        /// 收尾，等全部数据写完；在后台线程调用。调用两次也没关系
        public RecordStats Stop()
        {
            lock (gate)
            {
                if (stopping) { while (!stopped) Monitor.Wait(gate); return final; }
                stopping = true; open = false; stats.Seconds = Clock.Now - start; Monitor.PulseAll(gate);
            }
            foreach (Thread t in threads) t.Join();
            if (videoThread != null && !videoThread.Join(60000)) lock (gate) { if (stats.VideoError == null) stats.VideoError = "画面视频收尾超时"; videoOk = false; }
            foreach (Appender a in Files) { bool skip; lock (gate) skip = broken; if (skip) a.Quietly(); else Attempt(a.Close); }
            RecordStats s = Status; int skipped; lock (gate) skipped = videoDrops;
            meta["complete"] = s.Error == null && s.VideoError == null;
            meta["stats"] = new Dictionary<string, object> { { "seconds", s.Seconds }, { "colorFrames", s.ColorFrames }, { "depthFrames", s.DepthFrames }, { "bodyFrames", s.BodyFrames },
                { "videoFrames", s.VideoFrames }, { "framesNotWritten", s.Dropped }, { "framesMissingFromSensor", s.Gaps }, { "videoFramesSkipped", skipped } };
            if (s.Error != null || s.VideoError != null) meta["error"] = s.Error ?? s.VideoError;
            bool dead; lock (gate) dead = broken;
            if (!dead) Attempt(SaveMeta); else try { SaveMeta(); } catch (Exception) { }      // 已经出错时也试着留下说明，写不进去就算了
            lock (gate) { s.Error = stats.Error; final = s; stopped = true; Monitor.PulseAll(gate); }
            return s;
        }

        // ───────────── 骨骼的文字格式，与 Mac 版 Recorder.text 逐字相同 ─────────────

        public struct Note { public double T; public uint ColorTicks; public uint? DepthTicks; public Vector4? Floor; }
        static readonly string[] hands = { "unknown", "not_tracked", "open", "closed", "lasso" }, states = { "not_tracked", "inferred", "tracked" };
        public static readonly string Columns = MakeColumns();
        static string MakeColumns()
        {
            var s = new StringBuilder("frame,time_s,dancers,avatars,shared_upper,shared_lower,role,tracking_id,body_index,hand_left,hand_right,lean_x,lean_y,clipped_edges");
            foreach (string j in Skeleton.Names) foreach (string p in new[] { "x", "y", "z", "qx", "qy", "qz", "qw", "color_x", "color_y", "depth_x", "depth_y", "state" }) s.Append(',').Append(j).Append('_').Append(p);
            return s.ToString();
        }

        /// 一帧骨架写成一行 JSON（json），同时每人写一行表格（rows，每行以换行结尾）。没有的数 JSON 里是 null，表格里留空
        public static void Text(StringBuilder json, StringBuilder rows, Note note, IList<Body> bodies, Avatars a, int frame)
        {
            var inv = CultureInfo.InvariantCulture; Body shared = a.Shared;
            string up = shared == null ? "" : "person" + (a.Upper + 1), down = shared == null ? "" : "person" + (a.Lower + 1);
            json.Append("{\"t\":"); Printf.F(json, note.T, 6);
            json.Append(",\"colorTicks\":").Append(note.ColorTicks.ToString(inv)).Append(",\"depthTicks\":").Append(note.DepthTicks.HasValue ? note.DepthTicks.Value.ToString(inv) : "null");
            json.Append(",\"floor\":");
            if (note.Floor.HasValue) { Vector4 g = note.Floor.Value; json.Append('['); N(json, g.X); json.Append(','); N(json, g.Y); json.Append(','); N(json, g.Z); json.Append(','); N(json, g.W); json.Append(']'); }
            else json.Append("null");
            json.Append(",\"ratio\":\"").Append(a.Ratio.Title()).Append('"');
            if (shared != null) json.Append(",\"sharedUpper\":\"").Append(up).Append("\",\"sharedLower\":\"").Append(down).Append('"');
            json.Append(",\"bodies\":[");
            int count = bodies.Count + (shared == null ? 0 : 1);
            for (int k = 0; k < count; k++)
            {
                Body b = k < bodies.Count ? bodies[k] : shared;
                string role = k >= bodies.Count ? "shared" : b.Slot == 0 ? "person1" : b.Slot == 1 ? "person2" : "other";
                if (k > 0) json.Append(',');
                rows.Append(frame.ToString(inv)).Append(','); Printf.F(rows, note.T, 6);
                rows.Append(',').Append(a.Ratio.Dancers().ToString(inv)).Append(',').Append(a.Ratio.Avatars().ToString(inv)).Append(',').Append(up).Append(',').Append(down).Append(',').Append(role);
                rows.Append(',').Append(b.TrackingId.ToString(inv)).Append(',').Append(b.Index.ToString(inv)).Append(',').Append(hands[(int)b.HandLeft]).Append(',').Append(hands[(int)b.HandRight]).Append(',');
                N(rows, b.Lean.X, 3); rows.Append(','); N(rows, b.Lean.Y, 3); rows.Append(',').Append(b.ClippedEdges.ToString(inv));
                json.Append("{\"trackingId\":").Append(b.TrackingId.ToString(inv)).Append(",\"bodyIndex\":").Append(b.Index.ToString(inv)).Append(",\"role\":\"").Append(role);
                json.Append("\",\"handLeft\":").Append(((int)b.HandLeft).ToString(inv)).Append(",\"handLeftConfidence\":"); N(json, b.HandLeftConfidence, 2);
                json.Append(",\"handRight\":").Append(((int)b.HandRight).ToString(inv)).Append(",\"handRightConfidence\":"); N(json, b.HandRightConfidence, 2);
                json.Append(",\"lean\":["); N(json, b.Lean.X, 3); json.Append(','); N(json, b.Lean.Y, 3); json.Append("],\"clippedEdges\":").Append(b.ClippedEdges.ToString(inv)).Append(",\"joints\":[");
                for (int i = 0; i < K2.Joints; i++)
                {
                    Joint j = b.Joints[i]; Quaternion q = j.Orientation; bool seen = j.State != Seen.None;
                    if (i > 0) json.Append(',');
                    json.Append("{\"j\":").Append(i.ToString(inv)).Append(",\"s\":").Append(((int)j.State).ToString(inv)).Append(",\"p\":[");
                    N(json, j.Position.X); json.Append(','); N(json, j.Position.Y); json.Append(','); N(json, j.Position.Z);
                    json.Append("],\"q\":["); N(json, q.X); json.Append(','); N(json, q.Y); json.Append(','); N(json, q.Z); json.Append(','); N(json, q.W);
                    json.Append("],\"c\":["); N(json, j.Color.X, 1); json.Append(','); N(json, j.Color.Y, 1);
                    json.Append("],\"d\":["); N(json, j.Depth.X, 1); json.Append(','); N(json, j.Depth.Y, 1);
                    json.Append("],\"conf\":"); N(json, j.Confidence, 2); json.Append('}');
                    rows.Append(','); Cell(rows, j.Position.X, 4, seen); rows.Append(','); Cell(rows, j.Position.Y, 4, seen); rows.Append(','); Cell(rows, j.Position.Z, 4, seen);
                    rows.Append(','); Cell(rows, q.X, 4, seen); rows.Append(','); Cell(rows, q.Y, 4, seen); rows.Append(','); Cell(rows, q.Z, 4, seen); rows.Append(','); Cell(rows, q.W, 4, seen);
                    rows.Append(','); Cell(rows, j.Color.X, 1, seen); rows.Append(','); Cell(rows, j.Color.Y, 1, seen);
                    rows.Append(','); Cell(rows, j.Depth.X, 1, seen); rows.Append(','); Cell(rows, j.Depth.Y, 1, seen);
                    rows.Append(',').Append(states[(int)j.State]);
                }
                json.Append("]}"); rows.Append('\n');
            }
            json.Append("]}");
        }
        static void N(StringBuilder s, float v, int d = 4) { if (Util.Finite(v)) Printf.F(s, v, d); else s.Append("null"); }
        static void Cell(StringBuilder s, float v, int d, bool seen) { if (seen && Util.Finite(v)) Printf.F(s, v, d); }

        /// 顺序写一个文件，自己有 1 MB 缓冲。出错时抛出，由 Attempt 记下
        sealed class Appender
        {
            readonly Recorder owner; readonly FileStream f; byte[] buf = new byte[4096];
            public long Offset;
            public Appender(Recorder owner, string name) { this.owner = owner; f = new FileStream(Path.Combine(owner.Folder, name), FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20); }
            public void Write(byte[] b, int off, int n)
            {
                try { f.Write(b, off, n); } catch (Exception e) when (Full(n)) { throw new TooBig(e); }
                Offset += n; Interlocked.Add(ref owner.written, n);
            }
            bool Full(int more) => owner.fat && Offset + more > uint.MaxValue;
            public void Write(StringBuilder s)
            {
                int most = Encoding.UTF8.GetMaxByteCount(s.Length); if (buf.Length < most) buf = new byte[most];
                string t = s.ToString(); Write(buf, 0, Encoding.UTF8.GetBytes(t, 0, t.Length, buf, 0));
            }
            public void Line(string s)
            {
                int most = Encoding.UTF8.GetMaxByteCount(s.Length) + 1; if (buf.Length < most) buf = new byte[most];
                int n = Encoding.UTF8.GetBytes(s, 0, s.Length, buf, 0); buf[n++] = (byte)'\n'; Write(buf, 0, n);
            }
            public void Line(StringBuilder s) => Line(s.ToString());
            public void Flush() { try { f.Flush(); } catch (Exception e) when (Full(0)) { throw new TooBig(e); } }
            public void Close() { try { f.Flush(true); } catch (Exception e) when (Full(0)) { throw new TooBig(e); } f.Dispose(); }
            /// 已经出错时收尾：能关就关，不再报错
            public void Quietly() { try { f.Dispose(); } catch (Exception) { } }
        }
    }

    /// 数字写成文字，和 C 的 printf("%.Nf") 一模一样（正确舍入、负数舍成零时保留负号），在 .NET Framework 和新版 .NET 上结果相同
    static class Printf
    {
        static readonly ulong[] tens = { 1, 10, 100, 1000, 10000, 100000, 1000000 };
        public static void F(StringBuilder s, double v, int d)
        {
            long bits = BitConverter.DoubleToInt64Bits(v); bool neg = bits < 0;
            int ex = (int)((bits >> 52) & 0x7FF); ulong m = unchecked((ulong)bits) & 0xFFFFFFFFFFFFFUL, p = tens[d], q;
            if (ex == 0x7FF || Math.Abs(v) >= 1e12) { s.Append(v.ToString("F" + d, CultureInfo.InvariantCulture)); return; }
            if (ex == 0) ex = 1; else m |= 1UL << 52;
            int e = ex - 1075;                                                     // v = m · 2^e
            if (e >= 0) q = (m << e) * p;
            else
            {
                // m · p 用两个 64 位数表示，再右移 k 位，按“四舍六入五成双”取整
                ulong lo32 = (m & 0xFFFFFFFF) * p, hi32 = (m >> 32) * p;
                ulong lo = unchecked(lo32 + (hi32 << 32)), hi = (hi32 >> 32) + (lo < lo32 ? 1UL : 0);
                int k = -e; ulong rh = 0, rl = 0, hh = 1UL << 63, hl = 0;            // 余数、一半，各两段
                if (k >= 128) q = 0;                                                // m · p < 2^74，一定舍成 0
                else if (k >= 64)
                {
                    int r = k - 64; q = r == 0 ? hi : hi >> r;
                    rh = r == 0 ? 0 : hi & ((1UL << r) - 1); rl = lo;
                    if (r == 0) { hh = 0; hl = 1UL << 63; } else { hh = 1UL << (r - 1); hl = 0; }
                }
                else { q = (lo >> k) | (hi << (64 - k)); rl = lo & ((1UL << k) - 1); hh = 0; hl = 1UL << (k - 1); }
                int c = rh != hh ? (rh < hh ? -1 : 1) : rl != hl ? (rl < hl ? -1 : 1) : 0;
                if (c > 0 || (c == 0 && (q & 1) == 1)) q++;
            }
            if (neg) s.Append('-');
            ulong whole = q / p, part = q % p;
            s.Append(whole.ToString(CultureInfo.InvariantCulture));
            if (d > 0) { s.Append('.'); string f = part.ToString(CultureInfo.InvariantCulture); s.Append('0', d - f.Length).Append(f); }
        }
    }

    /// 出厂标定和 JSON 之间互相转换，结构与 Mac 版 Codable 的 Calibration 完全一样，两边可以互读
    static class CalibrationFile
    {
        public static Dictionary<string, object> Save(Calibration c) => new Dictionary<string, object>
        {
            { "ir", new Dictionary<string, object> { { "fx", c.Fx }, { "fy", c.Fy }, { "cx", c.Cx }, { "cy", c.Cy }, { "k1", c.K1 }, { "k2", c.K2_ }, { "k3", c.K3 }, { "p1", c.P1 }, { "p2", c.P2 } } },
            { "color", new Dictionary<string, object> { { "fx", c.CFx }, { "fy", c.CFy }, { "cx", c.CCx }, { "cy", c.CCy }, { "shift_d", c.ShiftD }, { "shift_m", c.ShiftM },
                { "mx", new List<object>(Array.ConvertAll(c.Mx, x => (object)x)) }, { "my", new List<object>(Array.ConvertAll(c.My, x => (object)x)) } } },
            { "serial", c.Serial ?? "" }, { "firmware", c.Firmware ?? "" }, { "mirrored", c.Mirrored }
        };

        /// 和 Mac 一样严格：缺一项就算读不出来，返回 null
        public static Calibration Load(object o)
        {
            object ir = Json.Get(o, "ir"), co = Json.Get(o, "color");
            string serial = Json.Str(Json.Get(o, "serial")), firmware = Json.Str(Json.Get(o, "firmware")); object mirrored = Json.Get(o, "mirrored");
            List<object> mx = Json.Arr(Json.Get(co, "mx")), my = Json.Arr(Json.Get(co, "my"));
            if (serial == null || firmware == null || !(mirrored is bool) || mx == null || my == null || mx.Count != 10 || my.Count != 10) return null;
            var c = new Calibration { Serial = serial, Firmware = firmware, Mirrored = (bool)mirrored };
            float[] v = new float[15]; string[] names = { "fx", "fy", "cx", "cy", "k1", "k2", "k3", "p1", "p2", "fx", "fy", "cx", "cy", "shift_d", "shift_m" };
            for (int i = 0; i < 15; i++) { object n = Json.Get(i < 9 ? ir : co, names[i]); if (!(n is double)) return null; v[i] = (float)(double)n; }
            for (int i = 0; i < 10; i++) { if (!(mx[i] is double) || !(my[i] is double)) return null; c.Mx[i] = (float)(double)mx[i]; c.My[i] = (float)(double)my[i]; }
            c.Fx = v[0]; c.Fy = v[1]; c.Cx = v[2]; c.Cy = v[3]; c.K1 = v[4]; c.K2_ = v[5]; c.K3 = v[6]; c.P1 = v[7]; c.P2 = v[8];
            c.CFx = v[9]; c.CFy = v[10]; c.CCx = v[11]; c.CCy = v[12]; c.ShiftD = v[13]; c.ShiftM = v[14];
            return c;
        }
    }
}
