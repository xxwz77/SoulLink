#!/usr/bin/env bash
# Run in the x64 MinGW build environment with GCC, GNU make and NASM on PATH.
# Pass a clean, verified FFmpeg 8.1.4 source directory and an output prefix.
set -euo pipefail
source_dir=$(cd "${1:?FFmpeg 8.1.4 source directory required}" && pwd)
prefix=${2:?Absolute output prefix required}
[[ "$prefix" == /* ]] || { echo "Output prefix must be absolute" >&2; exit 2; }
[[ "$(cat "$source_dir/RELEASE")" == "8.1.4" ]] || { echo "Expected FFmpeg 8.1.4" >&2; exit 2; }

# Keep generic x64 code runnable on machines without AVX. FFmpeg dispatches
# individual assembly routines using CPU and OS capability checks at runtime.
unset CFLAGS CXXFLAGS CPPFLAGS ASFLAGS
"$source_dir/configure" --prefix="$prefix" --cc=gcc --cxx=g++ \
    --arch=x86_64 --target-os=mingw32 --disable-autodetect --disable-everything \
    --disable-avformat --disable-avfilter --disable-avdevice --disable-swresample \
    --disable-programs --disable-doc --enable-runtime-cpudetect --enable-x86asm \
    --enable-shared --disable-static --enable-avcodec --enable-avutil --enable-swscale \
    --enable-decoder=h264 --enable-parser=h264 --enable-d3d11va \
    --enable-hwaccel=h264_d3d11va,h264_d3d11va2
make -j"${JOBS:-4}"
make install
