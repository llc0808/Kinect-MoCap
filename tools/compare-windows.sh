#!/bin/bash
# 开发用：给 Windows 版的骨架打分，项目和 compare.sh 一样。在 Mac 上算，编译选项同 Windows 成品（不用融合乘加）。只打印结果，不往录制文件夹里写东西。
#   tools/compare-windows.sh <录制文件夹>        表里“我们的”就是 Windows 版
set -uo pipefail
P="$(cd "$(dirname "$0")/.." && pwd)"; R="$(cd "$1" && pwd)" || exit 2; C="$HOME/Library/Caches/Kinect-MoCap"
[ -f "$R/sdk_bodies.jsonl" ] || { echo "这个文件夹里没有 sdk_bodies.jsonl，不是在 Windows 上录的"; exit 2; }
O="$(mktemp -d "$(cd "${TMPDIR:-/tmp}" && pwd)/kinect-score.XXXXXX")"; trap 'rm -rf "${O:?}"' EXIT
OUT="$C/wintest-score" MORECXX=-ffp-contract=off NATIVE="" FILES="Types.cs Calibration.cs Shared.cs Avatars.cs Tracker.cs" "$P/tools/win-test.sh" "$P/windows/test/TrackerTest.cs" "$R" "$O/ours_0.jsonl" 1 || exit 1
python3 "$P/tools/compare/metrics.py" "$R" "$O" || exit 1
L="$P/tools/compare/labels/$(basename "$R").json"; [ -f "$L" ] || exit 0
"$P/tools/dev-probe.sh" build "$P/tools/compare/labels_main.swift" && KINECT_MOCAP_SHADERS="$P/app/Shaders" "$C/build/labels_main" "$R" "$L" "$O/points.jsonl" "$O/ours_0.jsonl" 2> /dev/null && python3 "$P/tools/compare/labels.py" "$L" "$O/points.jsonl"
