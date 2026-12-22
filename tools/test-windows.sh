#!/bin/bash
# 开发用：在 Mac 上把 Windows 版能测的部分从头到尾测一遍，大约三分钟。
#   tools/test-windows.sh <录制文件夹>        只读这份录制；要在 Windows 上录的，里面有 sdk_bodies.jsonl
# 对照数据由 Mac 版的同一份源码当场生成（windows/test/mac/），所以改了任何一边，都能看出两边有没有变得不一样。
# 环境变量：KEEP=1 不删中间文件；ONLY="Osc Picture" 只跑名字里带这些字的
export LC_ALL=en_US.UTF-8; P="$(cd "$(dirname "$0")/.." && pwd)"; R="$(cd "$1" && pwd)" || exit 2; C="$HOME/Library/Caches/Kinect-MoCap"; D="$C/wintools/dotnet/dotnet"; M="$P/windows/test/mac"; cd "$P"
[ -f "$R/sdk_bodies.jsonl" ] || { echo "这个文件夹里没有 sdk_bodies.jsonl"; exit 2; }
T="$(mktemp -d "$(cd "${TMPDIR:-/tmp}" && pwd)/kinect-test.XXXXXX")"; L="$T/log"; mkdir -p "$L" "$T"/{demo,osc,picture,record,app,app2}
trap 'hdiutil detach -quiet "$T/small" 2>/dev/null; hdiutil detach -quiet "$T/pull" 2>/dev/null; hdiutil detach -quiet "$T/fat" 2>/dev/null; [ -n "$KEEP" ] && echo "中间文件在 $T" || rm -rf "${T:?}"' EXIT
export KINECT_MOCAP_SHADERS="$P/app/Shaders"

# run 名字 秒数 命令…：在后台跑，输出写进日志，最后一行记退出码和用时
run() {
  local n="$1" limit="$2" from=$SECONDS; shift 2
  if [ -n "$ONLY" ]; then local hit=; for w in $ONLY; do case "$n" in *$w*) hit=1;; esac; done; [ -n "$hit" ] || return 0; fi
  echo "$n" >> "$T/names"
  { LIMIT=$limit "$@" > "$L/$n.txt" 2>&1; echo "退出码 $? 用时 $((SECONDS - from)) 秒" >> "$L/$n.txt"; } &
}
within() { perl -e 'alarm $ENV{LIMIT}; exec @ARGV' "$@"; }
probe() { local m="$1"; shift; within "$C/build/$m" "$@" 2>&1 | grep -v FBBA; return "${PIPESTATUS[0]}"; }          # Mac 版那一边
cs() { local n="$1"; shift; within "$P/tools/win-test.sh" "$P/windows/test/$n.cs" "$@"; }                              # Windows 版那一边
rec() { within "$D" "$C/wintest-all-rec/RecordTest.dll" "$@"; }

cal() { OUT="$C/wintest-all-cal" FILES="Types.cs Calibration.cs Shared.cs" NATIVE="" cs CalTest "$R"; }
demo() { mkdir -p "$T/demo/swift" "$T/demo/out" && probe demo_dump_main "$T/demo/swift" && OUT="$C/wintest-all-demo" FILES="Types.cs Shared.cs Calibration.cs DemoSource.cs" NATIVE="Demo.cpp" cs DemoTest "$T/demo/swift" "$T/demo/out"; }
osc() { probe oscseq_main 47811 "$T/osc/seq.bin" "$T/osc/deg.bin" && OUT="$C/wintest-all-osc" FILES="Types.cs Shared.cs Calibration.cs Avatars.cs Osc.cs" NATIVE="" cs OscTest "$T/osc/seq.bin" "$T/osc/deg.bin" 47831; }
avatar() {
  probe avdump_main dump "$R" "$T/osc/av_rec.bin" 300 1000 & local a=$!; probe avdump_main dump demo "$T/osc/av_demo.bin" 0 300 & local b=$!; wait $a && wait $b || return 1
  OUT="$C/wintest-all-av" FILES="Types.cs Shared.cs Calibration.cs Avatars.cs" NATIVE="" cs AvatarTest "$T/osc/av_rec.bin" "$T/osc/av_demo.bin"; }
picture() { mkdir -p "$T/picture/mac" "$T/picture/win" && probe picture_dump_main "$R" "$T/picture/mac" 200,520,860,1220 && OUT="$C/wintest-all-pic" FILES="Types.cs Shared.cs Calibration.cs Avatars.cs Picture.cs" NATIVE="Picture.cpp" cs PictureTest "$T/picture/mac" "$T/picture/win"; }
pictureRules() { OUT="$C/wintest-all-pic2" FILES="Types.cs Shared.cs Calibration.cs Avatars.cs Picture.cs" NATIVE="Picture.cpp" cs PictureTest; }
joints() { rec joints "$R" "$T/record/joints.txt" && python3 "$M/record_joints.py" "$R/sdk_bodies.jsonl" "$T/record/joints.txt"; }
there() { rec record "$R" "$T/record/rec" && local f="$(head -1 "$T/record/rec/last.txt")" && probe record_mac_main open "$f" && rec broken "$f" "$T/record/broken"; }                     # Windows 录，Mac 开
back() { mkdir -p "$T/record/mac" && probe record_mac_main make "$R" "$T/record/mac" && local f="$(cat "$T/record/mac/mac.txt")" && rec mac "$f" "$T/record/mac.out" && python3 "$M/record_joints.py" "$f/bodies.jsonl" "$T/record/mac.out" "$f/depth_index.csv"; }      # Mac 录，Windows 开
text() { rec text "$T/record/text" && probe record_text_main "$T/record/text" && cmp "$T/record/text/cs.jsonl" "$T/record/text/swift.jsonl" && cmp "$T/record/text/cs.csv" "$T/record/text/swift.csv" && echo 两边写出的文字逐字节相同; }
disk() { hdiutil create -quiet -size "$2" -fs "$3" -volname "$1" -type SPARSE "$T/$1.sparseimage" && mkdir -p "$T/$1" && hdiutil attach -quiet -nobrowse -mountpoint "$T/$1" "$T/$1.sparseimage"; }
full() { disk small 60m HFS+ && rec full "$T/small/full"; }
gone() { disk pull 400m HFS+ && { ( sleep 3; diskutil eject force "$T/pull" > /dev/null ) & rec gone "$T/pull/gone"; }; }
fat() { disk fat 6g "MS-DOS FAT32" && rec fat "$T/fat"; }
tracker() { OUT="$C/wintest-all-track" FILES="Types.cs Calibration.cs Shared.cs Avatars.cs Tracker.cs" NATIVE="" within "$D" "$C/wintest-all-track/TrackerTest.dll" "$@"; }
scene() { SCENE="$1" tracker "$R" "$T/$1.jsonl" 1; }
kinect() { OUT="$C/wintest-all-kinect" NATIVE="" FILES="Types.cs Calibration.cs Shared.cs Json.cs Playback.cs Avatars.cs Recorder.cs" MORE="windows/test/FakeKinect.cs windows/src/ui/KinectSource.cs" cs KinectTest "$R"; }
app() { OUT="$C/wintest-all-app" DEFINE=KINECT MORE="windows/test/FakeKinect.cs windows/src/ui/KinectSource.cs" cs AppTest selftest "$T/app" "$R"; }
strict() { OUT="$C/wintest-all-strict" DEFINE=KINECT MORE="windows/test/FakeKinect.cs windows/src/ui/KinectSource.cs" MORECXX="-fsanitize=undefined,float-cast-overflow" MORECSC=-checked+ cs AppTest selftest "$T/app2" "$R"; }       # 越界转换、整数溢出当场报错

echo "先编译…"; from=$SECONDS
tools/dev-probe.sh core || exit 1
for m in demo_dump_main oscseq_main avdump_main picture_dump_main record_mac_main record_text_main; do tools/dev-probe.sh build "$M/$m.swift" || exit 1; done
OUT="$C/wintest-all-rec" FILES="Types.cs Shared.cs Calibration.cs Json.cs Recorder.cs Playback.cs Avatars.cs" NATIVE="" BUILD_ONLY=1 tools/win-test.sh windows/test/RecordTest.cs || exit 1
OUT="$C/wintest-all-track" FILES="Types.cs Calibration.cs Shared.cs Avatars.cs Tracker.cs" NATIVE="" BUILD_ONLY=1 tools/win-test.sh windows/test/TrackerTest.cs || exit 1
echo "编译 $((SECONDS - from)) 秒。第一批：和 Mac 版逐项对照…"
run Cal 60 cal
run Osc 200 osc; run Avatar 280 avatar; run Record-joints 100 joints; run Record-text 60 text; run Tracker-newcomer 60 tracker newcomer
wait
echo "第二批：画面、认人…"
run Picture 250 picture; for s in leave both renew blink cross; do run "Tracker-$s" 200 scene $s; done
wait
echo "第三批：看时间的测试，不能让电脑太忙…"
run Demo 200 demo                                          # 里面量每帧用时，要单独跑
wait
run Kinect 200 kinect; run App 300 app; run Record-there 200 there; run Record-back 100 back; run Record-vanish 60 rec vanish "$T/record/vanish"; run Record-full 60 full; run Record-gone 60 gone; run Record-fat 150 fat
wait
run App-strict 400 strict; run Record-slow 100 rec slow "$T/record/slow"; run Record-stopload 100 rec stopload "$T/record/stopload"; run Record-seek 60 rec seek "$R"; run Record-big 150 rec big "$R" "$T/record/big"
wait

bad=0; echo
[ -s "$T/names" ] || { echo "没有叫“${ONLY}”的测试，什么都没跑"; exit 2; }
while read -r n; do
  f="$L/$n.txt"; last="$(tail -1 "$f")"; good=
  case "$last" in "退出码 0 "*) good=1;; esac
  grep -qE '不对  |不对 有|^不对|不通过|失败  |超出$|没有结束|^Unhandled|runtime error|逐字节不同|处不同|没有回来' "$f" && good=
  grep -qE '通过|达标|全部正常' "$f" || good=
  [ -n "$good" ] || bad=$((bad + 1))
  printf '%s %-18s %s　%s\n' "$([ -n "$good" ] && echo ✓ || echo ✗)" "$n" "${last#退出码 }" "$(sed '$d' "$f" | grep -E '全部[通达正相]|项不|^通过|^不对|处不同|逐字节' | tail -1 | cut -c1-150)"
done < "$T/names"
[ $bad = 0 ] && echo "全部通过，用时 $SECONDS 秒" || { echo "$bad 项不对，用时 $SECONDS 秒"; KEEP=1; }
exit $bad
