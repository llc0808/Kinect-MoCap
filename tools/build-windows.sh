#!/bin/bash
# 在 Mac 上编出 Windows 版，放进 windows/KinectMoCap（整个文件夹拷到 Windows 电脑上就能用）和 windows/KinectMoCap.zip。
#   tools/build-windows.sh
# 工具都在 ~/Library/Caches/Kinect-MoCap/wintools：zig（C++ 交叉编译）、roslyn + dotnet（C# 编译器）、.NET Framework 4.8 和 Kinect 的引用程序集。第一次用先运行 tools/get-windows-tools.sh。
set -o pipefail
P="$(cd "$(dirname "$0")/.." && pwd)"; W="$HOME/Library/Caches/Kinect-MoCap/wintools"
O="$HOME/Library/Caches/Kinect-MoCap/windows-build"; B="$O/KinectMoCap"; mkdir -p "$O/obj" "$B" || exit 1
fail() { echo "失败：$*" >&2; exit 1; }
for t in "$W/zig/zig" "$W/dotnet/dotnet" "$W/roslyn/tasks/netcore/bincore/csc.dll" "$W/kinect/lib/net45/Microsoft.Kinect.dll" "$W/net48/build/.NETFramework/v4.8/mscorlib.dll"; do
  [ -e "$t" ] || fail "缺少工具 $t，先运行 tools/get-windows-tools.sh"
done
V="$(tr -d "[:space:]" < "$P/VERSION")"; [[ "$V" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || fail "VERSION 文件里要是 1.2.3 这样的版本号"

# ───────────── C# 文件 ─────────────
CS=(); for f in "$P"/windows/src/core/*.cs "$P"/windows/src/ui/*.cs; do case "$(basename "$f")" in ._*) ;; *) CS+=("$f");; esac; done

# ───────────── C++：KinectCore.dll 和 KinectVideo.dll ─────────────
cat > "$O/pe.py" <<'EOF'
# 读 Windows 的 DLL/EXE：机器类型、导出的函数名、依赖的 DLL
import struct, sys
def read(path):
    d = open(path, 'rb').read()
    o = struct.unpack_from('<I', d, 0x3c)[0]
    if d[o:o + 4] != b'PE\0\0': raise SystemExit(path + ' 不是 Windows 程序文件')
    machine, nsec = struct.unpack_from('<HH', d, o + 4); opt = o + 24
    dirs = opt + (112 if struct.unpack_from('<H', d, opt)[0] == 0x20b else 96)
    first = opt + struct.unpack_from('<H', d, o + 20)[0]
    secs = [struct.unpack_from('<IIII', d, first + 40 * i + 8) for i in range(nsec)]
    def off(rva):
        for vs, va, rs, ro in secs:
            if va <= rva < va + max(vs, rs): return rva - va + ro
        raise SystemExit(path + ' 结构不对')
    def name(rva): p = off(rva); return d[p:d.index(b'\0', p)].decode('ascii', 'replace')
    ex, im = [], []
    e = struct.unpack_from('<I', d, dirs)[0]
    if e:
        n, names = struct.unpack_from('<I', d, off(e) + 24)[0], struct.unpack_from('<I', d, off(e) + 32)[0]
        ex = [name(struct.unpack_from('<I', d, off(names) + 4 * i)[0]) for i in range(n)]
    i = struct.unpack_from('<I', d, dirs + 8)[0]
    if i:
        p = off(i)
        while struct.unpack_from('<I', d, p + 12)[0]: im.append(name(struct.unpack_from('<I', d, p + 12)[0])); p += 20
    return machine, ex, im
# 用法：pe.py 文件 [要有的导出名…] -- [允许的依赖…]（* 结尾表示前缀）
path = sys.argv[1]; args = sys.argv[2:]; cut = args.index('--')
need, allow = args[:cut], [a.lower() for a in args[cut + 1:]]
machine, ex, im = read(path)
bad = []
if machine != 0x8664: bad.append('不是 64 位（machine 0x%x）' % machine)
missing = [n for n in need if n not in ex]
if missing: bad.append('C# 要用、DLL 里却没有导出：' + ' '.join(missing))
odd = [m for m in im if not any(m.lower() == a or (a.endswith('*') and m.lower().startswith(a[:-1])) for a in allow)]
if odd: bad.append('依赖了不是每台 Windows 都有的 DLL：' + ' '.join(odd))
name = path.split('/')[-1]
print('  %s：64 位%s，依赖 %s' % (name, '，导出 %d 个函数（C# 用到 %d 个%s）' % (len(ex), len(need), '，缺 %d 个' % len(missing) if missing else '，都在') if ex or need else '', ', '.join(im) or '无（托管程序）'))
if bad: print('\n'.join('  ' + name + '：' + b for b in bad), file=sys.stderr); sys.exit(1)
EOF
# C# 里 [DllImport(Core.Dll)] / [DllImport(Core.VideoDll)] 声明的函数名
imports() { python3 - "$1" "${CS[@]}" <<'EOF'
import re, sys
want, names = sys.argv[1], set()
pat = re.compile(r'\[\s*DllImport\s*\(\s*Core\.(\w+)\b([^\]]*)\]\s*(?:\[[^\]]*\]\s*)*(?:(?:public|internal|private|protected|static|extern|unsafe|new)\s+)+[\w\.\[\]\*<>, ]+?\s+(\w+)\s*\(')
for f in sys.argv[2:]:
    for m in pat.finditer(open(f, encoding='utf-8-sig').read()):
        if m.group(1) == want:
            e = re.search(r'EntryPoint\s*=\s*"(\w+)"', m.group(2)); names.add(e.group(1) if e else m.group(3))
print(' '.join(sorted(names)))
EOF
}
CORE_NAMES="$(imports Dll)" || exit 1; VIDEO_NAMES="$(imports VideoDll)" || exit 1
[ -n "$CORE_NAMES" ] || fail "C# 里没有找到任何 [DllImport(Core.Dll)]"
Z=("$W/zig/zig" c++ -target x86_64-windows-gnu -mcpu=x86_64_v2 -O3 -std=c++17 -Wall -Wextra -I"$P/app/Core" -I"$P/windows/src/native")
HEADERS=("$P"/app/Core/*.h "$P"/windows/src/native/*.h)
newer() { local t="$1"; shift; [ -e "$t" ] || return 0; for f in "$@"; do case "$(basename "$f")" in ._*) continue;; esac; [ "$f" -nt "$t" ] && return 0; done; return 1; }
# 编一个 DLL：名字、导出名、链接参数、源文件…（只重编改过的）
dll() {
  local name="$1" names="$2" libs="$3"; shift 3
  local def="$O/obj/$name.def" objs=() pids=() f o
  printf 'LIBRARY %s.dll\nEXPORTS\n' "$name" > "$def.new"; for n in $names; do echo "  $n" >> "$def.new"; done
  cmp -s "$def.new" "$def" && rm -f "$def.new" || mv -f "$def.new" "$def"
  for f in "$@"; do
    o="$O/obj/$name-$(basename "$f").o"; objs+=("$o")
    if newer "$o" "$f" "${HEADERS[@]}"; then echo "  编译 $(basename "$f")"; "${Z[@]}" -c "$f" -o "$o" & pids+=($!); fi
  done
  for j in "${pids[@]}"; do wait "$j" || fail "C++ 编译出错（见上面）"; done
  if newer "$B/$name.dll" "${objs[@]}" "$def"; then
    "${Z[@]}" -shared -s "${objs[@]}" "$def" $libs -o "$B/$name.dll" || fail "$name.dll 链接出错（见上面）"
    rm -f "$B/$name.lib" "$B/$name.pdb"
  fi
}
NATIVE=("$P/app/Core/SkeletonFit.cpp" "$P/app/Core/BodyMask.cpp")
for f in "$P"/windows/src/native/*.cpp; do case "$(basename "$f")" in ._*|Video.cpp) ;; *) NATIVE+=("$f");; esac; done
echo "C++ → KinectCore.dll、KinectVideo.dll"
dll KinectCore "$CORE_NAMES" "" "${NATIVE[@]}"
dll KinectVideo "$VIDEO_NAMES" "-lmfplat -lmfreadwrite -lole32" "$P/windows/src/native/Video.cpp"
# 只许依赖每台 Windows 10/11 都有的 DLL（C++ 运行库已经静态链接进去）；媒体组件只给 KinectVideo.dll 用
BASE=(kernel32.dll user32.dll advapi32.dll ntdll.dll msvcrt.dll ucrtbase.dll 'api-ms-win-crt-*' 'api-ms-win-core-*')
python3 "$O/pe.py" "$B/KinectCore.dll" $CORE_NAMES -- "${BASE[@]}" || fail "KinectCore.dll 检查没通过"
python3 "$O/pe.py" "$B/KinectVideo.dll" $VIDEO_NAMES -- "${BASE[@]}" mfplat.dll mfreadwrite.dll ole32.dll || fail "KinectVideo.dll 检查没通过"

# ───────────── C# → KinectMoCap.exe ─────────────
UI="$P/windows/src/ui"; LIST="$O/obj/sources.txt"
printf 'using System.Reflection;\n[assembly: AssemblyVersion("%s.0")]\n[assembly: AssemblyFileVersion("%s.0")]\n' "$V" "$V" > "$O/obj/Version.cs.new"
sed -E "s/<assemblyIdentity version=\"[0-9.]+\" name=\"KinectMoCap\.app\"/<assemblyIdentity version=\"$V.0\" name=\"KinectMoCap.app\"/" "$UI/app.manifest" > "$O/obj/app.manifest.new"
grep -q "version=\"$V.0\"" "$O/obj/app.manifest.new" || fail "app.manifest 里没有找到版本号"
for f in Version.cs app.manifest; do cmp -s "$O/obj/$f.new" "$O/obj/$f" && rm -f "$O/obj/$f.new" || mv -f "$O/obj/$f.new" "$O/obj/$f"; done
CS+=("$O/obj/Version.cs")
printf '%s\n' "${CS[@]}" > "$LIST.new"; cmp -s "$LIST.new" "$LIST" && rm -f "$LIST.new" || mv -f "$LIST.new" "$LIST"
if newer "$B/KinectMoCap.exe" "${CS[@]}" "$LIST" "$O/obj/app.manifest" "$UI/icon.ico" "$0"; then
  echo "C# → KinectMoCap.exe（${#CS[@]} 个文件）"
  R="$W/net48/build/.NETFramework/v4.8"; REFS=()
  for r in mscorlib System System.Core System.Numerics System.Xaml WindowsBase PresentationCore PresentationFramework System.IO.Compression System.IO.Compression.FileSystem System.Windows.Forms System.Drawing; do REFS+=("-r:$R/$r.dll"); done
  rm -f "$B/KinectMoCap.exe"
  "$W/dotnet/dotnet" "$W/roslyn/tasks/netcore/bincore/csc.dll" -nologo -noconfig -nostdlib -langversion:latest -target:winexe -platform:x64 -optimize+ -unsafe+ -deterministic \
    -codepage:65001 -warn:4 -nowarn:1701,1702 -win32icon:"$UI/icon.ico" -win32manifest:"$O/obj/app.manifest" -out:"$B/KinectMoCap.exe" \
    "${REFS[@]}" -r:"$W/kinect/lib/net45/Microsoft.Kinect.dll" "${CS[@]}" | sed "s|$P/||" || fail "C# 编译出错（见上面）"
  [ -f "$B/KinectMoCap.exe" ] || fail "C# 编译出错（见上面）"
fi
python3 "$O/pe.py" "$B/KinectMoCap.exe" -- mscoree.dll || fail "KinectMoCap.exe 检查没通过"

# ───────────── 程序文件夹 ─────────────
# 不带 KinectMoCap.exe.config：Windows 平时不显示扩展名，它看上去就叫 KinectMoCap.exe，会被当成程序去点。要的设置写在 App.cs 里
rm -f "$B/KinectMoCap.exe.config" "$P/windows/KinectMoCap/KinectMoCap.exe.config"
cp -f "$P/touchdesigner/avatars.py" "$B/avatars.py" || fail "找不到 touchdesigner/avatars.py"
cp -f "$P/windows/程序说明.txt" "$B/程序说明.txt" || fail "找不到 windows/程序说明.txt"
[ -e "$B/Microsoft.Kinect.dll" ] && fail "程序文件夹里不能放 Microsoft.Kinect.dll（微软的许可不允许，它随驱动安装）"
FILES=(KinectMoCap.exe KinectCore.dll KinectVideo.dll avatars.py 程序说明.txt)
rm -rf "${B:?}/licenses"; mkdir -p "$B/licenses" "$P/windows/KinectMoCap/licenses" || fail "建不了 windows/KinectMoCap"
python3 - "$P" "$B/licenses" <<'EOF' || fail "许可证文件出错"
# 自己的和编进 DLL 里的第三方部分的许可证，换成记事本能看的格式
import sys, glob, os
for f in [sys.argv[1] + '/LICENSE', sys.argv[1] + '/THIRD_PARTY.md'] + sorted(glob.glob(sys.argv[1] + '/windows/licenses/[!.]*')):
    n = os.path.splitext(os.path.basename(f))[0] + '.txt'
    open(os.path.join(sys.argv[2], n), 'wb').write(b'\xef\xbb\xbf' + open(f, encoding='utf-8-sig').read().replace('\n', '\r\n').encode('utf-8'))
EOF
for f in "$B"/licenses/*.txt; do FILES+=("licenses/$(basename "$f")"); done
for f in "${FILES[@]}"; do cp -fX "$B/$f" "$P/windows/KinectMoCap/$f" || fail "复制 $f 出错"; done
rm -f "$P/windows/KinectMoCap/._licenses"; for f in "${FILES[@]}"; do rm -f "$P/windows/KinectMoCap/$(dirname "$f")/._$(basename "$f")"; done      # Mac 在 U 盘上留的附属文件，Windows 上看着像另一个程序
python3 - "$B" "$O/KinectMoCap.zip" "${FILES[@]}" <<'EOF' || fail "打包出错"
import sys, zipfile, os
src, out, names = sys.argv[1], sys.argv[2], sys.argv[3:]
with zipfile.ZipFile(out + '.new', 'w', zipfile.ZIP_DEFLATED, compresslevel=9) as z:
    for n in names: z.write(os.path.join(src, n), 'KinectMoCap/' + n)      # 中文文件名按 UTF-8 存，带 UTF-8 标记
os.replace(out + '.new', out)
EOF
cp -f "$O/KinectMoCap.zip" "$P/windows/KinectMoCap.zip" || fail "复制压缩包出错"
echo "好了：windows/KinectMoCap 和 windows/KinectMoCap.zip（$(( $(stat -f %z "$P/windows/KinectMoCap.zip") / 1024 )) KB）"
