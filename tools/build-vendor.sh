#!/bin/bash
# 从源码编译 Mac 的 Kinect 驱动（libusb + libfreenect2-metal，静态库，苹果芯片），放进 vendor/lib 和 vendor/include。
# 需要：命令行开发工具（xcode-select --install）、uv（用它临时取 cmake 和 ninja）、Homebrew 的 jpeg-turbo。
# 会从 GitHub 下载 libusb 和 libfreenect2-metal 的源码，放在 ~/Library/Caches/Kinect-MoCap，不装到系统里。
set -euo pipefail
export COPYFILE_DISABLE=1
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
CACHE="$HOME/Library/Caches/Kinect-MoCap"
SRC="$CACHE/src"; BUILD="$CACHE/build-vendor"; STAGE="$CACHE/stage"
LIBUSB_TAG=v1.0.30
LF2_COMMIT=600cef5
LF2_URL=https://github.com/hbmartin/libfreenect2-metal.git
MACOS=14.0
UV="$(command -v uv || echo "$HOME/.local/bin/uv")"
TURBO=/opt/homebrew/opt/jpeg-turbo
[ "$(uname -m)" = arm64 ] || { echo "只支持苹果芯片的 Mac" >&2; exit 1; }
[ -x "$UV" ] || { echo "缺少 uv。安装方法：brew install uv" >&2; exit 1; }
[ -f "$TURBO/lib/libturbojpeg.a" ] || { echo "缺少 jpeg-turbo。安装方法：brew install jpeg-turbo" >&2; exit 1; }
mkdir -p "$SRC" "$BUILD" "$STAGE/lib" "$STAGE/include/libusb-1.0"

[ -d "$SRC/libusb/.git" ] || git clone -q --depth 1 --branch "$LIBUSB_TAG" https://github.com/libusb/libusb.git "$SRC/libusb"
git -C "$SRC/libusb" checkout -q "$LIBUSB_TAG"
if [ ! -d "$SRC/libfreenect2-metal/.git" ]; then
  git clone -q "$LF2_URL" "$SRC/libfreenect2-metal"
  git -C "$SRC/libfreenect2-metal" checkout -q "$LF2_COMMIT"
fi
cd "$SRC/libfreenect2-metal"
grep -q MetalDepthJpegColorPacketPipeline src/packet_pipeline.cpp || git apply "$ROOT/vendor/patches/libfreenect2-kinect-mocap.patch"

echo "== libusb"
U="$SRC/libusb"; mkdir -p "$BUILD/libusb"
for f in core descriptor hotplug io strerror sync os/darwin_usb os/events_posix os/threads_posix; do
  clang -c -O2 -g -arch arm64 -mmacosx-version-min=$MACOS -Wno-deprecated-declarations \
    -I"$U/Xcode" -I"$U/libusb" "$U/libusb/$f.c" -o "$BUILD/libusb/$(basename "$f").o" &
done
wait
rm -f "$STAGE/lib/libusb-1.0.a"
libtool -static -o "$STAGE/lib/libusb-1.0.a" "$BUILD"/libusb/*.o
cp "$U/libusb/libusb.h" "$STAGE/include/libusb-1.0/"

echo "== libfreenect2"
export LibUSB_ROOT="$STAGE" TurboJPEG_ROOT="$TURBO"
RUN=("$UV" tool run --from cmake --with ninja)
NINJA="$("$UV" tool run --from ninja python -c 'import ninja,os;print(os.path.join(ninja.BIN_DIR,"ninja"))')"
"${RUN[@]}" cmake -S . -B "$BUILD/lf2" -G Ninja -DCMAKE_MAKE_PROGRAM="$NINJA" \
  -DCMAKE_POLICY_VERSION_MINIMUM=3.5 -DCMAKE_BUILD_TYPE=RelWithDebInfo -DBUILD_SHARED_LIBS=OFF \
  -DCMAKE_OSX_ARCHITECTURES=arm64 -DCMAKE_OSX_DEPLOYMENT_TARGET=$MACOS \
  -DBUILD_EXAMPLES=OFF -DBUILD_OPENNI2_DRIVER=OFF -DBUILD_TESTING=OFF \
  -DENABLE_METAL=ON -DENABLE_OPENCL=OFF -DENABLE_OPENGL=OFF -DENABLE_CUDA=OFF \
  -DENABLE_VAAPI=OFF -DENABLE_TEGRAJPEG=OFF -DENABLE_VIDEOTOOLBOX=OFF \
  -DLibUSB_INCLUDE_DIRS="$STAGE/include/libusb-1.0" -DLibUSB_LIBRARIES="$STAGE/lib/libusb-1.0.a" \
  -DTurboJPEG_INCLUDE_DIRS="$TURBO/include" -DTurboJPEG_LIBRARIES="$TURBO/lib/libturbojpeg.a" \
  -DCMAKE_INSTALL_PREFIX="$STAGE/lf2" > "$BUILD/lf2-configure.log" 2>&1 || { tail -40 "$BUILD/lf2-configure.log"; exit 1; }
"${RUN[@]}" cmake --build "$BUILD/lf2" --target install > "$BUILD/lf2-build.log" 2>&1 || { grep -E 'error|Error' "$BUILD/lf2-build.log" | head -20; tail -20 "$BUILD/lf2-build.log"; exit 1; }
grep -q '^#define LIBFREENECT2_WITH_METAL_SUPPORT' "$STAGE/lf2/include/libfreenect2/config.h" || { echo "built without Metal" >&2; exit 1; }

echo "== into vendor/"
mkdir -p "$ROOT/vendor/lib" "$ROOT/vendor/include" "$ROOT/vendor/licenses"
cp -X "$STAGE/lib/libusb-1.0.a" "$STAGE/lf2/lib/libfreenect2.a" "$TURBO/lib/libturbojpeg.a" "$ROOT/vendor/lib/"
cp -RX "$STAGE/lf2/include/libfreenect2" "$ROOT/vendor/include/"
cp -X "$TURBO/include/turbojpeg.h" "$STAGE/include/libusb-1.0/libusb.h" "$ROOT/vendor/include/"
cp -X LICENSE "$ROOT/vendor/licenses/libfreenect2.LICENSE"; cp -X APACHE20 "$ROOT/vendor/licenses/libfreenect2.APACHE20"; cp -X CONTRIB "$ROOT/vendor/licenses/libfreenect2.CONTRIB"
cp -X "$U/COPYING" "$ROOT/vendor/licenses/libusb.LGPL21"
cp -X "$TURBO/LICENSE.md" "$ROOT/vendor/licenses/libjpeg-turbo.LICENSE.md"
cp -X third_party/nlohmann/LICENSE.MIT "$ROOT/vendor/licenses/nlohmann-json.LICENSE.MIT"
echo "好了：$(ls "$ROOT/vendor/lib" | tr '\n' ' ')"
