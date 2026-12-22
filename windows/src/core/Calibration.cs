using System;
using System.Collections.Generic;
using System.Numerics;

namespace KinectMoCap
{
    /// 出厂标定，与 Mac 版的 Calibration 字段一致，写进录制后两边都能读。微软 SDK 用的是同一套公式，见 FromSdk。
    sealed class Calibration
    {
        public float Fx, Fy, Cx, Cy, K1, K2_, K3, P1, P2;                         // 深度相机
        public float CFx, CFy, CCx, CCy, ShiftD, ShiftM;                          // 彩色相机
        /// 次序：x3y0 x0y3 x2y1 x1y2 x2y0 x0y2 x1y1 x1y0 x0y1 x0y0
        public float[] Mx = new float[10], My = new float[10];
        public string Serial = "", Firmware = "";
        public bool Mirrored = true;
        public const float Dq = 0.01f, Cq = 0.002199f;

        /// 虚拟场景用的典型 Kinect v2 参数（没有畸变，彩色相机相对深度相机平移 52 mm）
        public static Calibration Standard
        {
            get
            {
                var c = new Calibration { Fx = 366, Fy = 366, Cx = 256, Cy = 212, CFx = 1081.37f, CFy = 1081.37f, CCx = 959.5f, CCy = 539.5f, ShiftD = 863, ShiftM = 52, Serial = "SYNTHETIC", Firmware = "-" };
                float f = 1081.37f, q = f * Cq / (Dq * 366);
                c.Mx[7] = q; c.Mx[9] = 52f / 863 * f * Cq; c.My[8] = q;
                return c;
            }
        }

        /// 由微软 SDK 给的深度镜头参数和一组“空间点 → 彩色像素”换算成同一套参数。SDK 内部是同一个多项式，拟合误差不到 0.001 像素。
        /// 每个样本：x、y、z（米）、彩色像素 u、v
        public static Calibration FromSdk(float fx, float fy, float cx, float cy, float k2, float k4, float k6, IList<float[]> samples, string serial)
        {
            var a = new List<double[]>(); var u = new List<double>(); var v = new List<double>();
            foreach (var s in samples)
            {
                bool ok = s[2] > 0.1f; foreach (float n in s) ok &= Util.Finite(n);
                if (!ok) continue;
                double x = (double)s[0] / s[2] * fx * Dq, y = -(double)s[1] / s[2] * fy * Dq;
                a.Add(new double[] { x * x * x, y * y * y, x * x * y, y * y * x, x * x, y * y, x * y, x, y, 1, 1 / (double)s[2] }); u.Add(s[3]); v.Add(s[4]);
            }
            if (a.Count < 40) throw new InvalidOperationException("Kinect 没有给出镜头参数");
            double[] p = Fit(a, u, 11), q = Fit(a, v, 10);
            var c = new Calibration { Fx = fx, Fy = fy, Cx = cx, Cy = cy, K1 = k2, K2_ = k4, K3 = k6, CFx = 1081.37f, CFy = 1081.37f, CCx = 959.5f, CCy = 539.5f, ShiftD = 863, Serial = serial ?? "", Firmware = "SDK" };
            c.ShiftM = (float)(p[10] * 1000 / c.CFx);
            for (int i = 0; i < 10; i++) { c.Mx[i] = (float)(p[i] * Cq); c.My[i] = (float)(q[i] * Cq); }
            c.Mx[9] = (float)((p[9] + p[10] * 1000 / c.ShiftD - c.CCx) * Cq); c.My[9] = (float)((q[9] - c.CCy) * Cq);
            return c;
        }

        /// 最小二乘：a 的前 n 列乘以系数，最接近 y
        static double[] Fit(List<double[]> a, List<double> y, int n)
        {
            var m = new double[n, n + 1];
            for (int r = 0; r < a.Count; r++) for (int i = 0; i < n; i++) { for (int j = 0; j < n; j++) m[i, j] += a[r][i] * a[r][j]; m[i, n] += a[r][i] * y[r]; }
            for (int i = 0; i < n; i++)
            {
                int p = i; for (int r = i + 1; r < n; r++) if (Math.Abs(m[r, i]) > Math.Abs(m[p, i])) p = r;
                if (Math.Abs(m[p, i]) < 1e-14) throw new InvalidOperationException("镜头参数算不出来");
                for (int k = 0; k <= n; k++) { double t = m[i, k]; m[i, k] = m[p, k]; m[p, k] = t; }
                for (int r = 0; r < n; r++) if (r != i) { double f = m[r, i] / m[i, i]; for (int k = i; k <= n; k++) m[r, k] -= f * m[i, k]; }
            }
            var x = new double[n]; for (int i = 0; i < n; i++) x[i] = m[i, n] / m[i, i];
            return x;
        }
    }

    /// 由标定预先算好的查找表：深度像素 <-> 相机空间 <-> 彩色像素
    sealed class CalibrationMaps
    {
        public readonly Calibration Cal;
        public readonly float[] Rays = new float[K2.DepthCount * 2];               // 去畸变后的 X/Z、Y/Z（图像向下为正）交错排列
        public readonly float[] MapX = new float[K2.DepthCount], MapY = new float[K2.DepthCount];

        public CalibrationMaps(Calibration c)
        {
            Cal = c;
            for (int y = 0; y < K2.DepthH; y++) for (int x = 0; x < K2.DepthW; x++)
            {
                int i = y * K2.DepthW + x;
                float xd = (x - c.Cx) / c.Fx, yd = (y - c.Cy) / c.Fy, u = xd, v = yd;
                for (int n = 0; n < 8; n++)                                         // 带畸变的像素 → 理想针孔方向，迭代求逆
                {
                    float r2 = u * u + v * v, k = 1 + ((c.K3 * r2 + c.K2_) * r2 + c.K1) * r2;
                    float tx = 2 * c.P1 * u * v + c.P2 * (r2 + 2 * u * u), ty = c.P1 * (r2 + 2 * v * v) + 2 * c.P2 * u * v;
                    u = (xd - tx) / k; v = (yd - ty) / k;
                }
                Rays[i * 2] = u; Rays[i * 2 + 1] = v;
                ColorMap(u * c.Fx * Calibration.Dq, v * c.Fy * Calibration.Dq, out MapX[i], out MapY[i]);
            }
        }

        void ColorMap(float x, float y, out float rx, out float ry)
        {
            var c = Cal; float[] a = c.Mx, b = c.My; float x2 = x * x, y2 = y * y, x3 = x2 * x, y3 = y2 * y, x2y = x2 * y, xy2 = y2 * x, xy = x * y;
            float wx = x3 * a[0] + y3 * a[1] + x2y * a[2] + xy2 * a[3] + x2 * a[4] + y2 * a[5] + xy * a[6] + x * a[7] + y * a[8] + a[9];
            float wy = x3 * b[0] + y3 * b[1] + x2y * b[2] + xy2 * b[3] + x2 * b[4] + y2 * b[5] + xy * b[6] + x * b[7] + y * b[8] + b[9];
            rx = wx / (c.CFx * Calibration.Cq) - c.ShiftM / c.ShiftD; ry = wy / Calibration.Cq + c.CCy;
        }

        /// 深度像素 + 毫米 → 彩色像素
        public Vector2 DepthToColor(int i, float mm) => new Vector2((MapX[i] + Cal.ShiftM / mm) * Cal.CFx + Cal.CCx, MapY[i]);
        /// 深度像素 + 毫米 → 相机空间米（y 向上）
        public Vector3 DepthToCamera(int i, float mm) { float z = mm * 0.001f; return new Vector3(Rays[i * 2] * z, -Rays[i * 2 + 1] * z, z); }

        /// 相机空间 → 深度像素（含畸变）
        public Vector2 CameraToDepth(Vector3 p)
        {
            if (!(p.Z > 0.01f)) return Util.Nowhere;
            var c = Cal; float u = p.X / p.Z, v = -p.Y / p.Z, r2 = u * u + v * v, k = 1 + ((c.K3 * r2 + c.K2_) * r2 + c.K1) * r2;
            float xd = u * k + 2 * c.P1 * u * v + c.P2 * (r2 + 2 * u * u), yd = v * k + c.P1 * (r2 + 2 * v * v) + 2 * c.P2 * u * v;
            return new Vector2(xd * c.Fx + c.Cx, yd * c.Fy + c.Cy);
        }

        /// 相机空间 → 彩色像素
        public Vector2 CameraToColor(Vector3 p)
        {
            if (!(p.Z > 0.01f)) return Util.Nowhere;
            float rx, ry; ColorMap(p.X / p.Z * Cal.Fx * Calibration.Dq, -p.Y / p.Z * Cal.Fy * Calibration.Dq, out rx, out ry);
            return new Vector2((rx + Cal.ShiftM / (p.Z * 1000)) * Cal.CFx + Cal.CCx, ry);
        }
    }
}
