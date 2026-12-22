// 演示用的两个虚拟舞者（Mac 版 app/Shaders/Synth.metal 的 CPU 版）。
// 人由 C# 摆好的图元拼成：每个图元是两端带半球的圆台，可以沿一个方向压扁。着色器里同组图元平滑相连，接缝处会鼓出来一点；
// 这里先直接求光线与图元（以及加粗了这么多的图元）的交点，再在交点附近一两步找到平滑表面，所以深度、轮廓与 Mac 版一致，
// 又不必整条光线步进。
// 空房间只算一次，以后每帧照抄。彩色里的人按半分辨率算，放大时按覆盖比例和房间混合，边缘顺带抗锯齿。
#include "Export.h"
#include <algorithm>
#include <cmath>
#include <cstring>

namespace {

struct V { float x, y, z; };
inline V operator+(V a, V b) { return {a.x + b.x, a.y + b.y, a.z + b.z}; }
inline V operator-(V a, V b) { return {a.x - b.x, a.y - b.y, a.z - b.z}; }
inline V operator*(V a, float s) { return {a.x * s, a.y * s, a.z * s}; }
inline float dot(V a, V b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
inline float len(V a) { return std::sqrt(dot(a, a)); }
inline V unit(V a) { return a * (1 / std::max(len(a), 1e-12f)); }
inline V vmin(V a, V b) { return {std::min(a.x, b.x), std::min(a.y, b.y), std::min(a.z, b.z)}; }
inline V vmax(V a, V b) { return {std::max(a.x, b.x), std::max(a.y, b.y), std::max(a.z, b.z)}; }
inline float sat(float v) { return std::min(std::max(v, 0.f), 1.f); }
inline float fract(float v) { return v - std::floor(v); }
inline float mixf(float a, float b, float t) { return a + (b - a) * t; }
inline V mixv(V a, V b, float t) { return a + (b - a) * t; }
inline float smoothstep(float a, float b, float x) { float t = sat((x - a) / (b - a)); return t * t * (3 - 2 * t); }

// 与着色器相同的散列和值噪声
float hash21(float x, float y) {
  x = fract(x * 123.34f); y = fract(y * 456.21f);
  float d = x * (x + 45.32f) + y * (y + 45.32f);
  return fract((x + d) * (y + d));
}
float noise2(float x, float y) {
  float ix = std::floor(x), iy = std::floor(y), fx = x - ix, fy = y - iy;
  fx = fx * fx * (3 - 2 * fx); fy = fy * fy * (3 - 2 * fy);
  return mixf(mixf(hash21(ix, iy), hash21(ix + 1, iy), fx), mixf(hash21(ix, iy + 1), hash21(ix + 1, iy + 1), fx), fy);
}

constexpr int MaxPrims = 160, MaxPeople = 6, CW = 1920, CH = 1080, HW = 960, HH = 540, DW = 512, DH = 424;
constexpr float Near = 0.05f, Reach = 0.05f;      // Reach：落点附近多远以内的图元参与平滑表面、法线和遮蔽
constexpr float Bulge[4] = {0.021f, 0.021f, 0.021f, 0.004f};   // 每组平滑相连最多鼓出多少（连着几次 k/4，再加着色器的命中阈值；量过）

struct Shape {
  V a, b, f, u, c, lo, hi;     // 端点、压扁方向、（压扁空间里的）单位轴、包围球心、包围盒
  float ra, rb, s, is, L, iL, g, R2;   // 半径、压扁倍数和倒数、轴长和倒数、半径变化率、加粗后包围球半径的平方
  float ga, gb;                // 加粗后的半径（压扁空间里）
  int mat, who, group, flat;
  int ch[4], dh[4];            // 光线可能碰到它的范围 x0 x1 y0 y1：彩色半分辨率网格、深度画面
  int cr[4], dr[4];            // 同上，再放宽 Reach：落点在这个范围里时它可能算“附近”
};
struct Scene {
  float cam[9];                // 彩色 fx fy cx cy 相机x；深度 fx fy cx cy
  float floorY, wallZ, seed;
  int count, people;
  float bound[MaxPeople][4];
  float color[MaxPeople][8][3];
  int ch[4], dh[4], sr[4];     // 人在彩色半分辨率、深度上的范围；地面影子在全分辨率彩色上的范围
  Shape s[MaxPrims];
};

inline V stretch(const Shape& q, V v) { return v + q.f * (dot(v, q.f) * (q.s - 1)); }
inline V squash(const Shape& q, V v) { return (v + q.f * (dot(v, q.f) * (q.s - 1))) * q.is; }

// 彩色相机：全分辨率像素 (px, py) 的光线方向
inline V colorRay(const Scene& sc, float px, float py) { return unit({(px - sc.cam[2]) / sc.cam[0], -(py - sc.cam[3]) / sc.cam[1], 1}); }

// 房间：地面 y = floorY，后墙 z = wallZ。返回光线到房间的距离，isFloor 说明碰到的是不是地面
inline float room(const Scene& sc, V o, V d, bool& isFloor) {
  float tf = d.y < -1e-4f ? (sc.floorY - o.y) / d.y : 1e3f, tw = (sc.wallZ - o.z) / d.z;
  isFloor = tf < tw; return std::min(tf, tw);
}

// 压扁空间里，光线 p + t·e（e 为单位向量）在 from 以后第一次进入半径 ra→rb 的图元的 t；没有返回 1e30
float enter(const Shape& q, V p, V e, float oy, float dy, float ra, float rb, float from) {
  float best = 1e30f, g = (rb - ra) * q.iL;
  // 两端半球：a 端只算 y<=0 的一半，b 端只算 y>=L 的一半
  for (int end = 0; end < 2; end++) {
    float r = end ? rb : ra; V o2 = end ? p - q.u * q.L : p;
    float bb = dot(o2, e), cc = dot(o2, o2) - r * r, disc = bb * bb - cc;
    if (disc < 0) continue;
    float sq = std::sqrt(disc), lo = -bb - sq, hi = -bb + sq;
    if (std::fabs(dy) < 1e-9f) { if (end ? oy < q.L : oy > 0) continue; }
    else { float tp = ((end ? q.L : 0) - oy) / dy; if ((end == 0) == (dy > 0)) hi = std::min(hi, tp); else lo = std::max(lo, tp); }
    if (lo < hi && lo >= from) best = std::min(best, lo);
  }
  // 中间的圆台：0 <= y <= L，离轴距离 < ra + g·y
  float s0 = -1e30f, s1 = 1e30f;
  if (std::fabs(dy) < 1e-9f) { if (oy < 0 || oy > q.L) s1 = -1e30f; }
  else { float t0 = -oy / dy, t1 = (q.L - oy) / dy; s0 = std::min(t0, t1); s1 = std::max(t0, t1); }
  if (s0 < s1) {
    float r0 = ra + g * oy, gd = g * dy;
    float A = 1 - dy * dy - gd * gd, B = dot(p, e) - oy * dy - gd * r0, C = dot(p, p) - oy * oy - r0 * r0;
    float lo = 1e30f;
    if (std::fabs(A) < 1e-7f) {                   // 光线几乎贴着锥面：一次式
      if (B < 0) lo = std::max(s0, -C / (2 * B)); else if (B > 0 ? s0 < -C / (2 * B) : C < 0) lo = s0;
      if (lo >= s1) lo = 1e30f;
    } else {
      float disc = B * B - A * C;
      if (A > 0) {
        if (disc > 0) { float sq = std::sqrt(disc), r1 = (-B - sq) / A, r2 = (-B + sq) / A; float l = std::max(r1, s0); if (l < std::min(r2, s1)) lo = l; }
      } else if (disc <= 0) lo = s0;                // 光线比锥面还陡，整段都在里面
      else {
        float sq = std::sqrt(disc), r1 = (-B + sq) / A, r2 = (-B - sq) / A;     // r1 < r2，里面是 [r1, r2] 之外
        if (s0 < r1 || s0 > r2) lo = s0; else if (r2 < s1) lo = r2;
      }
    }
    if (lo >= from) best = std::min(best, lo);
  }
  return best;
}

// 光线 o + t·d（d 为单位向量）在 from 以后第一次进入加粗图元的 t（没有返回 -1），raw 给出进入原样图元的 t（没有为 -1）
float hit(const Shape& q, V o, V d, float from, float* raw) {
  *raw = -1;
  V oc = o - q.c; float b = dot(oc, d), c = dot(oc, oc) - q.R2;
  if (b * b - c < 0 || (b > 0 && c > 0)) return -1;
  V p = o - q.a, e = d;
  if (q.flat) { p = stretch(q, p); e = stretch(q, e); }
  float k = len(e); e = e * (1 / k);
  float oy = dot(p, q.u), dy = dot(e, q.u), grown = enter(q, p, e, oy, dy, q.ga, q.gb, from * k);
  if (grown > 1e29f) return -1;
  float r = enter(q, p, e, oy, dy, q.ra, q.rb, from * k);
  if (r < 1e29f) *raw = r / k;
  return grown / k;
}

// 与着色器 primDist 相同的距离；gr 不为空时给出梯度
float dist(const Shape& q, V p, V* gr) {
  V pa = p - q.a;
  if (q.flat) pa = stretch(q, pa);
  float h = sat(dot(pa, q.u) * q.iL);
  V w = pa - q.u * (q.L * h); float l = len(w), d = l - mixf(q.ra, q.rb, h);
  if (gr) {
    V g = w * (1 / std::max(l, 1e-9f));
    if (h > 0 && h < 1) g = g - q.u * q.g;
    *gr = q.flat ? squash(q, g) : g;
  }
  return q.flat ? d * q.is : d;
}

// 同一融合组内平滑连接，组间、人与人之间取最近（同着色器 bodyDist）。near：落点附近的图元。
// who：最近的是哪个人；grad 不为空时给出梯度（即法线方向）和最近图元的材质
inline float smin(float a, float b, float k, float* wa) {
  float h = std::max(k - std::fabs(a - b), 0.f) / k;
  *wa = h <= 0 ? (a < b ? 1.f : 0.f) : a < b ? 1 - h / 2 : h / 2;
  return std::min(a, b) - h * h * k * 0.25f;
}
float field(const Scene& sc, const int* near, int n, V p, int* who, V* grad = nullptr, int* mat = nullptr) {
  float v[MaxPeople * 4], best = 1e3f; V g[MaxPeople * 4], gq;
  for (int k = 0; k < sc.people * 4; k++) { v[k] = 1e3f; g[k] = {0, 0, 0}; }
  for (int i = 0; i < n; i++) {
    const Shape& q = sc.s[near[i]]; int k = q.who * 4 + (q.group & 3); float wa, e = dist(q, p, grad ? &gq : nullptr);
    v[k] = smin(v[k], e, (q.group & 3) == 3 ? 0.006f : 0.045f, &wa);
    if (grad) { g[k] = g[k] * wa + gq * (1 - wa); if (e < best) { best = e; if (mat) *mat = q.mat; } }
  }
  int m = 0; for (int k = 1; k < sc.people * 4; k++) if (v[k] < v[m]) m = k;
  *who = m / 4; if (grad) *grad = g[m];
  return v[m];
}

// 沿一行逐列往右扫：at(x) 之后，hits 是这一列的光线可能碰到的图元，reach 是落点可能算“附近”的图元（按编号排，平滑连接的次序同着色器）
struct Sweep {
  const Scene& sc; bool color;
  int a[MaxPrims], na = 0, ia = 0, b[MaxPrims], nb = 0, ib = 0;
  int hits[MaxPrims], nh = 0, reach[MaxPrims], nr = 0;
  const int* tight(int i) const { return color ? sc.s[i].ch : sc.s[i].dh; }
  const int* wide(int i) const { return color ? sc.s[i].cr : sc.s[i].dr; }
  Sweep(const Scene& s, bool c, int y) : sc(s), color(c) {
    for (int i = 0; i < sc.count; i++) {
      if (y >= tight(i)[2] && y <= tight(i)[3]) a[na++] = i;
      if (y >= wide(i)[2] && y <= wide(i)[3]) b[nb++] = i;
    }
    std::sort(a, a + na, [&](int i, int j) { return tight(i)[0] < tight(j)[0]; });
    std::sort(b, b + nb, [&](int i, int j) { return wide(i)[0] < wide(j)[0]; });
  }
  void at(int x) {
    while (ia < na && tight(a[ia])[0] <= x) hits[nh++] = a[ia++];
    int k = 0; for (int i = 0; i < nh; i++) if (tight(hits[i])[1] >= x) hits[k++] = hits[i];
    nh = k;
    while (ib < nb && wide(b[ib])[0] <= x) { int v = b[ib++], p = nr++; while (p > 0 && reach[p - 1] > v) { reach[p] = reach[p - 1]; p--; } reach[p] = v; }
    k = 0; for (int i = 0; i < nr; i++) if (wide(reach[i])[1] >= x) reach[k++] = reach[i];
    nr = k;
  }
};

// 光线落在人身上的距离，没有落在人身上返回 -1。平滑表面在原样图元的表面上或者稍前（接缝处鼓出来），在加粗图元的表面之后。
// 光线碰到原样图元、而且离进入加粗图元的地方不远时：从那里沿梯度用一步牛顿法退到平滑表面。
// 否则（轮廓边上鼓出来的地方，或者隔着空隙才碰到原样图元）：从加粗图元的表面像着色器一样往里逼近（每步走距离的 0.92，
// 近于 1.2 毫米算碰到），最多 4 厘米，不再靠近就算擦边而过，接着找后面的图元。
// near/m 给出落点附近的图元；grad、mat 给出落点处距离场的梯度（法线方向）和材质
float trace(const Scene& sc, const Sweep& sw, V o, V d, float tmax, int& who, int* near, int& m, V& grad, int& mat) {
  float from = Near;
  for (int tries = 0; tries < 3; tries++) {
    float t = tmax, tr = tmax;
    for (int k = 0; k < sw.nh; k++) {
      float r, e = hit(sc.s[sw.hits[k]], o, d, from, &r);
      if (e >= 0 && e < t) t = e;
      if (r >= 0 && r < tr) tr = r;
    }
    if (t >= tmax) return -1;
    bool newton = tr - t < 0.025f;
    V p = o + d * (newton ? tr : t); m = 0;
    for (int k = 0; k < sw.nr; k++) {
      const Shape& q = sc.s[sw.reach[k]]; V lo = q.lo - p, hi = p - q.hi;
      if (std::max(std::max(std::max(lo.x, lo.y), lo.z), std::max(std::max(hi.x, hi.y), hi.z)) < Reach) near[m++] = sw.reach[k];
    }
    if (newton) {
      float f = field(sc, near, m, p, &who, &grad, &mat);
      if (f > -0.0008f) return tr;
      float t1 = tr + (0.0004f - f) / std::min(dot(grad, d), -0.2f);       // 着色器停步时离表面通常 0.4 毫米
      if (t1 > t - 0.001f) { float f1 = field(sc, near, m, o + d * t1, &who, &grad, &mat); if (std::fabs(f1 - 0.0004f) < 0.0012f) return t1; }
    }
    float start = t, last = 1e30f;
    for (int step = 0; step < 12 && t < tmax && t - start < 0.04f; step++) {
      float f = field(sc, near, m, o + d * t, &who);
      if (f < 0.0012f) { field(sc, near, m, o + d * t, &who, &grad, &mat); return t; }
      if (f > last * 0.9f) break;                                          // 不再靠近：擦边而过
      t += f * 0.92f; last = f;
    }
    from = t + 1e-4f;
  }
  return -1;
}

// 投到屏幕上：包围盒八个角的范围。color：彩色半分辨率网格，否则深度画面
void project(const Scene& sc, V lo, V hi, bool color, int r[4]) {
  float x0 = 1e9f, x1 = -1e9f, y0 = 1e9f, y1 = -1e9f; bool behind = false;
  for (int k = 0; k < 8; k++) {
    V p = {k & 1 ? hi.x : lo.x, k & 2 ? hi.y : lo.y, k & 4 ? hi.z : lo.z};
    if (p.z < Near) { behind = true; break; }
    float u, v;
    if (color) { u = ((sc.cam[0] * (p.x - sc.cam[4]) / p.z + sc.cam[2]) - 0.5f) / 2; v = ((sc.cam[3] - sc.cam[1] * p.y / p.z) - 0.5f) / 2; }
    else { u = sc.cam[5] * p.x / p.z + sc.cam[7]; v = sc.cam[8] - sc.cam[6] * p.y / p.z; }
    x0 = std::min(x0, u); x1 = std::max(x1, u); y0 = std::min(y0, v); y1 = std::max(y1, v);
  }
  int W = color ? HW : DW, H = color ? HH : DH;
  if (behind) { r[0] = 0; r[1] = W - 1; r[2] = 0; r[3] = H - 1; return; }
  r[0] = std::max(0, (int)std::floor(x0) - 1); r[1] = std::min(W - 1, (int)std::ceil(x1) + 1);
  r[2] = std::max(0, (int)std::floor(y0) - 1); r[3] = std::min(H - 1, (int)std::ceil(y1) + 1);
}
void widen(int r[4], const int q[4]) { r[0] = std::min(r[0], q[0]); r[1] = std::max(r[1], q[1]); r[2] = std::min(r[2], q[2]); r[3] = std::max(r[3], q[3]); }

V roomColor(const Scene& sc, V p, bool isFloor) {
  if (isFloor) {
    float plank = std::floor(p.x / 0.14f), qx = p.x / 0.14f, qy = p.z * 0.8f + hash21(plank, 3) * 7;
    float g = noise2(qx * 9, qy * 2) * 0.5f + noise2(qx * 30, qy * 3) * 0.3f, k = g + 0.25f * hash21(plank, std::floor(qy));
    V c = mixv({0.50f, 0.40f, 0.30f}, {0.66f, 0.55f, 0.43f}, k);
    float seam = smoothstep(0, 0.03f, std::fabs(fract(qx) - 0.5f) - 0.47f);
    return c * ((1 - 0.35f * seam) * (1.05f - 0.09f * p.z));
  }
  float n = 0.012f * (noise2(p.x * 60, p.y * 60) - 0.5f);
  V c = V{0.74f, 0.75f, 0.74f} * (0.98f - 0.10f * std::fabs(p.x + 0.8f)) + V{n, n, n};
  if (p.y - sc.floorY < 0.10f) c = {0.88f, 0.88f, 0.88f};
  float ax = std::fabs(p.x + 0.1f) - 0.36f, ay = std::fabs(p.y - sc.floorY - 1.75f) - 0.26f, m = std::max(ax, ay);
  if (m < 0) c = mixv({0.23f, 0.33f, 0.42f}, {0.80f, 0.62f, 0.40f}, smoothstep(-0.2f, 0.2f, p.y - sc.floorY - 1.75f + 0.1f * std::sin(p.x * 9)));
  else if (m < 0.025f) c = {0.12f, 0.12f, 0.12f};
  return c;
}

// 0–1 的线性值 → 着色器最后的 pow(x, 1/1.12) 再乘 255
struct Gamma {
  unsigned char t[4097];
  Gamma() { for (int i = 0; i <= 4096; i++) t[i] = (unsigned char)std::lround(std::pow(i / 4096.0, 1 / 1.12) * 255); }
  unsigned char operator()(float v) const { return t[(int)(sat(v) * 4096 + 0.5f)]; }
};
const Gamma& gamma() { static const Gamma g; return g; }

// 人身上一点的颜色（同着色器 synthColor 的光照，影子换成了遮蔽）。g：距离场的梯度
V shade(const Scene& sc, const int* near, int n, int who, int mat, V g, V p, V rd) {
  V nn = unit(g); const float* b = sc.color[who][mat]; V base = {b[0], b[1], b[2]};
  if (mat == 1 || mat == 2) {                    // 布料：褶皱和织纹
    float w = noise2(p.x * 11 + p.y * 5, p.y * 17) + 0.5f * noise2(p.x * 25, p.y * 31 + p.x * 9);
    nn = unit(nn + (V{w, noise2(p.y * 19, p.x * 19), 0.7f} - V{0.7f, 0.7f, 0.7f}) * 0.30f);
    base = base * ((0.88f + 0.2f * w) * (0.97f + 0.06f * hash21(std::floor(p.x * 450), std::floor(p.y * 450))));
  }
  if (mat == 4) base = base * (0.7f + 0.5f * noise2(p.x * 160, p.y * 14));
  const V L = unit({-0.5f, 0.9f, -0.75f}), F = unit({0.8f, 0.25f, -0.5f});
  float ao = 1; int other;
  for (int i = 1; i <= 3; i++) { float h = 0.035f * i; ao -= (h - std::min(h, field(sc, near, n, p + nn * h, &other))) * (3.2f / i); }
  float dif = sat(dot(nn, L)), fil = sat(dot(nn, F)), rim = 1 - sat(-dot(nn, rd)); rim = rim * rim * rim;
  float spec = 0;
  if (mat == 0 || mat == 3) { V r = rd - nn * (2 * dot(rd, nn)); float s = sat(dot(r, L)), s2 = s * s, s4 = s2 * s2, s8 = s4 * s4; spec = 0.12f * s8 * s8 * s2; }
  V col = base * ((0.34f + 0.80f * dif + 0.20f * fil) * sat(ao)) + V{spec, spec, spec} + base * (0.10f * rim);
  if (mat == 0) col = col + V{0.05f, 0.012f, 0} * (1 - dif);
  return col;
}

}  // namespace

KC_API int dm_scene_size() { return (int)sizeof(Scene); }

// 准备一帧。cam：彩色 fx fy cx cy 相机x、深度 fx fy cx cy；prims：每个 16 个数（a.xyz ra b.xyz rb f.xyz 压扁倍数 材质 人 组 0）；
// bound：每人 4 个数（包围球心、半径）；colors：每人 8 个颜色；seed：噪声种子（秒，对 97 取余）
KC_API void dm_scene(uint8_t* scene, const float* cam, const float* prims, int count, const float* bound, int people, const float* colors, float floorY, float wallZ, float seed) {
  Scene& sc = *(Scene*)scene;
  std::memcpy(sc.cam, cam, sizeof sc.cam);
  sc.floorY = floorY; sc.wallZ = wallZ; sc.seed = seed;
  sc.count = std::min(count, MaxPrims); sc.people = std::min(people, MaxPeople);
  std::memcpy(sc.bound, bound, sizeof(float) * 4 * sc.people);
  std::memcpy(sc.color, colors, sizeof(float) * 24 * sc.people);
  int none[4] = {1 << 20, -1, 1 << 20, -1};
  std::memcpy(sc.ch, none, sizeof none); std::memcpy(sc.dh, none, sizeof none);
  for (int i = 0; i < sc.count; i++) {
    const float* m = prims + i * 16; Shape& q = sc.s[i];
    q.a = {m[0], m[1], m[2]}; q.ra = m[3]; q.b = {m[4], m[5], m[6]}; q.rb = m[7]; q.f = {m[8], m[9], m[10]}; q.s = m[11];
    q.mat = (int)m[12]; q.who = (int)m[13]; q.group = (int)m[14]; q.flat = q.s > 1.001f;
    if (!q.flat) q.s = 1;
    q.is = 1 / q.s;
    V ba = q.flat ? stretch(q, q.b - q.a) : q.b - q.a;
    q.L = std::max(len(ba), 1e-6f); q.u = len(ba) > 1e-9f ? ba * (1 / len(ba)) : V{0, 1, 0}; q.iL = 1 / q.L; q.g = (q.rb - q.ra) / q.L;
    float grow = Bulge[q.group & 3] * q.s; q.ga = q.ra + grow; q.gb = q.rb + grow;
    float r = std::max(q.ga, q.gb), half = len(q.b - q.a) / 2 + r;
    q.c = (q.a + q.b) * 0.5f; q.R2 = half * half;
    q.lo = vmin(q.a, q.b) - V{r, r, r}; q.hi = vmax(q.a, q.b) + V{r, r, r};
    V lo = q.c - V{half, half, half}, hi = q.c + V{half, half, half}, w = {Reach, Reach, Reach};
    project(sc, vmax(lo, q.lo), vmin(hi, q.hi), true, q.ch); project(sc, q.lo - w, q.hi + w, true, q.cr); widen(sc.ch, q.ch);
    project(sc, vmax(lo, q.lo), vmin(hi, q.hi), false, q.dh); project(sc, q.lo - w, q.hi + w, false, q.dr); widen(sc.dh, q.dh);
  }
  // 地面上的影子：每人脚下一团，约 ±0.9 x ±0.7 米以外淡到看不出
  int sr[4] = {CW, -1, CH, -1};
  for (int k = 0; k < sc.people; k++) {
    V lo = {sc.bound[k][0] - 0.9f, floorY, sc.bound[k][2] - 0.7f}, hi = {sc.bound[k][0] + 0.9f, floorY, sc.bound[k][2] + 0.7f}; int r[4];
    project(sc, lo, hi, true, r); r[0] = r[0] * 2; r[1] = std::min(CW - 1, r[1] * 2 + 1); r[2] = r[2] * 2; r[3] = std::min(CH - 1, r[3] * 2 + 1); widen(sr, r);
  }
  std::memcpy(sc.sr, sr, sizeof sr);
}

// 空房间的彩色（全分辨率 BGRA，y0 到 y1 行）。只在开始时算一次
KC_API void dm_room(const uint8_t* scene, int y0, int y1, uint8_t* out) {
  const Scene& sc = *(const Scene*)scene; const Gamma& G = gamma(); V o = {sc.cam[4], 0, 0};
  for (int y = y0; y < y1; y++) for (int x = 0; x < CW; x++) {
    V d = colorRay(sc, (float)x, (float)y); bool fl; float t = room(sc, o, d, fl);
    V c = roomColor(sc, o + d * t, fl) * 0.92f; float g = (hash21((float)x, (float)y) - 0.5f) * 0.022f;
    uint8_t* q = out + ((size_t)y * CW + x) * 4; q[0] = G(c.z + g); q[1] = G(c.y + g); q[2] = G(c.x + g); q[3] = 255;
  }
}

// 空房间的深度（米，沿光轴），只在开始时算一次
KC_API void dm_room_depth(const uint8_t* scene, float* z) {
  const Scene& sc = *(const Scene*)scene;
  for (int y = 0; y < DH; y++) for (int x = 0; x < DW; x++) {
    V dir = {(x - sc.cam[7]) / sc.cam[5], -(y - sc.cam[8]) / sc.cam[6], 1}; float L = len(dir); bool fl;
    z[y * DW + x] = room(sc, {0, 0, 0}, dir * (1 / L), fl) / L;
  }
}

// 人：彩色半分辨率网格的 j0 到 j1 行，写 BGRA，A = 255 表示这里是人
KC_API void dm_body(const uint8_t* scene, int j0, int j1, uint8_t* half) {
  const Scene& sc = *(const Scene*)scene; const Gamma& G = gamma(); V o = {sc.cam[4], 0, 0};
  int near[MaxPrims];
  for (int j = std::max(j0, sc.ch[2]); j < std::min(j1, sc.ch[3] + 1); j++) {
    Sweep sw(sc, true, j);
    uint8_t* row = half + (size_t)j * HW * 4;
    std::memset(row + sc.ch[0] * 4, 0, (size_t)(sc.ch[1] - sc.ch[0] + 1) * 4);
    for (int i = sc.ch[0]; i <= sc.ch[1]; i++) {
      sw.at(i);
      if (!sw.nh) continue;
      float px = 2 * i + 0.5f, py = 2 * j + 0.5f; V d = colorRay(sc, px, py); bool fl;
      int who, m, mat = 0; V grad; float t = trace(sc, sw, o, d, room(sc, o, d, fl), who, near, m, grad, mat);
      if (t < 0) continue;
      V c = shade(sc, near, m, who, mat, grad, o + d * t, d); float g = (hash21(px + sc.seed * 17, py + sc.seed * 17) - 0.5f) * 0.022f;
      uint8_t* q = row + i * 4; q[0] = G(c.z + g); q[1] = G(c.y + g); q[2] = G(c.x + g); q[3] = 255;
    }
  }
}

// 彩色全分辨率的 y0 到 y1 行：抄空房间，加地面影子，再把半分辨率的人放大混进去
KC_API void dm_color(const uint8_t* scene, int y0, int y1, const uint8_t* roomBgra, const uint8_t* half, uint8_t* out) {
  const Scene& sc = *(const Scene*)scene;
  std::memcpy(out + (size_t)y0 * CW * 4, roomBgra + (size_t)y0 * CW * 4, (size_t)(y1 - y0) * CW * 4);
  // 地面上每行的 z 相同、x 随列线性变化，所以影子按行算
  for (int y = std::max(y0, sc.sr[2]); y < std::min(y1, sc.sr[3] + 1); y++) {
    float dy = -(y - sc.cam[3]) / sc.cam[1], z = sc.floorY / dy, ez[MaxPeople], most = 0;
    if (!(dy < 0) || z >= sc.wallZ) continue;
    for (int k = 0; k < sc.people; k++) { float d = (z - sc.bound[k][2]) / 0.26f; ez[k] = 0.55f * std::exp(-d * d); most = std::max(most, ez[k]); }
    if (most < 0.002f) continue;
    uint8_t* q = out + ((size_t)y * CW + sc.sr[0]) * 4;
    for (int x = sc.sr[0]; x <= sc.sr[1]; x++, q += 4) {
      float px = sc.cam[4] + (x - sc.cam[2]) / sc.cam[0] * z, ao = 1;
      for (int k = 0; k < sc.people; k++) { float d = (px - sc.bound[k][0]) / 0.34f; ao *= 1 - ez[k] * std::exp(-d * d); }
      if (ao > 0.998f) continue;
      int f = (int)(std::pow(ao, 1 / 1.12f) * 256);
      for (int c = 0; c < 3; c++) q[c] = (uint8_t)((q[c] * f + 128) >> 8);
    }
  }
  if (sc.ch[1] < sc.ch[0]) return;
  // 全分辨率像素 x 落在半分辨率 (x-0.5)/2 处：偶数列取 i-1 和 i 的 1:3，奇数列取 i 和 i+1 的 3:1
  auto at = [&](int i, int j) -> const uint8_t* { return i < sc.ch[0] || i > sc.ch[1] || j < sc.ch[2] || j > sc.ch[3] ? nullptr : half + ((size_t)j * HW + i) * 4; };
  for (int y = std::max(y0, 2 * sc.ch[2]); y < std::min(y1, 2 * sc.ch[3] + 2); y++) {
    int j = (y - 1) >> 1; float wy = (y & 1) ? 0.25f : 0.75f;
    for (int x = 2 * sc.ch[0]; x < std::min(CW, 2 * sc.ch[1] + 2); x++) {
      int i = (x - 1) >> 1; float wx = (x & 1) ? 0.25f : 0.75f;
      const uint8_t* s[4] = {at(i, j), at(i + 1, j), at(i, j + 1), at(i + 1, j + 1)};
      float w[4] = {(1 - wx) * (1 - wy), wx * (1 - wy), (1 - wx) * wy, wx * wy}, cov = 0, sum[3] = {0, 0, 0};
      for (int k = 0; k < 4; k++) if (s[k] && s[k][3]) { cov += w[k]; for (int c = 0; c < 3; c++) sum[c] += w[k] * s[k][c]; }
      if (cov <= 0) continue;
      uint8_t* q = out + ((size_t)y * CW + x) * 4;
      for (int c = 0; c < 3; c++) q[c] = (uint8_t)(q[c] * (1 - cov) + sum[c] + 0.5f);
    }
  }
}

// 深度（毫米）、红外、人体编号（0–5，255 = 没有人）的 y0 到 y1 行。roomZ：dm_room_depth 算好的空房间
KC_API void dm_depth(const uint8_t* scene, int y0, int y1, const float* roomZ, uint16_t* depth, uint16_t* ir, uint8_t* index) {
  const Scene& sc = *(const Scene*)scene; int near[MaxPrims]; float z[DW]; int who[DW];
  for (int y = y0; y < y1; y++) {
    Sweep sw(sc, false, y);
    for (int x = 0; x < DW; x++) {
      float zz = roomZ[y * DW + x]; int w = -1;
      sw.at(x);
      if (sw.nh) {
        V dir = {(x - sc.cam[7]) / sc.cam[5], -(y - sc.cam[8]) / sc.cam[6], 1}, g; float L = len(dir); int m, mat;
        float t = trace(sc, sw, {0, 0, 0}, dir * (1 / L), zz * L, w, near, m, g, mat);
        if (t >= 0) zz = t / L; else w = -1;
      }
      z[x] = zz + (hash21(x + sc.seed * 31, y + sc.seed * 31) - 0.5f) * 0.003f * zz; who[x] = w;
    }
    for (int x = 0; x < DW; x++) {
      int i = y * DW + x;
      bool edge = x > 0 && x < DW - 1 && std::fabs(z[x - 1] - z[x + 1]) > 0.12f;     // 真机在物体边缘会丢深度
      depth[i] = edge ? 0 : (uint16_t)std::min(std::max(z[x] * 1000, 0.f), 8000.f);
      ir[i] = (uint16_t)std::min(std::max(9000 / std::max(0.3f, z[x] * z[x]) * (who[x] >= 0 ? 1.0f : 0.7f), 0.f), 65535.f);
      index[i] = who[x] >= 0 && depth[i] ? (uint8_t)who[x] : 255;
    }
  }
}

