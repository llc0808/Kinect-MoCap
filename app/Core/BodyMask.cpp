#include "BodyMask.h"

#include <algorithm>
#include <cmath>
#include <cstdlib>
#include <vector>

namespace {
constexpr int W = 512, H = 424, N = W * H;
constexpr uint8_t kNone = 255;
constexpr int kHold = 45;          // 只靠记忆最多撑这么多帧
struct P3 { float x, y, z; };
struct Plane { float n[3] = {0, 0, 0}, w = 0; float at(P3 p) const { return n[0] * p.x + n[1] * p.y + n[2] * p.z + w; } };
// 两个平面在人站的地方（2.5 米远）差多少米
float apart(const Plane &a, const Plane &b) {
  float m = 0; for (float x : {-.8f, .8f}) for (float z : {1.5f, 3.5f}) { P3 p{x, -(a.n[0] * x + a.n[2] * z + a.w) / a.n[1], z}; m = std::max(m, std::fabs(b.at(p))); } return m;
}
}

struct SMMask {
  std::vector<float> far;          // 没有人时这个像素的深度（毫米）
  std::vector<int16_t> sure;       // 见过多少次，越大越可信
  std::vector<uint8_t> blank;      // 没有人时连续多少次测不到深度：很远或很黑的地方，有了深度就是有东西进来
  std::vector<uint8_t> mem, age; std::vector<uint16_t> memz;      // 上一刻是谁的、已经只靠记忆撑了几帧、当时多远
  const SMPerson *who[8] = {};
  std::vector<int> label, stack; std::vector<uint8_t> seen;
  Plane ground, rival; int votes = 0; bool grounded = false; uint32_t seed = 1;
  struct Piece { int n = 0, rim = 0, touch[8] = {}; double z = 0; bool keep = false; };
  std::vector<Piece> pieces;

  SMMask() : far(N), sure(N), blank(N), mem(N), age(N), memz(N), label(N), seen(N) { reset(); }
  void reset() { std::fill(far.begin(), far.end(), 0.f); std::fill(sure.begin(), sure.end(), (int16_t)0); std::fill(blank.begin(), blank.end(), (uint8_t)0); std::fill(mem.begin(), mem.end(), kNone); grounded = false; votes = 0; seed = 1; }

  static float slack(float mm) { return std::max(30.f, mm * .012f); }                       // 深度噪声随距离变大
  bool known(int k) const { return sure[k] >= 8; }
  bool isBackground(int k, float d) const { return known(k) && std::fabs(d - far[k]) < slack(d); }
  bool inFront(int k, float d) const { return known(k) ? d < far[k] - 2 * slack(d) : blank[k] >= 30; }
  // 离某人的身体范围还有多少米；没有资料时当作 0（不表态）
  float near(int seat, int k) const { const SMPerson *p = who[seat]; return p && p->near ? p->near[(k / W / 4) * 128 + k % W / 4] : 0; }
  // 上一刻是谁的，而且深度没怎么变；255 = 不记得
  uint8_t recall(int k, float d, float loose) const { return mem[k] < 8 && who[mem[k]] && age[k] < kHold && std::fabs(d - memz[k]) < loose * slack(d) ? mem[k] : kNone; }

  bool close(int k, float v) const { for (int s = 0; s < 8; s++) if (who[s] && who[s]->near && near(s, k) < 0 && (who[s]->expect < 300 || std::fabs(v - who[s]->expect) < 450)) return true; return false; }

  // 没有人的像素：更远的深度很快接受（东西被拿走了），更近的要连续看到很久才接受（可能是漏掉的手脚）
  void learn(const uint16_t *d, const uint8_t *before, const uint8_t *after) {
    for (int k = 0; k < N; k++) {
      if (!d[k]) { if (after[k] == kNone && blank[k] < 60) blank[k]++; continue; }
      const float v = d[k];
      if (after[k] == kNone && blank[k]) blank[k]--;
      if (after[k] != kNone) { if (known(k) && v > far[k] + slack(v)) sure[k] = 0; continue; }   // 人在“背景”后面：那个背景已经不在了
      if (before[k] != kNone && !known(k)) continue;                                             // 遮罩说是人，刚被去掉的，先不急着当背景
      if (!known(k) && close(k, v)) continue;                                                       // 紧挨着谁的骨头：多半是遮罩漏掉的身体
      if (!sure[k]) { far[k] = v; sure[k] = 1; }
      else if (std::fabs(v - far[k]) < slack(v)) { far[k] += (v - far[k]) * .1f; if (sure[k] < 40) sure[k]++; }
      else { if (v > far[k] && sure[k] > 6) sure[k] = 6; if (--sure[k] <= 0) { far[k] = v; sure[k] = 1; } }
    }
  }

  // 地面 = 画面下半部分里最大的、下面几乎没有别的东西的水平面。床和桌子也是平的，但它们下面还看得见地板。
  bool findFloor(const uint16_t *d, const float *ray, const uint8_t *ix, Plane &best) {
    std::vector<P3> p;
    for (int y = 190; y < H - 4; y += 6) for (int x = 6; x < W - 6; x += 7) {
      const int k = y * W + x; if (ix[k] != kNone || d[k] < 500 || d[k] > 5500) continue;
      const float z = d[k] * .001f; p.push_back({ray[k * 2] * z, -ray[k * 2 + 1] * z, z});
    }
    if (p.size() < 200) return false;
    auto pick = [&]() { seed = seed * 1664525u + 1013904223u; return p[(seed >> 8) % p.size()]; };
    float top = 0;
    for (int i = 0; i < 160; i++) {
      const P3 a = pick(), b = pick(), c = pick(); const float u[3] = {b.x - a.x, b.y - a.y, b.z - a.z}, v[3] = {c.x - a.x, c.y - a.y, c.z - a.z};
      Plane q; q.n[0] = u[1] * v[2] - u[2] * v[1]; q.n[1] = u[2] * v[0] - u[0] * v[2]; q.n[2] = u[0] * v[1] - u[1] * v[0];
      float l = std::sqrt(q.n[0] * q.n[0] + q.n[1] * q.n[1] + q.n[2] * q.n[2]); if (l < 1e-2f) continue; if (q.n[1] < 0) l = -l; for (float &e : q.n) e /= l;
      if (q.n[1] < .82f) continue;
      q.w = -(q.n[0] * a.x + q.n[1] * a.y + q.n[2] * a.z); if (q.w < .15f || q.w > 3) continue;       // 相机离地高度的合理范围
      float s = 0; for (const P3 &e : p) { const float h = q.at(e); s += h < -.07f ? -1.5f : std::fabs(h) < .025f ? 1 : 0; }
      if (s > top) { top = s; best = q; }
    }
    if (top < std::max(80.f, p.size() * .06f)) return false;
    // 用贴合的点做最小二乘，比三点定面准得多：y = a x + b z + c
    for (int round = 0; round < 4; round++) {
      double m[3][4] = {}; int n = 0; const float keep = round < 2 ? .03f : .018f;
      for (const P3 &e : p) if (std::fabs(best.at(e)) < keep) { const double r[3] = {e.x, e.z, 1}; for (int i = 0; i < 3; i++) { for (int j = 0; j < 3; j++) m[i][j] += r[i] * r[j]; m[i][3] += r[i] * e.y; } n++; }
      if (n < 60) return false;
      for (int i = 0; i < 3; i++) { if (std::fabs(m[i][i]) < 1e-9) return false; for (int j = 0; j < 3; j++) if (j != i) { const double f = m[j][i] / m[i][i]; for (int k = i; k < 4; k++) m[j][k] -= f * m[i][k]; } }
      const double a = m[0][3] / m[0][0], b = m[1][3] / m[1][1], c = m[2][3] / m[2][2], l = std::sqrt(a * a + b * b + 1); best.n[0] = float(-a / l); best.n[1] = float(1 / l); best.n[2] = float(-b / l); best.w = float(-c / l);
    }
    return best.n[1] > .82f;
  }
  // 地面不会跳：和现在的差不多就慢慢靠过去，差得多要连续三次都这么说才换
  void updateFloor(const uint16_t *d, const float *ray, const uint8_t *ix) {
    Plane q; if (!findFloor(d, ray, ix, q)) return;
    if (!grounded) { ground = q; grounded = true; votes = 0; return; }
    if (apart(ground, q) < .05f) { votes = 0; for (int i = 0; i < 3; i++) ground.n[i] += (q.n[i] - ground.n[i]) * .15f; ground.w += (q.w - ground.w) * .15f; const float l = std::sqrt(ground.n[0] * ground.n[0] + ground.n[1] * ground.n[1] + ground.n[2] * ground.n[2]); for (float &e : ground.n) e /= l; ground.w /= l; return; }
    votes = votes && apart(rival, q) < .05f ? votes + 1 : 1; rival = q; if (votes >= 3) { ground = q; votes = 0; }
  }

  void person(const uint16_t *d, const float *ray, const float *floor, uint8_t *ix, int seat, float expect) {
    const bool level = std::fabs(floor[1]) > .5f; int all = 0, same = 0; std::vector<uint16_t> zs;
    auto height = [&](int k) { const float z = d[k] * .001f; return floor[0] * ray[k * 2] * z - floor[1] * ray[k * 2 + 1] * z + floor[2] * z + floor[3]; };
    if (level) for (int k = 0; k < N; k++) if (ix[k] == seat && d[k] && height(k) < .025f) ix[k] = kNone;
    for (int k = 0; k < N; k++) if (ix[k] == seat && d[k] && near(seat, k) <= 0) { all++; same += isBackground(k, d[k]); }
    if (all < 60) return;
    if (same > all * .45) { for (int k = 0; k < N; k++) if (ix[k] == seat && near(seat, k) <= 0) sure[k] = 0; }        // 站着不动太久，人被当成了背景：忘掉重学。只看骨头周围，遮罩圈进来的墙不算
    for (int k = 0; k < N; k++) if (ix[k] == seat && (!d[k] || isBackground(k, d[k]))) ix[k] = kNone;
    for (int k = 0; k < N; k++) if (ix[k] == seat && d[k]) zs.push_back(d[k]);
    if (zs.size() < 60) return;
    // 他在多远：上一刻的骨架最可靠。两个人重叠时遮罩里常混着前面那个人，按多数像素算会认错
    int close = 0; for (uint16_t z : zs) close += std::fabs(z - expect) < 350;
    std::nth_element(zs.begin(), zs.begin() + zs.size() / 2, zs.end()); const double middle = expect > 300 && close > 60 ? expect : zs[zs.size() / 2];

    // 按深度连续性分块
    std::fill(label.begin(), label.end(), 0); pieces.assign(1, Piece());
    for (int s = 0; s < N; s++) {
      if (ix[s] != seat || label[s] || !d[s]) continue;
      Piece c; const int id = (int)pieces.size(); stack.assign(1, s); label[s] = id;
      while (!stack.empty()) {
        const int k = stack.back(); stack.pop_back(); c.n++; c.z += d[k]; int q[4]; near4(k, q);
        for (int e : q) if (e >= 0 && ix[e] == seat && !label[e] && d[e] && std::abs((int)d[e] - (int)d[k]) < d[k] * .015f) { label[e] = id; stack.push_back(e); }
      }
      c.z /= c.n; pieces.push_back(c);
    }
    int main = 0; for (int i = 1; i < (int)pieces.size(); i++) if (std::fabs(pieces[i].z - middle) < 400 && (!main || pieces[i].n > pieces[main].n)) main = i;
    // 和旁边另一个人的身体连成一片的块，是那个人的
    for (int k = 0; k < N; k++) {
      if (!label[k] || label[k] == main) continue;
      Piece &c = pieces[label[k]]; int q[4]; near4(k, q);
      for (int e : q) { if (e < 0 || label[e] == label[k]) continue; c.rim++; if (ix[e] < 8 && ix[e] != seat && d[e] && std::abs((int)d[e] - (int)d[k]) < d[k] * .015f) c.touch[ix[e]]++; }
    }
    auto owner = [&](const Piece &c) { const int b = int(std::max_element(c.touch, c.touch + 8) - c.touch); return c.touch[b] > 8 && c.touch[b] > c.rim * .2f ? b : -1; };
    // 伸到身前的手臂常常单独成块，要留；身后隔着断层的不留；画面上和身体不挨着的碎块也不留。被前面的人隔开的算挨着
    auto fits = [&](const Piece &c) { return c.n > 25 && c.z < middle + 250 && c.z > middle - 1000 && owner(c) < 0; };
    if (main) {
      pieces[main].keep = true; std::fill(seen.begin(), seen.end(), (uint8_t)0); std::vector<int> ring, later;
      for (int k = 0; k < N; k++) if (label[k] == main) { seen[k] = 1; ring.push_back(k); }
      for (int gap = 0; gap <= 8 && !ring.empty(); gap++, ring.swap(later)) {
        later.clear();
        while (!ring.empty()) {
          const int k = ring.back(); ring.pop_back(); int q[4]; near4(k, q);
          for (int e : q) {
            if (e < 0 || seen[e]) continue; seen[e] = 1;
            const bool part = label[e] && (pieces[label[e]].keep || fits(pieces[label[e]])); if (part) pieces[label[e]].keep = true;
            (part || (ix[e] != kNone && ix[e] != seat) ? ring : later).push_back(e);
          }
        }
      }
    } else for (Piece &c : pieces) c.keep = fits(c);
    for (int k = 0; k < N; k++) if (ix[k] == seat) { const Piece *c = d[k] ? &pieces[label[k]] : nullptr; if (!c || !c->keep) ix[k] = c && owner(*c) >= 0 ? (uint8_t)owner(*c) : kNone; }

  }

  static void near4(int k, int (&q)[4]) { const int x = k % W, y = k / W; q[0] = x ? k - 1 : -1; q[1] = x < W - 1 ? k + 1 : -1; q[2] = y ? k - W : -1; q[3] = y < H - 1 ? k + W : -1; }

  // 遮罩漏掉的部分：所有人一起从身体往外长。只长到确实比背景近、或者上一刻就是他的地方，不长到地板上
  void grow(const uint16_t *d, const float *ray, const float *floor, uint8_t *ix) {
    const bool level = std::fabs(floor[1]) > .5f;
    auto height = [&](int k) { const float z = d[k] * .001f; return floor[0] * ray[k * 2] * z - floor[1] * ray[k * 2 + 1] * z + floor[2] * z + floor[3]; };
    std::vector<int> edge, next;
    for (int k = 0; k < N; k++) if (ix[k] < 8 && who[ix[k]]) { int q[4]; near4(k, q); for (int e : q) if (e >= 0 && ix[e] == kNone) { edge.push_back(k); break; } }
    for (int step = 0; step < 400 && !edge.empty(); step++, edge.swap(next)) {
      next.clear();
      for (int k : edge) {
        const int s = ix[k]; int q[4]; near4(k, q);
        for (int e : q) {
          if (e < 0 || ix[e] != kNone || !d[e] || std::abs((int)d[e] - (int)d[k]) > d[k] * .008f || (level && height(e) < .04f)) continue;
          const uint8_t r = recall(e, d[e], 2.5f); const float away = near(s, e);
          if ((r != kNone && r != s) || (who[s]->whole && away > .15f)) continue;
          const bool front = inFront(e, d[e]); if (!front && (r != s || known(e))) continue;
          if (step >= 30 && r != s && !(who[s]->near && away < 0)) continue;              // 离骨头远的地方不要一直长下去
          ix[e] = (uint8_t)s; next.push_back(e);
        }
      }
    }
  }

  // 和身体隔着深度断层的小块：踢到身前的脚、伸出去的手。比背景近（或上一刻就是他的），又在他骨头的范围里，就是他的
  void fronts(const uint16_t *d, const float *ray, const float *floor, uint8_t *ix) {
    const bool level = std::fabs(floor[1]) > .5f;
    auto height = [&](int k) { const float z = d[k] * .001f; return floor[0] * ray[k * 2] * z - floor[1] * ray[k * 2 + 1] * z + floor[2] * z + floor[3]; };
    auto open = [&](int k) { return ix[k] == kNone && d[k] && !label[k] && (inFront(k, d[k]) || (!known(k) && recall(k, d[k], 2.5f) != kNone)) && !(level && height(k) < .04f); };
    std::fill(label.begin(), label.end(), 0); std::vector<int> mine; int id = 0;
    for (int s = 0; s < N; s++) {
      if (!open(s)) continue;
      mine.clear(); stack.assign(1, s); label[s] = ++id; double z = 0, away[8] = {}; int votes[8] = {};
      while (!stack.empty()) {
        const int k = stack.back(); stack.pop_back(); mine.push_back(k); z += d[k]; const uint8_t r = recall(k, d[k], 2.5f); if (r != kNone) votes[r]++;
        for (int p = 0; p < 8; p++) if (who[p] && who[p]->near) away[p] += std::min(std::max(near(p, k), -.08f), 1.f);
        int q[4]; near4(k, q); for (int e : q) if (e >= 0 && open(e) && std::abs((int)d[e] - (int)d[k]) < d[k] * .015f) { label[e] = id; stack.push_back(e); }
      }
      const int n = (int)mine.size(); if (n < 20) continue; z /= n;
      int touch[8] = {};                                                                        // 画面上离谁的身体不到 8 个像素
      for (int k : mine) { const int x = k % W, y = k / W; for (int e : {x >= 8 ? k - 8 : -1, x < W - 8 ? k + 8 : -1, y >= 8 ? k - 8 * W : -1, y < H - 8 ? k + 8 * W : -1}) if (e >= 0 && ix[e] < 8 && who[ix[e]]) touch[ix[e]]++; }
      int best = -1; double top = 1;
      for (int p = 0; p < 8; p++) {
        if (!who[p]) continue; const float c = who[p]->expect; if (c > 300 && (z > c + 350 || z < c - 1200)) continue;
        const double v = votes[p] > n * .5 && (!who[p]->near || away[p] / n < .30) ? -1 : who[p]->near ? away[p] / n : 9;   // 只凭记忆不够：放下的凳子，人走开了就不再是他的
        if (v < (touch[p] > 8 ? .30 : .03) && v < top) { top = v; best = p; }                 // 挨着身体的可以远一点：那条手臂也许没被认出来
      }
      if (best >= 0) for (int k : mine) ix[k] = (uint8_t)best;
    }
  }

  void clean(const uint16_t *d, const float *ray, const float *floor, uint8_t *ix, const SMPerson *people, int n) {
    for (auto &w : who) w = nullptr;
    for (int i = 0; i < n; i++) if (people[i].seat >= 0 && people[i].seat < 8) who[people[i].seat] = &people[i];
    // 离骨头很远、背景又还没露出来过的：多半是从一开始就挨着人的家具
    for (int k = 0; k < N; k++) { const int s = ix[k]; if (s < 8 && who[s] && who[s]->whole && !known(k) && near(s, k) > 0) { ix[k] = kNone; if (mem[k] == s) mem[k] = kNone; } }
    for (int k = 0; k < N; k++) if (ix[k] < 8 && d[k]) { const uint8_t r = recall(k, d[k], 1.5f); if (r != kNone && r != ix[k] && who[r]->vague && near(r, k) < near(ix[k], k) + .2f) ix[k] = r; }
    std::vector<uint8_t> said(ix, ix + N);                                                        // 遮罩这一帧是怎么说的
    for (int k = 0; k < N; k++) if (ix[k] == kNone && d[k]) { const uint8_t r = recall(k, d[k], 1.5f); if (r != kNone && !isBackground(k, d[k]) && near(r, k) <= 0) ix[k] = r; }
    std::vector<uint8_t> before(ix, ix + N);
    for (int i = 0; i < n; i++) if (people[i].seat >= 0 && people[i].seat < 8) person(d, ray, floor, ix, people[i].seat, people[i].expect);
    grow(d, ray, floor, ix); fronts(d, ray, floor, ix);
    learn(d, before.data(), ix);
    for (int k = 0; k < N; k++) {
      if (ix[k] < 8) { age[k] = said[k] == ix[k] || mem[k] != ix[k] || inFront(k, d[k]) ? 0 : std::min(age[k] + 1, 250); mem[k] = ix[k]; memz[k] = d[k]; }
      else if (mem[k] != kNone && ((d[k] && std::fabs((float)d[k] - memz[k]) > 2.5f * slack(d[k])) || ++age[k] > kHold)) mem[k] = kNone;
    }
    for (auto &w : who) w = nullptr;
  }
};

extern "C" {
SMMask *sm_create(void) { return new SMMask(); }
void sm_destroy(SMMask *m) { delete m; }
void sm_reset(SMMask *m) { m->reset(); }
void sm_forget(SMMask *m) { std::fill(m->mem.begin(), m->mem.end(), kNone); }
int sm_floor(SMMask *m, const uint16_t *depth, const float *ray, const uint8_t *index, float floor[4]) {
  m->updateFloor(depth, ray, index); for (int i = 0; i < 4; i++) floor[i] = !m->grounded ? 0 : i < 3 ? m->ground.n[i] : m->ground.w; return m->grounded;
}
void sm_clean(SMMask *m, const uint16_t *depth, const float *ray, const float floor[4], uint8_t *index, const SMPerson *people, int n) { m->clean(depth, ray, floor, index, people, n); }
void sm_near(const uint16_t *depth, const float *mapX, const float *mapY, float fx, float cx, float shift, const SMBone *bones, int n, float *out) {
  for (int gy = 0; gy < H / 4; gy++) for (int gx = 0; gx < W / 4; gx++) {
    float &o = out[gy * 128 + gx]; o = 9; int k = -1;
    for (int at : {W + 1, 2 * W + 2, W + 2, 2 * W + 1}) { const int e = gy * 4 * W + gx * 4 + at; if (depth[e]) { k = e; break; } }
    if (k < 0) continue;
    const float x = (mapX[k] + shift / depth[k]) * fx + cx, y = mapY[k], metre = depth[k] * .001f / fx;
    for (int i = 0; i < n; i++) {
      const SMBone &b = bones[i]; const float ux = b.bx - b.ax, uy = b.by - b.ay, vx = x - b.ax, vy = y - b.ay, l = std::max(ux * ux + uy * uy, 1e-3f), t = std::min(1.f, std::max(0.f, (ux * vx + uy * vy) / l));
      o = std::min(o, std::hypot(vx - ux * t, vy - uy * t) * metre - b.reach);
    }
  }
}
}
