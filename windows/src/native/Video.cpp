// 把画面写成 MP4（H.264），用 Windows 自带的 Media Foundation。单独编成 KinectVideo.dll：没有媒体功能的 Windows 只是不能录视频。
// mv_nv12 不碰系统，Mac 上也能编译，用来和 ffmpeg 对比。
#include "Export.h"
#include <stddef.h>

// BGRA → NV12，BT.709 有限范围（Y 16–235，UV 16–240）。色度取 2x2 四个像素的平均。w、h 必须是偶数
static inline int Q(double v) { return (int)(v * 65536 + (v < 0 ? -0.5 : 0.5)); }
KC_API void mv_nv12(const uint8_t *bgra, int w, int h, uint8_t *y, uint8_t *uv) {
  const double kr = 0.2126, kb = 0.0722, kg = 1 - kr - kb, sy = 219.0 / 255, sc = 224.0 / 255;
  const int yr = Q(sy * kr), yg = Q(sy * kg), yb = Q(sy * kb);
  const int ur = Q(-sc * kr / (2 * (1 - kb))), ug = Q(-sc * kg / (2 * (1 - kb))), ub = Q(sc / 2);
  const int vr = Q(sc / 2), vg = Q(-sc * kg / (2 * (1 - kr))), vb = Q(-sc * kb / (2 * (1 - kr)));
  for (int r = 0; r < h; r += 2) {
    const uint8_t *a = bgra + (size_t)r * w * 4, *b = a + (size_t)w * 4;
    uint8_t *ya = y + (size_t)r * w, *yb2 = ya + w, *c = uv + (size_t)(r / 2) * w;
    for (int x = 0; x < w; x += 2) {
      const uint8_t *p[4] = {a + x * 4, a + x * 4 + 4, b + x * 4, b + x * 4 + 4};
      uint8_t *o[4] = {ya + x, ya + x + 1, yb2 + x, yb2 + x + 1};
      int sb = 0, sg = 0, sr = 0;
      for (int k = 0; k < 4; k++) {
        int B = p[k][0], G = p[k][1], R = p[k][2];
        *o[k] = (uint8_t)(((16 << 16) + 32768 + yr * R + yg * G + yb * B) >> 16);
        sb += B; sg += G; sr += R;
      }
      // 四个像素之和，所以多右移 2 位
      c[x] = (uint8_t)(((128 << 18) + (1 << 17) + ur * sr + ug * sg + ub * sb) >> 18);
      c[x + 1] = (uint8_t)(((128 << 18) + (1 << 17) + vr * sr + vg * sg + vb * sb) >> 18);
    }
  }
}

#ifdef _WIN32
#ifndef _WIN32_WINNT
#define _WIN32_WINNT 0x0A00
#endif
#include <initguid.h>
#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <mferror.h>
#include <codecapi.h>
#include <stdlib.h>
#include <wchar.h>
#include <new>

namespace {
struct Video {
  IMFSinkWriter *writer = nullptr;
  DWORD stream = 0, thread = 0;
  IMFSample *held = nullptr;                 // 晚写一张：等下一张来了才知道这一张显示多久
  LONGLONG heldAt = 0;
  wchar_t *path = nullptr;
  int w = 0, h = 0, bitrate = 0, written = 0;
  bool hardware = false;                     // 正在用显卡的编码器
  bool com = false, mf = false;
};

void Release(IUnknown *u) { if (u) u->Release(); }

// 画面的颜色约定：BT.709、有限范围。输入和输出都写上，编码器才会在视频里注明，播放器的颜色才对
HRESULT Colors(IMFMediaType *t) {
  HRESULT hr = t->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709);
  if (SUCCEEDED(hr)) hr = t->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235);
  if (SUCCEEDED(hr)) hr = t->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT709);
  if (SUCCEEDED(hr)) hr = t->SetUINT32(MF_MT_TRANSFER_FUNCTION, MFVideoTransFunc_709);
  return hr;
}

HRESULT Shape(IMFMediaType *t, const GUID &sub, int w, int h) {
  HRESULT hr = t->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
  if (SUCCEEDED(hr)) hr = t->SetGUID(MF_MT_SUBTYPE, sub);
  if (SUCCEEDED(hr)) hr = t->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
  if (SUCCEEDED(hr)) hr = MFSetAttributeSize(t, MF_MT_FRAME_SIZE, (UINT32)w, (UINT32)h);
  if (SUCCEEDED(hr)) hr = MFSetAttributeRatio(t, MF_MT_FRAME_RATE, 30, 1);      // 只是标称值，每张的时间另外给
  if (SUCCEEDED(hr)) hr = MFSetAttributeRatio(t, MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
  if (SUCCEEDED(hr)) hr = Colors(t);
  return hr;
}

HRESULT Make(const wchar_t *path, int w, int h, int bitrate, bool hardware, IMFSinkWriter **out, DWORD *stream) {
  IMFAttributes *a = nullptr; IMFSinkWriter *wr = nullptr; IMFMediaType *o = nullptr, *i = nullptr;
  HRESULT hr = MFCreateAttributes(&a, 2);
  if (SUCCEEDED(hr)) hr = a->SetGUID(MF_TRANSCODE_CONTAINERTYPE, MFTranscodeContainerType_MPEG4);
  if (SUCCEEDED(hr)) hr = a->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, hardware ? TRUE : FALSE);
  if (SUCCEEDED(hr)) hr = MFCreateSinkWriterFromURL(path, nullptr, a, &wr);
  if (SUCCEEDED(hr)) hr = MFCreateMediaType(&o);
  if (SUCCEEDED(hr)) hr = Shape(o, MFVideoFormat_H264, w, h);
  if (SUCCEEDED(hr)) hr = o->SetUINT32(MF_MT_AVG_BITRATE, (UINT32)bitrate);
  if (SUCCEEDED(hr)) hr = o->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Main);
  if (SUCCEEDED(hr)) hr = o->SetUINT32(MF_MT_MAX_KEYFRAME_SPACING, 60);            // 约 2 秒一个完整画面，拖动进度条才跟手
  if (SUCCEEDED(hr)) hr = wr->AddStream(o, stream);
  if (SUCCEEDED(hr)) hr = MFCreateMediaType(&i);
  if (SUCCEEDED(hr)) hr = Shape(i, MFVideoFormat_NV12, w, h);
  if (SUCCEEDED(hr)) hr = i->SetUINT32(MF_MT_DEFAULT_STRIDE, (UINT32)w);          // 正数：第一行在上
  if (SUCCEEDED(hr)) hr = wr->SetInputMediaType(*stream, i, nullptr);
  if (SUCCEEDED(hr)) hr = wr->BeginWriting();
  Release(a); Release(o); Release(i);
  if (SUCCEEDED(hr)) *out = wr; else Release(wr);
  return hr;
}

// 用系统自带的软件编码打开文件
HRESULT Software(Video *v) {
  HRESULT hr = E_FAIL;
  Release(v->writer); v->writer = nullptr; v->hardware = false;
  for (int i = 0; i < 20; i++) {
    hr = Make(v->path, v->w, v->h, v->bitrate, false, &v->writer, &v->stream);
    if (hr != HRESULT_FROM_WIN32(ERROR_SHARING_VIOLATION)) break;
    Sleep(50);                               // 上一次打开的文件还没有完全关上，稍等再试
  }
  return hr;
}

// 一张画面。同一块内存可以给两张用
HRESULT Sample(IMFMediaBuffer *b, LONGLONG at, IMFSample **out) {
  IMFSample *s = nullptr;
  HRESULT hr = MFCreateSample(&s);
  if (SUCCEEDED(hr)) hr = s->AddBuffer(b);
  if (SUCCEEDED(hr)) hr = s->SetSampleTime(at);
  if (SUCCEEDED(hr)) *out = s; else Release(s);
  return hr;
}

HRESULT Put(Video *v, IMFSample *s, LONGLONG length) {
  if (!v->writer) return E_FAIL;
  HRESULT hr = s->SetSampleDuration(length > 0 ? length : 1);
  if (SUCCEEDED(hr)) hr = v->writer->WriteSample(v->stream, s);
  if (SUCCEEDED(hr)) v->written++;
  return hr;
}

// 写出留着的那一张，它显示到 next 为止。有的显卡编码器打开时说行、写了几张才说不行：
// 头两秒里出错就换软件编码重新开始，这一张从 0 秒显示起，后面的时间不变
HRESULT Write(Video *v, LONGLONG next) {
  IMFSample *s = v->held; v->held = nullptr;
  HRESULT hr = Put(v, s, next - v->heldAt);
  if (FAILED(hr) && v->hardware && v->written < 60) {
    IMFMediaBuffer *b = nullptr; IMFSample *again = nullptr;
    hr = Software(v);
    if (SUCCEEDED(hr)) hr = s->GetBufferByIndex(0, &b);
    if (SUCCEEDED(hr)) hr = Sample(b, 0, &again);
    if (SUCCEEDED(hr)) hr = Put(v, again, next);
    Release(b); Release(again);
  }
  s->Release();
  return hr;
}

void Free(Video *v) {
  Release(v->held); Release(v->writer); free(v->path);
  if (v->mf) MFShutdown();
  if (v->com && GetCurrentThreadId() == v->thread) CoUninitialize();
  delete v;
}
}

// 返回 HRESULT；成功时 *out 是句柄。path 是完整路径，可以有中文
KC_API int mv_open(const wchar_t *path, int w, int h, int bitrate, void **out) {
  *out = nullptr;
  if (w <= 0 || h <= 0 || (w & 1) || (h & 1)) return E_INVALIDARG;
  Video *v = new (std::nothrow) Video();
  if (!v) return E_OUTOFMEMORY;
  v->w = w; v->h = h; v->bitrate = bitrate; v->thread = GetCurrentThreadId(); v->path = _wcsdup(path);
  if (!v->path) { Free(v); return E_OUTOFMEMORY; }
  HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
  v->com = SUCCEEDED(hr);                    // RPC_E_CHANGED_MODE：这个线程已经是单线程套间，照样能用
  hr = MFStartup(MF_VERSION, MFSTARTUP_LITE);
  v->mf = SUCCEEDED(hr);
  // 先试显卡编码，省 CPU；不行再用系统自带的软件编码
  if (SUCCEEDED(hr)) {
    if (SUCCEEDED(Make(path, w, h, bitrate, true, &v->writer, &v->stream))) v->hardware = true;
    else hr = Software(v);
  }
  if (FAILED(hr)) { Free(v); return hr; }
  *out = v;
  return S_OK;
}

// seconds：从录制开始算的秒数，视频里的时间和它一样；第一张来以前显示第一张。返回 HRESULT；S_FALSE = 时间没有往后走，没有写
KC_API int mv_add(void *handle, const uint8_t *bgra, double seconds) {
  Video *v = (Video *)handle;
  LONGLONG t = (LONGLONG)(seconds * 1e7 + 0.5);
  if (t < 0) t = 0;
  if (v->held && t <= v->heldAt) return S_FALSE;                     // 时间没有往后走：跳过这张
  bool begin = !v->held && v->written == 0;
  IMFMediaBuffer *b = nullptr; IMFSample *s = nullptr; BYTE *p = nullptr;
  DWORD n = (DWORD)(v->w * v->h * 3 / 2);
  HRESULT hr = MFCreateMemoryBuffer(n, &b);
  if (SUCCEEDED(hr)) hr = b->Lock(&p, nullptr, nullptr);
  if (SUCCEEDED(hr)) { mv_nv12(bgra, v->w, v->h, p, p + (size_t)v->w * v->h); b->Unlock(); hr = b->SetCurrentLength(n); }
  if (SUCCEEDED(hr)) hr = Sample(b, t, &s);
  if (SUCCEEDED(hr) && begin && t > 0) { hr = Sample(b, 0, &v->held); v->heldAt = 0; }
  Release(b);
  if (FAILED(hr)) { Release(s); return hr; }
  if (v->held) hr = Write(v, t);
  v->held = s; v->heldAt = t;
  return hr;
}

// 写完最后一张并收尾，之后句柄不能再用。返回 HRESULT
KC_API int mv_close(void *handle) {
  Video *v = (Video *)handle;
  HRESULT hr = S_OK;
  if (v->held) hr = Write(v, v->heldAt + 333333);   // 最后一张显示 1/30 秒
  HRESULT end = v->writer ? v->writer->Finalize() : E_FAIL;
  if (SUCCEEDED(hr)) hr = end;
  Free(v);
  return hr;
}
#endif
