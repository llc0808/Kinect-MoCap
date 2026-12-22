#!/bin/bash
# 开发用：在仿真的 TouchDesigner 里检查 touchdesigner/avatars.py（搭建、重搭、计算、暂停、教程）。仿真只认官方文档里印着的参数名，真的 TouchDesigner 还是要另外试。
export LC_ALL=en_US.UTF-8; T="$(cd "$(dirname "$0")/../touchdesigner/test" && pwd)"; bad=0
for t in build "math slash" "math lead" "math under" "math num" pause tutorial; do
  set -- $t; if out="$(python3 "$T/test_$1.py" $2 2>&1)"; then echo "✓ ${t}　$(echo "$out" | grep -v '^断线' | tail -1 | cut -c1-150)"; else echo "✗ ${t}"; echo "$out" | tail -5; bad=1; fi
done
[ $bad = 0 ] && echo 全部通过; exit $bad
