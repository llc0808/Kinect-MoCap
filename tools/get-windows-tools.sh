#!/bin/bash
# 准备在 Mac 上编译 Windows 版要用的 5 个工具：下载约 131 MB，解开后约 820 MB，都放在 ~/Library/Caches/Kinect-MoCap/wintools。
# 不装到系统里，不用了直接删掉那个文件夹。下载过而且校验值对得上的不会再下载。只能在苹果芯片的 Mac 上用。
set -euo pipefail
W="$HOME/Library/Caches/Kinect-MoCap/wintools"; NUGET=https://api.nuget.org/v3-flatcontainer
[ "$(uname -sm)" = "Darwin arm64" ] || { echo "这些工具只能在苹果芯片的 Mac 上用" >&2; exit 1; }
mkdir -p "$W/dl"
echo "这些工具各有自己的许可证（见 THIRD_PARTY.md），继续下载就表示你同意。不同意请按 Control+C。"
[ -t 0 ] && read -r -p "按回车继续：" _ || true

# get 放进哪个文件夹 SHA-256 地址
get() {
  local dir="$W/$1" sum="$2" url="$3"; local f="$W/dl/$(basename "$url")"
  same() { [ -f "$1" ] && [ "$(shasum -a 256 "$1" | cut -d' ' -f1)" = "$sum" ]; }
  if ! same "$f"; then
    echo "下载 $(basename "$url")"; curl -fL --retry 3 --progress-bar -o "$f.part" "$url"
    same "$f.part" || { rm -f "$f.part"; echo "校验值不对，没有使用：$url" >&2; exit 1; }
    mv -f "$f.part" "$f"
  fi
  rm -rf "$dir"; mkdir -p "$dir"
  case "$f" in
    *zig*) tar -xf "$f" -C "$dir" --strip-components 1;;
    *.tar.*) tar -xf "$f" -C "$dir";;
    *) unzip -q "$f" -d "$dir";;
  esac
  echo "✓ $1"
}
get zig    75f1bc7a1e9852f17ec9a0c1895f767c4ec56d46bc8a834920eece1d0359dd8d https://ziglang.org/download/0.17.1/zig-aarch64-macos-0.17.1.tar.xz
get dotnet fa832935df78a4fc7888645bc7adf7fa6ec402acb94b3b032e32d74904409b52 https://builds.dotnet.microsoft.com/dotnet/Runtime/10.0.16/dotnet-runtime-10.0.16-osx-arm64.tar.gz
get roslyn 972d6829f790377de74906976fccb1b4bc360c14ea450c0eff8c72d4e0398a6c $NUGET/microsoft.net.compilers.toolset/5.13.0/microsoft.net.compilers.toolset.5.13.0.nupkg
get net48  8a7e348538e7eb91351696911689f49e3d4f63f8bab517432bbe159b8b1104a2 $NUGET/microsoft.netframework.referenceassemblies.net48/1.0.3/microsoft.netframework.referenceassemblies.net48.1.0.3.nupkg
get kinect 04e581e38b6ed51ac7dd9f33773e3e5d22cf3ad18310438015829fb6a035801e $NUGET/microsoft.kinect/2.0.1410.19000/microsoft.kinect.2.0.1410.19000.nupkg      # 只用来编译，不会放进成品
echo "工具齐了。现在可以运行 tools/build-windows.sh"
