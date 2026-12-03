# Benchmark results (roadmap 3.6)

Written by `dotnet run --project pdf/tools/bench -c Release -- report` on 2026-12-03. The corpus and the measures are described in
[README.md](README.md); run `make`, `run` and `report` again before a release and commit this file.

- **PC:** Microsoft Surface Laptop, 7th Edition, Snapdragon(R) X 12-core X1E80100 @ 3.40 GHz (12 logical processors), 32 GB RAM, Microsoft Windows 10.0.26340 Arm64, .NET 10.0.15.
- **Build:** commit 4d731c66, win-arm64, Release (optimized); each measure is the median of 3 runs, each in a fresh process.
- Inkvolt PDF 1.21.0 speed work (this branch), 2026-12-03; the only app running, PC otherwise idle

## The corpus

| File | What | Size | SHA-256 |
|---|---|---|---|
| `text.pdf` | 5,000-page text document: real paragraphs in Times, Helvetica, Courier and Helvetica-Bold (standard fonts, Flate content) | 8.0 MB | `1d6aa048fa3b78d0…` |
| `scan.pdf` | 500-page scan: 300 dpi grayscale JPEG pages (2550 × 3300 px) with paper noise, text-like lines and specks | 428.2 MB | `50bfafecc72d6468…` |
| `drawings.pdf` | 400-sheet drawing set (ARCH D, 36 × 24 in): hatching, polylines and circles, 72,000 paths per sheet, a title block | 1,017.0 MB | `f5067a3ce4224aef…` |
| `comments.pdf` | 250-page text document with 10,000 comments: notes, highlights, underlines, strike-outs, boxes, circles, ink, text boxes, with popups, and replies | 6.5 MB | `efdfd602a82dbe54…` |

## Measures against the targets

| Measure | Target | `text.pdf` | `scan.pdf` | `drawings.pdf` | `comments.pdf` |
|---|---|---|---|---|---|
| Pages |  | 5,000 | 500 | 400 | 250 |
| First page (read + open + render) | < 1 s | 0.43 s pass | 0.27 s pass | 1.26 s **miss** | 1.08 s **miss** |
|   of which: read the file / open / render |  | 5 / 381 / 48 ms | 0 / 33 / 240 ms | 0 / 24 / 1,238 ms | 4 / 1,022 / 57 ms |
| Scrolling proxy: 20 pages after a cold open, ms/page (slowest) | no page > 200 ms | 19 ms (57) pass | 51 ms (268) **miss**, 1 over | 493 ms (1,611) **miss**, 10 over | 23 ms (71) pass |
|   the same pages again, engine still holding them: ms/page |  | 6 ms | 35 ms | 667 ms | 10 ms |
| Find a word across all pages | < 5 s | 3.53 s pass ("lantern": 11,011 hits) | 0.90 s pass ("lantern": 0 hits) | 25.39 s **miss** ("detail": 80 hits) | 1.28 s pass ("lantern": 579 hits) |
|   find workers started, pages they read |  | 8 (4,941 pages) | 6 (455 pages) | 8 (396 pages) | 0 (0 pages) |
| Comment list ready | < 2 s | 0.14 s pass (0 comments) | 0.58 s pass (0 comments) | 0.92 s pass (0 comments) | 0.66 s pass (10,000 comments) |
| Peak working set | < 1.5 GB | 0.33 GB pass | 0.18 GB pass | 0.19 GB pass | 0.24 GB pass |
|   with the find workers' peaks added (an upper bound) | < 1.5 GB | 0.93 GB pass | 0.59 GB pass | 0.64 GB pass | 0.24 GB pass |
| On-screen scroll (app, 4 s at 1,500 px/s): frames per second | 60 fps | 58 fps pass, longest gap 39 ms | 60 fps pass, longest gap 34 ms | 60 fps pass, longest gap 43 ms | 56 fps pass, longest gap 182 ms |
|   frames with a blank page |  | 1 of 232 | 17 of 242 | 240 of 240 | 9 of 225 |
|   pages still blank 200 ms after the scroll stops | none | 0 pass | 0 pass | 5 **miss** | 0 pass |

## What missed

- `scan.pdf`: 1 of the first 20 pages took over 200 ms to render (slowest 268 ms; 51 ms on average).
- `drawings.pdf`: first page in 1.3 s (reading the file 0.0 s, opening 0.0 s, the render 1.2 s).
- `drawings.pdf`: 10 of the first 20 pages took over 200 ms to render (slowest 1,611 ms; 493 ms on average).
- `drawings.pdf`: find across 400 pages took 25.4 s.
- `drawings.pdf`: on-screen scroll at 60 fps, 5 page(s) still blank 200 ms after the scroll stopped.
- `comments.pdf`: first page in 1.1 s (reading the file 0.0 s, opening 1.0 s, the render 0.1 s).
