#include <metal_stdlib>
using namespace metal;

constexpr sampler vlin(filter::linear, address::clamp_to_edge);

struct QuadU {
  float4 rect;    // 画布像素 x0 y0 x1 y1
  float4 canvas;  // 画布宽 高，左右翻转，亮度
  float4 p;       // 深度：近 远（毫米）；红外：白点
  float4 colors[7]; // 6 个人的颜色 + 没有人
};
struct QOut { float4 pos [[position]]; float2 uv; };
vertex QOut quadV(uint i [[vertex_id]], constant QuadU &u [[buffer(0)]]) {
  float2 q = float2(i & 1, i >> 1), px = mix(u.rect.xy, u.rect.zw, q);
  QOut o; o.pos = float4(px / u.canvas.xy * float2(2, -2) + float2(-1, 1), 0, 1);
  o.uv = float2(u.canvas.z > 0.5 ? 1 - q.x : q.x, q.y); return o;
}
fragment float4 quadTexF(QOut i [[stage_in]], constant QuadU &u [[buffer(0)]], texture2d<float> t [[texture(0)]]) {
  float4 c = t.sample(vlin, i.uv); return float4(c.rgb * u.canvas.w, c.a);
}

// 双线性取深度，但不跨越物体边缘；返回 0 = 无效
static float depthAt(texture2d<ushort> t, float2 uv) {
  float2 p = uv * float2(512, 424) - 0.5; int2 b = int2(floor(p)); float2 f = p - float2(b);
  int2 n = clamp(int2(round(p)), int2(0), int2(511, 423)); float z0 = t.read(uint2(n)).r;
  if (z0 == 0) return 0;
  float s = 0, w = 0;
  for (int k = 0; k < 4; k++) {
    int2 q = clamp(b + int2(k & 1, k >> 1), int2(0), int2(511, 423)); float z = t.read(uint2(q)).r;
    float g = ((k & 1) ? f.x : 1 - f.x) * ((k >> 1) ? f.y : 1 - f.y);
    if (z > 0 && abs(z - z0) < 60) { s += z * g; w += g; }
  }
  return w > 0 ? s / w : z0;
}
static float3 spectrum(float t) { // Turbo 色谱的多项式近似
  t = saturate(t); float4 v = float4(1, t, t * t, t * t * t); float2 w = v.zw * v.z;
  return saturate(float3(dot(v, float4(0.13572138, 4.61539260, -42.66032258, 132.13108234)) + dot(w, float2(-152.94239396, 59.28637943)),
                         dot(v, float4(0.09140261, 2.19418839, 4.84296658, -14.18503333)) + dot(w, float2(4.27729857, 2.82956604)),
                         dot(v, float4(0.10667330, 12.64194608, -60.58204836, 110.36276771)) + dot(w, float2(-89.90310912, 27.34824973))));
}
static float relief(texture2d<ushort> t, float2 uv, float z) { // 由相邻深度算出的明暗，让形体更立体
  float2 e = 1.5 / float2(512, 424); float x = depthAt(t, uv + float2(e.x, 0)), y = depthAt(t, uv + float2(0, e.y));
  float dx = x > 0 && abs(x - z) < 80 ? x - z : 0, dy = y > 0 && abs(y - z) < 80 ? y - z : 0;
  float3 n = normalize(float3(-dx, -dy, z * 1.5 / 366 * 1.0)); return 0.55 + 0.45 * saturate(dot(n, normalize(float3(-0.35, -0.45, 0.82))));
}
fragment float4 depthF(QOut i [[stage_in]], constant QuadU &u [[buffer(0)]], texture2d<ushort> t [[texture(0)]]) {
  float z = depthAt(t, i.uv); if (z < 1) return float4(0.03, 0.03, 0.035, 1);
  float k = saturate((z - u.p.x) / (u.p.y - u.p.x)); return float4(spectrum(0.95 - 0.88 * k) * relief(t, i.uv, z), 1);
}
fragment float4 irF(QOut i [[stage_in]], constant QuadU &u [[buffer(0)]], texture2d<float> t [[texture(0)]]) {
  float v = t.sample(vlin, i.uv).r * 65535 / max(u.p.x, 1.0); return float4(float3(pow(saturate(v), 0.55)), 1);
}
fragment float4 indexF(QOut i [[stage_in]], constant QuadU &u [[buffer(0)]], texture2d<ushort> t [[texture(0)]], texture2d<ushort> idx [[texture(1)]]) {
  float z = depthAt(t, i.uv); uint2 p = uint2(clamp(i.uv * float2(512, 424), float2(0), float2(511, 423))); uint k = idx.read(p).r;
  float l = z > 0 ? relief(t, i.uv, z) : 0.8;
  if (k < 6) return float4(u.colors[k].rgb * l, 1);
  return float4(z > 0 ? float3(0.13, 0.135, 0.15) * l : float3(0.03, 0.03, 0.035), 1);
}

// ---- 火柴人：线段和圆都用抗锯齿胶囊 ----
struct Stick { float4 ab; float4 color; float4 r; }; // r：半径，圆环线宽（0 = 实心）
struct SOut { float4 pos [[position]]; float2 px; float4 ab [[flat]]; float4 color [[flat]]; float2 r [[flat]]; };
vertex SOut stickV(uint i [[vertex_id]], uint n [[instance_id]], const device Stick *s [[buffer(0)]], constant float2 &canvas [[buffer(1)]]) {
  Stick k = s[n]; float2 d = k.ab.zw - k.ab.xy; float l = length(d); d = l > 1e-3 ? d / l : float2(1, 0); float2 m = float2(-d.y, d.x); float e = k.r.x + 1.5;
  float2 p = (i & 1 ? k.ab.zw + d * e : k.ab.xy - d * e) + m * ((i >> 1) ? e : -e);
  SOut o; o.pos = float4(p / canvas * float2(2, -2) + float2(-1, 1), 0, 1); o.px = p; o.ab = k.ab; o.color = k.color; o.r = k.r.xy; return o;
}
fragment float4 stickF(SOut i [[stage_in]]) {
  float2 a = i.px - i.ab.xy, b = i.ab.zw - i.ab.xy; float d = length(a - b * saturate(dot(a, b) / max(dot(b, b), 1e-3))) - i.r.x;
  if (i.r.y > 0) d = abs(d + i.r.y * 0.5) - i.r.y * 0.5;
  return float4(i.color.rgb, i.color.a * smoothstep(0.75, -0.75, d));
}

// ---- 三维点云 ----
struct CloudU {
  float4 rot[3];   // 世界 -> 观察者（行向量）
  float4 eye;      // xyz，焦距（画布像素）
  float4 rect;     // 画布区域
  float4 canvas;   // 画布宽高，左右翻转，点大小
  float4 color;    // 彩色相机 fx cx shift_m，是否着彩色
  float4 colors[7];
};
struct POut { float4 pos [[position]]; float size [[point_size]]; float3 color [[flat]]; };
vertex POut cloudV(uint i [[vertex_id]], constant CloudU &u [[buffer(0)]], const device ushort *depth [[buffer(1)]], const device float4 *map [[buffer(2)]],
                   const device uchar *idx [[buffer(3)]], texture2d<float> tex [[texture(0)]]) {
  POut o; float mm = depth[i]; o.size = 0; o.pos = float4(0, 0, -2, 1); o.color = 0; if (mm < 1) return o;
  float4 m = map[i]; float z = mm * 0.001; float3 p = float3(m.x * z, -m.y * z, z) - u.eye.xyz;
  float3 c = float3(dot(u.rot[0].xyz, p), dot(u.rot[1].xyz, p), dot(u.rot[2].xyz, p)); if (c.z < 0.15) return o;
  if (u.canvas.z > 0.5) c.x = -c.x;
  float2 px = (u.rect.xy + u.rect.zw) * 0.5 + float2(c.x, -c.y) * u.eye.w / c.z;
  o.pos = float4(px / u.canvas.xy * float2(2, -2) + float2(-1, 1), saturate(c.z / 12), 1); o.size = max(1.0, u.canvas.w * z / c.z);
  float2 cp = float2((m.z + u.color.z / mm) * u.color.x + u.color.y, m.w) / float2(1920, 1080);
  bool in = all(cp > 0) && all(cp < 1); uint k = idx[i];
  float3 col = in ? tex.sample(vlin, cp, level(0)).rgb : float3(0.12);
  if (u.color.w < 0.5) col = float3(0.35);
  o.color = k < 6 ? mix(col, u.colors[k].rgb, 0.18) * 1.12 : col * 0.42; return o;
}
fragment float4 cloudF(POut i [[stage_in]]) { return float4(i.color, 1); }

// ---- 画布 -> 窗口 ----
vertex QOut presentV(uint i [[vertex_id]], constant float2 &fit [[buffer(0)]]) {
  float2 q = float2(i & 1, i >> 1); QOut o; o.pos = float4((q * 2 - 1) * fit * float2(1, -1), 0, 1); o.uv = q; return o;
}
fragment float4 presentF(QOut i [[stage_in]], texture2d<float> t [[texture(0)]]) {
  constexpr sampler s(filter::linear, address::clamp_to_edge); return float4(t.sample(s, i.uv).rgb, 1);
}
