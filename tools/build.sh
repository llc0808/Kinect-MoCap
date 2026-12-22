#!/bin/bash
# 编译并打包 “Kinect 动捕.app”，放在项目文件夹里。编译和签名在 ~/Library/Caches/Kinect-MoCap 里做：项目放在 exFAT 格式的移动硬盘上时，系统生成的 ._ 文件会弄坏签名。
# 需要苹果芯片的 Mac 和命令行开发工具（xcode-select --install），不需要 Xcode。第一次会先编译 Kinect 驱动（tools/build-vendor.sh）。
set -euo pipefail
P="$(cd "$(dirname "$0")/.." && pwd)"; O="$HOME/Library/Caches/Kinect-MoCap/app"; NAME="Kinect 动捕"; V="$(tr -d "[:space:]" < "$P/VERSION")"
[ "$P" != "$HOME/Library/Caches/Kinect-MoCap" ] || { echo "~/Library/Caches/Kinect-MoCap 是构建用的临时文件夹，请把项目换个地方放"; exit 1; }
[ -f "$P/vendor/lib/libfreenect2.a" ] || "$P/tools/build-vendor.sh"
rm -rf "$O"; mkdir -p "$O/obj" "$O/$NAME.app/Contents/MacOS" "$O/$NAME.app/Contents/Resources"
C="$O/$NAME.app/Contents"
SRC=(); for f in "$P"/app/Sources/*.swift; do case "$(basename "$f")" in ._*) ;; *) SRC+=("$f");; esac; done
clang++ -std=c++17 -O2 -arch arm64 -mmacosx-version-min=14.0 -I"$P/vendor/include" -c "$P/app/Bridge/KinectBridge.cpp" -o "$O/obj/KinectBridge.o" &
CPID=$!
clang++ -std=c++17 -O3 -arch arm64 -mmacosx-version-min=14.0 -c "$P/app/Core/SkeletonFit.cpp" -o "$O/obj/SkeletonFit.o" &
FPID=$!
clang++ -std=c++17 -O3 -arch arm64 -mmacosx-version-min=14.0 -c "$P/app/Core/BodyMask.cpp" -o "$O/obj/BodyMask.o" &
MPID=$!
swiftc -O -wmo -swift-version 5 -target arm64-apple-macosx14.0 -module-name KinectMoCap -parse-as-library -import-objc-header "$P/app/Bridge/Bridging.h" -Xcc -I"$P/vendor/include" \
  -c "${SRC[@]}" -o "$O/obj/app.o"
wait $CPID; wait $FPID; wait $MPID
swiftc -target arm64-apple-macosx14.0 "$O/obj/app.o" "$O/obj/KinectBridge.o" "$O/obj/SkeletonFit.o" "$O/obj/BodyMask.o" "$P"/vendor/lib/*.a -lc++ -lobjc -framework IOKit -framework Security -framework CoreFoundation \
  -o "$C/MacOS/KinectMoCap" 2>&1 | grep -v "was built for newer" || true
[ -x "$C/MacOS/KinectMoCap" ]
strip -S "$C/MacOS/KinectMoCap" 2>/dev/null                    # 去掉调试信息，里面有这台电脑的用户名和路径
for f in Synth Splice Views; do cp -X "$P/app/Shaders/$f.metal" "$C/Resources/"; done
cp -X "$P/touchdesigner/avatars.py" "$C/Resources/"
[ -f "$P/app/icon.icns" ] && cp -X "$P/app/icon.icns" "$C/Resources/"
mkdir "$C/Resources/licenses"; cp -X "$P/LICENSE" "$P/THIRD_PARTY.md" "$P"/vendor/licenses/[!.]* "$C/Resources/licenses/"
cat > "$C/Info.plist" <<PL
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>CFBundleIdentifier</key><string>local.kinect.mocap</string>
<key>CFBundleName</key><string>$NAME</string><key>CFBundleDisplayName</key><string>$NAME</string>
<key>CFBundleExecutable</key><string>KinectMoCap</string><key>CFBundlePackageType</key><string>APPL</string>
<key>CFBundleShortVersionString</key><string>$V</string><key>CFBundleVersion</key><string>$V</string>
<key>CFBundleDevelopmentRegion</key><string>zh_CN</string><key>CFBundleIconFile</key><string>icon</string>
<key>LSMinimumSystemVersion</key><string>14.0</string><key>NSHighResolutionCapable</key><true/>
<key>NSRemovableVolumesUsageDescription</key><string>程序放在移动硬盘上时，录制的数据保存在它旁边。</string>
<key>NSLocalNetworkUsageDescription</key><string>把骨架数据实时发给局域网里另一台电脑上的 TouchDesigner。</string>
<key>NSSupportsAutomaticGraphicsSwitching</key><false/>
</dict></plist>
PL
find "$O/$NAME.app" -name '._*' -delete; xattr -cr "$O/$NAME.app"
codesign --force --sign - "$O/$NAME.app"
codesign --verify --strict "$O/$NAME.app"
D="$P/$NAME.app"
rm -rf "$D.new"; cp -RX "$O/$NAME.app" "$D.new"; rm -rf "$D"; mv "$D.new" "$D"
echo "完成：$D"
