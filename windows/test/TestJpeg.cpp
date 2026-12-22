// 只在 Mac 上测试时用：代替 Windows 自带的 JPEG 编解码
#include <stdint.h>
#include <turbojpeg.h>
extern "C" int tj_decode(const uint8_t *data, int length, uint8_t *bgra) {
  tjhandle h = tjInitDecompress(); int r = tjDecompress2(h, data, (unsigned long)length, bgra, 1920, 7680, 1080, TJPF_BGRA, TJFLAG_FASTDCT);
  tjDestroy(h); return r == 0;
}
extern "C" int tj_encode(const uint8_t *bgra, uint8_t *out, int room) {
  tjhandle h = tjInitCompress(); unsigned char *buf = nullptr; unsigned long n = 0;
  int r = tjCompress2(h, bgra, 1920, 7680, 1080, TJPF_BGRA, &buf, &n, TJSAMP_420, 88, TJFLAG_FASTDCT), k = 0;
  if (r == 0 && (int)n <= room) { for (unsigned long i = 0; i < n; i++) out[i] = buf[i]; k = (int)n; }
  tjFree(buf); tjDestroy(h); return k;
}
