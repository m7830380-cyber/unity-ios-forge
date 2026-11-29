#!/bin/bash
# Builds forge_native.cpp + its third-party sources.
#   build_native.sh <deps dir> <output: libforgenative.a | libforgenative.so> <arm64|host> [jobs]
# iOS:  CC/CXX = xcrun -sdk iphoneos clang(++), AR via libtool.  host (desktop test harness): system clang.
set -euo pipefail
DEPS="$(cd "$1" && pwd)"; OUT="$2"; ARCH="$3"; JOBS="${4:-4}"
HERE="$(cd "$(dirname "$0")" && pwd)"
OBJ="$(mktemp -d)"
if [ "$ARCH" = arm64 ]; then
  CC="xcrun -sdk iphoneos clang -arch arm64 -miphoneos-version-min=15.0"
  CXX="xcrun -sdk iphoneos clang++ -arch arm64 -miphoneos-version-min=15.0"
  ASTC="-DASTCENC_NEON=1 -DASTCENC_SSE=0 -DASTCENC_AVX=0 -DASTCENC_POPCNT=0 -DASTCENC_F16C=0"
  EXTRA=""
else
  CC="clang"; CXX="clang++"
  ASTC="-DASTCENC_NEON=0 -DASTCENC_SSE=0 -DASTCENC_AVX=0 -DASTCENC_POPCNT=0 -DASTCENC_F16C=0"
  EXTRA="-fPIC -DFORGE_HOSTTEST"
fi
COMMON="-O2 -g0 -fvisibility=hidden $EXTRA"
INC="-I$DEPS/hlslcc -I$DEPS/hlslcc/include -I$DEPS/hlslcc/src -I$DEPS/hlslcc/src/internal_includes -I$DEPS/hlslcc/src/cbstring -I$DEPS/lz4/lib -I$DEPS/astcenc/Source -I$DEPS/bcdec -I$DEPS/crunch/inc"
jobs=()
add() { jobs+=("$1|$2|$3"); }   # compiler|flags|source
for f in "$DEPS"/hlslcc/src/*.cpp; do add CXX "-std=c++11 -w $INC" "$f"; done
for f in "$DEPS"/hlslcc/src/cbstring/*.c; do add CC "-w $INC" "$f"; done
add CC "-w" "$DEPS/lz4/lib/lz4.c"
add CC "-w" "$DEPS/lz4/lib/lz4hc.c"
for f in "$DEPS"/astcenc/Source/astcenc_*.cpp; do add CXX "-std=c++14 -w $ASTC" "$f"; done
add CXX "-std=c++17 -Wall -Wno-unused-function $INC $ASTC" "$HERE/forge_native.cpp"
# bash 3.2 (macOS) has no `wait -n`: compile in groups of $JOBS
i=0
for j in "${jobs[@]}"; do
  IFS='|' read -r c fl src <<< "$j"
  o="$OBJ/$i-$(basename "$src").o"; i=$((i+1))
  if [ "$c" = CC ]; then $CC $COMMON $fl -c "$src" -o "$o" & else $CXX $COMMON $fl -c "$src" -o "$o" & fi
  if [ $((i % JOBS)) -eq 0 ]; then wait; fi
done
wait
n=$(( $(ls "$OBJ" | grep -c '\.o$') ))
[ "$n" -eq "${#jobs[@]}" ] || { echo "compiled $n of ${#jobs[@]}"; exit 1; }
if [ "$ARCH" = arm64 ]; then
  xcrun -sdk iphoneos libtool -static -o "$OUT" "$OBJ"/*.o
else
  $CXX -shared -o "$OUT" "$OBJ"/*.o -lz -lpthread
fi
rm -rf "$OBJ"
echo "built $OUT from $n objects"
