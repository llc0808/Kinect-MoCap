// 只在 Mac 上测试时用：代替 Windows 的文字绘制，另外把画面存成 PNG 方便看
#import <CoreText/CoreText.h>
#import <CoreGraphics/CoreGraphics.h>
#import <ImageIO/ImageIO.h>
#import <Foundation/Foundation.h>
#include <stdint.h>
#include <algorithm>
// 白字，直通 alpha 的 BGRA。返回写了多少字节，放不下返回 0
extern "C" int tm_text(const char *utf8, float size, int bold, uint8_t *out, int room, int *w, int *h) {
  @autoreleasepool {
    CTFontRef base = CTFontCreateWithName(CFSTR("PingFang SC"), size, nullptr), font = bold ? CTFontCreateCopyWithSymbolicTraits(base, size, nullptr, kCTFontTraitBold, kCTFontTraitBold) : nullptr; if (!font) font = (CTFontRef)CFRetain(base);
    NSDictionary *a = @{(id)kCTFontAttributeName : (__bridge id)font, (id)kCTForegroundColorFromContextAttributeName : @YES};
    CTLineRef line = CTLineCreateWithAttributedString((CFAttributedStringRef)[[NSAttributedString alloc] initWithString:@(utf8) attributes:a]);
    CGFloat up, down, lead; double wide = CTLineGetTypographicBounds(line, &up, &down, &lead); int W = std::max(1, (int)ceil(wide)), H = (int)ceil(up + down), n = W * H * 4;
    *w = W; *h = H;
    if (n <= room) {
      memset(out, 0, n); CGColorSpaceRef s = CGColorSpaceCreateDeviceRGB(); CGContextRef c = CGBitmapContextCreate(out, W, H, 8, W * 4, s, (uint32_t)kCGImageAlphaPremultipliedFirst | (uint32_t)kCGBitmapByteOrder32Little);
      CGContextSetRGBFillColor(c, 1, 1, 1, 1); CGContextSetTextPosition(c, 0, ceil(down)); CTLineDraw(line, c); CGContextRelease(c); CGColorSpaceRelease(s);
      for (int i = 0; i < n; i += 4) out[i] = out[i + 1] = out[i + 2] = 255;
    }
    CFRelease(line); CFRelease(font); CFRelease(base); return n <= room ? n : 0;
  }
}
// opaque：忽略 alpha；否则按预乘 alpha 存
extern "C" int tm_png(const char *path, const uint8_t *bgra, int w, int h, int opaque) {
  @autoreleasepool {
    CGColorSpaceRef s = CGColorSpaceCreateWithName(kCGColorSpaceSRGB); CGDataProviderRef p = CGDataProviderCreateWithData(nullptr, bgra, (size_t)w * h * 4, nullptr);
    CGImageRef i = CGImageCreate(w, h, 8, 32, w * 4, s, (uint32_t)(opaque ? kCGImageAlphaNoneSkipFirst : kCGImageAlphaPremultipliedFirst) | (uint32_t)kCGBitmapByteOrder32Little, p, nullptr, false, kCGRenderingIntentDefault);
    CGImageDestinationRef d = CGImageDestinationCreateWithURL((__bridge CFURLRef)[NSURL fileURLWithPath:@(path)], CFSTR("public.png"), 1, nullptr); if (!d) return 0;
    CGImageDestinationAddImage(d, i, nullptr); bool ok = CGImageDestinationFinalize(d); CFRelease(d); CGImageRelease(i); CGDataProviderRelease(p); CGColorSpaceRelease(s); return ok;
  }
}

// Windows 的计时精度设置，Mac 上不需要。win-test.sh 让 winmm.dll 指到这个库
extern "C" __attribute__((visibility("default"))) unsigned timeBeginPeriod(unsigned) { return 0; }
extern "C" __attribute__((visibility("default"))) unsigned timeEndPeriod(unsigned) { return 0; }
