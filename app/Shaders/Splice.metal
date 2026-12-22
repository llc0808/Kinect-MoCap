#include <metal_stdlib>
using namespace metal;

// 与 Swift 端 SpliceU 逐字段一致
struct SpliceU {
  float4 origin;    // A 骨盆 xy，B 骨盆 xy（彩色像素）
  float4 up;        // A 躯干向上单位向量，B 骨盆向上单位向量
  float4 scale;     // s（A -> 拼接人），A 躯干长 px，拼接人躯干长 px，羽化（躯干单位）
  float4 place;     // 位移 xy，不透明度，下摆阴影强度
  float4 cutA[2];   // 5 列下摆高度（躯干单位，骨盆 = 0，向上为正）
  float4 cutB[2];   // 5 列裤腰高度
  float4 width;     // A 半宽 左 右（A 像素），A 拉伸 左 右
  float4 widthB;    // B 半宽 左 右（像素），B 拉伸 左 右
  float4 pelvisB;   // 裤腰处半宽 左 右（像素），_ _
  float4 armA[6];   // A 左右 前臂 手 指尖 线段 xyxy
  float4 armB[6];
  float4 legB[4];   // B 左大腿 左小腿 右大腿 右小腿
  float4 armR;      // A 前臂 手，B 前臂 手 半径（像素）
  float4 legR;      // 大腿 小腿 半径，_ _
  float4 refPantsA, refArmA, refPantsB, refArmB; // rgb + 可信度
  float4 feet;      // B 左脚 右脚 xyxy
  float4 topA[5];   // A 上衣各列颜色 + 可信度
  float4 topB[5];
};
struct ViewU {
  float4 mode;      // x: 0 同场 1 舞台 2 只有拼接人(评测)；z: 有拼接人；w: 时间
  float4 stage;     // P1 位移 xy，P2 位移 xy
  float4 present;   // P1 P2 是否在场，地面 y（像素），阴影强度
};
struct FuseU { float4 z; float4 floor; float4 cam; }; // 参考深度 mm, 时间混合, 是否有深度, 是否有地面；地面方程；彩色相机 fx fy cx cy

constexpr sampler lin(filter::linear, mip_filter::linear, address::clamp_to_edge);
constant float2 SZ = float2(1920, 1080);

static float cut5(constant float4 *c, float x) { // x: 横向位置 / 躯干长，列距 0.13
  float t = clamp(x / 0.13 + 2.0, 0.0, 4.0); int i = min(3, int(t)); float f = t - i;
  float a = i < 4 ? c[0][i] : c[1][0], b = i + 1 < 4 ? c[0][i + 1] : c[1][0];
  f = f * f * (3 - 2 * f); return mix(a, b, f);
}
static float segDist(float2 p, float4 s) {
  if (s.z < -9000) return 1e5;
  float2 a = p - s.xy, b = s.zw - s.xy; return length(a - b * saturate(dot(a, b) / max(dot(b, b), 1e-3)));
}

// ---- 遮罩融合：Vision 低清遮罩 + Kinect 深度 + 时间稳定 ----
kernel void maskFuse(texture2d<float> mask [[texture(0)]], texture2d<ushort> depth [[texture(1)]], texture2d<float> prev [[texture(2)]],
                     texture2d<float, access::write> out [[texture(3)]], constant FuseU &u [[buffer(0)]], uint2 id [[thread_position_in_grid]]) {
  float2 uv = (float2(id) + 0.5) / float2(out.get_width(), out.get_height());
  float m = mask.sample(lin, uv).r;
  if (u.z.z > 0.5) {
    float z = float(depth.read(id).r);
    if (z > 0) {
      float same = 1 - smoothstep(520.0, 760.0, abs(z - u.z.x));
      float unsure = 1 - abs(2 * m - 1);              // 遮罩拿不准的地方更相信深度
      if (u.z.w > 0.5) {                                // 脚边的地板和脚深度几乎一样：贴地 5 厘米内深度不作数
        float2 px = (float2(id) + 0.5) * 4; float zm = z * 0.001;
        float3 P = float3((px.x - u.cam.z) / u.cam.x * zm, -(px.y - u.cam.w) / u.cam.y * zm, zm);
        float up = dot(u.floor.xyz, P) + u.floor.w; unsure *= smoothstep(0.03, 0.08, up);
        m = mix(smoothstep(0.75, 1.0, m), m, smoothstep(0.005, 0.035, up)); // 贴地处只留遮罩很确定的（鞋），两脚间的地板去掉
      }
      m = mix(m, same, 0.65 * unsure);
      if (same < 0.01) m *= 0.12;                       // 明显在身后很远：不是这个人
    }
  }
  float p = prev.read(id).r;
  float k = mix(u.z.y, 1.0, smoothstep(0.12, 0.5, abs(m - p))); // 小抖动压住，大运动立即跟上
  out.write(float4(mix(p, m, k), 0, 0, 1), id);
}

kernel void downsample4(texture2d<float> src [[texture(0)]], texture2d<float, access::write> out [[texture(1)]], uint2 id [[thread_position_in_grid]]) {
  float2 px = 1.0 / SZ, uv = (float2(id) * 4 + 2) * px; float4 c = 0;
  for (int y = -1; y <= 1; y += 2) for (int x = -1; x <= 1; x += 2) c += src.sample(lin, uv + float2(x, y) * px);
  out.write(c * 0.25, id);
}

// ---- 干净前景：只留遮罩内部的颜色并预乘，生成 mip 后可向外扩散，去掉边缘沾上的背景色 ----
kernel void foreground(texture2d<float> color [[texture(0)]], texture2d<float> mask [[texture(1)]], texture2d<float, access::write> out [[texture(2)]],
                       uint2 id [[thread_position_in_grid]]) {
  float2 uv = (float2(id) + 0.5) / float2(out.get_width(), out.get_height());
  float w = smoothstep(0.80, 0.97, mask.sample(lin, uv).r);
  out.write(float4(color.sample(lin, uv).rgb * w, w), id);
}

static float armness(float3 c, float4 arm, float4 pants) { // 颜色更像手臂还是更像裤子
  float conf = min(arm.w, pants.w); if (conf < 0.05) return 0.5;
  float a = distance(c, arm.rgb), p = distance(c, pants.rgb);
  return mix(0.5, saturate(0.5 + (p - a) * 3.5), conf);
}

// 接缝附近按颜色再确认一次：像裤子(1) 还是像上衣(0)
static float pantsness(float3 c, constant float4 *top, float x, float4 pants) {
  float t = clamp(x / 0.13 + 2.0, 0.0, 4.0); int i = min(3, int(t)); float4 tc = mix(top[i], top[i + 1], t - i);
  float gap = distance(tc.rgb, pants.rgb), conf = min(tc.w, pants.w) * smoothstep(0.10, 0.22, gap);
  if (conf < 0.02) return 0.5;
  return mix(0.5, saturate(0.5 + (distance(c, tc.rgb) - distance(c, pants.rgb)) / max(gap, 0.05) * 0.9), conf);
}

// B 的裤子颜色源：排除手臂、裤腰以上，供补洞和向上延伸
kernel void pantsSource(texture2d<float> color [[texture(0)]], texture2d<float> mask [[texture(1)]], texture2d<float, access::write> out [[texture(2)]],
                        constant SpliceU &u [[buffer(0)]], uint2 id [[thread_position_in_grid]]) {
  float2 uv = (float2(id) + 0.5) / float2(out.get_width(), out.get_height()), q = uv * SZ;
  float w = smoothstep(0.80, 0.97, mask.sample(lin, uv).r); float3 c = color.sample(lin, uv).rgb;
  float2 r = q - u.origin.zw, up = u.up.zw, rt = float2(-up.y, up.x); float L = u.scale.z;
  float v = dot(r, up) / L, x = dot(r, rt) / L;
  w *= 1 - smoothstep(-0.035, -0.015, v - cut5(u.cutB, x));
  w *= smoothstep(0.30, 0.55, pantsness(c, u.topB, x, u.refPantsB) + 0.06 * step(v, -0.55)); // 垂到裤腰以下的上衣不算裤子
  float d = 1e5; for (int i = 0; i < 6; i++) d = min(d, segDist(q, u.armB[i]) - (i % 3 == 0 ? u.armR.z : u.armR.w));
  float in = 1 - smoothstep(0.0, 6.0, d);
  w *= 1 - in * smoothstep(0.40, 0.60, armness(c, u.refArmB, u.refPantsB) + 0.05);
  out.write(float4(c * w, w), id);
}

static float3 pull(texture2d<float> t, float2 uv, float start) { // 由近及远找到有效颜色
  float4 acc = 0;
  for (float l = start; l <= 7; l += 1) { float4 s = t.sample(lin, uv, level(l)); acc += s * (1 - acc.a); if (acc.a > 0.98) break; }
  return acc.rgb / max(acc.a, 1e-3);
}
static float3 cleanColor(texture2d<float> color, texture2d<float> fg, float2 uv, float m) {
  float3 c = color.sample(lin, uv).rgb; if (m > 0.97) return c;
  float4 acc = 0; for (int l = 0; l <= 3; l++) { float4 s = fg.sample(lin, uv, level(float(l))); acc += s * (1 - acc.a); }
  // 附近找得到可靠的内部颜色才替换；离得远（例如整只深色鞋都拿不准）就保留原色
  return mix(c, acc.rgb / max(acc.a, 1e-3), smoothstep(0.10, 0.45, acc.a) * (1 - smoothstep(0.80, 0.97, m)));
}
static float edge(float m) { return smoothstep(0.30, 0.78, m); }

struct Layer { float3 c; float a; };


// 拼接人：q 为拼接人空间（与 B 的原始像素对齐）
static Layer splice(float2 q, constant SpliceU &u, texture2d<float> color, texture2d<float> mA, texture2d<float> mB, texture2d<float> fA, texture2d<float> pants) {
  float L = u.scale.z, s = u.scale.x, LA = u.scale.y, fe = u.scale.w;
  // ---- 上半身：在 A 的画面里取样 ----
  float2 ua = u.up.xy, ra = float2(-ua.y, ua.x), pr = (q - u.origin.zw) / s;
  float va = dot(pr, ua) / LA, xa = dot(pr, ra);
  float hem = cut5(u.cutA, xa / LA);
  float near = 1 - smoothstep(0.0, 0.75, va - hem);              // 靠近接缝才变形，胸口以上不动
  float h = xa < 0 ? u.width.x : u.width.y, f = mix(1.0, xa < 0 ? u.width.z : u.width.w, near);
  float xs = abs(xa) <= h * f ? xa / f : xa - sign(xa) * h * (f - 1);
  float2 pa = u.origin.xy + ua * va * LA + ra * xs, uvA = pa / SZ;
  float inA = all(uvA > 0) && all(uvA < 1) ? 1.0 : 0.0, ma = mA.sample(lin, uvA).r * inA;
  float body = smoothstep(hem - fe, hem + fe, va);
  float3 ca = cleanColor(color, fA, uvA, ma);
  float dA = 1e5; for (int i = 0; i < 6; i++) dA = min(dA, segDist(pa, u.armA[i]) - (i % 3 == 0 ? u.armR.x : u.armR.y));
  float arm = (1 - smoothstep(-1.0, 5.0, dA)) * smoothstep(0.38, 0.62, armness(ca, u.refArmA, u.refPantsA));
  // 下摆上方一小段里明显是 A 裤子颜色的像素不要（两侧胯部常会露出来）
  body *= 1 - smoothstep(0.66, 0.86, pantsness(ca, u.topA, xa / LA, u.refPantsA)) * (1 - smoothstep(0.10, 0.20, va - hem)) * (1 - arm);
  float aUp = edge(ma) * max(body, arm);

  // ---- 下半身：在 B 的画面里取样 ----
  float2 ub = u.up.zw, rb = float2(-ub.y, ub.x), r = q - u.origin.zw;
  float vb = dot(r, ub) / L, xb = dot(r, rb);
  float belt = cut5(u.cutB, xb / L), top = hem + 0.10;
  float nb = smoothstep(hem - 0.60, hem, vb), hb = xb < 0 ? u.widthB.x : u.widthB.y, fb = mix(1.0, xb < 0 ? u.widthB.z : u.widthB.w, nb);
  float xq = abs(xb) <= hb * fb ? xb / fb : xb - sign(xb) * hb * (fb - 1);
  float2 qb = u.origin.zw + ub * vb * L + rb * xq, uvB = qb / SZ;
  float mb = mB.sample(lin, uvB).r * (all(uvB > 0) && all(uvB < 1) ? 1.0 : 0.0);
  float aLow = edge(mb) * (1 - smoothstep(top - 0.05, top, vb)); float3 cb;
  float above = vb - (belt - 0.03);
  float3 c0 = color.sample(lin, uvB).rgb;
  float dB = 1e5; for (int i = 0; i < 6; i++) dB = min(dB, segDist(qb, u.armB[i]) - (i % 3 == 0 ? u.armR.z : u.armR.w));
  float isArm = armness(c0, u.refArmB, u.refPantsB);
  float rm = (1 - smoothstep(0.0, 6.0, dB)) * smoothstep(0.40, 0.60, isArm + 0.05);
  float leg = 1e5; for (int i = 0; i < 4; i++) leg = min(leg, segDist(qb, u.legB[i]) - (i % 2 == 0 ? u.legR.x : u.legR.y));
  float inLeg = 1 - smoothstep(-4.0, 4.0, leg);
  // 腿轮廓以外、手附近的像素一律去掉（除非明确是裤子颜色），不留手的描边
  float halo = (1 - smoothstep(0.09, 0.15, dB / L)) * (1 - inLeg) * max(smoothstep(0.08, 0.16, distance(c0, u.refPantsB.rgb)), 1 - smoothstep(0.86, 0.97, mb));
  if (above > 0) {
    // 裤腰比 A 的下摆低：把裤子向上镜像延伸，填满两者之间
    float2 qs = qb - ub * (2 * above + 0.01) * L;
    cb = pull(pants, qs / SZ, 0);
    float hw = (xb < 0 ? u.pelvisB.x : u.pelvisB.y) * (1 - 0.18 * saturate(above / 0.45));
    float shape = 1 - smoothstep(hw - 3, hw + 3, abs(xb));
    aLow = edge(mb) * shape * (1 - smoothstep(top - 0.05, top, vb));
    c0 = cb;
  } else {
    cb = mix(pull(pants, uvB, 0), c0, smoothstep(0.80, 0.97, mb));
    float shirt = (1 - smoothstep(0.14, 0.34, pantsness(c0, u.topB, xb / L, u.refPantsB))) * (1 - smoothstep(0.40, 0.55, -above));
    cb = mix(cb, pull(pants, uvB, 1), max(rm, shirt));
    aLow *= mix(1.0, inLeg, rm) * (1 - halo);
  }
  // A 的下摆在裤子上投下的一道软阴影，让两层衣服真正“叠”在一起
  float2 ph = pa + ua * (hem - va + 0.05) * LA;
  float sh = exp(-max(0.0, hem - vb) / 0.045) * step(vb, hem + 0.02) * edge(mA.sample(lin, ph / SZ).r);
  cb *= 1 - u.place.w * sh;
  Layer o; o.a = aUp + aLow * (1 - aUp); o.c = (ca * aUp + cb * aLow * (1 - aUp)) / max(o.a, 1e-4); return o;
}

static float3 stageBackground(float2 d, float floorY) {
  float2 uv = d / SZ; float3 c = mix(float3(0.030, 0.032, 0.038), float3(0.075, 0.078, 0.088), smoothstep(0.0, 1.0, uv.y));
  float2 e = (d - float2(960, floorY)) / float2(1150, 190); c += float3(0.085, 0.082, 0.078) * exp(-dot(e, e));
  return c;
}
static float footShadow(float2 q, float4 feet, float L) {
  float k = 0; for (int i = 0; i < 2; i++) { float2 f = i == 0 ? feet.xy : feet.zw; if (f.x < -9000) continue;
    float2 e = (q - f) / float2(0.26 * L, 0.060 * L); k = max(k, exp(-dot(e, e))); }
  float2 m = (feet.xy + feet.zw) * 0.5, e = (q - m) / float2(0.62 * L, 0.14 * L); return max(k, 0.55 * exp(-dot(e, e)));
}

kernel void compose(texture2d<float> live [[texture(0)]], texture2d<float> color [[texture(1)]],
                    texture2d<float> mA [[texture(2)]], texture2d<float> mB [[texture(3)]], texture2d<float> fA [[texture(4)]], texture2d<float> pants [[texture(5)]],
                    texture2d<float> m1 [[texture(6)]], texture2d<float> m2 [[texture(7)]], texture2d<float> f1 [[texture(8)]], texture2d<float> f2 [[texture(9)]],
                    texture2d<float, access::write> out [[texture(10)]], texture2d<float, access::write> matte [[texture(11)]],
                    constant SpliceU &u [[buffer(0)]], constant ViewU &w [[buffer(1)]], uint2 id [[thread_position_in_grid]]) {
  float2 d = float2(id) + 0.5;
  float3 c; int mode = int(w.mode.x + 0.5);
  if (mode == 0) c = live.sample(lin, d / SZ).rgb;
  else if (mode == 1) {
    c = stageBackground(d, w.present.z);
    for (int k = 0; k < 2; k++) {
      if (w.present[k] < 0.5) continue;
      float2 q = d - (k == 0 ? w.stage.xy : w.stage.zw), uv = q / SZ; if (any(uv < 0) || any(uv > 1)) continue;
      float m = k == 0 ? m1.sample(lin, uv).r : m2.sample(lin, uv).r; if (m < 0.02) continue;
      float3 p = k == 0 ? cleanColor(live, f1, uv, m) : cleanColor(live, f2, uv, m); c = mix(c, p, edge(m));
    }
  } else c = float3(0.42, 0.43, 0.44);
  float a = 0;
  if (w.mode.z > 0.5) {
    float2 q = d - u.place.xy;
    c *= 1 - w.present.w * u.place.z * footShadow(q, u.feet, u.scale.z);
    if (w.mode.w > 0.5) {                                          // 一位舞者控制两个：整个人原样复制
      float2 uv = q / SZ; float m = any(uv < 0) || any(uv > 1) ? 0 : mA.sample(lin, uv).r;
      if (m > 0.02) { a = edge(m) * u.place.z; c = mix(c, cleanColor(color, fA, uv, m), a); }
    } else { Layer l = splice(q, u, color, mA, mB, fA, pants); a = l.a * u.place.z; c = mix(c, l.c, a); }
  }
  out.write(float4(c, 1), id);
  if (!is_null_texture(matte)) matte.write(float4(a, 0, 0, 1), id);
}

