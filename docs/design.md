# TakeSplitter design

## Problem

Raw camcorder footage comes in two shapes that both get in the way of editing:

- **Sharded recordings.** Cards formatted FAT32 or written as AVCHD split one press of the record
  button into consecutive 2 GiB or 4 GiB files (`00000.MTS`, `00001.MTS`, ...). The take is one, the
  files are many.
- **Rolling recordings.** The operator keeps the camera running across takes: director says cut,
  everyone resets, the slate comes in, action. One file, many takes.

The tool must join the first and split the second, never modify the originals, and leave a trail an
editor can use.

## Pipeline

```
scan -> probe -> group spans -> extract features -> detect -> segment -> review -> export
```

**Scan and probe.** `LocalFolderSource` lists video files; `Ffprobe` reads duration, resolution,
frame rate, codecs, field order, timecode and creation time.

**Group spans.** `SpanGrouper` joins consecutive files when the earlier one is within 3 % of a known
size limit, names are numerically consecutive in the same folder, stream parameters match and the
modification times are close. Joined files become one `Source` with a continuous timeline; ffmpeg
reads them through the concat demuxer.

**Extract features.** `FeatureExtractor` runs ffmpeg once per source and streams raw output:
64x36 grey frames sampled at 15 fps and mono 16 kHz PCM in 100 ms windows
(RMS and peak in dBFS). Per frame it keeps the mean luma, the spatial standard deviation (near zero
on a blank frame of any colour), the 32-bin histogram distance and the 8x6 block-mean distance to the
previous frame, and for each of those a *step* ratio: the one-frame change divided by the change
over 0.35 s on either side. A hard cut scores near 1; a pan, where the change accumulates frame by
frame, scores well below. Decoding dominates the cost. The cut rule was tuned at 15 fps; at the full 25 fps a stop/start on a digitised tape often spreads over two frames and the one-frame change halves, which cost about a fifth of the cuts on real footage, so analysis samples at 15 fps whatever the source rate. `ffprobe`
packet timestamps give clock jumps.
Everything lands in a `FeatureTrack` cached under the project's cache directory, keyed by the files'
path, size and mtime. `ProxyBuilder` writes a 360p H.264 proxy next to it.

**Detect.** Each `IBoundaryDetector` turns the track into `BoundaryEvidence` with a time range, a
signal name and a strength:

| Signal    | What it sees                                                                 | Weight (tape / narrative) |
|-----------|------------------------------------------------------------------------------|--------------------------:|
| `pts`     | Presentation clock jumps inside a file: camera paused                        | 1.0 / 1.0                 |
| `visual`  | A hard cut: block or histogram change at least 1.5x anything within 0.4 s, and at least 75% of the change over 0.35 s on both sides | 1.0 / 0.6 |
| `black`   | Blank frames (luma below 18, or spatial std-dev below 6: black, blue, grey) for 0.3 s (tape) or 0.6 s | 1.0 / 0.8 |
| `silence` | RMS below -45 dBFS for at least 1.5 s                                        | 0 / 0.5                   |
| `clap`    | A transient that rises 20 dB over the floor to above -12 dBFS and decays     | 0 / 0.9                   |

The cut rule was tuned on three digitised Hi8/DV tapes (1999, 2001, 2006) by labelling cuts against
frame contact sheets: 97% of the detections were real cuts and about 90% of the labelled cuts were
found; the misses were cuts inside fast handheld motion. Audio level jumps at a cut turned out to be
barely better than chance on home video, so the tape preset ignores audio entirely.

**Segment.** `Segmenter` weights evidence by the preset, clusters evidence closer than the merge
window, combines each cluster with a noisy-OR, and keeps clusters above the cut threshold. The
stretches between cuts are takes; the cut region itself (the silence, the black) belongs to neither.
Takes shorter than the preset minimum fold into a neighbour. Confidence is the weaker of a take's two
boundaries; source edges count as certain.

**Review.** `ReviewServer` is an ASP.NET Core minimal API over one project file, with the page
embedded in the assembly. It serves the proxy with range requests, a downsampled waveform and luma
strip, and endpoints to trim, split, merge, create, delete, confirm and reject takes, to re-detect
with other thresholds, and to run an export job with progress.

**Export.** `FfmpegCutter` cuts with `-ss` before the input. Copy mode stream-copies video and audio
(Blu-ray PCM is re-encoded to AAC when the container is MP4), so cuts snap to keyframes and handles
add slack. Re-encode mode uses libx264 and AAC and deinterlaces interlaced sources. The start
timecode is shifted to the take's offset and the recording time is written as `creation_time`.
`ManifestWriter` produces `takes.csv` and `takes.json`.

## Project file

`*.takes.json` holds the input path, the preset, the sources (with their files and stream details) and
the takes (in/out, confidence, signals, status, scene, label). Analysis saves after every source, so
a long run can be resumed, and reviewed takes survive a re-analysis of the same files.

## File source abstraction

`IFileSource` has three operations: list files under a root, give ffmpeg something it can open for a
file, and store an output. `LocalFolderSource` is the only implementation today. It also recognises
OneDrive Files On-Demand placeholders so the tool can warn before reading them triggers a download.

## Hosted mode (built, first version)

Footage already in OneDrive removes the main objection to a cloud service: nothing has to be uploaded
from a home connection.

- **Sign in** with a Microsoft account through MSAL, scope `Files.ReadWrite`. Work accounts may need
  one admin consent.
- **Pick footage** from the OneDrive folder tree. Graph already returns duration and a thumbnail per
  video.
- **Analyze** in a worker container with ffmpeg and whisper.cpp. Graph's download URLs support range
  requests, so ffmpeg can read them directly. Proxies, waveforms and feature caches go to blob
  storage; project state to a small database. Temp copies are deleted when the job ends.
- **Review** with the same page, proxy streamed from blob storage.
- **Export** through Graph upload sessions into a `Takes` folder next to the originals, plus the
  manifest. The user's OneDrive client syncs them down.

Infrastructure sketch on Azure: Container Apps for API and workers (scale to zero), Storage Queues,
Blob Storage, Postgres flexible server. CPU Whisper with the base or small model runs around real
time; a GPU only matters at volume.

`OneDriveSource : IFileSource` is the only new engine-facing code. The analyzer, detectors, segmenter
and cutter stay as they are. The first version keeps everything in one container with the share
mounted at `/data`: `JobRunner` is a background service with an in-process queue, `JobStore` mirrors
jobs to JSON files, and the review API is mounted per job with the OneDrive source as its file source.
Queues and blob storage are the upgrade path if several users share one deployment.

Runs survive a container restart. The job file records the owner's identity claims; the MSAL token
cache is persisted, encrypted, on the share (a small file-backed `IDistributedCache`), so after a
restart `JobRunner` rebuilds a principal from the claims, gets a Graph token silently from the cache
and re-queues every run that was busy. Downloaded footage and per-file feature caches are on the
share too, so the resumed run only redoes the file it was in the middle of. When the cache has no
usable token the run waits in the `Interrupted` state and resumes the next time its owner opens
the app; a failed or cancelled run can be resumed from its button as well.

## Later detectors

- **Speech cues.** Transcribe with Whisper and match "action", "cut", "rolling", "reset" and spoken
  scene and take numbers. On narrative shoots this is the strongest signal and labels takes for free.
- **Slate on screen.** A small detector for the clapperboard plus OCR of the scene and take fields.
  A printed QR or ArUco slate makes this exact.
- **Recording metadata.** AVCHD streams carry per-GOP record date and time in H.264 SEI user data;
  a jump there is a stop/start even when the clock does not jump.

## Testing

Unit tests cover the segmenter, span grouping, naming, timecode arithmetic and each detector on
synthetic feature tracks. End-to-end tests build footage with ffmpeg's `testsrc` and `sine` sources,
blank out gaps with `drawbox` and `volume`, and check the detected takes, the cache, both export modes
and the output durations. Real footage should be scored with hand-marked boundaries: precision and
recall within one second, per preset.
