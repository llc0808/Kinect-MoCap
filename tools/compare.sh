#!/bin/bash
# 比较微软骨架和我们的骨架。用法：compare.sh <在 Windows 上录的文件夹>。结果放在该文件夹的“对比”里。要装 ffmpeg。
set -uo pipefail
P="$(cd "$(dirname "$0")/.." && pwd)"; R="$(cd "$1" && pwd)"; O="$R/对比"; B="$HOME/Library/Caches/Kinect-MoCap/build"; N=3
[ -f "$R/sdk_bodies.jsonl" ] || { echo "这个文件夹里没有 sdk_bodies.jsonl，不是在 Windows 上录的"; exit 1; }
command -v ffmpeg > /dev/null || { echo "没有 ffmpeg，画不了对照视频。可以用 brew install ffmpeg 装"; exit 1; }
mkdir -p "$O"; "$P/tools/dev-probe.sh" build "$P/tools/compare/solve_main.swift" || exit 1
export KINECT_MOCAP_SHADERS="$P/app/Shaders"
rm -f "${O:?}"/ours_*.jsonl "${O:?}"/seg_*.mp4 "${O:?}"/log_*.txt "${O:?}/对照视频.mp4" "${O:?}/对比结果.md"      # 上一次的结果不能混进来
PIDS=(); for i in $(seq 0 $((N-1))); do "$B/solve_main" "$R" "$O" $i $N > "$O/log_$i.txt" 2>&1 & PIDS+=($!); done
BAD=; for i in $(seq 0 $((N-1))); do wait "${PIDS[$i]}" || BAD=1; grep -v FBBA "$O/log_$i.txt"; done
[ -z "$BAD" ] || { echo "有一段没有算完，这次没有结果"; exit 1; }
rm -f "${O:?}"/log_*.txt
for i in $(seq 0 $((N-1))); do echo "file 'seg_$i.mp4'"; done > "$O/list.txt"
ffmpeg -loglevel error -y -f concat -safe 0 -i "$O/list.txt" -c copy "$O/对照视频.mp4" && for i in $(seq 0 $((N-1))); do rm -f "$O/seg_$i.mp4"; done
python3 "$P/tools/compare/metrics.py" "$R" "$O"
# 这段录制有标注过的画面时，再按标注打一次分
L="$P/tools/compare/labels/$(basename "$R").json"
if [ -f "$L" ]; then
  "$P/tools/dev-probe.sh" build "$P/tools/compare/labels_main.swift" && "$B/labels_main" "$R" "$L" "$O/points.jsonl" "$O"/ours_*.jsonl 2> /dev/null && python3 "$P/tools/compare/labels.py" "$L" "$O/points.jsonl" "$O/对比结果.md"
  rm -f "${O:?}/points.jsonl"
fi
