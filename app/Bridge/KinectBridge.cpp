#include "KinectBridge.h"
#include <libfreenect2/libfreenect2.hpp>
#include <libfreenect2/logger.h>
#include <libfreenect2/packet_pipeline.h>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <vector>

using namespace libfreenect2;

namespace {
std::mutex g_log_mutex;
KBLogCallback g_log = nullptr;
void *g_log_ctx = nullptr;

class BridgeLogger : public Logger {
public:
  BridgeLogger() { level_ = Info; }
  void log(Level level, const std::string &message) override {
    std::lock_guard<std::mutex> lock(g_log_mutex);
    if (g_log) g_log(g_log_ctx, (int)level, message.c_str());
  }
};

void fail(char *err, size_t n, const std::string &s) {
  if (err && n) { std::strncpy(err, s.c_str(), n - 1); err[n - 1] = 0; }
}

KBMeta meta_of(const Frame *f) {
  return {f->timestamp, f->sequence, f->arrival_timestamp_us, f->exposure, f->gain, f->gamma};
}
}  // namespace

struct KBDevice : public FrameListener {
  std::unique_ptr<Freenect2> context;
  Freenect2Device *device = nullptr;
  KBColorCallback color = nullptr;
  KBDepthCallback depth = nullptr;
  void *ctx = nullptr;
  std::vector<float> ir;      // the IR half waits here for its depth half (same driver thread)
  uint32_t ir_sequence = 0;
  bool have_ir = false;

  bool onNewFrame(Frame::Type type, Frame *frame) override {
    if (type == Frame::Color) {
      if (frame->status == 0 && frame->format == Frame::Raw && frame->bytes_per_pixel > 0)
        color(ctx, frame->data, frame->bytes_per_pixel, meta_of(frame));
      return false;  // the driver keeps ownership
    }
    const size_t n = 512 * 424;
    if (frame->width * frame->height != n || frame->status != 0) return false;
    const float *data = reinterpret_cast<const float *>(frame->data);
    if (type == Frame::Ir) {
      ir.assign(data, data + n);
      ir_sequence = frame->sequence;
      have_ir = true;
    } else if (type == Frame::Depth) {
      const bool match = have_ir && ir_sequence == frame->sequence;
      depth(ctx, data, match ? ir.data() : nullptr, meta_of(frame));
    }
    return false;
  }
};

void kb_set_log(KBLogCallback cb, void *ctx) {
  static std::once_flag once;
  std::call_once(once, [] { setGlobalLogger(new BridgeLogger()); });
  std::lock_guard<std::mutex> lock(g_log_mutex);
  g_log = cb;
  g_log_ctx = ctx;
}

int kb_count(void) {
  Freenect2 f;
  return f.enumerateDevices();
}

KBDevice *kb_open(KBColorCallback color, KBDepthCallback depth, void *ctx, char *err, size_t err_len) {
  auto d = std::make_unique<KBDevice>();
  d->color = color;
  d->depth = depth;
  d->ctx = ctx;
  d->context = std::make_unique<Freenect2>();
  if (d->context->enumerateDevices() == 0) {
    fail(err, err_len, "no_device");
    return nullptr;
  }
  auto *pipeline = new MetalDepthJpegColorPacketPipeline();
  if (!pipeline->good()) {
    delete pipeline;
    fail(err, err_len, "metal_pipeline");
    return nullptr;
  }
  d->device = d->context->openDevice(d->context->getDefaultDeviceSerialNumber(), pipeline);
  if (!d->device) {
    fail(err, err_len, "open_failed");
    return nullptr;
  }
  Freenect2Device::Config config;
  config.MinDepth = 0.5f;
  config.MaxDepth = 8.0f;
  d->device->setConfiguration(config);
  d->device->setColorFrameListener(d.get());
  d->device->setIrAndDepthFrameListener(d.get());
  if (!d->device->start()) {
    fail(err, err_len, "start_failed: " + d->device->getLastError());
    d->device->close();
    delete d->device;
    return nullptr;
  }
  return d.release();
}

void kb_calibration(KBDevice *d, KBCalibration *o) {
  std::memset(o, 0, sizeof *o);
  const auto i = d->device->getIrCameraParams();
  const auto c = d->device->getColorCameraParams();
  o->fx = i.fx; o->fy = i.fy; o->cx = i.cx; o->cy = i.cy;
  o->k1 = i.k1; o->k2 = i.k2; o->k3 = i.k3; o->p1 = i.p1; o->p2 = i.p2;
  o->cfx = c.fx; o->cfy = c.fy; o->ccx = c.cx; o->ccy = c.cy; o->shift_d = c.shift_d; o->shift_m = c.shift_m;
  const float mx[10] = {c.mx_x3y0, c.mx_x0y3, c.mx_x2y1, c.mx_x1y2, c.mx_x2y0, c.mx_x0y2, c.mx_x1y1, c.mx_x1y0, c.mx_x0y1, c.mx_x0y0};
  const float my[10] = {c.my_x3y0, c.my_x0y3, c.my_x2y1, c.my_x1y2, c.my_x2y0, c.my_x0y2, c.my_x1y1, c.my_x1y0, c.my_x0y1, c.my_x0y0};
  std::memcpy(o->mx, mx, sizeof mx);
  std::memcpy(o->my, my, sizeof my);
  std::strncpy(o->serial, d->device->getSerialNumber().c_str(), sizeof o->serial - 1);
  std::strncpy(o->firmware, d->device->getFirmwareVersion().c_str(), sizeof o->firmware - 1);
}

void kb_status(KBDevice *d, KBStatus *o) {
  const auto s = d->device->getRuntimeStatistics();
  o->state = (int)d->device->getState();
  o->color_frames = s.color.decoded_frames;
  o->depth_frames = s.depth.decoded_frames;
  o->color_gaps = s.color.sequence_gaps;
  o->depth_gaps = s.depth.sequence_gaps;
  o->stalls = s.transfer_stall_events;
}

void kb_set_exposure(KBDevice *d, float ms) {
  if (ms <= 0) d->device->setColorAutoExposure(0);
  else d->device->setColorSemiAutoExposure(ms);
}

void kb_close(KBDevice *d) {
  if (!d) return;
  d->device->stop();
  d->device->close();
  delete d->device;
  delete d;
}
