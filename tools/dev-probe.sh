#!/bin/bash
# 开发用。先把核心源码编成静态库（有改动才重编），再编译测试入口并运行。
#   dev-probe.sh core                    只编核心库
#   dev-probe.sh build <入口.swift>      只编译这个测试
#   dev-probe.sh <入口.swift> [参数…]    编译并运行一个测试（多个测试可以同时跑）
P="$(cd "$(dirname "$0")/.." && pwd)"; O="$HOME/Library/Caches/Kinect-MoCap/build"; mkdir -p "$O"
[ -f "$P/vendor/lib/libfreenect2.a" ] || "$P/tools/build-vendor.sh" || exit 1
SRC=(); for f in "$P"/app/Sources/*.swift; do case "$(basename "$f")" in ._*|App*.swift|main.swift) ;; *) SRC+=("$f");; esac; done
OPT=(-O -swift-version 5 -target arm64-apple-macosx14.0 -import-objc-header "$P/app/Bridge/Bridging.h" -Xcc -I"$P/vendor/include")
stale() { [ ! -f "$1" ] && return 0; local t="$1"; shift; for f in "$@"; do [ "$f" -nt "$t" ] && return 0; done; return 1; }
if stale "$O/KinectBridge.o" "$P/app/Bridge/KinectBridge.cpp" "$P/app/Bridge/KinectBridge.h"; then
  clang++ -std=c++17 -O2 -arch arm64 -mmacosx-version-min=14.0 -I"$P/vendor/include" -c "$P/app/Bridge/KinectBridge.cpp" -o "$O/KinectBridge.o" || exit 1
fi
for c in SkeletonFit BodyMask; do
  if stale "$O/$c.o" "$P/app/Core/$c.cpp" "$P/app/Core/$c.h"; then clang++ -std=c++17 -O3 -Wall -Wextra -arch arm64 -mmacosx-version-min=14.0 -c "$P/app/Core/$c.cpp" -o "$O/$c.o" || exit 1; fi
done
if stale "$O/libCore.a" "${SRC[@]}" "$P/app/Core/SkeletonFit.h" "$P/app/Core/BodyMask.h"; then
  rm -f "$O/libCore.a"
  swiftc "${OPT[@]}" -wmo -enable-testing -emit-library -static -emit-module -module-name Core -emit-module-path "$O/Core.swiftmodule" "${SRC[@]}" -o "$O/libCore.a" > "$O/core.log" 2>&1
  [ -f "$O/libCore.a" ] || { grep -E 'error' "$O/core.log" | head -${ERRS:-15}; exit 1; }
fi
[ "$1" = core ] && exit 0
ONLY=; [ "$1" = build ] && { ONLY=1; shift; }
M="$1"; shift; N="$(basename "$M" .swift)"
if stale "$O/$N" "$M" "$O/libCore.a" "$O/SkeletonFit.o" "$O/BodyMask.o"; then
  rm -f "$O/$N"
  swiftc "${OPT[@]}" -I"$O" "$M" -parse-as-library -module-name "$N" "$O/libCore.a" "$O/KinectBridge.o" "$O/SkeletonFit.o" "$O/BodyMask.o" "$P"/vendor/lib/*.a -lc++ -lobjc \
    -framework IOKit -framework Security -framework CoreFoundation -o "$O/$N" > "$O/$N.log" 2>&1
  [ -x "$O/$N" ] || { grep -E 'error' "$O/$N.log" | head -${ERRS:-15}; exit 1; }
fi
[ -n "$ONLY" ] && exit 0
KINECT_MOCAP_SHADERS="$P/app/Shaders" perl -e 'alarm 60; exec @ARGV' "$O/$N" "$@" 2>&1 | grep -v FBBA
exit "${PIPESTATUS[0]}"
