// 界面层的绘图：抗锯齿的圆角矩形、圆环、线、圆弧、凸多边形，以及按颜色叠上文字小图。
// 画布是预乘 alpha 的 BGRA；clip = 只画这个范围 {左, 上, 右, 下}（像素，不含右和下）。颜色是直通 alpha 的 0xAARRGGBB。
// 边缘用“到形状边界的距离”算覆盖率，所以任何缩放下都平滑，落在整数像素上的边又是锐利的。
#include "Export.h"
#include <math.h>
#include <algorithm>

namespace {
struct Ink { float b, g, r, a; };                                   // 预乘，0–255
Ink ink(uint32_t c) { float a = (c >> 24) / 255.f; return {(c & 255) * a, ((c >> 8) & 255) * a, ((c >> 16) & 255) * a, a * 255}; }
inline void put(uint8_t *p, const Ink &c, float k) {
  if (k <= 0.002f) return;
  if (k > 1) k = 1;
  float keep = 1 - c.a * k / 255;
  p[0] = (uint8_t)(c.b * k + p[0] * keep + 0.5f); p[1] = (uint8_t)(c.g * k + p[1] * keep + 0.5f);
  p[2] = (uint8_t)(c.r * k + p[2] * keep + 0.5f); p[3] = (uint8_t)(c.a * k + p[3] * keep + 0.5f);
}
inline float cover(float d) { return std::min(1.f, std::max(0.f, 0.5f - d)); }        // d：到边界的距离，里面为负
struct Area { int x0, y0, x1, y1; bool empty() const { return x0 >= x1 || y0 >= y1; } };
Area area(int w, int h, const int *clip, float l, float t, float r, float b) {
  return {std::max({0, clip[0], (int)floorf(l)}), std::max({0, clip[1], (int)floorf(t)}), std::min({w, clip[2], (int)ceilf(r)}), std::min({h, clip[3], (int)ceilf(b)})};
}
// 以原点为中心、半宽 hx 半高 hy、圆角 r 的圆角矩形
inline float box(float x, float y, float hx, float hy, float r) {
  float qx = fabsf(x) - hx + r, qy = fabsf(y) - hy + r, ox = std::max(qx, 0.f), oy = std::max(qy, 0.f);
  return sqrtf(ox * ox + oy * oy) + std::min(std::max(qx, qy), 0.f) - r;
}
}

/// 圆角矩形，中心 cx cy，绕中心转 angle 弧度（顺时针）。stroke > 0 时只画边框，宽度 stroke，在形状里面
KC_API void pt_rect(uint8_t *px, int w, int h, const int *clip, float cx, float cy, float hx, float hy, float r, float angle, float stroke, uint32_t color) {
  r = std::min(r, std::min(hx, hy));
  float reach = angle != 0 ? sqrtf(hx * hx + hy * hy) : 0, ex = angle != 0 ? reach : hx, ey = angle != 0 ? reach : hy, cs = cosf(angle), sn = sinf(angle);
  Area a = area(w, h, clip, cx - ex - 1, cy - ey - 1, cx + ex + 1, cy + ey + 1);
  if (a.empty()) return;
  Ink c = ink(color);
  for (int y = a.y0; y < a.y1; y++) {
    uint8_t *row = px + ((size_t)y * w) * 4;
    for (int x = a.x0; x < a.x1; x++) {
      float dx = x + 0.5f - cx, dy = y + 0.5f - cy, u = dx * cs + dy * sn, v = dy * cs - dx * sn, d = box(u, v, hx, hy, r), k = cover(d);
      if (stroke > 0) k -= cover(d + stroke);
      put(row + x * 4, c, k);
    }
  }
}

/// 一个矩形（边在整数像素上），中间挖掉一个圆角矩形的洞。用来压暗画面又露出某个按钮
KC_API void pt_dim(uint8_t *px, int w, int h, const int *clip, float l, float t, float rt, float b, float cx, float cy, float hx, float hy, float r, uint32_t color) {
  Area a = area(w, h, clip, l, t, rt, b);
  if (a.empty()) return;
  Ink c = ink(color); bool hole = hx > 0 && hy > 0; r = std::min(r, std::min(hx, hy));
  for (int y = a.y0; y < a.y1; y++) {
    uint8_t *row = px + ((size_t)y * w) * 4; float dy = y + 0.5f - cy; bool near = hole && fabsf(dy) < hy + 1;
    for (int x = a.x0; x < a.x1; x++) {
      float dx = x + 0.5f - cx;
      put(row + x * 4, c, near && fabsf(dx) < hx + 1 ? 1 - cover(box(dx, dy, hx, hy, r)) : 1);
    }
  }
}

/// 两端圆头的线
KC_API void pt_line(uint8_t *px, int w, int h, const int *clip, float x0, float y0, float x1, float y1, float width, uint32_t color) {
  float e = width / 2 + 1, bx = x1 - x0, by = y1 - y0, bb = std::max(1e-6f, bx * bx + by * by);
  Area a = area(w, h, clip, std::min(x0, x1) - e, std::min(y0, y1) - e, std::max(x0, x1) + e, std::max(y0, y1) + e);
  if (a.empty()) return;
  Ink c = ink(color);
  for (int y = a.y0; y < a.y1; y++) {
    uint8_t *row = px + ((size_t)y * w) * 4;
    for (int x = a.x0; x < a.x1; x++) {
      float ax = x + 0.5f - x0, ay = y + 0.5f - y0, t = std::min(1.f, std::max(0.f, (ax * bx + ay * by) / bb)), qx = ax - bx * t, qy = ay - by * t;
      put(row + x * 4, c, cover(sqrtf(qx * qx + qy * qy) - width / 2));
    }
  }
}

/// 圆弧，两端圆头。角度是弧度，0 = 向右，顺时针为正（y 向下），从 a0 画到 a1（a1 > a0）
KC_API void pt_arc(uint8_t *px, int w, int h, const int *clip, float cx, float cy, float radius, float a0, float a1, float width, uint32_t color) {
  float e = radius + width / 2 + 1, sx = cx + radius * cosf(a0), sy = cy + radius * sinf(a0), tx = cx + radius * cosf(a1), ty = cy + radius * sinf(a1);
  float mid = (a0 + a1) / 2, half = (a1 - a0) / 2;
  Area a = area(w, h, clip, cx - e, cy - e, cx + e, cy + e);
  if (a.empty()) return;
  Ink c = ink(color);
  for (int y = a.y0; y < a.y1; y++) {
    uint8_t *row = px + ((size_t)y * w) * 4;
    for (int x = a.x0; x < a.x1; x++) {
      float dx = x + 0.5f - cx, dy = y + 0.5f - cy, turn = remainderf(atan2f(dy, dx) - mid, 6.2831853f), d;
      if (fabsf(turn) <= half) d = fabsf(sqrtf(dx * dx + dy * dy) - radius);
      else { float px0 = x + 0.5f - sx, py0 = y + 0.5f - sy, px1 = x + 0.5f - tx, py1 = y + 0.5f - ty; d = sqrtf(std::min(px0 * px0 + py0 * py0, px1 * px1 + py1 * py1)); }
      put(row + x * 4, c, cover(d - width / 2));
    }
  }
}

/// 凸多边形，xy 交替，n 个顶点，顺时针逆时针都可以
KC_API void pt_poly(uint8_t *px, int w, int h, const int *clip, const float *xy, int n, uint32_t color) {
  if (n < 3) return;
  float l = xy[0], t = xy[1], r = l, b = t, turn = 0;
  for (int i = 0; i < n; i++) {
    l = std::min(l, xy[i * 2]); r = std::max(r, xy[i * 2]); t = std::min(t, xy[i * 2 + 1]); b = std::max(b, xy[i * 2 + 1]);
    int j = (i + 1) % n; turn += xy[i * 2] * xy[j * 2 + 1] - xy[j * 2] * xy[i * 2 + 1];
  }
  Area a = area(w, h, clip, l - 1, t - 1, r + 1, b + 1);
  if (a.empty() || turn == 0) return;
  float sign = turn > 0 ? 1.f : -1.f, nx[64], ny[64], off[64];
  n = std::min(n, 64);
  for (int i = 0; i < n; i++) {                                     // 每条边向外的单位法线
    int j = (i + 1) % n; float ex = xy[j * 2] - xy[i * 2], ey = xy[j * 2 + 1] - xy[i * 2 + 1], len = std::max(1e-6f, sqrtf(ex * ex + ey * ey));
    nx[i] = sign * ey / len; ny[i] = -sign * ex / len; off[i] = nx[i] * xy[i * 2] + ny[i] * xy[i * 2 + 1];
  }
  Ink c = ink(color);
  for (int y = a.y0; y < a.y1; y++) {
    uint8_t *row = px + ((size_t)y * w) * 4;
    for (int x = a.x0; x < a.x1; x++) {
      float d = -1e9f;
      for (int i = 0; i < n; i++) d = std::max(d, nx[i] * (x + 0.5f) + ny[i] * (y + 0.5f) - off[i]);
      put(row + x * 4, c, cover(d));
    }
  }
}

/// 文字小图（直通 alpha，只用 alpha 当覆盖率）按 color 叠到 x y（左上角，整数像素）
KC_API void pt_text(uint8_t *px, int w, int h, const int *clip, const uint8_t *img, int iw, int ih, int x, int y, uint32_t color) {
  Area a = area(w, h, clip, (float)x, (float)y, (float)(x + iw), (float)(y + ih));
  if (a.empty()) return;
  Ink c = ink(color);
  for (int j = a.y0; j < a.y1; j++) {
    uint8_t *row = px + ((size_t)j * w) * 4; const uint8_t *src = img + ((size_t)(j - y) * iw) * 4;
    for (int i = a.x0; i < a.x1; i++) put(row + i * 4, c, src[(i - x) * 4 + 3] / 255.f);
  }
}
