#!/bin/bash
# 开发用：在 Mac 上编译并运行 Windows 版里不碰界面和驱动的部分（windows/src/core 和原生库）。
#   tools/win-test.sh <测试.cs> [参数…]
# 环境变量：OUT=编译到哪里（几个测试同时跑时各用各的）；FILES="A.cs B.cs" 只编 core 里的这几个文件（也可以写完整路径）；NATIVE="Picture.cpp" 只编 native 里的这几个；
# MORECXX、MORECSC=另外的编译参数，例如 MORECXX=-fsanitize=undefined,float-cast-overflow MORECSC=-checked+ 找出在 Windows 上结果会不一样的越界转换
P="$(cd "$(dirname "$0")/.." && pwd)"; W="$HOME/Library/Caches/Kinect-MoCap/wintools"; O="${OUT:-$HOME/Library/Caches/Kinect-MoCap/wintest}"; mkdir -p "$O"
T="$1"; shift; N="$(basename "$T" .cs)"
CPP=("$P/app/Core/SkeletonFit.cpp" "$P/app/Core/BodyMask.cpp" "$P/windows/test/TestJpeg.cpp" "$P/windows/test/TestMac.mm")
if [ -n "${NATIVE+x}" ]; then for f in $NATIVE; do CPP+=("$P/windows/src/native/$f"); done; else for f in "$P"/windows/src/native/*.cpp; do case "$(basename "$f")" in ._*|Video.cpp|'*.cpp') ;; *) CPP+=("$f");; esac; done; fi
NEW=; for f in "${CPP[@]}" "$P"/windows/src/native/*.h "$P"/app/Core/*.h; do [ -e "$f" ] && [ "$f" -nt "$O/libKinectCore.dylib" ] && NEW=1; done
[ "$(cat "$O/native.txt" 2>/dev/null)" = "${CPP[*]}" ] || NEW=1
if [ -n "$NEW" ]; then
  OBJ=(); for f in "${CPP[@]}"; do o="$O/$(basename "$f").o"; OBJ+=("$o"); clang++ $([ "${f##*.}" = mm ] && echo -fobjc-arc) -std=c++17 -O3 $MORECXX -Wall -Wextra -arch arm64 -mmacosx-version-min=14.0 -I"$P/vendor/include" -c "$f" -o "$o" & done
  for j in $(jobs -p); do wait "$j" || exit 1; done
  clang++ $MORECXX -shared -arch arm64 -mmacosx-version-min=14.0 "${OBJ[@]}" "$P/vendor/lib/libturbojpeg.a" -framework Foundation -framework CoreText -framework CoreGraphics -framework ImageIO -o "$O/libKinectCore.dylib" 2>&1 | grep -v "was built for newer\|^$" ; [ -f "$O/libKinectCore.dylib" ] || exit 1
  echo "${CPP[*]}" > "$O/native.txt"
  ln -sf libKinectCore.dylib "$O/winmm.dll"
fi
CS=("$P/windows/test/TestCodecs.cs" "$T")
if [ -n "${FILES+x}" ]; then for f in $FILES; do case "$f" in /*) CS+=("$f");; *) CS+=("$P/windows/src/core/$f");; esac; done
else
  for f in "$P"/windows/src/core/*.cs; do case "$(basename "$f")" in ._*) ;; *) CS+=("$f");; esac; done
fi
# MORE：另外要编进去的文件；DEFINE：编译开关。Mac 上没有 SetApartmentState，编译前去掉
for f in $MORE; do case "$f" in /*) ;; *) f="$P/$f";; esac; if grep -q SetApartmentState "$f"; then sed 's/[a-zA-Z]*\.SetApartmentState([^)]*);//' "$f" > "$O/$(basename "$f")"; f="$O/$(basename "$f")"; fi; CS+=("$f"); done
R="$W/net48/build/.NETFramework/v4.8"
"$W/dotnet/dotnet" "$W/roslyn/tasks/netcore/bincore/csc.dll" -nologo -noconfig -nostdlib -langversion:latest -target:exe -platform:anycpu -optimize+ -unsafe+ -codepage:65001 -nowarn:1701,1702,0649,0067,0414,0169 ${DEFINE:+-define:$DEFINE} $MORECSC -out:"$O/$N.dll" \
  -r:"$R/mscorlib.dll" -r:"$R/System.dll" -r:"$R/System.Core.dll" -r:"$R/System.Numerics.dll" -r:"$R/System.IO.Compression.dll" "${CS[@]}" || exit 1
echo '{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"},"configProperties":{"System.GC.Concurrent":true}}}' > "$O/$N.runtimeconfig.json"
[ -n "$BUILD_ONLY" ] || exec "$W/dotnet/dotnet" "$O/$N.dll" "$@"
