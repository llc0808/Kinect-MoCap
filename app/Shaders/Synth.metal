#include <metal_stdlib>
using namespace metal;

// 虚拟双人场景：用有向距离场画两个穿衣服的人和一个房间。只用于演示和自动测试。
struct Prim {
  float4 a;      // xyz 起点, w 半径
  float4 b;      // xyz 终点, w 半径
  float4 f;      // xyz 压扁方向, w 压扁倍数（>=1，越大越扁）
  int4 m;        // x 材质, y 人, z 融合组, w 保留
};
struct SynthU {
  float4 cam;    // fx fy cx cy
  float4 origin; // 相机位置
  float4 size;   // w h  noise  seed
  int4 count;    // 图元数 人数 模式(0 彩色 1 深度)
  float4 bound[6]; // 每个人的包围球
  int4 range[6];   // 每个人的图元区间
  float4 floorY;   // x 地面 y, y 后墙 z
  float4 colors[48]; // 人*8 + 材质
};

static float hash21(float2 p) { p = fract(p * float2(123.34, 456.21)); p += dot(p, p + 45.32); return fract(p.x * p.y); }
static float noise2(float2 p) {
  float2 i = floor(p), f = fract(p); f = f * f * (3 - 2 * f);
  return mix(mix(hash21(i), hash21(i + float2(1, 0)), f.x), mix(hash21(i + float2(0, 1)), hash21(i + 1), f.x), f.y);
}
static float smin(float a, float b, float k) { float h = max(k - abs(a - b), 0.0) / k; return min(a, b) - h * h * k * 0.25; }

static float primDist(float3 p, constant Prim &q) {
  float3 pa = p - q.a.xyz, ba = q.b.xyz - q.a.xyz;
  float s = q.f.w;
  if (s > 1.001) { pa += q.f.xyz * (dot(pa, q.f.xyz) * (s - 1)); ba += q.f.xyz * (dot(ba, q.f.xyz) * (s - 1)); }
  float h = saturate(dot(pa, ba) / max(dot(ba, ba), 1e-6));
  float d = length(pa - ba * h) - mix(q.a.w, q.b.w, h);
  return s > 1.001 ? d / s : d;
}

static float bodyDist(float3 p, constant Prim *prims, int2 range, thread int *mat) {
  float d = 1e3, best = 1e3; int m = 0;
  // 同一融合组内平滑连接（皮肤连皮肤、衣服连衣服），组间取最近
  float g[4] = {1e3, 1e3, 1e3, 1e3};
  for (int i = range.x; i < range.y; i++) {
    float e = primDist(p, prims[i]);
    int k = prims[i].m.z & 3;
    g[k] = smin(g[k], e, k == 3 ? 0.006 : 0.045);
    if (e < best) { best = e; m = i; }
  }
  for (int k = 0; k < 4; k++) d = min(d, g[k]);
  if (mat) *mat = m;
  return d;
}

static bool march(float3 ro, float3 rd, constant SynthU &u, constant Prim *prims, thread float &tHit, thread int &who) {
  tHit = 1e3; who = -1;
  for (int k = 0; k < u.count.y; k++) {
    float3 oc = ro - u.bound[k].xyz; float b = dot(oc, rd), c = dot(oc, oc) - u.bound[k].w * u.bound[k].w;
    float disc = b * b - c; if (disc < 0) continue;
    float t = max(0.05, -b - sqrt(disc)), t1 = -b + sqrt(disc);
    for (int i = 0; i < 72 && t < t1 && t < tHit; i++) {
      float d = bodyDist(ro + rd * t, prims, u.range[k].xy, nullptr);
      if (d < 0.0012) { tHit = t; who = k; break; }
      t += d * 0.92;
    }
  }
  return who >= 0;
}

static float3 roomColor(float3 p, float3 rd, constant SynthU &u, bool isFloor) {
  if (isFloor) {
    float plank = floor(p.x / 0.14); float2 q = float2(p.x / 0.14, p.z * 0.8 + hash21(float2(plank, 3)) * 7);
    float g = noise2(float2(q.x * 9, q.y * 2)) * 0.5 + noise2(float2(q.x * 30, q.y * 3)) * 0.3;
    float3 c = mix(float3(0.50, 0.40, 0.30), float3(0.66, 0.55, 0.43), g + 0.25 * hash21(float2(plank, floor(q.y))));
    float seam = smoothstep(0.0, 0.03, abs(fract(q.x) - 0.5) - 0.47); c *= 1 - 0.35 * seam;
    float ao = 1; for (int k = 0; k < u.count.y; k++) { float2 d = (p.xz - u.bound[k].xz) / float2(0.34, 0.26); ao *= 1 - 0.55 * exp(-dot(d, d)); }
    return c * ao * (1.05 - 0.09 * p.z);
  }
  float3 c = float3(0.74, 0.75, 0.74) * (0.98 - 0.10 * abs(p.x + 0.8)) + 0.012 * (noise2(p.xy * 60) - 0.5);
  float y = p.y - u.floorY.x;
  if (y < 0.10) c = float3(0.88);
  float2 a = abs(p.xy - float2(-0.1, u.floorY.x + 1.75)) - float2(0.36, 0.26);
  if (max(a.x, a.y) < 0) c = mix(float3(0.23, 0.33, 0.42), float3(0.80, 0.62, 0.40), smoothstep(-0.2, 0.2, p.y - u.floorY.x - 1.75 + 0.1 * sin(p.x * 9)));
  else if (max(a.x, a.y) < 0.025) c = float3(0.12);
  return c;
}

kernel void synthColor(texture2d<float, access::write> out [[texture(0)]], constant SynthU &u [[buffer(0)]],
                       constant Prim *prims [[buffer(1)]], uint2 id [[thread_position_in_grid]]) {
  float2 px = float2(id);
  float3 ro = u.origin.xyz, rd = normalize(float3((px.x - u.cam.z) / u.cam.x, -(px.y - u.cam.w) / u.cam.y, 1));
  float tf = rd.y < -1e-4 ? (u.floorY.x - ro.y) / rd.y : 1e3, tw = (u.floorY.y - ro.z) / rd.z;
  float t; int who; float3 col;
  if (march(ro, rd, u, prims, t, who) && t < min(tf, tw)) {
    float3 p = ro + rd * t; int mi; bodyDist(p, prims, u.range[who].xy, &mi);
    float2 e = float2(0.0015, 0); int2 r = u.range[who].xy;
    float3 n = normalize(float3(bodyDist(p + e.xyy, prims, r, nullptr) - bodyDist(p - e.xyy, prims, r, nullptr),
                                bodyDist(p + e.yxy, prims, r, nullptr) - bodyDist(p - e.yxy, prims, r, nullptr),
                                bodyDist(p + e.yyx, prims, r, nullptr) - bodyDist(p - e.yyx, prims, r, nullptr)));
    int mat = prims[mi].m.x; float3 base = u.colors[who * 8 + mat].rgb;
    if (mat == 1 || mat == 2) { // 布料：褶皱和织纹
      float w = noise2(float2(p.x * 11 + p.y * 5, p.y * 17)) + 0.5 * noise2(float2(p.x * 25, p.y * 31 + p.x * 9));
      n = normalize(n + 0.30 * (float3(w, noise2(p.yx * 19), 0.7) - 0.7)); base *= 0.88 + 0.2 * w;
      base *= 0.97 + 0.06 * hash21(floor(p.xy * 450));
    }
    if (mat == 4) base *= 0.7 + 0.5 * noise2(float2(p.x * 160, p.y * 14));
    float3 L = normalize(float3(-0.5, 0.9, -0.75)), F = normalize(float3(0.8, 0.25, -0.5));
    float ao = 1; for (int i = 1; i <= 3; i++) { float h = 0.035 * i; ao -= (h - min(h, bodyDist(p + n * h, prims, r, nullptr))) * (3.2 / i); }
    float sh = 1; { float s = 0.03; for (int i = 0; i < 14; i++) { float d = bodyDist(p + n * 0.01 + L * s, prims, r, nullptr); sh = min(sh, 9 * d / s); s += max(d, 0.02); if (sh < 0.02 || s > 0.8) break; } sh = saturate(sh); }
    float dif = saturate(dot(n, L)) * mix(0.35, 1.0, sh), fil = saturate(dot(n, F));
    float rim = pow(1 - saturate(dot(n, -rd)), 3.0);
    float spec = (mat == 0 || mat == 3) ? 0.12 * pow(saturate(dot(reflect(rd, n), L)), 18) : 0.0;
    col = base * (0.34 + 0.80 * dif + 0.20 * fil) * saturate(ao) + spec + base * 0.10 * rim;
    if (mat == 0) col += float3(0.05, 0.012, 0.0) * (1 - dif);
  } else {
    bool fl = tf < tw; float3 p = ro + rd * min(tf, tw); col = roomColor(p, rd, u, fl) * 0.92;
  }
  float g = (hash21(px + u.size.w * 17.0) - 0.5) * 0.022;
  col = pow(saturate(col + g), 1.0 / 1.12);
  out.write(float4(col, 1), id);
}

// 深度 + 人物编号（来自深度相机视角）。out.x = 米, out.y = 编号
kernel void synthDepth(device float2 *out [[buffer(2)]], constant SynthU &u [[buffer(0)]],
                       constant Prim *prims [[buffer(1)]], uint2 id [[thread_position_in_grid]]) {
  float2 px = float2(id); float3 ro = u.origin.xyz;
  float3 dir = float3((px.x - u.cam.z) / u.cam.x, -(px.y - u.cam.w) / u.cam.y, 1); float L = length(dir); float3 rd = dir / L;
  float tf = rd.y < -1e-4 ? (u.floorY.x - ro.y) / rd.y : 1e3, tw = (u.floorY.y - ro.z) / rd.z;
  float t; int who; float z; float label = 0;
  if (march(ro, rd, u, prims, t, who) && t < min(tf, tw)) { z = t / L; label = who + 1; } else z = min(tf, tw) / L;
  z += (hash21(px + u.size.w * 31.0) - 0.5) * 0.003 * z;
  out[id.y * uint(u.size.x) + id.x] = float2(z, label);
}
