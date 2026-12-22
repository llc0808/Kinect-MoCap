// 画面的逐像素部分：Picture.cs 排好一串绘制步骤，画布横着分成几段，这里每次只画其中一段，几段可以同时画。
// 公式与 app/Shaders/Views.metal 一致，结果按 8 位存（GPU 每画一层也是这样）。
#include "Export.h"
#include <math.h>
#include <string.h>
#include <algorithm>

namespace {
const int W = 1920, H = 1080, DW = 512, DH = 424;

struct Op {                    // 同 Picture.cs 的 Op
  int32_t kind, x0, y0, x1, y1;  // 只画这些像素：x0 ≤ x < x1，y0 ≤ y < y1
  int32_t first, count, flip;    // 火柴人线段的范围；左右翻转
  float r[4];                    // 画面在画布上的矩形 x0 y0 x1 y1
  float p[4];                    // 参数
  const uint8_t *src; int32_t sw, sh;
};
struct Stick { float ax, ay, bx, by, r, ring, c[4]; };     // 线段两端、半径、圆环线宽（0 = 实心）、颜色和不透明度
struct Point { float x, y, half, z; uint32_t bgra; };     // 一个三维点投到画布上：中心、半边长（< 0 = 不画）、远近
struct Res {                   // 同 Picture.cs 的 Res
  uint8_t *canvas; const uint8_t *color; const uint16_t *depth, *ir; const uint8_t *index, *curve; const float *palette;
  float *zbuf; Point *points;
  int32_t *bins, *list;        // 三维点按段分组：bins[块 * 段数 + 段] 先是个数，后是在 list 里从哪开始（按段排），bins[段数 * 段数] = 总数
  int32_t count, bands;        // 点数、段数（也是算点时分的块数）
};
struct Cloud { float right[3], up[3], fwd[3], eye[3], focal, mx, my, size, flip, cfx, ccx, shift; int32_t colored, pad; };
enum { Fill = 0, ColorQuad, DepthQuad, IrQuad, IndexQuad, Sticks, Label, CloudPoints };

inline int bandTop(const Res &s, int b) { return b * H / s.bands; }
inline int bandOf(const Res &s, int y) {
  int b = std::min(y * s.bands / H, s.bands - 1);
  while (b + 1 < s.bands && bandTop(s, b + 1) <= y) b++;
  while (b > 0 && bandTop(s, b) > y) b--;
  return b;
}
// 一个点盖住哪几行（不含 r1）
inline bool rows(const Point &p, int &r0, int &r1) {
  if (p.half < 0) return false;
  r0 = std::max(0, (int)ceilf(p.y - p.half - 0.5f)); r1 = std::min(H, (int)ceilf(p.y + p.half - 0.5f));
  return r0 < r1;
}

inline float sat(float v) { return v < 0 ? 0 : (v > 1 ? 1 : v); }
inline uint8_t q8(float v) { return (uint8_t)(sat(v) * 255 + 0.5f); }
inline void blend(uint8_t *d, float b, float g, float r, float a) {
  float k = 1 - a; d[0] = q8(b * a + d[0] / 255.f * k); d[1] = q8(g * a + d[1] / 255.f * k); d[2] = q8(r * a + d[2] / 255.f * k);
}

// 纹理坐标沿一个方向的取样位置：双线性的两格、权重，以及最近的一格。step = 每格的间隔（行方向是一行的像素数）
struct Ax { int b0, b1, n; float f; };
inline Ax axis(float uv, int size, int step = 1) {
  float p = uv * size - 0.5f, fl = floorf(p); int b = (int)fl;
  return Ax{std::min(std::max(b, 0), size - 1) * step, std::min(std::max(b + 1, 0), size - 1) * step, std::min(std::max((int)roundf(p), 0), size - 1) * step, p - fl};
}
// 双线性取深度，但不跨越物体边缘；0 = 无效
inline float depthAt(const uint16_t *t, const Ax &x, const Ax &y) {
  float z0 = t[y.n + x.n]; if (z0 == 0) return 0;
  float a = t[y.b0 + x.b0], b = t[y.b0 + x.b1], c = t[y.b1 + x.b0], d = t[y.b1 + x.b1], gx = 1 - x.f, gy = 1 - y.f;
  float wa = a > 0 && fabsf(a - z0) < 60 ? gx * gy : 0, wb = b > 0 && fabsf(b - z0) < 60 ? x.f * gy : 0;
  float wc = c > 0 && fabsf(c - z0) < 60 ? gx * y.f : 0, wd = d > 0 && fabsf(d - z0) < 60 ? x.f * y.f : 0, w = wa + wb + wc + wd;
  return w > 0 ? (a * wa + b * wb + c * wc + d * wd) / w : z0;
}
// Turbo 色谱的多项式近似
inline void spectrum(float t, float *c) {
  t = sat(t); float t2 = t * t, t3 = t2 * t, t4 = t2 * t2, t5 = t4 * t;
  c[0] = sat(0.13572138f + 4.61539260f * t - 42.66032258f * t2 + 132.13108234f * t3 - 152.94239396f * t4 + 59.28637943f * t5);
  c[1] = sat(0.09140261f + 2.19418839f * t + 4.84296658f * t2 - 14.18503333f * t3 + 4.27729857f * t4 + 2.82956604f * t5);
  c[2] = sat(0.10667330f + 12.64194608f * t - 60.58204836f * t2 + 110.36276771f * t3 - 89.90310912f * t4 + 27.34824973f * t5);
}
// 由相邻深度算出的明暗，让形体更立体
inline float relief(const uint16_t *t, const Ax &x, const Ax &y, const Ax &xe, const Ax &ye, float z) {
  float a = depthAt(t, xe, y), b = depthAt(t, x, ye);
  float dx = a > 0 && fabsf(a - z) < 80 ? a - z : 0, dy = b > 0 && fabsf(b - z) < 80 ? b - z : 0, nz = z * 1.5f / 366;
  float m = sqrtf(dx * dx + dy * dy + nz * nz), l = (0.35f * dx + 0.45f * dy + 0.82f * nz) / (m * 0.998699f);   // 光线方向 (-0.35, -0.45, 0.82) 的长度是 0.998699
  return 0.55f + 0.45f * sat(l);
}

// 画面矩形里第 i 个像素中心对应的纹理坐标
inline float uvAt(const Op &o, int i, bool horizontal) {
  float a = horizontal ? o.r[0] : o.r[1], b = horizontal ? o.r[2] : o.r[3], q = (i + 0.5f - a) / (b - a);
  return horizontal && o.flip ? 1 - q : q;
}

void colorQuad(const Res &s, const Op &o, int y0, int y1) {
  if (!s.color) return;
  int n = o.x1 - o.x0;
  if (n <= 0) return;
  if (o.r[0] == 0 && o.r[2] == W && o.r[1] == 0 && o.r[3] == H) {            // 一比一：原样复制
    for (int y = y0; y < y1; y++) {
      uint8_t *d = s.canvas + ((size_t)y * W + o.x0) * 4; const uint8_t *c = s.color + (size_t)y * W * 4;
      uint32_t *d32 = (uint32_t *)d; const uint32_t *c32 = (const uint32_t *)c;
      if (!o.flip) for (int x = o.x0; x < o.x1; x++) *d32++ = c32[x] | 0xFF000000u;
      else for (int x = o.x0; x < o.x1; x++) *d32++ = c32[W - 1 - x] | 0xFF000000u;
    }
    return;
  }
  int xa[W], xb[W], xw[W];
  for (int i = 0; i < n; i++) { Ax a = axis(uvAt(o, o.x0 + i, true), W); xa[i] = a.b0 * 4; xb[i] = a.b1 * 4; xw[i] = (int)(a.f * 256 + 0.5f); }
  for (int y = y0; y < y1; y++) {
    Ax v = axis(uvAt(o, y, false), H); int wy = (int)(v.f * 256 + 0.5f);
    const uint8_t *r0 = s.color + (size_t)v.b0 * W * 4, *r1 = s.color + (size_t)v.b1 * W * 4; uint8_t *d = s.canvas + ((size_t)y * W + o.x0) * 4;
    for (int i = 0; i < n; i++, d += 4)
      for (int c = 0; c < 3; c++) {
        int top = r0[xa[i] + c] * (256 - xw[i]) + r0[xb[i] + c] * xw[i], bottom = r1[xa[i] + c] * (256 - xw[i]) + r1[xb[i] + c] * xw[i];
        d[c] = (uint8_t)((top * (256 - wy) + bottom * wy + 32768) >> 16);
      }
  }
}

// 深度、红外、人体分割三种画面
void depthQuad(const Res &s, const Op &o, int y0, int y1) {
  int n = o.x1 - o.x0;
  if (n <= 0) return;
  Ax xs[W], xe[W]; const float ex = 1.5f / DW, ey = 1.5f / DH;
  for (int i = 0; i < n; i++) { float u = uvAt(o, o.x0 + i, true); xs[i] = axis(u, DW); xe[i] = axis(u + ex, DW); }
  const float *pal = s.palette;
  for (int y = y0; y < y1; y++) {
    float v = uvAt(o, y, false); Ax ya = axis(v, DH, DW), yb = axis(v + ey, DH, DW);
    uint8_t *d = s.canvas + ((size_t)y * W + o.x0) * 4;
    int row = std::min(std::max((int)(v * DH), 0), DH - 1) * DW;
    for (int i = 0; i < n; i++, d += 4) {
      float c[3];
      if (o.kind == IrQuad) {
        const Ax &x = xs[i]; const uint16_t *t = s.ir;
        float a = t[ya.b0 + x.b0] + (t[ya.b0 + x.b1] - (float)t[ya.b0 + x.b0]) * x.f, b = t[ya.b1 + x.b0] + (t[ya.b1 + x.b1] - (float)t[ya.b1 + x.b0]) * x.f;
        float g = (a + (b - a) * ya.f) / std::max(o.p[0], 1.f);
        d[0] = d[1] = d[2] = s.curve[(int)(sat(g) * 65535 + 0.5f)]; d[3] = 255; continue;
      }
      float z = depthAt(s.depth, xs[i], ya);
      if (o.kind == DepthQuad) {
        if (z < 1) { c[0] = 0.03f; c[1] = 0.03f; c[2] = 0.035f; }
        else { float k = sat((z - o.p[0]) / (o.p[1] - o.p[0])), l = relief(s.depth, xs[i], ya, xe[i], yb, z); spectrum(0.95f - 0.88f * k, c); c[0] *= l; c[1] *= l; c[2] *= l; }
      } else {
        float u = uvAt(o, o.x0 + i, true); int k = s.index[row + std::min(std::max((int)(u * DW), 0), DW - 1)];
        float l = z > 0 ? relief(s.depth, xs[i], ya, xe[i], yb, z) : 0.8f;
        if (k < 6) { c[0] = pal[k * 3] * l; c[1] = pal[k * 3 + 1] * l; c[2] = pal[k * 3 + 2] * l; }
        else if (z > 0) { c[0] = 0.13f * l; c[1] = 0.135f * l; c[2] = 0.15f * l; }
        else { c[0] = 0.03f; c[1] = 0.03f; c[2] = 0.035f; }
      }
      d[0] = q8(c[2]); d[1] = q8(c[1]); d[2] = q8(c[0]); d[3] = 255;
    }
  }
}

// 火柴人：线段和圆都是抗锯齿胶囊
void sticks(const Res &s, const Op &o, const Stick *all, int y0, int y1) {
  for (int k = o.first; k < o.first + o.count; k++) {
    const Stick &t = all[k]; float e = t.r + 1.5f;
    int xa = std::max(o.x0, (int)floorf(std::min(t.ax, t.bx) - e)), xb = std::min(o.x1, (int)ceilf(std::max(t.ax, t.bx) + e) + 1);
    int ya = std::max(y0, (int)floorf(std::min(t.ay, t.by) - e)), yb = std::min(y1, (int)ceilf(std::max(t.ay, t.by) + e) + 1);
    float vx = t.bx - t.ax, vy = t.by - t.ay, vv = std::max(vx * vx + vy * vy, 1e-3f);
    for (int y = ya; y < yb; y++) {
      // 这一行里线段够得着的范围：线段上离这一行不到 e 的那部分，左右再放宽 e。长的斜线（地面网格）不必扫整个外框
      int x0 = xa, x1 = xb;
      if (fabsf(vy) > 1e-3f) {
        float t0 = sat((y + 0.5f - e - t.ay) / vy), t1 = sat((y + 0.5f + e - t.ay) / vy), u0 = t.ax + vx * t0, u1 = t.ax + vx * t1;
        x0 = std::max(xa, (int)floorf(std::min(u0, u1) - e)); x1 = std::min(xb, (int)ceilf(std::max(u0, u1) + e) + 1);
      }
      uint8_t *d = s.canvas + ((size_t)y * W + x0) * 4;
      for (int x = x0; x < x1; x++, d += 4) {
        float px = x + 0.5f - t.ax, py = y + 0.5f - t.ay, h = sat((px * vx + py * vy) / vv), qx = px - vx * h, qy = py - vy * h, dist = sqrtf(qx * qx + qy * qy) - t.r;
        if (t.ring > 0) dist = fabsf(dist + t.ring * 0.5f) - t.ring * 0.5f;
        if (dist >= 0.75f) continue;
        float u = sat((dist - 0.75f) / -1.5f), a = t.c[3] * u * u * (3 - 2 * u);
        blend(d, t.c[2], t.c[1], t.c[0], a);
      }
    }
  }
}

// 小画面的标题：直通 alpha 的小图，左上角在 (x0, y0)
void label(const Res &s, const Op &o, int y0, int y1) {
  int lx = (int)o.r[0], ly = (int)o.r[1];
  for (int y = std::max(y0, std::max(o.y0, ly)); y < std::min(std::min(y1, o.y1), ly + o.sh); y++)
    for (int x = std::max(o.x0, lx); x < std::min(o.x1, lx + o.sw); x++) {
      const uint8_t *p = o.src + ((size_t)(y - ly) * o.sw + (x - lx)) * 4; if (!p[3]) continue;
      blend(s.canvas + ((size_t)y * W + x) * 4, p[0] / 255.f, p[1] / 255.f, p[2] / 255.f, p[3] / 255.f);
    }
}

// 点云：先清这一段的远近缓冲，再按顺序画落在这一段的点（近的盖住远的，一样远时先画的留下，同 GPU）
void cloud(const Res &s, const Op &o, int band, int y0, int y1) {
  int ya = std::max(y0, o.y0), yb = std::min(y1, o.y1);
  if (ya >= yb || o.x0 >= o.x1) return;
  for (int y = ya; y < yb; y++) std::fill(s.zbuf + (size_t)y * W + o.x0, s.zbuf + (size_t)y * W + o.x1, 1.f);
  int end = band + 1 < s.bands ? s.bins[band + 1] : s.bins[s.bands * s.bands];
  for (int n = s.bins[band]; n < end; n++) {
    const Point &p = s.points[s.list[n]]; int r0, r1;
    rows(p, r0, r1); r0 = std::max(r0, ya); r1 = std::min(r1, yb);
    int c0 = std::max(o.x0, (int)ceilf(p.x - p.half - 0.5f)), c1 = std::min(o.x1, (int)ceilf(p.x + p.half - 0.5f));
    for (int y = r0; y < r1; y++) {
      float *z = s.zbuf + (size_t)y * W; uint32_t *d = (uint32_t *)s.canvas + (size_t)y * W;
      for (int x = c0; x < c1; x++) { bool near = p.z < z[x]; z[x] = near ? p.z : z[x]; d[x] = near ? p.bgra : d[x]; }   // 不用分支，快一倍
    }
  }
}

// 双线性取彩色画面，坐标是像素
void sampleColor(const uint8_t *img, float u, float v, float *c) {
  float px = u - 0.5f, py = v - 0.5f, fx0 = floorf(px), fy0 = floorf(py), fx = px - fx0, fy = py - fy0;
  int x0 = std::min(std::max((int)fx0, 0), W - 1), x1 = std::min(std::max((int)fx0 + 1, 0), W - 1), y0 = std::min(std::max((int)fy0, 0), H - 1), y1 = std::min(std::max((int)fy0 + 1, 0), H - 1);
  const uint8_t *a = img + ((size_t)y0 * W + x0) * 4, *b = img + ((size_t)y0 * W + x1) * 4, *e = img + ((size_t)y1 * W + x0) * 4, *f = img + ((size_t)y1 * W + x1) * 4;
  for (int k = 0; k < 3; k++) { float top = a[2 - k] + (b[2 - k] - a[2 - k]) * fx, bottom = e[2 - k] + (f[2 - k] - e[2 - k]) * fx; c[k] = (top + (bottom - top) * fy) / 255; }
}
}  // namespace

/// 画第 band 段。各段之间互不影响
KC_API void pc_draw(const Res *s, const Op *ops, int nops, const Stick *all, int band) {
  int y0 = bandTop(*s, band), y1 = bandTop(*s, band + 1);
  for (int i = 0; i < nops; i++) {
    const Op &o = ops[i]; int ya = std::max(y0, o.y0), yb = std::min(y1, o.y1);
    switch (o.kind) {
      case Fill:
        if (o.x0 < o.x1) {
          uint32_t c = (uint32_t)o.p[2] | (uint32_t)o.p[1] << 8 | (uint32_t)o.p[0] << 16 | 0xFF000000u;
          for (int y = ya; y < yb; y++) std::fill((uint32_t *)s->canvas + (size_t)y * W + o.x0, (uint32_t *)s->canvas + (size_t)y * W + o.x1, c);
        }
        break;
      case ColorQuad: if (ya < yb) colorQuad(*s, o, ya, yb); break;
      case DepthQuad: case IrQuad: case IndexQuad: if (ya < yb) depthQuad(*s, o, ya, yb); break;
      case Sticks: if (ya < yb) sticks(*s, o, all, ya, yb); break;
      case Label: label(*s, o, y0, y1); break;
      case CloudPoints: cloud(*s, o, band, y0, y1); break;
    }
  }
}

// 三维视图分三步：pc_project 各块同时把深度像素变成画布上的点并数每段有几个，pc_bins 排好位置，pc_fill 各块同时把点的编号放进各段

/// 第 chunk 块深度像素变成画布上的点
KC_API void pc_project(const Res *s, const Cloud *u, const float *rays, const float *mapx, const float *mapy, int chunk) {
  float pal[18]; for (int k = 0; k < 18; k++) pal[k] = s->palette[k];
  int i0 = chunk * s->count / s->bands, i1 = (chunk + 1) * s->count / s->bands, *bins = s->bins + chunk * s->bands;
  for (int b = 0; b < s->bands; b++) bins[b] = 0;
  for (int i = i0; i < i1; i++) {
    Point &o = s->points[i]; o.half = -1; float mm = s->depth[i];
    if (mm < 1) continue;
    float z = mm * 0.001f, p[3] = {rays[i * 2] * z - u->eye[0], -rays[i * 2 + 1] * z - u->eye[1], z - u->eye[2]};
    float cx = u->right[0] * p[0] + u->right[1] * p[1] + u->right[2] * p[2], cy = u->up[0] * p[0] + u->up[1] * p[1] + u->up[2] * p[2], cz = u->fwd[0] * p[0] + u->fwd[1] * p[1] + u->fwd[2] * p[2];
    if (cz < 0.15f) continue;
    if (u->flip > 0.5f) cx = -cx;
    o.x = u->mx + cx * u->focal / cz; o.y = u->my - cy * u->focal / cz; o.z = sat(cz / 12); o.half = std::max(1.f, u->size * z / cz) * 0.5f;
    float c[3] = {0.35f, 0.35f, 0.35f};
    if (u->colored && s->color) {
      float qx = (mapx[i] + u->shift / mm) * u->cfx + u->ccx, qy = mapy[i];
      if (qx > 0 && qy > 0 && qx < W && qy < H) sampleColor(s->color, qx, qy, c); else c[0] = c[1] = c[2] = 0.12f;
    }
    int k = s->index[i];
    for (int j = 0; j < 3; j++) c[j] = k < 6 ? (c[j] + (pal[k * 3 + j] - c[j]) * 0.18f) * 1.12f : c[j] * 0.42f;
    o.bgra = q8(c[2]) | (uint32_t)q8(c[1]) << 8 | (uint32_t)q8(c[0]) << 16 | 0xFF000000u;
    int r0, r1;
    if (rows(o, r0, r1)) for (int b = bandOf(*s, r0), e = bandOf(*s, r1 - 1); b <= e; b++) bins[b]++;
  }
}

/// 个数换成位置：先按段，段里再按块，所以每段里的点仍按原来的次序。返回总数
KC_API int pc_bins(const Res *s) {
  int run = 0, n = s->bands;
  for (int b = 0; b < n; b++) for (int c = 0; c < n; c++) { int k = s->bins[c * n + b]; s->bins[c * n + b] = run; run += k; }
  return s->bins[n * n] = run;
}

/// 第 chunk 块的点放进各段
KC_API void pc_fill(const Res *s, int chunk) {
  int n = s->bands, at[256], i0 = chunk * s->count / n, i1 = (chunk + 1) * s->count / n;
  for (int b = 0; b < n; b++) at[b] = s->bins[chunk * n + b];
  for (int i = i0; i < i1; i++) {
    int r0, r1;
    if (rows(s->points[i], r0, r1)) for (int b = bandOf(*s, r0), e = bandOf(*s, r1 - 1); b <= e; b++) s->list[at[b]++] = i;
  }
}
