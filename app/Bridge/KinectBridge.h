// C interface between Swift and libfreenect2 (Kinect v2 driver).
#pragma once
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#ifdef __cplusplus
extern "C" {
#endif

typedef struct {
  uint32_t timestamp;   // device clock, 0.125 ms units
  uint32_t sequence;
  uint64_t arrival_us;  // host monotonic clock
  float exposure, gain, gamma;
} KBMeta;

typedef struct {
  float fx, fy, cx, cy, k1, k2, k3, p1, p2;      // depth/IR camera
  float cfx, cfy, ccx, ccy, shift_d, shift_m;     // colour camera
  float mx[10], my[10];                           // x3y0 x0y3 x2y1 x1y2 x2y0 x0y2 x1y1 x1y0 x0y1 x0y0
  char serial[64];
  char firmware[64];
} KBCalibration;

typedef struct {
  int state;            // libfreenect2::DeviceState: 2 = streaming, 3 = disconnected, 4 = error
  uint64_t color_frames, depth_frames, color_gaps, depth_gaps, stalls;
} KBStatus;

// Called on driver threads. Data is only valid during the call: copy it and return quickly.
typedef void (*KBColorCallback)(void *ctx, const uint8_t *jpeg, size_t length, KBMeta meta);
// depth_mm and ir are 512x424 floats belonging to the same exposure.
typedef void (*KBDepthCallback)(void *ctx, const float *depth_mm, const float *ir, KBMeta meta);
typedef void (*KBLogCallback)(void *ctx, int level, const char *message);

typedef struct KBDevice KBDevice;

void kb_set_log(KBLogCallback cb, void *ctx);
int kb_count(void);
// Opens and starts the first sensor. Returns NULL and fills err on failure.
KBDevice *kb_open(KBColorCallback color, KBDepthCallback depth, void *ctx, char *err, size_t err_len);
void kb_calibration(KBDevice *d, KBCalibration *out);
void kb_status(KBDevice *d, KBStatus *out);
// ms <= 0: fully automatic. Otherwise caps the exposure so colour stays at 30 fps in dim rooms.
void kb_set_exposure(KBDevice *d, float ms);
void kb_close(KBDevice *d);  // blocks until no callback is running

#ifdef __cplusplus
}
#endif
