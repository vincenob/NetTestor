#!/usr/bin/env bash
# Generates synthetic "camcorder" footage to try TakeSplitter without real files.
# Each clip is a test pattern with a tone; takes are separated by black + silent gaps,
# and the second clip also has a clap-like transient at the start of each take.
set -euo pipefail
out="${1:-samples/footage}"
mkdir -p "$out"

# Clip 1: 40 s, three takes (0-12, 15-27, 30-40)
ffmpeg -y -hide_banner -loglevel error \
  -f lavfi -i "testsrc=size=640x360:rate=25:duration=40" \
  -f lavfi -i "sine=frequency=330:sample_rate=48000:duration=40" \
  -filter_complex "[0:v]drawbox=enable='between(t,12,15)+between(t,27,30)':color=black:t=fill[v];[1:a]volume=enable='between(t,12,15)+between(t,27,30)':volume=0[a]" \
  -map "[v]" -map "[a]" -c:v libx264 -preset veryfast -g 12 -pix_fmt yuv420p -c:a aac \
  -metadata creation_time=2024-05-01T14:30:00Z "$out/00001.MP4"

# Clip 2: 30 s, camera kept rolling; takes separated only by 2 s of silence, each starting with a clap
ffmpeg -y -hide_banner -loglevel error \
  -f lavfi -i "smptebars=size=640x360:rate=25:duration=30" \
  -f lavfi -i "sine=frequency=220:sample_rate=48000:duration=30" \
  -f lavfi -i "anoisesrc=color=white:sample_rate=48000:duration=30:amplitude=0.9" \
  -filter_complex "[1:a]volume=enable='between(t,10,12)+between(t,20,22)':volume=0,volume=0.2[tone];[2:a]volume=enable='between(t,0,0.05)+between(t,12,12.05)+between(t,22,22.05)':volume=1:eval=frame,volume=enable='not(between(t,0,0.05)+between(t,12,12.05)+between(t,22,22.05))':volume=0:eval=frame[clap];[tone][clap]amix=inputs=2:normalize=0[a]" \
  -map 0:v -map "[a]" -c:v libx264 -preset veryfast -g 12 -pix_fmt yuv420p -c:a aac \
  -metadata creation_time=2024-05-01T15:10:00Z "$out/00002.MP4"

echo "Sample footage in $out"
