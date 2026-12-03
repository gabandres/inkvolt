# Interaction latency (roadmap 3.8)

Written by `dotnet run --project pdf/tools/latency -c Release -- run` on 2026-12-03 03:55. The scenarios, what is timed and how are in
[README.md](README.md); run it again on a Release build before a release and commit this file.

- **PC:** Microsoft Surface Laptop, 7th Edition, Snapdragon(R) X 12-core X1E80100 @ 3.40 GHz (12 logical processors), 32 GB RAM, Microsoft Windows 10.0.26340 Arm64.
- **Build:** commit 4d731c66, Release. Each scenario runs in a fresh app with a fresh profile: one warm-up iteration (reported, not held to the targets), then the measured ones.
- After: this branch (pill TSF writes, XAML strings by name, open split, title read, big-file memory), the only app running, PC otherwise idle

## Targets

| Target | Scenario | Measured | |
|---|---|---:|---|
| no UI-thread block over 100 ms | check-box | 25.2 ms | met |
| memory growth < 2 MB per iteration | check-box | -0.1 MB | met |
| no UI-thread block over 100 ms | comments-filter | 357 ms | **missed** |
| no UI-thread block over 100 ms | ink | 23.0 ms | met |
| memory growth < 2 MB per iteration | ink | 1.0 MB | met |
| no UI-thread block over 100 ms | long-field | 24.4 ms | met |
| field enter p95 < 50 ms | long-field | 28.7 ms | met |
| memory growth < 2 MB per iteration | long-field | 1.8 MB | met |
| no UI-thread block over 100 ms | open | 539 ms | **missed** |
| idle working set with a 1-page file < 300 MB | open | 499 MB | **missed** |
| no UI-thread block over 100 ms | page-down | 0.0 ms | met |
| no UI-thread block over 100 ms | paragraph | 32.6 ms | met |
| editor keystroke p95 < 16 ms UI time | paragraph | 30.2 ms | **missed** |
| memory growth < 2 MB per iteration | paragraph | 0.2 MB | met |
| no UI-thread block over 100 ms | short-field | 23.9 ms | met |
| field enter p95 < 50 ms | short-field | 25.0 ms | met |
| editor keystroke p95 < 16 ms UI time | short-field | 22.1 ms | **missed** |
| field leave to new value shown p95 < 100 ms | short-field | 31.7 ms | met |
| field leave to final picture p95 < 300 ms | short-field | 93.3 ms | met |
| memory growth < 2 MB per iteration | short-field | 2.5 MB | **missed** |
| no UI-thread block over 100 ms | sticky-note | 22.1 ms | met |
| memory growth < 2 MB per iteration | sticky-note | 0.4 MB | met |
| no UI-thread block over 100 ms | undo-redo | 422 ms | **missed** |
| memory growth < 2 MB per iteration | undo-redo | 0.6 MB | met |
| zoom burst: no UI-thread block over 50 ms | zoom | 26.2 ms | met |
| memory growth < 2 MB per iteration | zoom | -0.5 MB | met |

**7 of 26 missed.**

## Scenarios

### check-box

A check box: click it (on, then off the next time). Fixture: `check.pdf`; 30 measured iterations.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| toggle.shown | 31 | 7.3 | 21.8 | 29.9 | 0 |
| toggle.final | 31 | 60.0 | 82.5 | 141 | 0 |

UI-thread blocks: the longest per iteration p50 0.0 ms, max 25.2 ms; 8 over 16 ms, 0 over 50 ms, 0 over 100 ms; warm-up's longest 29.8 ms.

Memory after each iteration (after a full collection): private 483 → 496 MB (-0.1 MB per iteration), working set 531 → 553 MB, managed 9.6 MB.

### comments-filter

The Comments pane's filter: type a word into it (the benchmark's comments.pdf, 10,000 comments, when it was made; else 500 comments), then clear it outside the timed phase. Few iterations: on 10,000 comments a key took 5 to 150 s at the baseline (2026-12-02). Fixture: `comments`; 3 measured iterations.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| type | 16 | 10.9 | 30.0 | 44.3 | 0 |
| cleared.idle | 4 | 1.9 | 5.6 | 6.3 | 0 |

UI-thread blocks: the longest per iteration p50 275 ms, max 357 ms; 2 over 16 ms, 2 over 50 ms, 2 over 100 ms; warm-up's longest 0.0 ms.

Memory after each iteration (after a full collection): private 573 → 581 MB (3.8 MB per iteration), working set 616 → 627 MB, managed 45.3 MB.

### ink

Draw a pen stroke (timed from the button's release; undone outside the timed phase). Fixture: `page1.pdf`; 30 measured iterations.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| stroke.final | 31 | 69.2 | 84.8 | 174 | 0 |
| restore.final | 31 | 0.0 | 0.0 | 0.0 | 0 |

UI-thread blocks: the longest per iteration p50 0.0 ms, max 23.0 ms; 7 over 16 ms, 0 over 50 ms, 0 over 100 ms; warm-up's longest 27.2 ms.

Memory after each iteration (after a full collection): private 502 → 537 MB (1.0 MB per iteration), working set 552 → 599 MB, managed 9.7 MB.

### long-field

The multiline field holding about 120 words of Spanish: click in, read for a moment, click away. Fixture: `form.pdf`; 30 measured iterations.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| enter.editor | 31 | 19.9 | 28.7 | 51.1 | 0 |
| leave.noeditor | 31 | 8.1 | 14.5 | 17.7 | 0 |
| leave.final | 31 | 8.1 | 14.5 | 17.7 | 0 |

UI-thread blocks: the longest per iteration p50 0.0 ms, max 24.4 ms; 4 over 16 ms, 0 over 50 ms, 0 over 100 ms; warm-up's longest 56.3 ms.

Memory after each iteration (after a full collection): private 465 → 507 MB (1.8 MB per iteration), working set 522 → 570 MB, managed 9.4 MB.

### open

Open a 1-page file in a freshly started app (time to its first picture), then its memory after 10 s idle. Each process is one sample. Fixture: `none`; 5 app starts.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| open.picture | 5 | 257 | 285 | 291 | 0 |
| open.final | 5 | 609 | 1,016 | 1,107 | 0 |

UI-thread blocks: the longest per iteration p50 168 ms, max 539 ms; 31 over 16 ms, 19 over 50 ms, 8 over 100 ms.

Memory `idle` (5 samples, median and range): working set 452 MB (436–499), private 411 MB (395–456), managed 11.6 MB (11.3–11.8).

### page-down

Page Down through a 200-page text file: 10 presses an iteration (each back at page 1 first, outside the timed phase). Fixture: `long.pdf`; 10 measured iterations.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| top.picture | 11 | 1.4 | 8.9 | 11.7 | 0 |
| pgdn.idle | 110 | 12.0 | 27.8 | 37.3 | 0 |
| pgdn.picture | 110 | 5.9 | 24.8 | 36.8 | 0 |

UI-thread blocks: the longest per iteration p50 0.0 ms, max 0.0 ms; 0 over 16 ms, 0 over 50 ms, 0 over 100 ms; warm-up's longest 0.0 ms.

Memory after each iteration (after a full collection): private 620 → 653 MB (2.7 MB per iteration), working set 660 → 698 MB, managed 10.4 MB.

### paragraph

Edit Text & Images: open a paragraph, type 20 characters, click away (then undo, outside the timed phase). Fixture: `page1.pdf`; 30 measured iterations.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| open.idle | 31 | 41.2 | 52.8 | 310 | 0 |
| open.editor | 31 | 28.9 | 35.9 | 215 | 0 |
| type | 620 | 13.7 | 30.2 | 76.6 | 0 |
| leave.noeditor | 31 | 26.7 | 34.8 | 36.2 | 0 |
| leave.final | 31 | 92.2 | 128 | 193 | 0 |
| restore.final | 31 | 0.0 | 0.0 | 0.0 | 0 |

UI-thread blocks: the longest per iteration p50 21.0 ms, max 32.6 ms; 60 over 16 ms, 0 over 50 ms, 0 over 100 ms; warm-up's longest 212 ms.

Memory after each iteration (after a full collection): private 555 → 604 MB (0.2 MB per iteration), working set 626 → 688 MB, managed 22.3 MB.

### short-field

A one-line form field: click in, select all, type a new value, click away (enter, keystroke, shown, final). Fixture: `form.pdf`; 30 measured iterations.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| enter.editor | 31 | 18.3 | 25.0 | 55.4 | 0 |
| type | 331 | 9.9 | 22.1 | 62.4 | 0 |
| leave.noeditor | 31 | 17.8 | 31.7 | 35.4 | 0 |
| leave.shown | 31 | 17.8 | 31.7 | 35.4 | 0 |
| leave.final | 31 | 79.5 | 93.3 | 174 | 0 |

UI-thread blocks: the longest per iteration p50 16.7 ms, max 23.9 ms; 24 over 16 ms, 0 over 50 ms, 0 over 100 ms; warm-up's longest 49.5 ms.

Memory after each iteration (after a full collection): private 474 → 559 MB (2.5 MB per iteration), working set 537 → 634 MB, managed 11.2 MB.

### sticky-note

Add a sticky note (then undo it, outside the timed phase, so every iteration starts from the same file). Fixture: `page1.pdf`; 30 measured iterations.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| add.final | 31 | 75.9 | 95.0 | 159 | 0 |
| restore.final | 31 | 0.0 | 0.0 | 0.0 | 0 |

UI-thread blocks: the longest per iteration p50 0.0 ms, max 22.1 ms; 15 over 16 ms, 0 over 50 ms, 0 over 100 ms; warm-up's longest 51.5 ms.

Memory after each iteration (after a full collection): private 497 → 546 MB (0.4 MB per iteration), working set 547 → 606 MB, managed 9.7 MB.

### undo-redo

Undo and redo a sticky note. Fixture: `page1.pdf`; 30 measured iterations.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| added.final | 1 | 0.0 | 0.0 | 0.0 | 0 |
| undo.final | 31 | 64.7 | 86.1 | 86.4 | 0 |
| redo.final | 31 | 76.4 | 85.8 | 89.0 | 0 |

UI-thread blocks: the longest per iteration p50 16.5 ms, max 422 ms; 30 over 16 ms, 1 over 50 ms, 1 over 100 ms; warm-up's longest 32.5 ms.

Memory after each iteration (after a full collection): private 512 → 539 MB (0.6 MB per iteration), working set 558 → 595 MB, managed 9.6 MB.

### zoom

Ctrl+wheel: a burst of 8 notches in, then 8 out, on a 200-page file. Fixture: `long.pdf`; 30 measured iterations.

| Sample (ms) | n | p50 | p95 | max | timeouts |
|---|---:|---:|---:|---:|---:|
| in.final | 31 | 154 | 173 | 185 | 0 |
| out.final | 31 | 160 | 185 | 193 | 0 |

UI-thread blocks: the longest per iteration p50 0.0 ms, max 26.2 ms; 10 over 16 ms, 0 over 50 ms, 0 over 100 ms; warm-up's longest 20.8 ms.

Memory after each iteration (after a full collection): private 590 → 590 MB (-0.5 MB per iteration), working set 635 → 638 MB, managed 9.8 MB.
