# Inkvolt PDF glossary

Domain terms that modules are named after. Architecture words (module, interface, depth, seam, adapter, leverage,
locality) are used in their usual sense: the interface is everything a caller must know, and it is the test surface.

- **Document session** (`Core/DocumentSession.cs`): one open document: its bytes, the MuPDF engine over them, the
  passwords that open them, undo/redo steps and the saved/dirty state. The tab shows it; it never touches WPF.
- **Document windows** (`Core/DocumentWindows.cs`; in the app `App.Hub`, `MainWindow.Windows.cs`): the main windows and the
  tabs each owns. A document is open in one tab of one window; the **window in use** (the one activated last) takes other
  launches' files. A tab **moves** to another window with its document whole, never while a job holds it; a window's only
  tab doesn't **tear off**, and a window a move emptied closes. Closing one of several windows forgets its files for the
  next start; the last window, or every window closing at once (Exit, sign-out), remembers them. **Tab drag** (`TabDrag`):
  where a dragged tab lands: its own strip (reorder), another window's (move), or neither (tear off). On the Mac
  (`PdfCore/Ux/DocumentWindows.swift`; the app's `WindowHub`) a window is a group of AppKit's window tabs, which AppKit
  moves and merges; `WindowHub` keeps the rules in step with it.
- **Reflow view** (`Core/Reflow.cs`; in the app `DocumentTab.Reflow.cs`): a document's text as one readable column in
  its tab: the **document export**'s HTML with a **look** of its own (`ReflowLook`: Windows' Text size, the view's zoom,
  Dark pages), served at one address with page scripts off. Read-only: `Reflow.Runs` names the commands that work while
  it shows. The **page kept** (`ReflowPosition`): the page at the top of the column and the page view's, kept in step
  both ways, each side's echo of the other's move ignored. On the Mac (`PdfCore/Export/Reflow.swift`; the app's
  `ReflowView`) the column is put in a WKWebView at the same address, and `Reflow.runsAction` names its menu actions.
- **Refused shape** (`Core/PdfShapeGuard.cs`, `PdfShapeException`): a file PDFsharp is never given because it couldn't survive it: nesting
  without end, a page tree that holds itself, runs deep or multiplies, one comment list shared by too many pages, cross-reference
  sections that loop. Checked once per byte array in `PdfObj.Read`. Its pages still show (MuPDF); its objects can't be read or edited.
- **Repaired document** (`Core/PdfRepair.cs`, `DocumentSession.Repaired`): a damaged file opened as a repaired copy. A
  file's bytes are made readable once, as it opens from outside the app (`PdfRepair.Normalize`; the app's own output
  is opened as it is): as they are when PDFsharp reads them soundly (a reference to no object alone is no damage), else
  without a **stale tail** (`Core/StaleTail.cs`: an older, longer copy's last bytes after the last good %%EOF), else with
  a cross-reference stream rebuilt from the objects in the file and appended (never for an encrypted file whose trailer
  is lost). The view, every reader and Save use those bytes. Only the rebuild counts as repaired: the tab says so once;
  every signature check is given `RepairedLength`, so signatures made before it show as not checked, and are never
  certified over or extended.
- **Find worker** (`Core/FindWorkers.cs`, its parent's side in `Core/PdfEngine.Find.cs`): the app started again with
  `--find-worker <pipe name>`, reading pages' text for one long search and sending each page's text and hits back over
  a private pipe. It writes nothing and shows nothing, and ends with the search or the app. A worker that fails loses
  nothing: this process's threads read its pages.
- **Folder index** (`Core/FolderIndex.cs`, `FolderIndex.Search.cs`): one folder's search index in one local file in the data folder's `FolderIndex`:
  the words of its PDFs' pages (**terms**, `Core/IndexTerms.cs`: folded so whatever Find reads alike is one term) leading to
  the pages they are on, each page's text compressed, and each file's size, time and state. Written only at its end, a
  **commit** at a time; **compacting** writes what is live to a new file. A search narrows by terms, then runs Find on the kept text.
- **Ask across folders** (`Core/FolderAsk.cs`; Windows `App/FolderAsk.cs`): a question over the indexed folders or a set of
  PDFs, answered by the user's own model (Pro). The index **ranks** pages by how many of the question's words they hold
  (`FolderIndex.Rank`, any word, not all as a search); their **passages** that fit the model go, each under its **source**
  (a file, numbered as the model cites it) and page; a **citation** ([2, p. 5]) is a link only when that source's page was
  sent. The send window's **listing** names every file and its pages.
- **Edit by asking** (`Core/AskEdit.cs`; Windows `App/DocumentTab.AskEdit.cs`): a request in the person's words turned by
  their own model into **steps**, calls of a few palette commands offered as **tools** (go to page, rotate, delete, bookmark,
  highlight, find for redaction). A call is a step only when its tool is one of those and its pages and values **check
  out**; the rest is **left out** and said. Steps run only on the person's Run, each edit one undo step; a later step's
  pages **follow** pages deleted before it (`AfterDelete`).
- **Summary to audio** (`Core/AiAnswerSpeech.cs`; Windows `App/SpeechFile.cs`): an AI answer read aloud to a file. Its
  **paragraphs** are what a voice reads (`AiAnswerSpeech.Paragraphs`: what was asked, the answer as sentences, the AI
  note), each synthesized by Read Aloud's voice and **joined** into one WAV (`WavFile.Join`), or encoded to MP3 by Windows.
- **Meaning index** (`Core/MeaningIndex.cs`, `Core/AiEmbeddings.cs`; Windows `App/FolderMeaning.cs`): search by meaning's file
  beside a folder index (`.meaning`): each page's text in a few **pieces**, each piece's **embedding** (a vector from the
  user's own embedding model) kept unit length in 8 bits a number. **Pending** is what it lacks against its folder index
  (new or changed files' pieces, gone files), shown in the send window before it is **embedded**; **nearest** pages are those
  whose best piece points closest to the query's vector. Made for one model at one endpoint: another one starts it again.
- **Index worker** (`Core/IndexWorkers.cs`): the app started again with `--index-worker <pipe name>`, the only thing that
  parses a PDF for the index: told a path, it sends the pages' text back. A file that kills it costs that worker and is **skipped**.
- **Indexer** (`Core/FolderIndexer.cs`; in the app `IndexedFolder`, `FolderSearches`, `App/FolderSearch.cs`): keeps one folder's index
  current: lists the folder (**a look**), has workers read what is new or changed, commits, waits for a change notice or the next look.
  On the Mac (`PdfCore/FolderIndex/`, the app's `FolderSearch.swift`) there are no workers: **reading threads** read in
  process through the engine's page check, a **watchdog** gives up a file past its processor time or silent too long, and
  the **crash journal** beside the index (`.reading`, `.crashes`) names a file that was being read when the app ended.
- **Page check** (`Core/PageChecks.cs`, the engine's side in `Core/PdfEngine.Checks.cs`): the app started again with
  `--page-check <pipe name>`, drawing a page small (every picture decoded) before the app first runs that page's
  content in MuPDF, a picture of over 4,096 × 4,096 also decoded at its full size, and so is an image's soft mask of
  that size (found through PDFsharp, `Core/PageMasks.cs`, only to decode more). One still drawing after the limit
  (10 s), or on which MuPDF runs out of the process's 2 GB, is ended and the page **refused** (`PageRefusedException`):
  the viewer says it took too long or can't be displayed, Find, export, print and read aloud go on without it; any
  other failure there draws the page as before. A page's **verdict** is kept for its engine only: an edit, undo or
  Reload's engine checks each page again when it is first used. When one fails to start, the other takes its pages;
  when none can, pages run unchecked and a start is tried again later. Two, shared by every open document (a document
  slow to check, such as a drawing set, gets up to `PageCheckPlan.SlowWorkers` for the pages ahead); they end with the app.
- **Interface language** (`App/AppLanguage.cs`, the choice in the shared `UiLanguage`): the language the app's own words
  are in, English or Spanish, picked once at start-up and read from `Strings` (the app) and `PdfStrings` (Core, English
  unless the app opts in through `PdfLanguage`, so the command line stays English). What a document says stays as it is.
- **Spell checker** (`Core/SpellChecker.cs`; in the app `App/Spelling.cs`): spell check where people type. It decides
  what in typed text is a **word** to look up (letters, an apostrophe inside; not numbers, capitals or addresses) and asks
  an `ISpellingDictionary` (Windows' own in the app, a word list in tests); a word it doesn't know is a **misspelling**.
  **Ignore** lasts for the app's session; **Add to dictionary** writes Windows' user dictionary. Only the **edited
  ranges** are checked (`Core/EditedRanges.cs`: what was typed or changed since the editor opened, never the text it
  opened with). Its language is the **text's language** when `Core/TextLanguage.cs` can tell (small words and letters;
  es, en, fr, pt, de, it, among Windows' dictionaries), else the document's (/Lang), else the interface's, else Windows'.
  Windows' app draws its own underlines in every editor (never WPF's speller). On the Mac: `PdfCore/Text/SpellChecker.swift` over a
  `SpellingDictionary` (NSSpellChecker in the app's `SpellCheck`, Spelling.swift, which draws the underlines in every
  editor and its `SpellingField`); Add to dictionary is macOS's Learn Spelling, and the third language is the Mac's.
- **Find and Replace** (`Core/TextReplace.cs`; in the app `ReplaceDialog`, `DocumentTab.Replace.cs`): a **match** is found
  in a page's paragraphs as Edit Text & Images groups them, and **replaced** by rewriting its paragraph
  (`ContentEditor.ReplaceParagraphIn`), all of Replace All's in one pass and one save. A **note** says how a replacement went
  other than as asked: made in a stand-in font or on a wider line, or left as it was (and why). On the Mac:
  `PdfCore/Content/TextReplace.swift`, the app's `ReplaceSheet.swift`.
- **Edit transaction** (`DocumentSession.EditAsync`, `Core/DocumentSession.Edit.cs`): one edit from request to undo
  step: runs the edit off the UI thread keeping the document's protection and signatures where it can, asks for a
  missing password and retries, asks before breaking signatures, then commits. Outcomes: Done, NoChange, Busy,
  Declined, Failed. The result's engine is opened on the edit's worker; the UI thread only swaps it in.
- **Document change** (`Core/DocumentChange.cs`): what an edit changed, as its kind declares it: the **parts** (field
  values, annotations, page content, page structure, outline, labels, metadata, attachments, layers, fields, structure,
  protection, signatures) and the **pages** the drawn ones are on. An edit that doesn't say changed everything. Kept with
  the undo step: undoing or redoing it changes the same. `DocumentChangeTests` reads every view before and after each
  kind of edit and fails when a view changed that the declaration doesn't refresh.
- **Content refresh** (`Core/ContentRefresh.cs`): what a document change makes stale, view by view (`DocumentViews`:
  page layout, pictures, text, fields, comments, outline...): the tab, the page view and the panes reload that and keep
  the rest. Signatures are always read again (an edit changes what they cover).
- **Document reads** (`Core/DocumentReads.cs`): the views' readers (`DocumentReaders`: fields, Fill & Sign items, labels,
  comments, layers, bookmarks, Prepare Form's fields...) of one content, run on one worker over one import read of it;
  a reader whose names the bytes never mention isn't run. Results are kept with the content, so an undo or redo back to
  one of the last few contents reads nothing again.
- **Translated copy** (`Core/Translation.cs`, `Core/ContentEditor.Translate.cs`): a new document in another language, made in
  three stages: the **plan** (the pages' paragraphs, nothing sent), the **answers** (what the model said, each checked; a
  stopped run keeps its answers) and **apply** (one pass over the pages, each paragraph written in its box at the largest
  **fit**, its size against its own, that it has room for). A **flag** is what the reader should look at: most get a comment in the copy.
- **Undo step**: one committed edit; its id (`UndoStepId`) stays with it through undo and redo, so a toast's Undo acts
  only on the edit it announced.
- **Edit prompts** (`IEditPrompts`): the questions an edit transaction asks the user (signed file, open password,
  permissions password, signature rewrite, breaking edit). WPF adapter: `App/EditPrompts.cs`; the dev script's adapter
  answers open passwords (`openpw`) and passes the rest on; tests answer from a script.
- **Kept protection** (`Core/KeptProtection.cs`): an encrypted document stays encrypted, with the same passwords and
  permissions, through an edit.
- **Signed edit** (`Core/SignedEdits.cs`): an edit of a signed document is appended after the signed bytes when it can
  be; otherwise it needs the user's consent to rewrite the file.
- **Long-term data** (`Core/Ltv.cs`, `Core/Dss.cs`): the certificates, OCSP answers and CRLs a signature will need when it is
  checked years from now, stored in the file's /DSS as an incremental update. `LtvClient` is the one way online for it, and what it
  will contact is listed first (`LtvPlan`). `RevocationPool` holds such data while a check judges it, as hostile until its signature
  checks out; `LongTermCheck` says what a signature's level is from what the file holds, and goes nowhere.
- **Simple shape** (`ExportShape`, `Core/ExportShapes.cs`): a line, rectangle or ellipse a page draws, which becomes a shape on
  a PowerPoint slide. MuPDF reports only a path's bounds, so what the rendered page shows decides; any other path stays a
  picture.
- **Slide page** (`SlidePage`, from `DocLayout.AnalyzeSlides`): a page laid out for a slide. Unlike the flow Word and HTML
  use, every line stays on its page, so a running head shows on the slide, and it says where those are so one never becomes
  the slide's title.
- **Document export** (`Core/DocumentExport.cs`): a document's pages to Word, Excel (the tables found), plain text, PowerPoint or HTML:
  reads each page (a damaged page exports empty, a page without text goes to the recognizer when one is given), lays the
  document out (`DocLayout`) and writes the format, or reports that nothing was extracted and saves nothing. Used by
  File › Export, Batch and `tools/export-corpus`.
- **Recognizer** (`ITextRecognizer`, `shared/InkvoltPrint.Core/Imaging/TextRecognizer.cs`): text recognition (OCR) of
  a page image, on the device, returning words with boxes in reading order. Windows' is `WindowsRecognizer`
  (`shared/InkvoltPrint.Windows/Ocr`, one per installed OCR language; no confidence); Tesseract's, downloaded on request,
  is `TesseractRecognizer` (`Core/TesseractRecognizer.cs`; its words carry a confidence); two languages read together go
  through `MixedRecognizer`; the Mac's is Vision. `App/PageOcr.cs` picks it; Core gets it as an interface or a function.
- **Scan cleanup** (`shared/InkvoltPrint.Core/Imaging/ScanCleanup.cs`): what a page image goes through before the
  recognizer reads it: straightened (skew up to ±15°), turned upright (sideways, upside down), smoothed, the paper evened
  out to white, lone specks removed, and (when chosen, on by default) a photographed page's trapezoid and bent lines
  straightened (`Imaging/PageWarp.cs`). The **cleaned page** is its result; it replaces the scan only when the user asks
  (Replace the scans with the cleaned pages, `Core/ScanPage.cs`).
- **Recognized page** (`Core/ScanText.cs`): one page through render, cleanup and recognizer, its words mapped back to the
  page (`ScanFrame`: through the quarter turns and the straightening, each word turned with the text), with its skew and
  turns.
- **Page recognizer** (`PageRecognizer`, `Core/PageRecognizer.cs`): a recognizer with how it reads (`RecognizeOptions`: cleaned or
  as scanned, suspect words, the cleaned pages kept) and the spell checker for its language, reading a document's pages
  without text into words (`RecognizedPages`: the words per page, the pages that had text, the cleaned pages, the suspect
  count), which it writes as the text layer. Recognize Text, Batch's Recognize Text (`BatchHost.Ocr`, as Recognize Text was
  last set: `PageOcr.ForBatch`), File › Scan and the redacted pages (`Redaction.TextBack`) read through it. The Mac has no
  `PageRecognizer` yet: Batch and export read through `PageOcr.recognizer(_:options:spelling:)` with Recognize Text's
  choices (the app's `SavedOcr`), Recognize Text and Scan through `PageOcr.recognizeText`.
- **Text layer** (`Core/TextLayer.cs`): the invisible OCR text over a scanned page; it keeps its words, boxes, suspect
  marks and language in comment lines at its start, so it can be read back, reviewed and corrected in place.
- **Suspect word** (`Core/SuspectWords.cs`): a recognized word worth a second look, found by a heuristic (Windows'
  recognizer has no confidence): not in the spell checker's dictionary for the language, letters and digits mixed
  inside, odd characters, or read as a different real word before cleaning; with Tesseract, also a word read under 60. Listed in the Suspect words pane
  (`App/DocumentTab.SuspectWords.cs`), corrected or kept as read.
- **Redaction check** (`Core/RedactionCheck.cs`, `RedactionCheck.Data.cs`): what is still recoverable after a redaction
  (covered text, unapplied marks, leftovers of the redacted text anywhere in the file, earlier versions), each finding
  with where it is and its fix (redact, sanitize, rewrite). Runs after Apply, from Review › Check Redaction… and in Batch.
- **Redact Patterns run** (`PatternRedaction`, `Core/PatternRedaction.cs`): one Redact Patterns after its hits were chosen
  (accepted, skipped): the redaction, with the redacted pages' text recognized again (`Redaction.ApplyWithText`), run as one
  edit the caller's way; then the read-back, the redaction check, its **verdict** (passed, still there, left in the file,
  incomplete) and the removal report. Its **mode** says what checks it: **reviewed** (Review › Redact by Pattern: the full
  check, only leftovers of what was removed fail) or **unattended** (Batch: the removed values only, anything found fails).
- **Document inventory** (`Core/DocumentInventory.cs`, `InventoryReportFiles.cs`): "What's in this PDF": everything a
  file carries besides what its pages show (scripts and what they call, actions that run by themselves, addresses and
  whether they are reached without a click, attachments, metadata, signatures, earlier versions, hidden content, form
  values, covers that hide nothing), each item with where it is and the Sanitize kind that removes it. Nothing is
  changed or contacted. Review › What's in This PDF…, Batch, saved as HTML or JSON.
- **Accessibility check** (`Core/AccessibilityCheck*.cs`): the machine-checkable failure conditions of the Matterhorn
  Protocol 1.1 (PDF/UA-1) run on a document: each **finding** has its condition number ("13-004"), page, element, what is
  wrong and what fixes it; the **human checks** are the checklist of what only a person can judge. The **report** is the
  findings, the ticked checklist and every condition's result as one web page (`AccessibilityReportHtml`). Runs from
  Review › Accessibility Check… (the Accessibility pane) and in Batch. On the Mac: `PdfCore/Accessibility`, Tools ›
  Accessibility Check…, the same pane as a segment of the sidebar.
- **Make Accessible** (`Core/AutoTag*.cs`): tagging a document from its layout. The **tag plan** (`TagPlan`) is what
  will be written: the **blocks** (`TagBlock`: paragraph, heading, list, table, figure, caption, footnote, table of
  contents, formula) of each page in reading order, the running headers and footers (artifacts), the title and
  language; the **reading order panel** edits it (order within a page, the **reading page** a piece is read with when it
  moved to another page, a piece's kind, alternate text, decorative pictures) and **writing** it puts each piece of page content in
  marked content with an MCID and builds the structure tree, replacing tags the document had, and gives characters
  without Unicode theirs (`FontUnicode`, `TexGlyphs`). In the app: `AccessibleActions`, `DocumentTab.ReadingOrder.cs`; in
  Batch: Make Accessible. Make Accessible, the panel's fixes and Save as PDF/A-2a are Pro features (`ProFeature`).
- **Batch preset** (`Core/BatchPresets.cs`): a saved batch (its actions in order with their settings, the output
  names and choices) as a plain JSON file with a version; never holds passwords. Run by the Batch window, a watched
  folder and the command line.
- **Watched folder** (`Core/WatchedFolder.cs`): a folder whose new PDFs and images run through a preset once complete
  (size and time unchanged for the quiet period, nobody holding them), taken by a move into `working`, then moved to
  `done` or `failed` with a log line. In the app: `FolderWatches` (`App/BatchAutomation.cs`); unattended: `--watch`.
- **Comment file** (`Core/CommentFiles.cs`): a document's comments outside it, as XFDF, FDF or CSV, with their ids,
  replies and (FDF; a stamp's in XFDF) appearances. Importing one merges: comments whose id is already there are skipped.
- **Comment summary** (`Core/CommentSummary.cs`): a new PDF of each page with comments beside its numbered list of them,
  numbers on both sides joined by a line.
- **Form data file** (`Core/FormDataFiles.cs`): a form's values outside it, as XFDF, FDF, CSV (one row) or JSON.
- **Merge** (`Core/FormMerge.cs`): Fill Forms from CSV: one filled copy of a form per CSV row, rows with refused values
  reported instead of saved.
- **Pro check** (`Core/Pro.cs`, on the suite's `ProCheck` in `InkvoltPrint.Core/Suite`): `Pro.Allows(feature)`, the one
  place a Pro feature asks whether it may run: yes with a **licence** (a signed key, `ProKeys`, kept in the file both
  Inkvolt apps read and verified on the PC), and yes for everyone while `Pro.Enforced` is off (the launch period).
- **Measuring scale** (`Core/Measurement.cs`, `MeasureScale`): what a length on the page stands for ("1 in = 10 ft"),
  kept by a page in a viewport (/VP, the PDF's own way; several per page for details, the last listed wins where they
  overlap) and by each **measurement** (a Line, PolyLine or Polygon comment with /Measure, labeled with its value).
  Without one, values are real size. A measurement still being clicked is a **measurement under way** (`MeasureDraft`:
  Windows `Core/MeasureDraft.cs`, the Mac in PdfCore): its points on one page, the pointer's spot, the value so far and
  what is drawn; `PageViewer.Measure` only feeds it the mouse and keys and draws it.
- **Vertex draft** (`Core/VertexDraft.cs`, Windows; the Mac keeps it in its page view's `vertices`): a polygon or
  polyline still being clicked with the Polygon or Polyline tool, its corners on one page so far, and what the next click,
  Enter, Backspace or Esc does to it. Finished, it becomes the comment `Annotations.AddPolygon` adds.
- **Reading order state** (`ReadingOrderState`; Windows `ReadingOrderPane.State` in `Core/ReadingOrderPane.cs`, the Mac
  `ReadingOrder.state` in PdfCore): what the Reading Order pane shows for a tag plan on a page: its pieces numbered, the
  boxes on every page, the summary, what can be done. `ReadingOrderPane` also holds what each action does to the plan
  (a move, a drop, another page, a kind, alternate text, decorative) and which are Pro; `DocumentTab.ReadingOrder` only
  shows them. (Core's `ReadingOrder` is another thing: the order of fields and links on a page.)
- **What is sent, where** (`AiActions.ConfirmSend`; on the Mac `AiConfirmSheet` over PdfCore's `AiConsent`): the window before each send of the AI assistant, with where the text goes, how much, and every message under a disclosure. **Reach** (`AiReach`) is where an endpoint keeps text, as its address is written: this PC or this Mac, your network, or the internet; a connection only ever goes to an address that keeps that promise.
- **Prepare Form's designer** (`FormDesigner`, with `FormDesignRules`; Windows in Core, `FormDesigner.cs`, the Mac in
  PdfCore): what Prepare Form has selected and under way on the page, and what a click, drag, key or typed value does.
  `PageViewer.FormDesign` and `DocumentTab.FormDesign` (the Mac's view and window) are adapters: they pass on the mouse,
  keys and typed values and draw what it says (ADR 1). On Windows its handles, resizes and arrow keys follow the view's
  turn. It hands over the edits; `FormDesign` makes them. Several fields can be selected (Ctrl+click): the first one
  picked is the **anchor**, which Arrange Fields (align, same size, space evenly: `FormDesignRules.Aligned`,
  `SizedAlike`, `Spread`) leaves where it is and lines the others up with.
- **Guide** (`PageGuides`, `Guide`; rulers and snapping `LayoutAids`, `Snapper`): a line on a page dragged from a ruler,
  at a page x or y (`GuideAxis`), kept on the document's session (`DocumentSession.Guides`) and never written into the
  PDF. **Snapping** moves a point or box being placed onto the nearest guide, grid line or other object's edge or middle
  within a few pixels; the **snap line** is shown while it holds. Not the Snapshot tool.
- **Turn** (Edit Text &amp; Images; `ContentEditor.RotateImage`, `RotateParagraph`, the handle's and angle box's rules
  `ContentTurn`): a picture or a paragraph turned to any angle about the middle of its box, degrees clockwise as the page
  shows (`PageImage.Angle`, `TextParagraph.Angle`). A paragraph's show operators are drawn again from a turned text
  matrix, so its text isn't rewritten. Not the page's rotation (Rotate Pages) nor the view's (Rotate View).
- **Calculated field** (`FormCalculations`, `FieldCalc`, `CalcKind`): a field whose value is worked out from others
  when the form is filled (its /AA /C script, run by `FormEditor` in the **calculation order**, the form's /CO). Prepare
  Form writes a **simple calculation** (sum, product, average, minimum, maximum of named fields:
  `AFSimple_Calculate`) or **simplified field notation** (Acrobat's "Price * Qty", kept in a `BVCALC … EVCALC` comment
  before the JavaScript it stands for); any other calculate script is **custom** and kept as it is.
- **Document command table** (`DocumentCommands`; Mac, in PdfCore `Ux/DocumentCommands.swift`): every menu bar command
  once, each a **document command** (title, key, the action it sends, its place in the menus, its plain-words note and
  what it **needs**, a `Requirement`), from which the app builds the menu bar (`MainMenu`) and decides what can run over a
  window's **document state** (`DocumentState`: pages, selection, busy, signing…); the command palette lists the menus so
  built. Windows keeps its commands in the main window's menus (`MainWindow.xaml`) and each command's CanExecute; the
  command bar's groups are `CommandBarLayout` (Core).
- **Blank page** (`Core/BlankPages.cs`, on the shared `BlankPage` in `InkvoltPrint.Core/Imaging/PageImage.cs`; Mac: PdfCore
  `Pages/BlankPages.swift` on PrintCore's `BlankPage`): a page whose
  picture, drawn with its comments at about 1,100 pixels, is almost all paper by the test File › Scan skips blank scans
  with (a short line of text is not blank; specks and show-through are). Remove Blank Pages deletes them; Split at Blank
  Pages and its Batch action take them as **separator pages** between documents.
- **Page label** (`Core/PageLabels.cs`, the document's /PageLabels; Mac: PdfCore `Pages/PageLabels.swift`): what the page
  box, thumbnails and Go to Page show for a page instead of its number ("iv", "A-3"), a numbering, prefix and first number
  per range. Page Labels sets them for a range; every page edit keeps each page's label with it (`PdfStructure.WriteLabels`;
  a replacing page takes the label of the page it replaces).
- **Black-and-white picture** (`Core/OneBitImages.cs`; the codings in the shared `InkvoltPrint.Core/Imaging`: `CcittG4`,
  `Jbig2Generic`, chosen by `PdfWriter.OneBit`): a picture stored at 1 bit, in the smallest of lossless JBIG2 (one
  generic region, every pixel coded as it is: never symbol matching, which can swap one digit for another), CCITT G4 or
  Flate. File › Scan saves a page scanned in black and white this way; Recognize Text's cleaned page of a black-and-white
  scan stays one; Reduce File Size codes one again when smaller, proving the new coding draws the same pixels, and makes a
  grey **scan of text** (ink and paper, few shades between: `LooksBlackAndWhite`) one only when asked. On the Mac: PdfCore's
  `OneBitImages` over PrintCore's `Jbig2Generic`, `CcittG4` and `PdfWriter.oneBitData`; its File › Scan has no
  black-and-white mode.
- **Snapshot area** (`PageViewer.SnapshotArea`, `Core/AreaCopy.cs`): the last box drawn with Snapshot, outlined on its
  page until another tool is chosen or the document changes. Its picture is copied as it is drawn; Copy Text from Area and
  Copy Area as Table copy its words (the page's text there, else the box read by the recognizer). On the Mac
  (`PdfCore/Export/AreaCopy.swift`, the app's `AreaCopyActions.swift`) it isn't outlined; it goes as on Windows, when
  another tool is chosen or the document changes.
- **Found address** (`FoundAddress`, `Core/AddressLinks.cs`): a web or email address printed in a page's text that no
  link covers yet, with the address its link would open (`Links.Normalize`) and its box on each line; Links from Addresses
  makes the ticked ones links in one edit. On the Mac: `PdfCore/Annotations/AddressLinks.swift`, the app's
  `LinkAddresses.swift`.
- **Content-only edit**: an edit that leaves the pages as they were (form values, Fill & Sign): the open field editor
  stays (`ContentChange.ContentOnlyEdit`).
- **Proofreading mark** (`Core/Annotations.Proofreading.cs`, `ProofMarkKind`): Insert Text (a /Caret at the **insertion
  point**, the place before a character of the page's text, `Annotations.CaretAt`; the words to insert are its comment) or
  Replace Text (a /Caret after struck-out words, holding the new text, with the /StrikeOut bound to it as a **comment
  group**: /IRT the caret, /RT /Group, `AnnotationInfo.Grouped`). A group is one comment: its **head** (the caret) is
  listed, its members aren't (`Annotations.IsGroupMember`, `Annotations.AsListed`; a loop of groups or replies is listed
  as comments of their own), and deleting or moving the head takes them along. A reply (/RT /R) is not a group.
- **Redaction suggestion** (`Core/RedactionSuggestions.cs`, `RedactionProposal`; Windows `App/DocumentTab.RedactSuggest.cs`):
  a **proposal** of something to redact, the exact words and what kind of thing they are (name, organization, address,
  account, other), from the user's own model (Pro, never on by default; its answer is data, read as a list of quotes) or
  from the user's **names and terms list** (`RedactionTerms`, one per line in the data folder). A model's proposal is
  **kept** only when the text its request carried holds it word for word (`Verify`), else **dropped** and counted. Kept
  proposals are searched for as phrases (`SearchOptions`, `RedactionSearch.Find`), each hit **labelled** by its kind
  (`RedactionMatch.Label`), and go the Redact Patterns run's way: the review list, apply, read-back with the same phrases,
  the check and the report. On the Mac: PdfCore's `RedactionSuggestions` and `RedactionTerms` (the list in Application
  Support's `Inkvolt PDF/redaction-terms.txt`), the app's `RedactSuggest.swift`.
- **AI conversation** (`Core/AiAnswers.cs`: `AiConversation`, `AiExchange`; `DocumentSession.AiConversation`): the AI
  assistant's answers about one document (each an **exchange**: what the pane showed as asked, what a follow-up sends as
  that turn, the answer, the model, when), kept with its document session until cleared or closed. Follow-up questions
  send it again (`Turns`); **Save an AI answer** (`AiAnswerExport`) writes one exchange or all of them to Word or a PDF,
  or one as a note on the first page it cites, always naming the model and saying it may be wrong. On the Mac: PdfCore's
  `Ai/AiAnswers.swift`, `DocumentSession.aiConversation`, the app's `AiSave.swift`.
