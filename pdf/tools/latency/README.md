# Interaction latency harness

Roadmap item 3.8 promises that clicking into a form field, typing, leaving it, drawing, zooming and undoing feel
instant on small files. The speed benchmark (`pdf/tools/bench`, roadmap 3.6) measures the Core on huge files; this tool
drives the real app through everyday interactions and writes what it measured into [RESULTS.md](RESULTS.md), with
each target met or missed.

```powershell
dotnet build pdf/src/InkvoltPdf.App -c Release                          # the tool builds nothing itself
dotnet run --project pdf/tools/latency -c Release -- run                # every scenario (about an hour at the baseline), RESULTS.md; exit 1 if a target is missed
dotnet run --project pdf/tools/latency -c Release -- run --only short-field,long-field --reps 10
dotnet run --project pdf/tools/latency -c Release -- report             # RESULTS.md again from the last run's logs
```

`--app path\InkvoltPdf.exe` names the app (default: the newest Release build under `src/InkvoltPdf.App/bin/Release` for
this processor); `--reps n` changes the measured iterations of every scenario that repeats; `--only a,b` runs some
scenarios (RESULTS.md then reports what the log folder holds); `--note text` adds a line to RESULTS.md; `--out dir` moves
the fixtures and logs from `%LOCALAPPDATA%\Inkvolt\latency`. `make` only writes the fixtures. Run it before a release on
an idle PC and commit RESULTS.md (`pdf/packaging/README.md`, "Upload"), and after a change to the edit pipeline, form
fields, spell check or the window's state updates.

## How it measures

Each scenario (`scenarios/*.txt`) becomes a dev script (`DevScript.cs`, `DevScript.Latency.cs`) run by a fresh app with
`INKVOLTPDF_DEVSCRIPT=1` and a fresh profile (`INKVOLTPDF_DATA` in a temporary folder: default settings, no recent
files). It runs its setup, one warm-up iteration (JIT, first reads: reported, not held to the targets), then 30
measured iterations, each in its own phase. Nothing is measured from inside the code being timed, so the agents
changing that code don't have to keep probes in it:

- **UI-thread blocks** (`stallmon`, `mark`): a thread asks the UI thread for a turn at the top priority every 4 ms; any
  wait over 16 ms is a block. Each phase logs its longest block and how many went over 16, 50 and 100 ms.
- **Timed actions** (`latfield`, `latleave`, `latkey`, `latkeys`, `latdrag`, `latwheel`, `latstep`, `latopen`,
  `latwait`): the clock starts as the input is posted, then targets are polled every millisecond (the pixels every
  15 ms): `editor`/`noeditor` (an inline editor open), `idle` (the dispatcher's background work reached), `picture`
  (no page in view blank), `changed:slot` (the view's pixels over a box captured before the action differ) and
  `final` (the view's picture last changed and then stayed still for 1.5 s, with no edit pending: the time of that last
  change). `latkeys` logs each key's UI time: posted to handled, layout and render included.
- **Memory** (`latmem`): working set, private bytes and the managed heap after each iteration, after a full garbage
  collection; growth is the least-squares slope of private bytes over the measured iterations.

A field is entered and a check box clicked through the code a click runs (`PageViewer.DevClick`), and a field is left
the way a click beside it starts (the view takes the keyboard focus): Windows gives an off-screen window posted mouse
messages only while it can hold the mouse capture, which a background window often can't, so the runs don't depend on
where the real pointer is or what the person at the PC is doing. The ink stroke is the one scenario that needs posted
mouse messages; an iteration whose stroke never reached the window logs `lat skip` and is left out (RESULTS.md counts them; with none at all its targets read "not measured"). Zoom raises
Ctrl+wheel events on the view; their anchor is where the real pointer is, outside the off-screen window.

The poll costs the UI thread a little (a quarter-size picture of the view every 15 ms while `final` is awaited); the
numbers include it.

## Scenarios and fixtures

| Scenario | File | Each iteration |
|---|---|---|
| `short-field` | `form.pdf` | click a one-line field, Ctrl+A, type "Ana Ruiz N", leave: enter, keys, left → shown → final |
| `long-field` | `form.pdf` | click the multiline field of ~120 Spanish words, 0.3 s, leave (spell check on) |
| `check-box` | `check.pdf` | click the check box: its new look shown, final picture |
| `sticky-note` | `page1.pdf` | add a note (the tab's Add Note), final picture; undone outside the phase |
| `ink` | `page1.pdf` | a pen stroke from mouse messages, timed from the release; undone outside the phase |
| `undo-redo` | `page1.pdf` | undo then redo a note: final picture each |
| `paragraph` | `page1.pdf` | Edit Text & Images: open a paragraph, type 20 characters, leave; undone outside the phase |
| `comments-filter` | the benchmark's `comments.pdf` (10,000 comments) if made, else `comments500.pdf` | type 4 keys into the Comments pane's filter (3 iterations: a key took up to minutes at the baseline) |
| `zoom` | `long.pdf` | 8 Ctrl+wheel notches in 15 ms apart, then 8 out |
| `page-down` | `long.pdf` | 10 Page Down presses from page 1 (memory not held to a target) |
| `open` | `page1.pdf` | 5 app starts: open the file (to its first picture), then working set after 10 s idle |

`Fixtures.cs` writes them with the benchmark's `PdfFileWriter`, deterministically (no dates, seeded words): `form.pdf`
is a one-page form like the ones offices hand out, 7 one-line text fields and a multiline one holding the Spanish
paragraph, each a widget with its own appearance and none listed in the form's `/Fields` (orphan widgets, as many
generated forms have); `check.pdf` one check box; `page1.pdf` a page of six paragraphs; `long.pdf` 200 such pages;
`comments500.pdf` 50 pages with 10 sticky notes each. Real forms people sent are never committed.

## Targets (`LatencyStats.cs`, `Targets`)

Pass means strictly under the limit; a timeout or nothing measured is a miss. `LatencyStatsTests` covers the
percentiles (linear between ranks, as Excel's PERCENTILE.INC), the slope, the log parsing and each target's check.

| Target | Scenario, sample |
|---|---|
| no UI-thread block over 100 ms (zoom: 50 ms) | every scenario, the measured phases |
| field enter p95 < 50 ms | `short-field`, `long-field`: `enter.editor` |
| field leave to new value shown p95 < 100 ms | `short-field`: `leave.shown` |
| leave to final picture p95 < 300 ms | `short-field`: `leave.final` |
| editor keystroke p95 < 16 ms UI time | `short-field`, `paragraph`: `type` |
| memory growth < 2 MB per iteration | every scenario marked `memory on` |
| idle working set with a 1-page file < 300 MB | `open`: `idle` |

## Scenario files

A description (the first `#` lines), directives (`fixture name|comments|none`, `iterations n`, `processes n`,
`memory on|off`), `setup:` steps run once and `each:` steps run per iteration; in steps `{i}` is the iteration,
`{phase}` its phase (`warmup`, `iter`) and `{fixtures}` the fixtures' folder. Any dev script step works; the latency
steps are listed at the top of `DevScript.Latency.cs`.
