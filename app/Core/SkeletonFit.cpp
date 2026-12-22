#include "SkeletonFit.h"

#include <algorithm>
#include <cmath>
#include <cstring>
#include <initializer_list>
#include <vector>

namespace {

struct V3 {
  double x = 0, y = 0, z = 0;
  double &operator[](int i) { return (&x)[i]; }
  double operator[](int i) const { return (&x)[i]; }
};
inline V3 operator+(V3 a, V3 b) { return {a.x + b.x, a.y + b.y, a.z + b.z}; }
inline V3 operator-(V3 a, V3 b) { return {a.x - b.x, a.y - b.y, a.z - b.z}; }
inline V3 operator*(V3 a, double s) { return {a.x * s, a.y * s, a.z * s}; }
inline double dot(V3 a, V3 b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
inline V3 cross(V3 a, V3 b) { return {a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x}; }
inline double norm(V3 a) { return std::sqrt(dot(a, a)); }
inline V3 unit(V3 a, V3 fallback = {0, -1, 0}) { double n = norm(a); return n > 1e-9 ? a * (1 / n) : fallback; }
inline double clamp(double v, double a, double b) { return std::min(std::max(v, a), b); }
inline double ramp(double a, double b, double x) { double t = clamp((x - a) / (b - a), 0, 1); return t * t * (3 - 2 * t); }

enum J { Base, Mid, Neck, Head, ShL, ElL, WrL, HaL, ShR, ElR, WrR, HaR, HiL, KnL, AnL, FoL, HiR, KnR, AnR, FoR, Chest, TiL, ThL, TiR, ThR };
enum L { LowSpine, UpSpine, NeckLen, HeadLen, HalfShoulder, UpperArm, Forearm, HandLen, HalfHip, Thigh, Shin, FootLen };
enum G { gHead, gTorso, gArm, gHand, gThigh, gShin };

// 参与求解的 21 个关节；手掌在腕和指尖之间，拇指由外部给出
constexpr int NV = 21, NX = NV * 3, NS = SF_LENGTHS + SF_GIRTHS;
constexpr int kVar[SF_JOINTS] = {0, 1, 2, 3, 4, 5, 6, -1, 7, 8, 9, -1, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, -1, 20, -1};

// 1.75 米成年人的参考骨长、个体差异（相对值）、以及测量里不会随时间平均掉的系统误差（相对值）
constexpr double kLen[SF_LENGTHS] = {0.255, 0.250, 0.060, 0.145, 0.170, 0.282, 0.245, 0.165, 0.090, 0.400, 0.395, 0.140};
constexpr double kLenVar[SF_LENGTHS] = {0.07, 0.07, 0.12, 0.07, 0.07, 0.05, 0.05, 0.07, 0.10, 0.07, 0.06, 0.10};
constexpr double kLenBias[SF_LENGTHS] = {0.10, 0.10, 0.30, 0.12, 0.08, 0.05, 0.05, 0.15, 0.20, 0.08, 0.05, 0.15};
constexpr double kGirthVar = 0.12, kGirthBias = 0.05, kScaleVar = 0.08;

struct Link { J a, b; L len; double k, sigma; };  // |a-b| = k * 骨长
constexpr Link kLinks[] = {
    {Base, Mid, LowSpine, 1, .010}, {Mid, Chest, UpSpine, 1, .010}, {Chest, Neck, NeckLen, 1, .008}, {Neck, Head, HeadLen, 1, .008},
    {Chest, ShL, HalfShoulder, 1, .012}, {Chest, ShR, HalfShoulder, 1, .012}, {ShL, ShR, HalfShoulder, 1.97, .025},
    {ShL, ElL, UpperArm, 1, .004}, {ElL, WrL, Forearm, 1, .004}, {WrL, TiL, HandLen, 1, .015},
    {ShR, ElR, UpperArm, 1, .004}, {ElR, WrR, Forearm, 1, .004}, {WrR, TiR, HandLen, 1, .015},
    {Base, HiL, HalfHip, 1, .006}, {Base, HiR, HalfHip, 1, .006}, {HiL, HiR, HalfHip, 1.98, .006},
    {HiL, KnL, Thigh, 1, .004}, {KnL, AnL, Shin, 1, .004}, {AnL, FoL, FootLen, 1, .010},
    {HiR, KnR, Thigh, 1, .004}, {KnR, AnR, Shin, 1, .004}, {AnR, FoR, FootLen, 1, .010}};

struct Mix { J j[3]; double w[3]; };  // 端点 = 关节的加权和
// trust：这个部位用圆柱近似真实身体的误差（米）。四肢接近圆柱，躯干和衣服差得多
struct Capsule { Mix a, b; double ra, rb; G girth; double trust; };
constexpr Mix one(J j) { return {{j, j, j}, {1, 0, 0}}; }
constexpr Capsule kCaps[] = {
    {{{Head, Neck, Neck}, {1.22, -.22, 0}}, {{Head, Neck, Neck}, {.72, .28, 0}}, .088, .078, gHead, .012},
    {{{Neck, Head, Head}, {.55, .45, 0}}, {{Neck, Chest, Chest}, {.8, .2, 0}}, .055, .062, gHead, .025},
    {{{Chest, Base, Base}, {.86, .14, 0}}, one(Base), .108, .112, gTorso, .022},
    {{{ShL, Chest, Base}, {.50, .34, .16}}, {{HiL, Base, Chest}, {.62, .26, .12}}, .098, .102, gTorso, .022},
    {{{ShR, Chest, Base}, {.50, .34, .16}}, {{HiR, Base, Chest}, {.62, .26, .12}}, .098, .102, gTorso, .022},
    {{{ShL, Chest, Chest}, {.8, .2, 0}}, {{ShR, Chest, Chest}, {.8, .2, 0}}, .060, .060, gTorso, .022},
    {one(HiL), one(HiR), .098, .098, gTorso, .025},
    {one(ShL), one(ElL), .054, .043, gArm, .009}, {one(ElL), one(WrL), .043, .029, gArm, .007}, {one(WrL), one(TiL), .034, .018, gHand, .012},
    {one(ShR), one(ElR), .054, .043, gArm, .009}, {one(ElR), one(WrR), .043, .029, gArm, .007}, {one(WrR), one(TiR), .034, .018, gHand, .012},
    {one(HiL), one(KnL), .086, .058, gThigh, .009}, {one(KnL), one(AnL), .057, .041, gShin, .007}, {one(AnL), one(FoL), .042, .032, gShin, .012},
    {one(HiR), one(KnR), .086, .058, gThigh, .009}, {one(KnR), one(AnR), .057, .041, gShin, .007}, {one(AnR), one(FoR), .042, .032, gShin, .012}};
constexpr int NC = sizeof(kCaps) / sizeof(kCaps[0]);

constexpr J kPairs[][2] = {{ShL, ShR}, {ElL, ElR}, {WrL, WrR}, {HaL, HaR}, {TiL, TiR}, {HiL, HiR}, {KnL, KnR}, {AnL, AnR}, {FoL, FoR}};
constexpr double kEye[3][3] = {{1, 0, 0}, {0, 1, 0}, {0, 0, 1}};
// 不能伸到背景里的采样点：骨段、位置、离轮廓至少留多少（米）
struct Probe { J a, b; double t, inside; };
constexpr Probe kProbes[] = {{ShL, ElL, 0, .030}, {ShL, ElL, .5, .025}, {ElL, WrL, 0, .022}, {ElL, WrL, .5, .018}, {WrL, TiL, 0, .012}, {WrL, TiL, .55, .008},
    {ShR, ElR, 0, .030}, {ShR, ElR, .5, .025}, {ElR, WrR, 0, .022}, {ElR, WrR, .5, .018}, {WrR, TiR, 0, .012}, {WrR, TiR, .55, .008},
    {HiL, KnL, 0, .035}, {HiL, KnL, .5, .040}, {KnL, AnL, 0, .032}, {KnL, AnL, .5, .028}, {HiR, KnR, 0, .035}, {HiR, KnR, .5, .040}, {KnR, AnR, 0, .032}, {KnR, AnR, .5, .028},
    {Neck, Head, 0, .025}, {Neck, Head, 1, .055}, {Chest, Mid, 0, .05}};

// 不能浮在看得见的表面前面的采样点（骨段、位置）；半径按粗细算
struct Front { J a, b; double t, r; G girth; };
constexpr Front kFront[] = {{ShL, ElL, .5, .048, gArm}, {ShL, ElL, 1, .043, gArm}, {ElL, WrL, .5, .036, gArm}, {ElL, WrL, 1, .029, gArm}, {WrL, TiL, .6, .022, gHand},
    {ShR, ElR, .5, .048, gArm}, {ShR, ElR, 1, .043, gArm}, {ElR, WrR, .5, .036, gArm}, {ElR, WrR, 1, .029, gArm}, {WrR, TiR, .6, .022, gHand},
    {HiL, KnL, .5, .072, gThigh}, {HiL, KnL, 1, .058, gThigh}, {KnL, AnL, .5, .049, gShin}, {KnL, AnL, 1, .041, gShin},
    {HiR, KnR, .5, .072, gThigh}, {HiR, KnR, 1, .058, gThigh}, {KnR, AnR, .5, .049, gShin}, {KnR, AnR, 1, .041, gShin}, {Neck, Head, 1, .083, gHead}};
// 不能叠在一起的部位（kCaps 的序号）：上臂 7/10、前臂 8/11、大腿 13/16、小腿 14/17
constexpr int kApart[][2] = {{8, 11}, {8, 10}, {7, 11}, {13, 16}, {14, 17}, {13, 17}, {14, 16}};

// deep：这个看得见的点落进了哪个躯干部位里面（-1 = 没有），深度 dr（负值，米）
struct Point { V3 p, n, v; bool hasN; int cap; double t, r; V3 m; int deep; double dt, dr; V3 dm; };

// 对称正定方程组，只用下三角。H、g 是姿势；S、T、h 是身材（骨长和粗细）
struct System {
  double H[NX][NX], g[NX], S[NS][NX], T[NS][NS], h[NS];
  void clear() { std::memset(this, 0, sizeof *this); }
};

bool cholesky(double *a, int n, int stride) {
  for (int j = 0; j < n; j++) {
    double *aj = a + j * stride, d = aj[j];
    for (int k = 0; k < j; k++) d -= aj[k] * aj[k];
    if (!(d > 1e-12)) return false;
    d = std::sqrt(d); aj[j] = d;
    for (int i = j + 1; i < n; i++) {
      double *ai = a + i * stride, s = ai[j];
      for (int k = 0; k < j; k++) s -= ai[k] * aj[k];
      ai[j] = s / d;
    }
  }
  return true;
}
void forward(const double *l, int n, int stride, double *x) {
  for (int i = 0; i < n; i++) { double s = x[i]; const double *li = l + i * stride; for (int k = 0; k < i; k++) s -= li[k] * x[k]; x[i] = s / li[i]; }
}
void backward(const double *l, int n, int stride, double *x) {
  for (int i = n - 1; i >= 0; i--) { double s = x[i]; for (int k = i + 1; k < n; k++) s -= l[k * stride + i] * x[k]; x[i] = s / l[i * stride + i]; }
}

// 轮廓距离图：每格 4 个深度像素；负 = 在身体里面，正 = 在背景里（单位：格）
struct Outline {
  static constexpr int C = 4, W = 128, H = 106;
  float d[H][W]; bool good = false;
  double fx = 366, fy = 366, cx = 256, cy = 212; const float *ray = nullptr;

  void build(const SFScene &s, double z) {
    ray = s.ray; good = false;
    // 针孔参数由查找表反推，不依赖外部传入
    auto at = [&](int x, int y, int c) { return (double)ray[(y * 512 + x) * 2 + c]; };
    fx = 64 / (at(288, 212, 0) - at(224, 212, 0)); fy = 64 / (at(256, 244, 1) - at(256, 180, 1));
    cx = 256 - at(256, 212, 0) * fx; cy = 212 - at(256, 212, 1) * fy;
    if (!(fx > 100 && fx < 1000 && fy > 100 && fy < 1000)) return;
    const bool ground = std::fabs(s.floor[1]) > .5f; int own = 0;
    static thread_local uint8_t open[H][W];  // 1 = 肯定是背景
    for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) {
      int back = 0, mine = 0, other = 0;
      for (int j = 0; j < C; j += 1) for (int i = 0; i < C; i += 1) {
        int k = (y * C + j) * 512 + x * C + i; if (k >= 512 * 424) continue;
        if (s.index[k] == s.body) { mine++; continue; }
        double m = s.depth[k] * .001; if (m == 0) { other++; continue; }
        bool far = m > z + .25;
        if (!far && ground) { double h = s.floor[0] * ray[k * 2] * m - s.floor[1] * ray[k * 2 + 1] * m + s.floor[2] * m + s.floor[3]; far = h < .025; }
        far ? back++ : other++;
      }
      own += mine > 0; open[y][x] = back > mine + other;
    }
    if (own < 12) return;
    // 两遍倒角距离变换，里外各一次
    static thread_local float in[H][W], out[H][W]; const float B = 60;
    for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) { in[y][x] = open[y][x] ? 0 : B; out[y][x] = open[y][x] ? B : 0; }
    for (auto *m : {in, out}) {
      for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) { float v = m[y][x]; if (x) v = std::min(v, m[y][x-1] + 1); if (y) { v = std::min(v, m[y-1][x] + 1); if (x) v = std::min(v, m[y-1][x-1] + 1.414f); if (x + 1 < W) v = std::min(v, m[y-1][x+1] + 1.414f); } m[y][x] = v; }
      for (int y = H - 1; y >= 0; y--) for (int x = W - 1; x >= 0; x--) { float v = m[y][x]; if (x + 1 < W) v = std::min(v, m[y][x+1] + 1); if (y + 1 < H) { v = std::min(v, m[y+1][x] + 1); if (x) v = std::min(v, m[y+1][x-1] + 1.414f); if (x + 1 < W) v = std::min(v, m[y+1][x+1] + 1.414f); } m[y][x] = v; }
    }
    for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) d[y][x] = open[y][x] ? out[y][x] - .5f : .5f - in[y][x];
    good = true;
  }
  // 相机空间一点落在哪个深度像素
  bool pixel(V3 p, double &x, double &y) const {
    double u = p.x / p.z, v = -p.y / p.z; if (!(p.z >= .3 && std::fabs(u) < 2 && std::fabs(v) < 2 && fx > 100 && fx < 1000)) return false;
    x = u * fx + cx; y = v * fy + cy;
    for (int i = 0; i < 2; i++) {  // 镜头畸变：查表修正
      int k = (int)clamp(y, 0, 423) * 512 + (int)clamp(x, 0, 511); x += (u - ray[k * 2]) * fx - (x - (int)clamp(x, 0, 511)); y += (v - ray[k * 2 + 1]) * fy - (y - (int)clamp(y, 0, 423));
    }
    return x >= 3 && y >= 3 && x < 509 && y < 421;
  }
  // 相机空间一点到轮廓的有符号距离（米）和梯度；画面外返回 false
  bool sample(V3 p, double &dist, V3 &grad) const {
    double x, y; if (!pixel(p, x, y)) return false;
    double a = x / C - .5, b = y / C - .5; if (a < 1 || b < 1 || a >= W - 2 || b >= H - 2) return false;
    int i = (int)a, j = (int)b; double s = a - i, t = b - j, m = C * p.z / fx;
    double d00 = d[j][i], d10 = d[j][i+1], d01 = d[j+1][i], d11 = d[j+1][i+1];
    dist = ((d00 * (1-s) + d10 * s) * (1-t) + (d01 * (1-s) + d11 * s) * t) * m;
    double gx = (d10 - d00) * (1-t) + (d11 - d01) * t, gy = (d01 - d00) * (1-s) + (d11 - d10) * s;
    grad = {gx, -gy, 0}; return true;
  }
};

}  // namespace

struct SFBody {
  bool alive = false;
  double time = 0, lag = 0, face = 0;
  V3 X[SF_JOINTS], vel[SF_JOINTS];
  V3 usual[SF_JOINTS];         // 检测和骨架之间平时就有的偏差（定义不同、衣服等），不算动作
  V3 drift[SF_JOINTS];         // 超出平时的那部分的短时平均。真动作方向一致会累积，检测的抖动会互相抵消
  double loose[SF_JOINTS];     // 每个关节最近的“跳动程度”，决定跟随还是求稳
  double unseen[SF_JOINTS];    // 连续多久没看到（秒）
  double astray[SF_JOINTS];    // 连续多久与二维检测对不上（秒）
  double half[2] = {};         // 手臂、腿单独被认反多久了（秒）
  double idle[4] = {};         // 手脚找回失败后，隔多久再试（秒）
  double buried[4] = {};       // 手脚埋在看得见的表面后面多久了（秒），负数 = 刚试过，过一会儿再试
  int recovered = 0;           // 换过几次摆法（测试用）
  double shape[NS], mean[NS], info0[NS][NS], acc[NS][NS], accb[NS], bias[NS];
  int learned = 0; double age = 0, doubt = 0;   // doubt：越来越多证据说现在的左右是反的
  std::vector<Point> pts;
  Outline outline;
  System sys;

  SFBody() { resetAll(); }

  void resetAll() {
    alive = false; learned = 0; doubt = 0; recovered = 0; std::fill(astray, astray + SF_JOINTS, 0.0); std::fill(buried, buried + 4, 0.0);
    // 先验：高个子各段都长，所以各段骨长彼此相关
    double c[NS][NS];
    for (int i = 0; i < NS; i++) { shape[i] = mean[i] = i < SF_LENGTHS ? kLen[i] : 1; bias[i] = 1 / std::pow(mean[i] * (i < SF_LENGTHS ? kLenBias[i] : kGirthBias), 2); accb[i] = 0; }
    for (int i = 0; i < NS; i++)
      for (int j = 0; j < NS; j++) { c[i][j] = kScaleVar * kScaleVar * mean[i] * mean[j] + (i == j ? std::pow(mean[i] * (i < SF_LENGTHS ? kLenVar[i] : kGirthVar), 2) : 0); acc[i][j] = 0; }
    cholesky(&c[0][0], NS, NS);
    for (int j = 0; j < NS; j++) {
      double e[NS] = {}; e[j] = 1;
      forward(&c[0][0], NS, NS, e); backward(&c[0][0], NS, NS, e);
      for (int i = 0; i < NS; i++) info0[i][j] = e[i];
    }
  }

  double len(L l) const { return shape[l]; }

  void sample(const SFScene &s) {
    pts.clear();
    constexpr int W = 512, H = 424;
    int count = 0, x0 = W, x1 = 0, y0 = H, y1 = 0;
    for (int y = 0; y < H; y++) {
      const uint8_t *row = s.index + y * W;
      for (int x = 0; x < W; x++) if (row[x] == s.body) { count++; x0 = std::min(x0, x); x1 = std::max(x1, x); y0 = std::min(y0, y); y1 = std::max(y1, y); }
    }
    if (count < 60) return;
    const int step = std::max(1, (int)std::ceil(std::sqrt(count / 1000.0)));
    auto at = [&](int x, int y) { int i = y * W + x; double z = s.depth[i] * 0.001; return V3{s.ray[i * 2] * z, -s.ray[i * 2 + 1] * z, z}; };
    auto ok = [&](int x, int y, int z) { if (x < 0 || y < 0 || x >= W || y >= H) return false; int i = y * W + x; return s.index[i] == s.body && s.depth[i] && std::abs((int)s.depth[i] - z) < 45; };
    for (int y = y0 + step / 2; y <= y1; y += step)
      for (int x = x0 + ((y / step) & 1) * step / 2; x <= x1; x += step) {
        int i = y * W + x, z = s.depth[i];
        if (s.index[i] != s.body || !z) continue;
        Point q{};
        // 边缘像素会飘（同时照到前景和背景），四邻都连续才用
        if (!ok(x - 1, y, z) || !ok(x + 1, y, z) || !ok(x, y - 1, z) || !ok(x, y + 1, z)) continue;
        q.p = at(x, y); q.v = unit(q.p);
        if (ok(x - 2, y, z) && ok(x + 2, y, z) && ok(x, y - 2, z) && ok(x, y + 2, z)) {
          V3 n = unit(cross(at(x + 2, y) - at(x - 2, y), at(x, y + 2) - at(x, y - 2)));
          q.n = dot(n, q.v) > 0 ? n * -1 : n; q.hasN = true;
        }
        pts.push_back(q);
      }
  }

  static int part(const Point &q) { return q.t <= 0 ? 1 : q.t >= 1 ? 2 : 0; }   // 侧面、起点端、终点端

  int deepN = 0;
  // 每个表面点找最合适的身体部位。n 按侧面和两端分开计数
  void match(double gate, int (*n)[3]) {
    V3 a[NC], b[NC]; double ra[NC], rb[NC]; deepN = 0;
    for (int c = 0; c < NC; c++) {
      a[c] = b[c] = {};
      for (int k = 0; k < 3; k++) { a[c] = a[c] + X[kCaps[c].a.j[k]] * kCaps[c].a.w[k]; b[c] = b[c] + X[kCaps[c].b.j[k]] * kCaps[c].b.w[k]; }
      double g = shape[SF_LENGTHS + kCaps[c].girth]; ra[c] = kCaps[c].ra * g; rb[c] = kCaps[c].rb * g; n[c][0] = n[c][1] = n[c][2] = 0;
    }
    for (Point &q : pts) {
      q.cap = q.deep = -1; q.dr = -.025; double best = 1e9;
      for (int c = 0; c < NC; c++) {
        V3 ab = b[c] - a[c], ap = q.p - a[c]; double t = clamp(dot(ap, ab) / std::max(dot(ab, ab), 1e-9), 0, 1), R = ra[c] + (rb[c] - ra[c]) * t;
        V3 d = ap - ab * t; double full = norm(d);
        if (full > R + gate + .06) continue;
        // 相机只看得见朝向它的一面：点落在轴线后方，说明部位应当整体后移
        double dv = dot(d, q.v); V3 m = dv > 0 ? d - q.v * (2 * dv) : d; m = unit(m, q.v * -1);
        double r = dot(d, m) - R;
        if (kCaps[c].girth == gTorso && r < q.dr && full < R) { q.deep = c; q.dt = t; q.dr = r; q.dm = m; }
        if (std::fabs(r) > gate) continue;
        double cost = std::fabs(r) + (q.hasN ? .035 * (1 - dot(q.n, m)) : .012);
        if (cost < best) { best = cost; q.cap = c; q.t = t; q.r = r; q.m = m; }
      }
      if (q.cap >= 0) n[q.cap][part(q)]++;
      deepN += q.deep >= 0;
    }
  }

  // 残差 e = Σ c_i X_i - 目标，信息矩阵 w * M
  static void addVec(System &s, const int *vars, const double *c, int k, V3 e, const double M[3][3], double w) {
    for (int i = 0; i < k; i++) for (int a = 0; a < 3; a++) {
      int r = vars[i] * 3 + a; double ge = 0; for (int b = 0; b < 3; b++) ge += M[a][b] * e[b];
      s.g[r] += w * c[i] * ge;
      for (int j = 0; j < k; j++) for (int b = 0; b < 3; b++) { int o = vars[j] * 3 + b; if (o <= r) s.H[r][o] += w * c[i] * c[j] * M[a][b]; }
    }
  }

  static V3 miss(const SFRay &r, V3 p) {  // 点到视线的垂直偏差
    V3 d{r.dir[0], r.dir[1], r.dir[2]}, e = p - V3{r.origin[0], r.origin[1], r.origin[2]};
    return e - d * dot(e, d);
  }

  int solve(const SFScene &scene, const SFRay *in, double now, SFResult &out) {
    std::memset(&out, 0, sizeof out);
    sample(scene);
    SFRay rays[SF_JOINTS]; std::memcpy(rays, in, sizeof rays);
    int seen = 0; for (auto &r : rays) seen += r.sigma > 0;
    if (seen < 4 && !(alive && pts.size() > 150)) return 0;
    double dt = clamp(now - time, 1.0 / 240, 1);
    if (alive && now - time > .6) alive = false;       // 隔太久，姿势作废，身材保留
    lag = clamp(scene.lag, -.08, .05); face = scene.face;
    const V3 down = std::fabs(scene.floor[1]) > .5f ? unit(V3{-scene.floor[0], -scene.floor[1], -scene.floor[2]}) : V3{0, -1, 0};
    auto lift = [&](int j) { const SFRay &r = rays[j]; double z = r.z, k = (z - r.origin[2]) / std::max(.05f, r.dir[2]); return V3{r.origin[0] + r.dir[0] * k, r.origin[1] + r.dir[1] * k, z}; };
    auto has = [&](int j) { return rays[j].sigma > 0 && rays[j].z > .3f; };

    V3 pred[SF_JOINTS]; double sp[SF_JOINTS];
    const bool fresh = !alive;
    if (fresh) {
      // 看得见正脸，左肩就应该在画面左边；检测给反了就先换过来
      if (rays[ShL].sigma > 0 && rays[ShR].sigma > 0 && has(ShL) && has(ShR)) {
        double side = lift(ShR).x - lift(ShL).x;
        if ((face > .5 && side < -.08) || (face < -.5 && side > .08)) for (auto &p : kPairs) std::swap(rays[p[0]], rays[p[1]]);
      }
      if (!start(lift, has, down)) return 0;
      doubt = age = 0;
      for (int j = 0; j < SF_JOINTS; j++) { pred[j] = X[j]; sp[j] = has(j) ? .25 : .5; vel[j] = drift[j] = usual[j] = {}; loose[j] = 1; unseen[j] = has(j) ? 0 : 1; astray[j] = 0; }
    } else {
      out.flipped = sides(rays, down, dt, scene);
      for (int j = 0; j < SF_JOINTS; j++) {
        pred[j] = X[j] + vel[j] * (dt * (unseen[j] > .1 ? .3 : .85));
        // 新证据离预测多远：远就跟上去，近就压住抖动
        V3 off = rays[j].sigma > 0 ? miss(rays[j], pred[j] + vel[j] * lag) : V3{}; const double keep = std::exp(-dt / .10), slow = std::exp(-dt / .5); drift[j] = drift[j] * keep + (off - usual[j]) * (1 - keep); usual[j] = usual[j] * slow + off * (1 - slow);
        double want = std::max(std::max(ramp(.006, .030, norm(drift[j])), ramp(.04, .10, norm(off - usual[j]))), ramp(.10, .60, norm(vel[j])));
        loose[j] = want > loose[j] ? loose[j] + (want - loose[j]) * .7 : loose[j] + (want - loose[j]) * (1 - std::exp(-dt / .15));
        X[j] = pred[j];
      }
      // 没有检测的关节跟着邻居：邻居在动，它也该放开
      constexpr int next[][3] = {{Mid, Base, Chest}, {Neck, Chest, Head}, {FoL, AnL, AnL}, {FoR, AnR, AnR}, {TiL, WrL, WrL}, {TiR, WrR, WrR}, {Base, HiL, HiR}, {Chest, ShL, ShR}};
      for (auto &q : next) if (rays[q[0]].sigma <= 0 || q[0] == Base || q[0] == Chest) loose[q[0]] = std::max(loose[q[0]], .7 * std::max(loose[q[1]], loose[q[2]]));
      for (int j = 0; j < SF_JOINTS; j++) sp[j] = (.002 + .08 * loose[j]) * std::sqrt(dt * 30) + std::min(.3, unseen[j] * .05);
    }
    outline.build(scene, X[Chest].z);
    // 侧身时，远处那一侧的肩和胯被身体挡住，二维检测给的只是猜测
    for (int i : {0, 5}) { const J a = kPairs[i][0], b = kPairs[i][1]; V3 d = X[a] - X[b]; const double hide = ramp(.45, .85, std::fabs(d.z) / std::max(.05, norm(d))); SFRay &q = rays[d.z > 0 ? a : b]; if (q.sigma > 0) q.sigma *= 1 + 1.5f * hide; }

    if (!refine(rays, pred, sp, scene, down, dt, fresh ? 14 : 6, fresh)) return 0;
    if (!fresh) recover(rays, pred, sp, scene, down, dt, lift);
    finish(rays, pred, scene, down, now, dt, fresh, out);
    return 1;
  }

  bool refine(const SFRay *rays, const V3 *pred, const double *sp, const SFScene &scene, V3 down, double dt, int iterations, bool wide) {
    int capN[NC][3];
    for (int it = 0; it < iterations; it++) {
      double k = (double)it / (iterations - 1), gate = wide ? .18 - .125 * k : .10 - .045 * k;
      match(gate, capN);
      build(rays, scene, down, capN, gate);
      if (wide && it == 8 && learned == 0) { learn(1, dt); continue; }   // 第一帧先粗估身材，再继续
      for (int j = 0; j < SF_JOINTS; j++) if (kVar[j] >= 0) { int v = kVar[j]; double c = 1; addVec(sys, &v, &c, 1, X[j] - pred[j], kEye, 1 / (sp[j] * sp[j])); }
      if (!cholesky(&sys.H[0][0], NX, NX)) return false;
      double dx[NX]; for (int i = 0; i < NX; i++) dx[i] = -sys.g[i];
      forward(&sys.H[0][0], NX, NX, dx); backward(&sys.H[0][0], NX, NX, dx);
      double big = 0;
      for (int j = 0; j < SF_JOINTS; j++) if (kVar[j] >= 0) { V3 d{dx[kVar[j] * 3], dx[kVar[j] * 3 + 1], dx[kVar[j] * 3 + 2]}; double n = norm(d); if (n > .25) d = d * (.25 / n); X[j] = X[j] + d; big = std::max(big, n); }
      if (big < .0008 && it >= 2 && !(wide && it <= 8)) break;
    }
    return true;
  }

  // 当前姿势与全部证据的吻合程度，越小越好。用来比较两种假设，不含“运动连续”。
  double score(const SFRay *rays, V3 down) {
    int capN[NC][3]; match(.055, capN);
    double e = 0; for (const Point &q : pts) e += q.cap < 0 ? 1 : std::min(1.0, q.r * q.r / (.03 * .03));
    e *= 12.0 / std::max<size_t>(1, pts.size());
    for (int j = 0; j < SF_JOINTS; j++) if (kVar[j] >= 0 && rays[j].sigma > 0) { double m = norm(miss(rays[j], X[j] + vel[j] * lag)) / (.04 + 2 * rays[j].sigma); e += .5 * std::min(4.0, m * m); }
    for (const Link &l : kLinks) { double d = (norm(X[l.a] - X[l.b]) - l.k * shape[l.len]) / (3 * l.sigma); e += std::min(4.0, d * d); }
    if (outline.good) for (const Probe &q : kProbes) { double d; V3 g; if (outline.sample(X[q.a] * (1 - q.t) + X[q.b] * q.t, d, g) && d + q.inside > 0) e += std::min(2.0, std::pow((d + q.inside) / .04, 2)); }
    // 腰扭过 100°、膝盖反折都不可能
    V3 up = unit(X[Chest] - X[Base], down * -1), a = X[ShR] - X[ShL], b = X[HiR] - X[HiL]; a = a - up * dot(a, up); b = b - up * dot(b, up);
    double c = dot(a, b) / std::max(1e-6, norm(a) * norm(b)); if (c < -.17) e += 6 * std::min(1.0, (-.17 - c) / .4);
    V3 f = unit(cross(up, b), front(down)); const J leg[2][3] = {{HiL, KnL, AnL}, {HiR, KnR, AnR}};
    for (auto &l : leg) { V3 t = unit(X[l[2]] - X[l[0]], down), k = X[l[1]] - X[l[0]]; k = k - t * dot(k, t); e += 2 * ramp(.03, .10, -dot(k, f)); }
    // 肘和膝最多弯 150° 左右：腕不可能贴着肩，踝不可能贴着胯
    const J bend[4][3] = {{ShL, ElL, WrL}, {ShR, ElR, WrR}, {HiL, KnL, AnL}, {HiR, KnR, AnR}};
    for (auto &l : bend) { V3 u = unit(X[l[0]] - X[l[1]], down), w = unit(X[l[2]] - X[l[1]], down); e += 4 * ramp(.80, .95, dot(u, w)); }
    // 清楚检测到的手脚应该是看得见的，不该埋在自己身体后面很深
    for (int j : {ElL, WrL, ElR, WrR, KnL, AnL, KnR, AnR}) if (rays[j].sigma > 0 && rays[j].sigma < .075f && rays[j].z > .3f) e += .4 * ramp(.10, .25, X[j].z - rays[j].z);
    // 两条前臂（小腿）不可能叠在同一个位置
    for (int i : {1, 6}) { double d = 0; for (int k = 0; k < 3; k++) d += norm((X[kPairs[i][0]] * (2 - k) + X[kPairs[i+1][0]] * k - X[kPairs[i][1]] * (2 - k) - X[kPairs[i+1][1]] * k) * .5) / 3; e += 5 * (1 - ramp(.04, .11, d)); }
    return e;
  }

  // 试一种新的摆法：place 改动 move 里的关节，重算后更吻合才留下
  template <class F> bool attempt(const SFRay *rays, V3 *pred, double *sp, const SFScene &scene, V3 down, double dt, const bool *move, bool wide, double margin, F place) {
    const double was = score(rays, down);
    V3 keep[SF_JOINTS], old[SF_JOINTS]; double os[SF_JOINTS];
    std::copy(X, X + SF_JOINTS, keep); std::copy(pred, pred + SF_JOINTS, old); std::copy(sp, sp + SF_JOINTS, os);
    place();
    for (int j = 0; j < SF_JOINTS; j++) if (move[j]) { pred[j] = X[j]; sp[j] = .25; }
    if (refine(rays, pred, sp, scene, down, dt, wide ? 10 : 5, wide) && score(rays, down) < was - margin) {
      for (int j = 0; j < SF_JOINTS; j++) if (move[j]) { pred[j] = X[j]; vel[j] = drift[j] = usual[j] = {}; loose[j] = 1; astray[j] = 0; }   // 换了位置，不算作运动
      recovered++; return true;
    }
    std::copy(keep, keep + SF_JOINTS, X); std::copy(old, old + SF_JOINTS, pred); std::copy(os, os + SF_JOINTS, sp);
    refine(rays, pred, sp, scene, down, dt, 3, false);
    return false;
  }

  // 局部最优的出口。求解只会往近处走，摆错了自己出不来，所以有明确的反证时换一种摆法重算。
  template <class F> void recover(const SFRay *rays, V3 *pred, double *sp, const SFScene &scene, V3 down, double dt, F lift) {
    const J chain[4][4] = {{ShL, ElL, WrL, TiL}, {ShR, ElR, WrR, TiR}, {HiL, KnL, AnL, FoL}, {HiR, KnR, AnR, FoR}};
    const L bone[4][4] = {{HalfShoulder, UpperArm, Forearm, HandLen}, {HalfShoulder, UpperArm, Forearm, HandLen}, {HalfHip, Thigh, Shin, FootLen}, {HalfHip, Thigh, Shin, FootLen}};
    // 1 关节连续 0.1 秒与清楚的二维检测对不上：按检测的位置重摆，后面没看到的末端跟着走
    bool move[SF_JOINTS] = {}, any = false; double worst = 0;
    for (int j = 0; j < SF_JOINTS; j++) {
      if (kVar[j] < 0) continue;
      // 位置偏了，或者浮在检测处测到的表面前面，都算对不上（在后面不算：可能被别的部位挡着）
      const bool off = rays[j].sigma > 0 && rays[j].sigma < .075f && rays[j].z > .3f && (norm(miss(rays[j], X[j] + vel[j] * lag)) > std::max(.09, 2.5 * rays[j].sigma) || X[j].z < rays[j].z - .12);
      astray[j] = off ? astray[j] + dt : std::min(0.0, astray[j]) + (astray[j] > 0 ? std::max(0.0, astray[j] - 2 * dt) : std::min(-astray[j], dt));
      worst = std::max(worst, astray[j]); if (off && astray[j] > .03) move[j] = any = true;
    }
    if (any && worst > .1) {
      bool follow[SF_JOINTS] = {};
      for (auto &c : chain) for (int k = 1; k < 4; k++) if ((move[c[k-1]] || follow[c[k-1]]) && !move[c[k]] && rays[c[k]].sigma <= 0) follow[c[k]] = true;
      for (int j = 0; j < SF_JOINTS; j++) follow[j] |= move[j];
      const bool ok = attempt(rays, pred, sp, scene, down, dt, follow, true, .4, [&] {
        for (int j = 0; j < SF_JOINTS; j++) if (move[j]) X[j] = lift(j);
        for (int i = 0; i < 4; i++) for (int k = 1; k < 4; k++) { J j = chain[i][k]; if (follow[j] && !move[j]) X[j] = X[chain[i][k-1]] + (k > 1 ? unit(X[chain[i][k-1]] - X[chain[i][k-2]], down) : down) * len(bone[i][k]); }
      });
      if (!ok) for (double &a : astray) if (a > 0) a = -.2;          // 没有更好，过一会儿再试
    }
    // 1b 清楚检测到、却埋在看得见的表面后面很深的手脚：也许其实就在表面上。前臂搭在肚子前面和伸到身后，正面看一模一样
    for (int i = 0; i < 4; i++) {
      bool one[SF_JOINTS] = {}, deep = false;
      for (int k = 1; k < 3; k++) { const J j = chain[i][k]; const SFRay &r = rays[j]; deep |= one[j] = r.sigma > 0 && r.sigma < .075f && r.z > .3f && X[j].z > r.z + .10; }
      if (!deep) { buried[i] = std::min(0.0, buried[i] + dt); continue; }
      if ((buried[i] += dt) < .1) continue;
      const J tip = chain[i][3]; if (one[chain[i][2]] && rays[tip].sigma <= 0) one[tip] = true;
      buried[i] = attempt(rays, pred, sp, scene, down, dt, one, true, .3, [&] {
        for (int k = 1; k < 3; k++) if (one[chain[i][k]]) X[chain[i][k]] = lift(chain[i][k]);
        if (one[tip]) X[tip] = X[chain[i][2]] + unit(X[chain[i][2]] - X[chain[i][1]], down) * len(bone[i][3]);
      }) ? 0 : -.3;
    }
    // 2 手掌、脚掌没被检测到、又贴不上表面，而腕、踝旁边有一团没有归属的表面：那就是它
    for (int i = 0; i < 4; i++) {
      const J tip = chain[i][3], root = chain[i][2]; const int cap = i < 2 ? 9 + 3 * i : 15 + 3 * (i - 2); const double l = len(bone[i][3]);
      if ((idle[i] -= dt) > 0 || rays[tip].sigma > 0) continue;
      int capN[NC][3]; match(.055, capN);
      V3 c; int n = 0; for (const Point &q : pts) if (q.cap < 0) { double d = norm(q.p - X[root]); if (d > .35 * l && d < 1.35 * l) { c = c + q.p; n++; } }
      if (n < 6 || n < capN[cap][0] + capN[cap][1] + capN[cap][2]) continue;
      c = c * (1.0 / n); c = c + unit(c) * .02; bool one[SF_JOINTS] = {}; one[tip] = true;
      if (!attempt(rays, pred, sp, scene, down, dt, one, false, .3, [&] { X[tip] = X[root] + unit(c - X[root], down) * l; })) idle[i] = .15;
    }
  }

  // 第一帧：把二维关键点直接抬到三维，缺的按身体比例补
  template <class F, class G2> bool start(F lift, G2 has, V3 down) {
    bool got[SF_JOINTS] = {};
    for (int j = 0; j < SF_JOINTS; j++) if (kVar[j] >= 0 && has(j)) { X[j] = lift(j); got[j] = true; }
    auto half = [&](J a, J b, J o) { if (!got[o] && got[a] && got[b]) { X[o] = (X[a] + X[b]) * .5; got[o] = true; } };
    half(HiL, HiR, Base); half(ShL, ShR, Chest);
    if (!got[Chest]) { if (got[ShL]) X[Chest] = X[ShL] + V3{len(HalfShoulder), 0, 0}; else if (got[ShR]) X[Chest] = X[ShR] - V3{len(HalfShoulder), 0, 0}; else if (got[Base]) X[Chest] = X[Base] - down * (len(LowSpine) + len(UpSpine)); else return false; }
    if (!got[Base]) X[Base] = X[Chest] + down * (len(LowSpine) + len(UpSpine));
    V3 up = unit(X[Chest] - X[Base], down * -1);
    X[Mid] = X[Base] * .49 + X[Chest] * .51; X[Neck] = X[Chest] + up * len(NeckLen);
    if (!got[Head]) X[Head] = X[Neck] + up * len(HeadLen);
    // 胯只有 20 厘米宽，二维检测差几厘米就会左右颠倒；第一帧按肩线的方向放
    if (got[ShL] && got[ShR] && got[HiL] && got[HiR]) {
      V3 sh = X[ShR] - X[ShL], hi = X[HiR] - X[HiL];
      if (dot(sh, hi) < .5 * norm(sh) * norm(hi) || norm(hi) < len(HalfHip)) { V3 c = (X[HiL] + X[HiR]) * .5, d = unit(sh, V3{1, 0, 0}) * len(HalfHip); X[HiL] = c - d; X[HiR] = c + d; }
    }
    const J arm[2][4] = {{ShL, ElL, WrL, TiL}, {ShR, ElR, WrR, TiR}}, leg[2][4] = {{HiL, KnL, AnL, FoL}, {HiR, KnR, AnR, FoR}};
    double turn = got[ShL] && got[ShR] && X[ShR].x < X[ShL].x ? -1 : 1;
    for (int s = 0; s < 2; s++) {
      double sg = (s ? 1 : -1) * turn;
      if (!got[arm[s][0]]) X[arm[s][0]] = X[Chest] + V3{sg * len(HalfShoulder), 0, 0};
      if (!got[arm[s][1]]) X[arm[s][1]] = X[arm[s][0]] + down * len(UpperArm);
      if (!got[arm[s][2]]) X[arm[s][2]] = X[arm[s][1]] + down * len(Forearm);
      if (!got[arm[s][3]]) X[arm[s][3]] = X[arm[s][2]] + unit(X[arm[s][2]] - X[arm[s][1]], down) * len(HandLen);
      if (!got[leg[s][0]]) X[leg[s][0]] = X[Base] + V3{sg * len(HalfHip), 0, 0};
      if (!got[leg[s][1]]) X[leg[s][1]] = X[leg[s][0]] + down * len(Thigh);
      if (!got[leg[s][2]]) X[leg[s][2]] = X[leg[s][1]] + down * len(Shin);
    }
    for (int s = 0; s < 2; s++) if (!got[leg[s][3]]) X[leg[s][3]] = X[leg[s][2]] + front(down) * (len(FootLen) * .9) + down * .05;
    return true;
  }

  // 身体正面的水平方向：上 × 右
  V3 front(V3 down) const {
    V3 f = cross(down * -1, X[ShR] - X[ShL] + (X[HiR] - X[HiL])); f = f - down * dot(f, down); return unit(f, V3{0, 0, -1});
  }

  // 脚朝哪边，只看深度：贴近地面、踝周围的表面点会偏向脚尖那侧。返回 1（与 f 一致）到 -1（相反），看不清为 0。
  // 相机只照得到朝向它的一面，所以即使脚跟对着相机，这些点也会往相机偏几厘米，要先扣掉。
  double toes(V3 ankle, V3 f, V3 down, const SFScene &s) const {
    if (std::fabs(s.floor[1]) <= .5f) return 0;
    V3 c; int n = 0;
    for (const Point &q : pts) {
      double h = s.floor[0] * q.p.x + s.floor[1] * q.p.y + s.floor[2] * q.p.z + s.floor[3]; if (h < .015 || h > .12) continue;
      V3 d = q.p - ankle; d = d - down * dot(d, down); if (dot(d, d) < .24 * .24) { c = c + d; n++; }
    }
    if (n < 6) return 0;
    V3 v = ankle * -1; v = unit(v - down * dot(v, down));
    return clamp(dot(c * (1.0 / n) - v * .045, f) / .025, -1, 1);
  }

  // 身体自己说的朝向：脚尖朝前、膝盖往前弯。与左右标注矛盾时为负，一致时为正，看不清为 0。
  double posture(V3 down, const SFScene &scene) const {
    V3 f = front(down); double say = 0;
    const J leg[2][4] = {{HiL, KnL, AnL, FoL}, {HiR, KnR, AnR, FoR}};
    for (auto &l : leg) {
      if (unseen[l[2]] == 0) say += 1.6 * toes(X[l[2]], f, down, scene);
      if (unseen[l[0]] == 0 && unseen[l[1]] == 0 && unseen[l[2]] == 0) {
        V3 a = X[l[2]] - X[l[0]], k = X[l[1]] - X[l[0]]; k = k - a * (dot(k, a) / std::max(1e-6, dot(a, a))); say += .8 * clamp(dot(k, f) / .07, -1, 1);
      }
    }
    return say;
  }

  // 二维检测常把左右认反。人不可能一瞬间转身：反过来更贴合就先换回来，同时累积怀疑；
  // 怀疑来自三处：检测持续说反了，正脸 / 后脑与当前朝向矛盾，脚尖和膝盖的方向与当前朝向矛盾。够多了才真的换边。
  int sides(SFRay *rays, V3 down, double dt, const SFScene &scene) {
    if (face > 5) return 0;                                // 调用者保证左右不会认反（微软的骨架按人跟踪，左右是连贯的）
    double same = 0, swapped = 0; int n = 0, flipped = 0;
    auto cost = [&](int j, const SFRay &r) { double m = norm(miss(r, X[j] + vel[j] * (dt + lag))); return std::min(m * m, .09); };
    for (auto &p : kPairs) if (rays[p[0]].sigma > 0 && rays[p[1]].sigma > 0) {
      same += cost(p[0], rays[p[0]]) + cost(p[1], rays[p[1]]); swapped += cost(p[0], rays[p[1]]) + cost(p[1], rays[p[0]]); n += 2;
    }
    V3 across = X[ShR] - X[ShL]; double side = across.x / std::max(.05, norm(across));   // +1 = 正对相机
    double say = 0;
    if (n >= 4 && std::sqrt(same / n) > .06 && swapped < same * .35) { flipped = 1; say = .25; } else if (n >= 4 && swapped > same * 2) say = -.6;
    // “看得见鼻子眼睛”很可靠；“看不见”可能只是光线暗，分量轻
    if (std::fabs(face) > .5 && std::fabs(side) > .45) say += (face * side < 0 ? 1 : -1) * (face > 0 ? 2.5 : .7);
    say -= posture(down, scene);
    age += dt; if (age < .5) say *= 4;                    // 刚认识这个人，尽快定下来
    doubt = clamp(doubt + say * dt, 0, 1.2);
    if (doubt > 1) {
      for (auto &p : kPairs) { std::swap(X[p[0]], X[p[1]]); std::swap(vel[p[0]], vel[p[1]]); std::swap(drift[p[0]], drift[p[1]]); std::swap(usual[p[0]], usual[p[1]]); std::swap(loose[p[0]], loose[p[1]]); std::swap(unseen[p[0]], unseen[p[1]]); std::swap(astray[p[0]], astray[p[1]]); }
      doubt = 0; return 0;
    }
    if (flipped) for (auto &p : kPairs) std::swap(rays[p[0]], rays[p[1]]);
    // 只有两条腿（或两条手臂）被认反：同样先换回来。连续 0.2 秒都这么说，就交给 recover 去判断谁对。
    constexpr int group[2][2] = {{1, 5}, {6, 9}};   // kPairs 里的肘腕掌指、膝踝脚
    for (int g = 0; g < 2; g++) {
      double a = 0, b = 0; int k = 0;
      for (int i = group[g][0]; i < group[g][1]; i++) { auto &p = kPairs[i]; if (rays[p[0]].sigma <= 0 || rays[p[1]].sigma <= 0) continue; a += cost(p[0], rays[p[0]]) + cost(p[1], rays[p[1]]); b += cost(p[0], rays[p[1]]) + cost(p[1], rays[p[0]]); k += 2; }
      const bool cross = k >= 4 && std::sqrt(a / k) > .08 && b < a * .3;
      half[g] = cross ? half[g] + dt : std::max(0.0, half[g] - dt);
      if (cross && half[g] < .2) for (int i = group[g][0]; i < group[g][1]; i++) std::swap(rays[kPairs[i][0]], rays[kPairs[i][1]]);
    }
    // 一只手被挡住时，检测常把两只手都认到看得见的那只上。同一处不能既是左又是右：去掉离预测远的那个。
    for (int i = 1; i < 9; i++) {
      if (i == 5) continue;
      const J l = kPairs[i][0], h = kPairs[i][1]; SFRay &a = rays[l], &b = rays[h]; if (a.sigma <= 0 || b.sigma <= 0) continue;
      const double z = (X[l].z + X[h].z) * .5, apart = std::hypot(a.dir[0] / a.dir[2] - b.dir[0] / b.dir[2], a.dir[1] / a.dir[2] - b.dir[1] / b.dir[2]) * z, ma = std::sqrt(cost(l, a)), mb = std::sqrt(cost(h, b));
      if (apart < .07 && std::max(ma, mb) > .10 && std::max(ma, mb) > 2 * std::min(ma, mb)) (ma > mb ? a : b).sigma = 0;
    }
    return flipped;
  }

  // 除“运动连续”之外的全部证据
  void build(const SFRay *rays, const SFScene &scene, V3 down, const int (*capN)[3], double gate) {
    System &s = sys; s.clear();
    // 1 身体表面
    const double wp = 1 / (.012 * .012), cut = gate * .45;
    for (const Point &q : pts) {
      if (q.cap < 0) continue;
      const Capsule &c = kCaps[q.cap];
      double gm = 1 / (1 + q.r * q.r / (cut * cut)), w = (c.girth == gTorso ? .5 : 1) * gm * gm * std::min(wp, (part(q) ? 1.5 : 4) / (c.trust * c.trust) / capN[q.cap][part(q)]);
      int v[6], n = 0; double k[6];
      for (int e = 0; e < 2; e++) for (int i = 0; i < 3; i++) {
        double cw = (e ? c.b.w[i] * q.t : c.a.w[i] * (1 - q.t)); if (cw == 0) continue;
        int id = kVar[e ? c.b.j[i] : c.a.j[i]], f = 0; while (f < n && v[f] != id) f++;
        if (f == n) { v[n] = id; k[n++] = 0; }
        k[f] += cw;
      }
      // r = (p - q)·m - R*g；对关节的导数是 -k m，对粗细的导数是 -R
      double R = c.ra + (c.rb - c.ra) * q.t; int gi = SF_LENGTHS + c.girth;
      for (int i = 0; i < n; i++) for (int a = 0; a < 3; a++) {
        double Ji = -k[i] * q.m[a]; int r = v[i] * 3 + a;
        s.g[r] += w * Ji * q.r; s.S[gi][r] += w * Ji * -R;
        for (int j = 0; j < n; j++) for (int b = 0; b < 3; b++) { int o = v[j] * 3 + b; if (o <= r) s.H[r][o] += w * Ji * -k[j] * q.m[b]; }
      }
      s.h[gi] += w * -R * q.r; s.T[gi][gi] += w * R * R;
    }
    // 身体不可能挡在看得见的表面前面：相机看到的点落进了躯干里面，就把躯干往后推
    if (deepN > 8) for (const Point &q : pts) {
      if (q.deep < 0) continue;
      const Capsule &c = kCaps[q.deep]; double e = q.dr + .02, gm = 1 / (1 + e * e / (.12 * .12)), M[3][3]; int v[6], n = 0; double k[6];
      for (int i = 0; i < 2; i++) for (int l = 0; l < 3; l++) {
        double cw = (i ? c.b.w[l] * q.dt : c.a.w[l] * (1 - q.dt)); if (cw == 0) continue;
        int id = kVar[i ? c.b.j[l] : c.a.j[l]], f = 0; while (f < n && v[f] != id) f++;
        if (f == n) { v[n] = id; k[n++] = 0; }
        k[f] -= cw;
      }
      for (int a = 0; a < 3; a++) for (int b = 0; b < 3; b++) M[a][b] = q.dm[a] * q.dm[b];
      addVec(s, v, k, n, q.dm * e, M, gm * std::min(wp, 1 / (.018 * .018) / deepN));
    }
    // 2 二维关键点的视线
    for (int j = 0; j < SF_JOINTS; j++) {
      if (kVar[j] < 0 || rays[j].sigma <= 0) continue;
      const SFRay &r = rays[j]; V3 d{r.dir[0], r.dir[1], r.dir[2]}, e = miss(r, X[j] + vel[j] * lag);
      double si = r.sigma, c = std::max(.05, 3 * si), gm = 1 / (1 + dot(e, e) / (c * c)), w = 5 * gm * gm / (si * si), M[3][3];
      for (int a = 0; a < 3; a++) for (int b = 0; b < 3; b++) M[a][b] = (a == b) - d[a] * d[b];
      int v = kVar[j]; double o = 1; addVec(s, &v, &o, 1, e, M, w);
      if (r.z > .3f) {  // 深度初值只作弱约束，精确深度由表面决定
        double ez = X[j].z - r.z, gz = 1 / (1 + ez * ez / (.12 * .12)), wz = gz * gz / (.07 * .07);
        if (ez > 0) wz *= .1;      // 关节可以在看得见的表面后面（被别的部位挡住）
        s.g[v * 3 + 2] += wz * ez; s.H[v * 3 + 2][v * 3 + 2] += wz;
      }
    }
    // 3 骨长
    for (const Link &l : kLinks) {
      V3 d = X[l.a] - X[l.b]; double n = std::max(norm(d), 1e-6), r = n - l.k * shape[l.len], w = (l.len == HalfShoulder ? .3 : 1) / (l.sigma * l.sigma); V3 u = d * (1 / n);
      int va = kVar[l.a] * 3, vb = kVar[l.b] * 3;
      for (int a = 0; a < 3; a++) {
        s.g[va + a] += w * u[a] * r; s.g[vb + a] -= w * u[a] * r; s.S[l.len][va + a] -= w * u[a] * l.k; s.S[l.len][vb + a] += w * u[a] * l.k;
        for (int b = 0; b < 3; b++) {
          double h = w * u[a] * u[b]; if (b <= a) { s.H[va + a][va + b] += h; s.H[vb + a][vb + b] += h; }
          if (va + a >= vb + b) s.H[va + a][vb + b] -= h; else s.H[vb + b][va + a] -= h;
        }
      }
      s.h[l.len] -= w * l.k * r; s.T[l.len][l.len] += w * l.k * l.k;
    }
    // 4 骨架不能伸进看得见的背景里
    if (outline.good) for (const Probe &q : kProbes) {
      V3 p = X[q.a] * (1 - q.t) + X[q.b] * q.t, g; double d;
      if (!outline.sample(p, d, g)) continue;
      double r = d + q.inside; if (r <= 0 || r > .4) continue;
      double n2 = dot(g, g); if (n2 < .05) continue; g = g * (1 / std::sqrt(n2));
      double M[3][3]; for (int a = 0; a < 3; a++) for (int b = 0; b < 3; b++) M[a][b] = g[a] * g[b];
      int v[2] = {kVar[q.a], kVar[q.b]}; double c[2] = {1 - q.t, q.t}; int from = c[0] == 0, n = (c[0] != 0) + (c[1] != 0);
      addVec(s, v + from, c + from, n, g * r, M, 1 / (.018 * .018) / (1 + r * r / (.12 * .12)));
    }
    // 相机看到的表面和相机之间是空的，手脚不能在那里
    if (outline.fx > 100) for (const Front &q : kFront) {
      V3 p = X[q.a] * (1 - q.t) + X[q.b] * q.t; double x, y; if (!outline.pixel(p, x, y)) continue;
      int near = 0; for (int j = -2; j <= 2; j += 2) for (int i = -2; i <= 2; i += 2) { int m = scene.depth[((int)(y + .5) + j) * 512 + (int)(x + .5) + i]; if (m && (!near || m < near)) near = m; }
      if (!near) continue;
      double r = near * .001 + .5 * q.r * shape[SF_LENGTHS + q.girth] - p.z; if (r <= 0 || r > .35) continue;
      V3 u = unit(p); double M[3][3]; for (int a = 0; a < 3; a++) for (int b = 0; b < 3; b++) M[a][b] = u[a] * u[b];
      int v[2] = {kVar[q.a], kVar[q.b]}; double c[2] = {1 - q.t, q.t}; int from = c[0] == 0, n = (c[0] != 0) + (c[1] != 0);
      addVec(s, v + from, c + from, n, u * -r, M, 1 / (.02 * .02) / std::pow(1 + r * r / (.12 * .12), 2));
    }
    // 两条腿、两只手臂不能占同一个位置。一前一后时，没被看见的那条在后面
    for (auto &q : kApart) {
      const Capsule &A = kCaps[q[0]], &B = kCaps[q[1]]; const J a0 = A.a.j[0], a1 = A.b.j[0], b0 = B.a.j[0], b1 = B.b.j[0];
      V3 d1 = X[a1] - X[a0], d2 = X[b1] - X[b0], r0 = X[a0] - X[b0]; double a = dot(d1, d1), e = dot(d2, d2), f = dot(d2, r0), c = dot(d1, r0), b = dot(d1, d2), den = a * e - b * b;
      double u = den > 1e-9 ? clamp((b * f - c * e) / den, 0, 1) : .5, t = clamp((b * u + f) / std::max(e, 1e-9), 0, 1); u = clamp((b * t - c) / std::max(a, 1e-9), 0, 1);
      V3 pa = X[a0] + d1 * u, pb = X[b0] + d2 * t, gap = pa - pb; double ga = shape[SF_LENGTHS + A.girth], gb = shape[SF_LENGTHS + B.girth], need = .85 * ((A.ra + (A.rb - A.ra) * u) * ga + (B.ra + (B.rb - B.ra) * t) * gb), d = norm(gap);
      if (d >= need) continue;
      const int na = capN[q[0]][0] + capN[q[0]][1] + capN[q[0]][2], nb = capN[q[1]][0] + capN[q[1]][1] + capN[q[1]][2]; V3 look = unit(pa + pb), n = d > .01 ? gap * (1 / d) : look; double now = d;
      if (std::min(na, nb) < .35 * std::max(na, nb) || d <= .01) { n = na < nb ? look : look * -1; now = dot(gap, n); }
      if (now >= need) continue;
      double M[3][3]; for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) M[i][j] = n[i] * n[j];
      int v[4] = {kVar[a0], kVar[a1], kVar[b0], kVar[b1]}; double k[4] = {1 - u, u, t - 1, -t}; addVec(s, v, k, 4, n * (now - need), M, 1 / (.025 * .025));
    }
    // 5 身体结构的弱约束：没有证据时给出合理姿势，有证据时几乎不起作用
    auto relate = [&](std::initializer_list<J> js, std::initializer_list<double> cs, V3 off, double sigma) {
      int v[4]; double c[4]; int n = 0; V3 e = off * -1; auto ci = cs.begin();
      for (J j : js) { v[n] = kVar[j]; c[n] = *ci++; e = e + X[j] * c[n]; n++; }
      addVec(s, v, c, n, e, kEye, 1 / (sigma * sigma));
    };
    V3 up = unit(X[Chest] - X[Base], down * -1), f = front(down);
    relate({Base, HiL, HiR}, {1, -.5, -.5}, {}, .010);
    // 腰最多扭五十来度：胯被抬起的腿挡住时，胯线跟着肩线走
    V3 across = X[ShR] - X[ShL], hips = X[HiR] - X[HiL], flat = unit(across - up * dot(across, up), V3{1, 0, 0}), side = cross(up, flat); hips = hips - up * dot(hips, up);
    double twist = std::atan2(dot(hips, side), dot(hips, flat)), aim = clamp(twist, -.8, .8), wide = 2 * len(HalfHip);
    relate({HiR, HiL}, {1, -1}, (flat * std::cos(aim * .85) + side * std::sin(aim * .85)) * wide + up * dot(X[HiR] - X[HiL], up), std::fabs(twist) > .8 ? .03 : .15);
    relate({Mid, Base, Chest}, {1, -.49, -.51}, {}, .020);
    relate({Chest, ShL, ShR}, {1, -.5, -.5}, up * .03, .022);
    relate({Neck, Chest, Head}, {1, -.69, -.31}, {}, .015);
    relate({Head, Neck}, {1, -1}, up * len(HeadLen), .09);
    const J arm[2][4] = {{ShL, ElL, WrL, TiL}, {ShR, ElR, WrR, TiR}}, leg[2][4] = {{HiL, KnL, AnL, FoL}, {HiR, KnR, AnR, FoR}};
    for (int i = 0; i < 2; i++) {
      relate({arm[i][3], arm[i][2], arm[i][1]}, {1, -1 - len(HandLen) / len(Forearm), len(HandLen) / len(Forearm)}, {}, .07);
      auto lax = [&](J j, double s) { return std::max(.15, s * std::exp(-unseen[j] / .3)); };      // 看不见越久，越当它自然下垂
      relate({arm[i][1], arm[i][0]}, {1, -1}, down * len(UpperArm), lax(arm[i][1], .6)); relate({arm[i][2], arm[i][1]}, {1, -1}, down * len(Forearm), lax(arm[i][2], .6));
      relate({leg[i][1], leg[i][0]}, {1, -1}, down * len(Thigh), lax(leg[i][1], .35)); relate({leg[i][2], leg[i][1]}, {1, -1}, down * len(Shin), lax(leg[i][2], .35));
      const bool ground = std::fabs(scene.floor[1]) > .5f;
      auto height3 = [&](V3 p) { return ground ? scene.floor[0] * p.x + scene.floor[1] * p.y + scene.floor[2] * p.z + scene.floor[3] : 0.0; };
      auto height = [&](J j) { return height3(X[j]); };
      const double air = ramp(.16, .40, height(leg[i][2])); V3 shin = unit(X[leg[i][2]] - X[leg[i][1]], down), g = f; double sure = 0;
      if (ground) {   // 脚边的表面点偏向哪边，脚尖就朝哪边
        V3 c; int n = 0; const V3 an = X[leg[i][2]], other = X[leg[1 - i][2]];
        // 脚面上方是空的；上方还有东西的低处点是裤腿、家具，不看
        const int G = 15; const double cell = .04, top = height(leg[i][2]) + .03; uint8_t tall[G * G] = {}; const V3 ex = unit(V3{1, 0, 0} - down * down.x), ez = unit(V3{0, 0, 1} - down * down.z - ex * dot(ex, V3{0, 0, 1} - down * down.z));
        auto spot = [&](V3 d, int &gx, int &gz) { gx = (int)std::floor(dot(d, ex) / cell + G * .5); gz = (int)std::floor(dot(d, ez) / cell + G * .5); return gx >= 0 && gz >= 0 && gx < G && gz < G; };
        int gx, gz; for (const Point &q : pts) { double h = height3(q.p); if (h > top + .06 && h < top + .40 && spot(q.p - an, gx, gz)) tall[gz * G + gx] = 1; }
        for (const Point &q : pts) { double h = height3(q.p); if (h < .02 || h > top) continue; V3 d = q.p - an, o = q.p - other; if (!spot(d, gx, gz) || tall[gz * G + gx]) continue; d = d - down * dot(d, down); o = o - down * dot(o, down); double r = dot(d, d); if (r < .26 * .26 && r < dot(o, o)) { c = c + d; n++; } }
        if (n >= 8) { V3 v = an * -1; v = unit(v - down * dot(v, down)); c = c * (1.0 / n) - v * .035; double l = norm(c), t = dot(c, f) / std::max(l, 1e-6); sure = ramp(.025, .06, l) * ramp(.1, .5, t) * (1 - air); g = unit(f * (1 - sure) + c * (sure / std::max(l, 1e-6)), f); }
      }
      relate({leg[i][3], leg[i][2]}, {1, -1}, unit((g * .86 + down * .5) * (1 - air) + (shin + f * .45) * air, f) * len(FootLen), .05 + .06 * air - .02 * sure);
      // 脚不会穿过地面
      if (std::fabs(scene.floor[1]) > .5f) for (int k = 2; k < 4; k++) {
        V3 n{scene.floor[0], scene.floor[1], scene.floor[2]}; double h = dot(n, X[leg[i][k]]) + scene.floor[3] - (k == 2 ? .065 : .022);
        if (h < 0) { double M[3][3]; for (int a = 0; a < 3; a++) for (int b = 0; b < 3; b++) M[a][b] = n[a] * n[b]; int v = kVar[leg[i][k]]; double o = 1; addVec(s, &v, &o, 1, n * h, M, 1 / (.012 * .012)); }
      }
    }
  }

  // 用当前这一帧更新身材。sys 里必须是刚 build 好、还没加运动约束的方程。
  // 消去姿势后剩下的就是这一帧对身材的看法；按信息量累积，长时间平均。
  void learn(double gain, double dt) {
    double hx[NX][NX], gx[NX], y[NS][NX];
    for (int i = 0; i < NX; i++) { for (int j = 0; j <= i; j++) hx[i][j] = sys.H[i][j]; hx[i][i] += 1; gx[i] = sys.g[i]; }
    if (!cholesky(&hx[0][0], NX, NX)) return;
    forward(&hx[0][0], NX, NX, gx);
    for (int i = 0; i < NS; i++) { std::memcpy(y[i], sys.S[i], sizeof y[i]); forward(&hx[0][0], NX, NX, y[i]); }
    double keep = std::exp(-dt / 60), sc[NS][NS];
    for (int i = 0; i < NS; i++) for (int j = 0; j < NS; j++) { double v = i == j ? sys.T[i][i] : 0; for (int k = 0; k < NX; k++) v -= y[i][k] * y[j][k]; sc[i][j] = v; }
    for (int i = 0; i < NS; i++) {
      double grad = sys.h[i], b = 0; for (int k = 0; k < NX; k++) grad -= y[i][k] * gx[k];
      for (int j = 0; j < NS; j++) { b += sc[i][j] * shape[j]; acc[i][j] = acc[i][j] * keep + gain * sc[i][j]; }
      accb[i] = accb[i] * keep + gain * (b - grad);
    }
    // 系统误差不会随时间平均掉：acc' = D - D (acc + D)^-1 D，累积再久也不会盖过人体比例的先验
    double m[NS][NS], rhs[NS], post[NS][NS]; for (int i = 0; i < NS; i++) { for (int j = 0; j < NS; j++) m[i][j] = acc[i][j] + (i == j ? bias[i] : 0); rhs[i] = accb[i]; }
    if (!cholesky(&m[0][0], NS, NS)) return;
    forward(&m[0][0], NS, NS, rhs); backward(&m[0][0], NS, NS, rhs);
    for (int j = 0; j < NS; j++) { double e[NS] = {}; e[j] = bias[j]; forward(&m[0][0], NS, NS, e); backward(&m[0][0], NS, NS, e); for (int i = 0; i < NS; i++) post[i][j] = info0[i][j] + (i == j ? bias[i] : 0) - bias[i] * e[i]; }
    double x[NS]; for (int i = 0; i < NS; i++) { x[i] = bias[i] * rhs[i]; for (int j = 0; j < NS; j++) x[i] += info0[i][j] * mean[j]; }
    if (!cholesky(&post[0][0], NS, NS)) return;
    forward(&post[0][0], NS, NS, x); backward(&post[0][0], NS, NS, x);
    for (int i = 0; i < NS; i++) shape[i] = clamp(x[i], mean[i] * .6, mean[i] * 1.5);
    learned++;
  }

  void finish(const SFRay *rays, const V3 *pred, const SFScene &scene, V3 down, double now, double dt, bool fresh, SFResult &out) {
    int capN[NC][3]; match(.055, capN);
    std::vector<double> rs; for (const Point &q : pts) if (q.cap >= 0) rs.push_back(std::fabs(q.r));
    out.points = (int)rs.size(); out.surface = 0;
    if (!rs.empty()) { std::nth_element(rs.begin(), rs.begin() + rs.size() / 2, rs.end()); out.surface = (float)rs[rs.size() / 2]; }
    // 关节误差：sys.H 此刻是完整方程的分解，取逆矩阵对角线
    double sig[SF_JOINTS]; for (double &v : sig) v = .5;
    for (int j = 0; j < SF_JOINTS; j++) if (kVar[j] >= 0) {
      double tr = 0, e[NX];
      for (int a = 0; a < 3; a++) { std::memset(e, 0, sizeof e); e[kVar[j] * 3 + a] = 1; forward(&sys.H[0][0], NX, NX, e); for (double v : e) tr += v * v; }
      sig[j] = std::sqrt(tr);
    }
    int strong = 0; for (int j = 0; j < SF_JOINTS; j++) strong += rays[j].sigma > 0 && rays[j].sigma < .06f;
    if (out.points > 200 && out.surface < .02f && strong >= 8) {   // 证据差的一帧不改身材
      build(rays, scene, down, capN, .055);
      learn(std::max(.03, .3 / (1 + learned / 6.0)), dt);
    }
    for (int j = 0; j < SF_JOINTS; j++) {
      if (kVar[j] < 0) continue;
      int near = 0;
      for (const Point &q : pts) if (q.cap >= 0 && std::fabs(q.r) < .03) {
        const Capsule &c = kCaps[q.cap];
        if ((q.t < .5 && c.a.j[0] == j && c.a.w[0] == 1) || (q.t >= .5 && c.b.j[0] == j && c.b.w[0] == 1)) near++;
      }
      bool ray = rays[j].sigma > 0 && rays[j].sigma < .075f && norm(miss(rays[j], X[j] + vel[j] * lag)) < std::max(.06, 2.5 * rays[j].sigma);
      bool torso = j == Mid || j == Neck, ok = ray || near >= 6 || (torso && out.points > 200);
      double was = unseen[j] > .1 ? .3 : .85;
      V3 v = fresh ? V3{} : (X[j] - (pred[j] - vel[j] * (dt * was))) * (1 / dt); double sp = norm(v); if (sp > 9) v = v * (9 / sp);
      unseen[j] = ok ? 0 : std::min(5.0, unseen[j] + dt);
      out.state[j] = ok ? 2 : 1;
      const double b = .3 + .35 * loose[j]; vel[j] = fresh ? V3{} : vel[j] * (1 - b) + v * b; if (!ok) vel[j] = vel[j] * .7;
    }
    const J hand[2][3] = {{HaL, WrL, TiL}, {HaR, WrR, TiR}};
    for (auto &h : hand) {
      X[h[0]] = X[h[1]] + (X[h[2]] - X[h[1]]) * .45; vel[h[0]] = vel[h[1]] * .55 + vel[h[2]] * .45;
      out.state[h[0]] = std::min(out.state[h[1]], out.state[h[2]]); sig[h[0]] = sig[h[1]];
    }
    for (int j = 0; j < SF_JOINTS; j++) { for (int a = 0; a < 3; a++) { out.position[j][a] = (float)X[j][a]; out.velocity[j][a] = (float)vel[j][a]; } out.sigma[j] = (float)sig[j]; }
    out.state[ThL] = out.state[ThR] = 0;
    for (int i = 0; i < SF_LENGTHS; i++) out.length[i] = (float)shape[i];
    for (int i = 0; i < SF_GIRTHS; i++) out.girth[i] = (float)shape[SF_LENGTHS + i];
    alive = true; time = now;
  }
};

extern "C" {
SFBody *sf_create(void) { return new SFBody(); }
void sf_destroy(SFBody *b) { delete b; }
void sf_reset(SFBody *b) { b->resetAll(); }
int sf_solve(SFBody *b, const SFScene *scene, const SFRay rays[SF_JOINTS], double time, SFResult *out) { return b->solve(*scene, rays, time, *out); }
}
