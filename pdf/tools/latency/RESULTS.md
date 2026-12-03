# Interaction latency (roadmap 3.8)

Written by `dotnet run --project pdf/tools/latency -c Release -- run` on 2026-12-02 23:36. The scenarios, what is timed and how are in
[README.md](README.md); run it again on a Release build before a release and commit this file.

- **PC:** Microsoft Surface Laptop, 7th Edition, Snapdragon(R) X 12-core X1E80100 @ 3.40 GHz (12 logical processors), 32 GB RAM, Microsoft Windows 10.0.26340 Arm64.
- **Build:** commit 0e3277ff, Release. Each scenario runs in a fresh app with a fresh profile: one warm-up iteration (reported, not held to the targets), then the measured ones.
- Baseline: master's behaviour before the 1.21.0 speed work, on a PC also running other agent sessions (not idle). short-field run again after the capture fix (commit above).

## Targets

| Target | Scenario | Measured | |
|---|---|---:|---|
| no UI-thread block over 100 ms | check-box | 33.1 ms | met |
| memory growth < 2 MB per iteration | check-box | 0.4 MB | met |
| no UI-thread block over 100 ms | comments-filter | 63,512 ms | **missed** |
| no UI-thread block over 100 ms | ink | 37.1 ms | met |
| memory growth < 2 MB per iteration | ink | -0.7 MB | met |
| no UI-thread block over 100 ms | long-field | 17,344 ms | **missed** |
| field enter p95 < 50 ms | long-field | 69.4 ms | **missed** |
| memory growth < 2 MB per iteration | long-field | 25.3 MB | **missed** |
| no UI-thread block over 100 ms | open | 4,915 ms | **missed** |
| idle working set with a 1-page file < 300 MB | open | 523 MB | **missed** |
| no UI-thread block over 100 ms | page-down | 103 ms | **missed** |
| no UI-thread block over 100 ms | paragraph | 85.0 ms | met |
| editor keystroke p95 < 16 ms UI time | paragraph | 24.0 ms | **missed** |
| memory growth < 2 MB per iteration | paragraph | 1.5 MB | met |
| no UI-thread block over 100 ms | short-field | 36.2 ms | met |
| field enter p95 < 50 ms | short-field | 28.0 ms | met |
| editor keystroke p95 < 16 ms UI time | short-field | 16.7 ms | **missed** |
| field leave to new value shown p95 < 100 ms | short-field | 91.5 ms | met |
| field leave to final picture p95 < 300 ms | short-field | 91.5 ms | met |
| memory growth < 2 MB per iteration | short-field | 1.5 MB | met |
| no UI-thread block over 100 ms | sticky-note | 349 ms | **missed** |
| memory growth < 2 MB per iteration | sticky-note | 0.8 MB | met |
| no UI-thread block over 100 ms | undo-redo | 538 ms | **missed** |
| memory growth < 2 MB per iteration | undo-redo | 0.6 MB | met |
| zoom burst: no UI-thread block over 50 ms | zoom | 519 ms | **missed** |
| memory growth < 2 MB per iteration | zoom | 0.2 MB | met |

**12 of 26 missed.**

## Scenarios

### check-box

A check box: click it (on, then off the next time). Fixture: `check.pdf`; 30 measured iterations.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| toggle.shown | 31 | 8.2 | 22.7 | 34.5 | 0 |
| toggle.final | 31 | 54.9 | 74.6 | 150 | 0 |

UI-thread blocks: the longest per iteration p50 0.0 ms, max 33.1 ms; 12 over 16 ms, 0 over 50 ms, 0 over 100 ms; warm-up's longest 37.2 ms.

Memory after each iteration (after a full collection): private 513 → 539 MB (0.4 MB per iteration), working set 560 → 597 MB, managed 9.7 MB.

### comments-filter

The Comments pane's filter: type a word into it (the benchmark's comments.pdf, 10,000 comments, when it was made; else 500 comments), then clear it outside the timed phase. Few iterations: on 10,000 comments a key took 5 to 150 s at the baseline (2026-12-02). Fixture: `comments`; 3 measured iterations.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| type | 16 | 12,520 | 99,790 | 144,847 | 0 |
| cleared.idle | 4 | 1.0 | 11.1 | 12.9 | 0 |

UI-thread blocks: the longest per iteration p50 58,218 ms, max 63,512 ms; 44 over 16 ms, 37 over 50 ms, 35 over 100 ms; warm-up's longest 115,049 ms.

Memory after each iteration (after a full collection): private 1,983 → 1,529 MB (-226.9 MB per iteration), working set 2,026 → 1,576 MB, managed 118 MB.

### ink

Draw a pen stroke (timed from the button's release; undone outside the timed phase). Fixture: `page1.pdf`; 30 measured iterations.

**25 actions skipped:** no mouse input reached the off-screen window (README, "How it measures"); the samples are from the rest.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| restore.final | 31 | 0.0 | 0.0 | 0.0 | 0 |
| stroke.final | 6 | 50.3 | 114 | 134 | 0 |

UI-thread blocks: the longest per iteration p50 0.0 ms, max 37.1 ms; 2 over 16 ms, 0 over 50 ms, 0 over 100 ms; warm-up's longest 0.0 ms.

Memory after each iteration (after a full collection): private 484 → 479 MB (-0.7 MB per iteration), working set 524 → 537 MB, managed 9.6 MB.

### long-field

The multiline field holding about 120 words of Spanish: click in, read for a moment, click away. Fixture: `form.pdf`; 30 measured iterations.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| enter.editor | 31 | 18.1 | 69.4 | 440 | 0 |
| leave.noeditor | 31 | 5.8 | 11.9 | 14.8 | 0 |
| leave.final | 31 | 6.0 | 89.2 | 345 | 0 |

UI-thread blocks: the longest per iteration p50 9,270 ms, max 17,344 ms; 81 over 16 ms, 61 over 50 ms, 60 over 100 ms; warm-up's longest 9,379 ms.

Memory after each iteration (after a full collection): private 546 → 1,249 MB (25.3 MB per iteration), working set 616 → 1,326 MB, managed 6.8 MB.

### open

Open a 1-page file in a freshly started app (time to its first picture), then its memory after 10 s idle. Each process is one sample. Fixture: `none`; 5 app starts.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| open.picture | 5 | 1,114 | 2,144 | 2,290 | 0 |
| open.final | 5 | 2,076 | 7,143 | 7,874 | 0 |

UI-thread blocks: the longest per iteration p50 973 ms, max 4,915 ms; 60 over 16 ms, 33 over 50 ms, 24 over 100 ms.

Memory `idle` (5 samples, median and range): working set 512 MB (466–523), private 470 MB (424–480), managed 13.2 MB (11.9–23.1).

### page-down

Page Down through a 200-page text file: 10 presses an iteration (each back at page 1 first, outside the timed phase). Fixture: `long.pdf`; 10 measured iterations.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| top.picture | 11 | 1.8 | 26.2 | 36.7 | 0 |
| pgdn.idle | 110 | 9.6 | 53.0 | 102 | 0 |
| pgdn.picture | 110 | 5.4 | 43.3 | 70.7 | 0 |

UI-thread blocks: the longest per iteration p50 0.0 ms, max 103 ms; 1 over 16 ms, 1 over 50 ms, 1 over 100 ms; warm-up's longest 0.0 ms.

Memory after each iteration (after a full collection): private 751 → 756 MB (-0.8 MB per iteration), working set 792 → 805 MB, managed 13.1 MB.

### paragraph

Edit Text & Images: open a paragraph, type 20 characters, click away (then undo, outside the timed phase). Fixture: `page1.pdf`; 30 measured iterations.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| open.idle | 31 | 31.9 | 99.0 | 287 | 0 |
| open.editor | 31 | 18.7 | 73.9 | 216 | 0 |
| type | 620 | 9.8 | 24.0 | 36.8 | 0 |
| leave.noeditor | 31 | 24.5 | 33.4 | 73.5 | 0 |
| leave.final | 31 | 81.0 | 121 | 127 | 0 |
| restore.final | 31 | 0.0 | 0.0 | 0.0 | 0 |

UI-thread blocks: the longest per iteration p50 21.4 ms, max 85.0 ms; 51 over 16 ms, 1 over 50 ms, 0 over 100 ms; warm-up's longest 127 ms.

Memory after each iteration (after a full collection): private 535 → 627 MB (1.5 MB per iteration), working set 607 → 713 MB, managed 22.0 MB.

### short-field

A one-line form field: click in, select all, type a new value, click away (enter, keystroke, shown, final). Fixture: `form.pdf`; 30 measured iterations.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| enter.editor | 31 | 16.7 | 28.0 | 175 | 0 |
| type | 331 | 6.0 | 16.7 | 31.0 | 0 |
| leave.noeditor | 31 | 13.5 | 39.4 | 40.6 | 0 |
| leave.shown | 31 | 73.4 | 91.5 | 163 | 0 |
| leave.final | 31 | 73.4 | 91.5 | 163 | 0 |

UI-thread blocks: the longest per iteration p50 18.6 ms, max 36.2 ms; 22 over 16 ms, 0 over 50 ms, 0 over 100 ms; warm-up's longest 133 ms.

Memory after each iteration (after a full collection): private 498 → 572 MB (1.5 MB per iteration), working set 565 → 654 MB, managed 8.5 MB.

### sticky-note

Add a sticky note (then undo it, outside the timed phase, so every iteration starts from the same file). Fixture: `page1.pdf`; 30 measured iterations.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| add.final | 31 | 71.2 | 89.2 | 169 | 0 |
| restore.final | 31 | 0.0 | 0.0 | 0.0 | 0 |

UI-thread blocks: the longest per iteration p50 8.1 ms, max 349 ms; 19 over 16 ms, 5 over 50 ms, 4 over 100 ms; warm-up's longest 39.9 ms.

Memory after each iteration (after a full collection): private 500 → 575 MB (0.8 MB per iteration), working set 548 → 636 MB, managed 9.7 MB.

### undo-redo

Undo and redo a sticky note. Fixture: `page1.pdf`; 30 measured iterations.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| added.final | 1 | 0.0 | 0.0 | 0.0 | 0 |
| undo.final | 31 | 58.4 | 76.5 | 456 | 0 |
| redo.final | 31 | 65.2 | 80.7 | 90.2 | 0 |

UI-thread blocks: the longest per iteration p50 19.2 ms, max 538 ms; 45 over 16 ms, 9 over 50 ms, 9 over 100 ms; warm-up's longest 16.7 ms.

Memory after each iteration (after a full collection): private 492 → 513 MB (0.6 MB per iteration), working set 544 → 574 MB, managed 9.8 MB.

### zoom

Ctrl+wheel: a burst of 8 notches in, then 8 out, on a 200-page file. Fixture: `long.pdf`; 30 measured iterations.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| in.final | 31 | 169 | 238 | 333 | 0 |
| out.final | 31 | 163 | 272 | 290 | 0 |

UI-thread blocks: the longest per iteration p50 22.1 ms, max 519 ms; 30 over 16 ms, 14 over 50 ms, 14 over 100 ms; warm-up's longest 128 ms.

Memory after each iteration (after a full collection): private 737 → 661 MB (0.2 MB per iteration), working set 780 → 708 MB, managed 10.2 MB.
