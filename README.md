# TakeSplitter

Splits raw camcorder recordings into one file per take.

A camcorder gives you two kinds of mess: a recording the camera sharded into 2 GB or 4 GB files, and a
recording where the camera kept rolling across several takes. TakeSplitter reassembles the first and
cuts the second, then writes one clip per take with a manifest you can import into an editor.

This repository holds the **core library** and the **local mode**: a command line tool plus a local
review page served from your own machine. A hosted mode that reads footage straight from OneDrive
through Microsoft Graph is designed but not built yet; see [docs/design.md](docs/design.md).

## How it works

1. **Scan.** Walk a folder (a card's `PRIVATE/AVCHD`, a OneDrive sync folder, anything), probe every
   video with `ffprobe`, and regroup spanned files into one logical recording.
2. **Analyze.** Decode each recording once at low resolution and keep a small feature track: mean
   luma and histogram change at 5 fps, RMS and peak audio level in 100 ms windows, and stream clock
   jumps. A 360p proxy is written for the review page. Both are cached, so changing thresholds later
   never touches the footage again.
3. **Detect.** Five detectors turn features into boundary evidence: stream clock discontinuities,
   silence gaps, slate claps, black frames, and visual cuts. A preset weights them, evidence close in
   time is combined, and anything above the cut threshold becomes a cut.
4. **Review.** A local web page shows the waveform, the proposed takes and the proxy video. Trim,
   split, merge, confirm, reject, label.
5. **Export.** Each take becomes its own file, by default a lossless stream copy snapped to keyframes
   with two second handles, or a frame accurate re-encode. `takes.csv` and `takes.json` describe
   every clip. Timecode and recording time are carried into each output.

## Requirements

- .NET 8 SDK
- `ffmpeg` and `ffprobe` on `PATH` (or set `TAKESPLIT_FFMPEG` / `TAKESPLIT_FFPROBE`), built with
  libx264 and AAC for proxies and re-encoding

## Quick start

```bash
dotnet build
alias takesplit='dotnet src/TakeSplitter.Cli/bin/Debug/net8.0/takesplit.dll'

takesplit doctor                                   # checks ffmpeg
samples/make-sample.sh samples/footage             # synthetic footage to play with

takesplit analyze samples/footage --preset narrative -o shoot.takes.json
takesplit takes shoot.takes.json
takesplit review shoot.takes.json                  # opens http://127.0.0.1:5123
takesplit export shoot.takes.json --out takes --mode copy --handles 2 \
    --name "{date}_{source}_T{take:00}"
```

`resegment` re-runs detection from the cache with another preset or thresholds, without decoding:

```bash
takesplit resegment shoot.takes.json --preset interview
```

### Presets

| Preset       | For                                          | Leans on                         |
|--------------|----------------------------------------------|----------------------------------|
| `narrative`  | Scripted shoots with a slate                 | clock jumps, claps, black        |
| `interview`  | Long sit-downs with pauses between questions | silence, clock jumps             |
| `event`      | Theatre, ceremonies, long continuous takes   | long silence, black, 10 s minimum|
| `continuous` | Camera left rolling on one set               | everything, lower threshold      |

### Export modes

- `copy` is instant and lossless but can only cut on keyframes. The in point moves back to the
  previous keyframe, and the handles give slack on top. On long GOP AVCHD that is up to a second.
- `reencode` is frame accurate and re-encodes with libx264 CRF 18 and AAC. Interlaced sources are
  deinterlaced.

### OneDrive sync folders

Point `analyze` at the synced folder. Files that OneDrive keeps online-only are placeholders;
reading one downloads it in full. The tool warns when it sees them, and
`--refuse-cloud-placeholders` turns that into an error so you can pin the folder first.

## Layout

```
src/TakeSplitter.Core     models, file sources, ffmpeg wrappers, analysis, detectors, segmenter, export
src/TakeSplitter.Server   local review API and the embedded web page (wwwroot/)
src/TakeSplitter.Cli      the `takesplit` command
tests/                    unit tests plus an end-to-end test that builds footage with ffmpeg
samples/                  synthetic footage generator
docs/design.md            the design, including the hosted OneDrive mode
```

Run the tests with `dotnet test`. The end-to-end tests skip themselves when ffmpeg is missing.

## Roadmap

- Speech cues ("action", "cut", spoken scene and take numbers) through a local Whisper model
- Slate detection and OCR for scene and take labels
- EDL and FCPXML export so takes land in an editor as separate clips
- OneDrive source through Microsoft Graph and a hosted worker, see the design doc
