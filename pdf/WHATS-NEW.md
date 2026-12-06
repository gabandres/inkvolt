# What's new in Inkvolt PDF

Shown in the app once after an update (Help › What's New any time) and used for the Store's "What's new in this version".
Each release gets a `## x.y.z` heading before it's packed (`packaging/pack-msix.ps1` warns when the version has none);
`## Next` collects what's done since the last release and is never shown. Short lines, in the user's words.

## Next

## 1.21.1
- Flatten is on the toolbar: Fill & Sign › Flatten… draws your comments and filled-in fields into the pages, so the form can be sent as it is and nobody can change it.

## 1.21.0
- Filling in a form is quick again: clicking into a field that already holds a long text no longer freezes the window. Spell check now guesses the language of each text (a Spanish form in an English Windows is checked in Spanish) and checks only the words you type or change.
- Leaving a field shows its new value at once, and every edit redraws only the pages it changed instead of reopening the whole document and refreshing every pane.
- Large files open without being read whole into memory (a 450 MB scan used 1.8 GB), and the start page draws previews only for the files you can see, never downloading OneDrive files that are online-only.
- Typing in the Comments filter, zooming with Ctrl+wheel, selecting text and Compare respond without pauses, and pages use less memory while you scroll.
- Inkvolt PDF does less before your first page shows: panes you don't use are set up the first time you open them, and the app comes compiled ahead for Windows.

## 1.20.1
- Redacting text on a highlighted line (or in a shaded table cell) now closes up the line, as on a white one; before, the gap left behind could still show how wide the removed word was.

## 1.20.0
- View › Customize Command Bar… (or right-click the bar) lets you choose which buttons the command bar shows and in what order, and add Share. What you take off stays in the bar's "…" menu.
- Review › Reply to Comment… (Ctrl+Shift+R, or right-click a comment in the Comments pane) adds your reply under a comment, as Acrobat shows replies.
- File › Share… hands the PDF to Windows' share sheet (mail, Nearby Sharing, Teams and other apps). With changes not saved, it asks whether to save first or to share a copy with them.
- View › Next Comment and Previous Comment (Ctrl+] and Ctrl+[) go from one comment to the next and show it on its page.
- Edit › Forms › Reset Form… puts every field of a form back to its default value, in one step you can undo.
- Adding a picture while you edit a paragraph accepts JPEG files; it used to say a JPEG wasn't a picture.
- A PDF, picture or e-book made to stall or crash a PDF app (a damaged font, an absurd picture size, a book that unpacks to gigabytes) is refused or read only in part, and Share, Reset Form and Fill from CSV say what went wrong instead of doing nothing or freezing the window.

## 1.19.1
- When a Windows update leaves a printer's driver broken (Windows then can't print to it from any app), printing says so before the print dialog opens, explains how to fix the printer, and offers to print the document with Inkvolt Print, which sends it straight to a network printer.

## 1.19.0
- Four places no longer hang on a file or an answer made to stall them: Links from Addresses on a page with a run of thousands of brackets, Suggest Redactions on an AI answer padded with megabytes of quotes, the rulers' guides on a big file whose pages share one drawing, and Edit by Asking deleting and then turning pages of a huge document. Each now finishes in a moment.

## 1.18.0
- Two documents side by side: File › New Window (Ctrl+N), New Window in the taskbar's jump list, or drag a tab out of the tab bar and it becomes a window of its own, ready for Windows Snap. Drag a tab onto another window's tabs to move it there; it keeps its page, panes, undo and unsaved changes. Right-click a tab for Move to New Window and Move to Window. A file already open in one window comes forward there instead of opening twice, and closing a window asks only about its own documents.
- Reflow (View › Reflow, Ctrl+3): read the document as one column of text that fits the window, handy on a small screen or when you need larger text. It follows Windows' text size and Dark pages, Zoom In and Zoom Out change the text size, links work, and you come back to Pages at the page you were reading.
- Calculated form fields (Prepare Form): a text field can add up, multiply, average, or take the lowest or highest of the fields you tick, or work out a formula like Price * Quantity. They update as the form is filled, here and in Acrobat, which reads them back as its own. Calculation Order sets which ones work out first. New number formats: negatives in brackets, 1.234,56 and euros.
- Several fields at once (Prepare Form): Ctrl+click fields to select them together, then move them, delete them, line them up with the first one you picked, give them its width or height, or space them evenly across or down.
- Turn a picture or a block of text to any angle (Edit Text & Images): drag the round handle by its corner (hold Shift for 15° steps), or type the angle in the bar. Text stays text you can edit and search, and the rest of the page stays put.
- Rulers, guides and a grid (View menu, Ctrl+R and Ctrl+U): drag a guide from a ruler, and form fields, shapes, stamps and measuring points snap to guides, the grid and the edges and middles of what's already on the page. The rulers count in the page's drawing scale when it has one. Hold Alt to place something without snapping.
- Ask Across Folders (Edit menu; Inkvolt Pro): ask a question about the PDFs in your indexed folders, or about PDFs you choose, and your own AI assistant answers from the pages most related to it. Each answer cites the file and page, and a click opens it there. Before anything goes, you see every page that will be sent and from which file.
- Search by meaning (Search Folders and Ask Across Folders; Inkvolt Pro): find pages by what they mean, not only the words they use. Turn it on and name an embedding model on your own AI server; you see every page before it's sent, the result stays on your PC beside the folder index, and only new or changed pages are sent after that.
- Summary to Audio (Review › AI Assistant): summarize pages with your AI assistant and get the summary read aloud to an MP3 or WAV file in your Read Aloud voice, to listen to later. Save AI Answer can save any answer as a recording too.
- Edit by Asking (Review › AI Assistant): tell your AI assistant what to do in your own words, like "delete page 2 and bookmark page 5 as Results". It proposes the steps (go to a page, rotate, delete, add a bookmark, highlight a word, find things to redact), you see each one and untick what you don't want, and nothing runs until you press Run. Undo takes each edit back, and none of the document's text is sent.

## 1.17.0
- Spell check where you type: edited text, sticky notes, text boxes, callouts and form fields underline misspelled words in red, in the document's language. Right-click a word for suggestions, Ignore or Add to dictionary. Turn it off in Settings.
- Find and Replace (Edit › Replace…, Ctrl+H): change a word or phrase across the document, one match at a time or all at once (one undo step), with Match case and Whole words only. Each match is listed with its page and the words around it. A replacement that can't be made as asked (a character no font has, a paragraph that would run into the text below) is listed afterwards.
- Interleave Pages (Organize): two-sided sheets scanned one side at a time come back in order, front 1, back 1, front 2… The backs can be pages of the same file or another PDF, in reverse order (a stack turned over) or not. Scan the Backs (File menu, and Scan & OCR on the bar) scans the backs straight into place.
- Remove Blank Pages (Organize) finds the pages that are almost all paper, shows them for you to untick any you want to keep, and deletes them in one step Undo puts back. Split at Blank Pages saves the pages between blank separator sheets as separate PDFs. Both are Batch actions too.
- Bookmarks from Headings (View menu, and a button in the Bookmarks pane): bookmarks made from the document's headings, nested by level and shown before they're made. They replace the bookmarks or go after them.
- Resize Pages (Organize): put pages on Letter, A4, Legal or a size you type, the content scaled to fit or kept at its size with margins added. Pages of mixed sizes become one size, and comments and form fields move with the content.
- Replace Pages (Organize): swap pages for pages of another PDF. Bookmarks and links that led to a replaced page now lead to the page that took its place.
- Page Labels (Organize): number pages i, ii, iii or I, II, A, B, a, b, 1, 2, 3, with a prefix (A-1) and a first number, for any range: a preface in Roman numerals and the body from 1 in one step. The page box, the thumbnails and Go to Page show them.
- Smaller black-and-white scans: a page scanned in black and white is now saved as a black-and-white picture (JBIG2 or CCITT G4, nothing lost beyond the black and white you chose), about a twentieth of the size it was. Its text is read before it's made black and white, so it's recognized as well as before. Reduce File Size packs black-and-white pictures smaller too, and can make scanned pages of text black and white if you ask.
- Copy Text from Area and Copy Area as Table (Edit menu, right-click, and Scan & OCR): draw a box with Snapshot and copy the words in it, read from the picture when the page is a scan. As a table, it pastes into Excel or Word as cells. After a snapshot, the Copy text button on its message does the same.
- Links from Addresses (Review menu, and Edit on the bar): every web and email address written in the document becomes a link you can click. You see the list first and can untick any; addresses that are links already are left alone. Undo removes them all in one step.
- Mark All Matches (Review menu, Comment on the bar, and Highlight all matches in the Search pane): search for a word or phrase, then highlight, underline or strike out every match at once, each as a comment of its own. Matches marked already aren't marked twice, and Undo takes them all off in one step.
- Proofreading marks (Review menu, Comment on the bar, and right-click): Insert Text puts a blue caret where words should go in, with the words as its comment; Replace Text crosses out the selected words and puts a caret after them with what replaces them. They're the marks Acrobat makes, so Acrobat and other viewers show them the same way, and Replace Text is one comment in the Comments pane, in Summarize Comments and in exported comments.
- Suggest Redactions (Review menu, Protect on the bar; Inkvolt Pro): your own AI assistant reads the pages and suggests names, companies, addresses and account numbers to redact, or whatever you describe, and you see exactly what is sent and where before it goes. Or keep your own list of names and terms, with no AI at all. Only words really on the page are kept; every place they appear goes into the same list as Redact by Pattern for you to accept or skip, and the result is read back and checked.
- Save an AI answer: the Save button on an answer, or Review › AI Assistant › Save AI Answer and Save AI Conversation, saves it as a Word document or a PDF, with what you asked, its page references and the model's name, or puts it into the document as a note on the page it cites. The conversation stays with the document while it's open.
## 1.16.0
- Scan: a scan preset with a clean up (made in Inkvolt Print: crop to the paper, whiten the background, descreen printed pictures, restore faded colors) now cleans each page the same way here.
- Translate with AI keeps more of a paragraph's look: a regular word in a bold paragraph, a word in another color or another kind of font (a name in Times among Arial, code in a typewriter font), subscripts and superscripts at their own size and height, and a superscript longer than a footnote mark, however long (a list of references raised after a word stays whole). A long paragraph sent in parts keeps its look too, and so does text with a "<" or ">" of its own (p < 0.05). A line with a superscript or subscript gets the room it needs, so it doesn't run into the line above or below. Footnotes that each start with their own mark are translated apart, not run together.
- Translate with AI keeps underlined words underlined: the line drawn under them moves to the words that translate them, in its color and thickness.
- Translate with AI into Arabic or Hebrew keeps bold, italic, coloured and underlined words, subscripts and superscripts, each in its place in the right-to-left line.
- An Arabic or Hebrew translation opened in Firefox's PDF viewer (and the other viewers built on pdf.js) now keeps the spaces between its Arabic or Hebrew words when you copy or search it; they all used to run together.
- Translate with AI keeps up to three different colours or fonts in one paragraph (a red word and a name in Courier, say), each as it was; only the first was kept before.
- Translate with AI keeps more of what a small local model sends back: bold and italic it marks in its own way, and a label or name it puts in angle brackets, which used to be dropped. Checked with a local model in Spanish, French, German, Arabic and Japanese.
- Titles in URW's bold Times (NimbusRomNo9L-Medi, as in many LaTeX papers) stay bold when translated or converted to Word, and LaTeX's math letters come out in italic.
- Recognize Text reads more than 100 more languages with Tesseract, a free recognizer, for the ones Windows doesn't have (Hindi, Thai, Hebrew, Ukrainian, Vietnamese and many more). Choose one and Inkvolt PDF offers to download it (about 30 MB the first time); nothing is downloaded until you say so, and it stays on your PC.
- Pages in two languages: choose a second language in Recognize Text. Each line is read in the language that fits it, or both at once with Tesseract.
- Batch, Scan, the exports, Compare Files and Redact by Pattern now read scans in the language you last chose in Recognize Text.
- With Tesseract, a word it wasn't sure of is listed among the suspect words to check.
- Recognize Text straightens a page photographed at an angle and flattens lines bent by a book's spine before reading it, so phone photos and open books read much better. Replace the scans with the cleaned pages to keep them straightened. Both are on by default and leave pages that don't need them as they are.
- Make Text Editable (Review menu, and Scan & OCR on the bar) turns a scanned page's recognized text into real text, in the installed font closest to the scan's (italic, bold and coloured text too) and at its size and place, so you can edit its paragraphs with Edit Text & Images. The scan is covered behind the text in the paper's own colour, or left showing if you prefer. Undo puts the page back.
- The command line (`inkvoltpdf --batch`, `--watch`, `--fill`, `--help`) typed in a terminal works: it ended at once without printing anything. Sent to a file or another program, its lines no longer have an extra line break after each (a blank line between lines in PowerShell, a stray character at the end of each in a script), and its lines and errors sent to the same file (`> log.txt 2>&1`) all stay there. Errors sent to a file of their own (`2> errors.txt`) go there.
- Redaction no longer lets the width of what you removed show. Text after a black box used to stay where it was, so the gap (and the box itself) could tell how long the hidden words were. Now each redacted line is laid out again: its words keep their order, spaces are even, and the box's width is rounded, so the line looks the same whatever was under it.
- Check Redaction also finds black boxes drawn into a page's picture (by tools that turn pages into images, or on a scan) with text beside them that may give the hidden width away.
- Accessibility Check compares the widths a PDF gives its characters with the font's own for every kind of embedded font, not just TrueType: CFF and Type 1 fonts too (most PDFs from InDesign, LaTeX and Acrobat).
- Batch runs a small file that unpacks to far more than its size (a 200 KB file holding 200 MB) on its own, so it no longer takes memory from the files beside it.
- Export to PowerPoint and HTML keeps the PDF's links: web and email links still open, and a link to another page goes to that slide or that part of the page. Only the words the link covers are linked.
- Compare Files lines up a scanned page that was scanned at another size or a quarter turn off (sideways or upside down) with the other version before showing what looks different, so the same page no longer looks different all over.
- Search Folders finds a phrase of common words several times faster: one that had to look through every page of 10,000 files took 3 to 5 seconds and now takes under a second.
- Recognize Text and Compare Files no longer read a scanned page upside down because of a large picture or shaded box on it.
- Edit Text & Images rewraps a paragraph that mixes sizes or colors (a bigger word, a word in red, a subscript) as one paragraph: each part keeps its size, color and height, and a color stays exactly as the PDF had it.
- New letter pairs typed into kerned text get the font's own kerning ("To", "AV"), so edited lines are set as tightly as the lines around them.
- A small picture on a paragraph's line, between its words, now moves with its words when you edit the paragraph. It shows as ￼ in the editor; delete the mark to take the picture off. Picture… on the editor's bar adds a new one where the cursor is.
- Crop a picture: select it, choose Crop Picture (or press C) and drag its handles in. What you cut off is removed from the file, not just hidden, so nobody can bring it back from the PDF; Undo takes the crop back while you work.
- Make Accessible finds rows that share a label in tables drawn without lines (a region over its countries) and tags the label as spanning those rows, so a screen reader reads it with each of them.
- Help › Open Log Folder in the Microsoft Store version opens the folder its log is really kept in, which Windows keeps in the app's package folder.
- What's New is in Spanish when Inkvolt PDF is.

## 1.15.0
- Move a sticky note, a highlight, an underline or a strike-out with the hand tool: drag a note; click a text mark to select it, then drag it (dragging elsewhere still scrolls the page). The arrow keys nudge what's selected. Its replies come along.
- Change a note's or a text mark's color from the bar that shows when you select it, or from Color in the Comments pane's menu. Ctrl+Z undoes either.
- Polygon and Polyline tools in the Draw menu (keys V and Z): click each corner, then double-click or press Enter to finish; a click on a polygon's first corner closes it. Backspace takes a corner back, Esc cancels. Color, line width and fill as for the other shapes.

## 1.14.0
- Checking signatures for the long term is stricter with files built to mislead: a timestamp only counts when its authority is trusted, a certificate is never left trusted when a file holds more validation data than a check reads, and data stored in a file can't hide a later change to the document (an attachment, the form, a page's size).
- Revocation lists are read more carefully: one that names a certificate with a date it can't read counts it as revoked, and one made for another part of an authority's certificates says nothing about yours.
- Signing for the long term needs complete validation data for your own signature only: another signer's certificate that names no usable address no longer stops you.
- Certificate names and addresses from a file are shown on one line, without hidden characters.

## 1.13.0
- Right-click a PDF in File Explorer and choose "Convert to Word with Inkvolt PDF": the Word file is saved next to it (never over another file), without opening the PDF. Select several PDFs to convert them all at once. On Windows 11 it's under "Show more options"; it shows when Inkvolt PDF is the app that opens your PDFs.
- Converting many protected PDFs at once asks once whether to go on, and cancelling a password stops asking for the rest.
- Editing a paragraph that's part of a reused drawing (as in many letterheads and templates) writes it where it was, and the same text shown twice edits each copy on its own.

## 1.12.0
- A familiar command bar: Edit, Convert, Comment, Fill & Sign, Organize, Protect and Scan & OCR, where Acrobat, Foxit and Nitro put them. One click runs each group's main job; its arrow shows the rest, with a line saying what each does.
- Convert › Word in one click: the Word file is saved next to the PDF (never over another file) and opens. Excel, PowerPoint, text and HTML work the same way from the Convert menu. Shift+click, or Change options… in the notice, to choose pages and other options first.
- Protect asks only for a password; Fill & Sign places your signature (or helps you make one); Comment highlights the selected text; Scan & OCR makes every scanned page searchable.
- Convert's file types in their colors (Word blue, Excel green, PowerPoint orange), and Apply Redactions in red, so the one step that removes content for good stands out; under high contrast they follow your Windows colors.

## 1.11.1
- Some PDFs that 1.11.0 opened view-only (a page whose drawing holds many square brackets, such as an uncompressed picture or "[1]"-style references) can be filled and edited again.
- A file whose index loops back on itself opens repaired and can be edited, instead of view-only.
- Social security, phone and ZIP boxes split into cells show every digit in its cell (123-45-67 lost the last two), and a number pasted with its dashes goes in whole.
- A file whose check takes too long can be filled once the check is done, instead of the app waiting on it when you type.

## 1.11.0
- Protected government forms that allow filling in (USCIS and OPM forms among them) now fill without asking for a password, as in Acrobat: the saved form keeps its protection, and comments work too when the form allows them. Other changes still ask for the permissions password.
- Social security, phone and ZIP+4 boxes take every digit you type: the dashes show once you leave the field, as in Acrobat, instead of counting against the field's length while you type (typing 123456789 into a California 540 SSN box gave 123-45-67).
- Radio buttons and other fields whose form doesn't list every button under its group work as one group, under the group's own name, as in Acrobat; they showed up as extra fields named "field1_p1" and didn't turn each other off.
- A list or drop-down you change shows the new choice in every other viewer too; some forms' boxes kept showing the old one in browsers.
- A check box you tick shows its tick everywhere, also on forms that came without a look for it or with a broken one (LaTeX forms): it used to stay empty in Preview, on phones and in print.
- Totals and other calculated fields update on more forms: a calculation that sets its own field's value directly keeps it, as in Acrobat, and the AFSimple and AFExtractNums helpers forms use work.
- A field placed on several pages shows on each of them, and a filled field whose form doesn't link it back to its box shows its value in every viewer.
- Compare names both pages of text that moved to another pair of pages ("page 2 → 2" after a page was inserted before it), where it said "on page 2"; and a page of zero size is no longer taken for a scan.
- Search Folders finds a phrase with a word longer than 48 letters and digits again (a code, a hash, a German compound before or after other words); 1.10.0 missed it.
- Damaged forms open and fill again, with their comments and bookmarks: a file another program saved over an older copy of itself, or whose index is broken or missing (the pages showed, but no field could be filled and typing chose tools instead). Type, tick, totals recalculate, and the saved file opens cleanly everywhere; if the file had to be repaired a bar says so, and signatures made before the repair aren't shown as checked. Tab also keeps going to the next field after a value is written, instead of jumping back to the page's first field.
- On a slow or busy PC, nothing you type or click in a form is lost: a click on the next field no longer waits behind "working" while the last value is written, and a value the form refuses no longer takes the next one with it, also right before Ctrl+S.
- A PDF built to stop the app (pages or lists nested without end) no longer quits it: its pages show, and it says it can't be edited.

## 1.10.0
- Search Folders finds the end or the middle of a long word, code, hash or German compound (more than 48 letters and digits), as Find does in an open document; it used to find only its start. Folders already indexed are read again once, by themselves, after the update.
- Translate with AI keeps a paragraph's bold and italic words, subscripts and superscripts ("d_model", "2¹⁰") in the translation, drawn in the page's own bold or italic when it has them; when the model's answer mixes up the marks, that paragraph is written plain.
- Compare no longer hangs on a very long document against a short one (thousands of pages against a few): it finishes in seconds, Cancel and closing the window stop it at once, and saving its report is as quick.

## 1.9.0
- Translate with AI lets a table's label that is alone on its row (a heading over the rows under it) use the empty cells beside it, so a longer translation keeps its size.
- Translate with AI moves a link and its underline onto the link's words when the translation keeps them (a document number, a name), and takes off a link whose words were translated, so no underline starts in the middle of a word any more.
- Translate with AI translates tables and text set sideways on a page (a landscape table on a portrait page) cell by cell too, and the translation reads the same way the original did.
- A paragraph with check marks, arrows or other symbols in the standard ZapfDingbats font, as older software and forms wrote them, edits as a whole paragraph too, and they stay in ZapfDingbats.
- Large drawings (sheets with tens of thousands of lines) show up and scroll faster: each sheet is read and drawn once instead of twice, and the next two sheets are drawn while you look at one.
- Translate with AI keeps a table row's figures in their columns when the row's label and its figures were drawn as one piece of text (as many papers and reports draw them): only the label is translated, and the figures stay where they were.
- Translate with AI lets white text on a dark band (a heading bar) use the band's width, so a longer translation keeps its size instead of shrinking to the old word's width.
- Translate with AI keeps a paragraph whole when one of its lines starts with a bracket or a quote drawn on its own, as LaTeX papers often draw "(" and "[": the paragraph is no longer cut there, its last line no longer left on its own after a hyphen, and the bracket is translated with its sentence.
- Translate with AI keeps a table's label that ends in a colon ("Income ratios:") apart from the row under it, so the row's own label stays on its row.
- Translate with AI keeps a short table heading at its size more often: a centered heading with free room on one side moves over into it rather than shrinking, and the spaces in a heading the table drew in one piece with its neighbor are as wide as the page's own.
- Translate with AI writes a column's body text in one size: when one paragraph has to shrink to fit, the others in its column shrink with it (by no more than a fifth), instead of each coming out in a size of its own.
- Flatten no longer draws what the page never shows into it: a comment's pop-up note, a comment marked invisible, or a form widget that belongs to no field.

## 1.8.0
- A page built to take minutes to read (a few kilobytes that unpack to gigabytes) is given up on after 10 seconds: it says "This page took too long to read", and the rest of the document still shows, searches, prints and exports. A picture like that on a page, or in Reduce File Size, too.
- Batch's Redact Patterns gives the redacted pages their text back, as Apply Redactions does, so a redacted scan stays searchable and selectable.
- Edit Text & Images edits turned text (a sideways column, a title set at an angle) as a whole paragraph too: it rewraps in its own direction, with the editor turned to match.
- A paragraph with a word in another font (a name in Times among Arial, a line that starts with one) edits as a whole paragraph now, and that word keeps its font.
- With large text (Windows' Text size) on a smaller window, the Comment menu stays on the command bar; Print and Redo give way to it (Ctrl+P and Ctrl+Y, and the File and Edit menus, still have them).
- With large text, Organize's page pictures grow with it, so the rotate and delete buttons on a page fit on its picture.
- A paragraph with Greek letters or math signs in the standard Symbol font, as older software wrote them, edits as a whole paragraph too, and they stay in Symbol.
- Make Accessible tags text inside drawings a page reuses (a page placed as one drawing, a letterhead) piece by piece, so each heading and paragraph there is read as its own.
- In the Reading Order pane, choose what a piece is under Kind: a heading and its level, a paragraph, a caption, a footnote, a formula or a picture (a list can become a table of contents). Apply changes tags it that way.
- Make Accessible tags a table cell that spans several rows as one cell, so a screen reader reads its header with each of those rows.
- Make Accessible and Save as PDF/A-2a give text in old TeX papers' bitmap fonts its letters when the file names the TeX font, so it can be read aloud, searched and copied.
- Batch, watched folders, the command line, File › Scan and the exports to Word, Excel, PowerPoint, HTML and text follow Recognize Text's "Straighten and clean the pages first": turned off, they read the pages as scanned.

## 1.7.0
- Inkvolt PDF speaks Spanish: it follows Windows' language, or choose under Settings › Language (Same as Windows, English or Español). It takes effect the next time the app starts. The command palette still finds commands by their English names.
- On a small or scaled laptop screen, the window's size when not maximized fits the screen, so Minimize and Close stay in sight.
- When you certify a form, you can lock all its fields, only the ones you choose, or all but those. A later change to a locked field shows as not allowed when the signatures are checked. It's part of Inkvolt Pro.
- Batch can add long-term validation data to many signed files at once, with a document timestamp if you like, from the window or the command line. You see every address it will ask first, and each file says what happened. It's part of Inkvolt Pro. A watched folder whose preset adds long-term data says so when you start it, instead of failing every file: it can't go online on its own (the command line's --watch can, with --online).
- The Fill & Sign, Comment, pointer and Draw menus say in a line under each tool what it does.
- With large text (Windows' Text size), the command bar keeps more of its buttons on a smaller window, and its menus get the larger text too.
- Saving a large file while a Word, Excel or PowerPoint file converts to PDF no longer fails.
- Text recognition reads again, on their own, the lines Windows' recognizer skips on a page, so Recognize Text and Redact by Pattern find words they missed.
- Text recognition no longer turns a page of numbers upside down, so card numbers on a scan read right and Redact by Pattern finds them.
- Text recognition now reads "1111" (four 1s in a row), which Windows' recognizer never reads and which made it leave out the whole line, so card numbers like 4111 1111 1111 1111 are found. A word left out inside a line is read again too.
- Batch, File › Scan and the exports to Word, Excel, PowerPoint, HTML and text mark suspect words as Recognize Text does. Open a file made by Batch or a scan and the Suspect words button is there to review them; an export says how many it found.
- An AI server whose answer isn't a chat reply gets a clear message instead of an error.
- A PDF with a part that unpacks to hundreds of megabytes is refused with a message instead of using up the memory. The redaction check says when such a part couldn't be searched.
- That limit now holds while a file opens and for every way a part can be packed, so a file built to unpack to gigabytes as it opens gets the same message. Optimize leaves such a part as it is, and a page holding one keeps its pictures.

## 1.6.0
- Translate with AI (Review › AI Assistant): a translated copy opens in a new tab with the original beside it, and the two scroll together. It goes one paragraph at a time through your own AI, with no page limit, and you see what will be sent, and where, first. Nothing goes anywhere else.
- Each paragraph stays in its box: its text wraps there, shrinks if it must, and gets a comment if it still doesn't fit. Tables go cell by cell, and pictures stay where they are.
- A long translation shows how far it has come, and you can stop it and keep what's done. Your original file isn't changed.
- Redact by Pattern searches scanned pages too, through text recognition on your PC, and lists every match with its page and the words around it. Accept or skip them one by one or all, with the page beside the list, before anything is removed.
- Text recognition can miss words and whole lines, so a page read that way is never called clean: it is flagged for you to look at, and places with ink where nothing was read are marked on it.
- After redacting, the result is read back and searched again, and what was removed is looked for in the rest of the file. In Batch, a file with anything left fails and isn't saved.
- Save your own pattern sets under a name on this PC, and run one over a folder with Batch's Redact Patterns; password files are asked for as usual.
- A removal report, as a page and as CSV, lists per file the page, pattern and a masked value of each removal. It never holds the value itself.

## 1.5.0
- Compare Files takes Word, Excel and PowerPoint files and scans as well as PDFs, on either side. Words on a scan are recognized on your PC first, and a difference that may be a misreading says so.
- Compare lists formatting changes (font, size, bold, italic, color) and moved paragraphs apart from changes of wording, and leaves running headers and footers out. Tick off any kind to hide it.
- Scans are lined up before they are overlaid, so a page fed a little crooked no longer looks different all over.
- The annotated copy now also marks moves, formatting and areas that look different, such as a picture that was swapped.
- Long-term validation: Add Verification Information stores in a signed file the proof that each certificate was good, so its signatures can still be checked after the certificates expire. It can add a document timestamp too (PAdES B-LTA), and Sign Digitally can do all of it as it signs. It's part of Inkvolt Pro.
- Before any of that goes online, you see every address that will be contacted and what it gets. Addresses on your PC or local network are never contacted, whatever a file's certificates say.
- Opening a signed file no longer goes online at all, where it used to check revocation by itself. Check Signatures Online does it when you ask, and a signature's details now say what the file holds for checking it later.
- Timestamps now go over https only. Sectigo's free server is suggested, and you can enter another. Nothing is contacted unless you add a timestamp.
- A locked form field's appearance swapped in a later update now shows as a change the signature doesn't allow, not only a changed value.
- Something laid over a signed page in a later update, as a field calling itself a timestamp or a comment written inside the page's own list, now shows as a change; on a file certified with no changes, as one the certification doesn't allow.
- Search Folders (Edit menu, Ctrl+Alt+Shift+F): find a word in every PDF of a folder in a moment, with the text around each hit, and open the file right at it. Inkvolt PDF indexes the folder in the background, on your PC, and keeps up as files change. Files it can't read are skipped and listed.

## 1.4.0
- Save as PDF/A now works on IRS forms and on documents with Fill & Sign check marks, which it used to refuse. The list of changes says what the copy lost or gained: the form's Reader usage rights, and check marks drawn in a slightly different shape.
- PDF/A copies pass an independent validator on more files: pictures' and pages' own metadata no longer stays in the copy.
- Accessibility check: a file it can't check to the end (very long, or built to slow it down) now says "Not fully checked" and what was left out, and is never called a pass; Batch counts it as failed. Some tables in files saved by Word no longer fail by mistake.
- Make Accessible no longer closes the app on a file with a form that draws itself.
- Prepare Form: editing a list box no longer clears its default selections, or what was picked in it.
- Find is much faster on long documents: about three times as fast on a 5,000-page PDF or a large set of drawings. For a long search Inkvolt PDF works on several processor cores at once, and files with a password are searched as before.
- Export to PowerPoint: one slide per page, with text you can edit in text boxes, headings as slide titles, tables, pictures and simple shapes.
- Export to HTML: one web page that fits any screen, with real headings, lists and tables, the pictures inside it and their descriptions. It has no scripts and loads nothing from anywhere.
- Batch can export to PowerPoint and HTML too.
- Recognize Text straightens and cleans each page before reading it: skewed pages up to 15°, sideways and upside-down pages, specks and grey paper. Fewer words come out wrong, and you can choose any text recognition language installed in Windows.
- Words that may have come out wrong are listed as suspect words, each beside how it looks on the page. Correct one or keep it as read; search finds the corrected word (Review › Review Suspect Words).
- Recognize Text can also replace the scanned pages with the cleaned ones, straight, upright and on white paper. It's off unless you tick it.

## 1.3.0
- Scan now finds USB scanners and others that have a Windows driver, listed beside your network scanners, and TWAIN scanners when their TWAIN driver is installed. Scan from the glass or a stack in the feeder, both sides where the scanner can, in color, grayscale or black and white.
- Scanning can leave out blank pages, such as the empty backs when you scan one-sided sheets on both sides. It's on by default and says how many it left out.
- Save your scan settings as a preset (source, color, resolution, page size, text recognition, blank pages) and pick it next time; it works with any scanner, as closely as that scanner allows.
- Inkvolt PDF follows Windows' Text size (Settings › Accessibility): dialogs, the tabs at the top, the command bar, the panes, the start page and Organize Pages get larger with it. The pages keep their own zoom.
- A toast with Undo goes away when you close the document it was about, so it can't undo something in a file that's gone.
- Toasts and the command palette slide in briefly instead of popping up; they don't move at all when Windows' animation effects are off.
- Sanitize and Reduce File Size say what they remove in plain words ("document properties", "leftover pieces of earlier edits") instead of "XMP metadata" and "unused objects".
- Boxes say what goes in them: Search, Find, the comment filter and the shortcuts filter show a hint until you type.
- The command palette (Ctrl+K) says when nothing matches and what to try; with no file open it says the document commands come once you open one.
- A tidier command bar with words, not just icons: Fill & Sign, Comment, Draw, Redact and Organize are labeled buttons, each opening its tools (add text, check mark, sign; highlight, note, image, link, stamp…), and the hand and select tools share one. The labels show on ordinary window sizes now; rotate, delete pages, find and combine are in the … menu.
- Settings take effect as soon as you change them, as in Windows' own Settings: no Save button. Undo changes puts everything back as it was when you opened Settings, Reset to defaults included.
- The icon rail (Pages, Bookmarks, Search, Comments…) is in the Tab order with a visible focus ring, and F6 reaches it.
- Dialogs that only inform close with Close, not OK; Combine says "No files yet" with what to do; the Accessibility pane's tabs no longer wrap; What's New's text stays clear of its scrollbar.
- Every box in the dialogs has a name a screen reader reads (its label), including the Crop margins, page ranges and Document Properties.
- Make Accessible (Review menu): tags a PDF for screen readers on your PC, nothing uploaded. Headings, paragraphs, lists, tables, pictures and links are found from the layout, in reading order, and page headers, footers and page numbers are skipped; you confirm the title and language. One step you can undo.
- Reading Order and Alt Text (Review menu): see the order a screen reader follows as numbered boxes on the page, and drag or press Alt+Up / Alt+Down to fix it. Type a description for each picture, mark decorative ones, or have your own AI model suggest one (you see what is sent, and where, first).
- Make Accessible also finds captions, footnotes, a table of contents, equations, lists inside lists, and the headers down the side of a table or spanning several columns. A chart's numbers stay part of the chart instead of turning into a table.
- Papers written in LaTeX now read out their math after Make Accessible: big brackets, sums and integrals get the characters they show, so they pass the PDF/UA check.
- In Reading Order and Alt Text, move a piece to the page before or after (Alt+Page Up / Alt+Page Down), for a sidebar that continues the page before. Everything works from the keyboard: Page Up / Page Down shows another page's pieces, Enter goes to a picture's description and Esc comes back. An equation's spoken text can be changed like a picture's.
- Save as PDF/A-2a (File menu): an archival copy that keeps the document's tags, for archives that ask for accessible PDFs. Batch has Make Accessible and PDF/A-2a too.
- Huge files: a PDF of 256 MB or more opens in place instead of being read into memory first, so a 1 GB drawing set shows its first page in about half a second and uses a fraction of the memory. While it's open, other programs can't save over it; once you edit it, Inkvolt PDF lets it go.
- Big pages draw on several processor cores, and a page full of drawing shows a quick preview while you scroll, sharpened a moment later.
- Search across a long document reads it faster and still shows the first matches at once. Searching the same document again skips the pages that can't match; on a drawing set a second search is instant.
- Help › Inkvolt Pro…: enter an Inkvolt Pro licence key, see whom it's licensed to, or remove it. Everything in Inkvolt PDF stays free while it launches, Pro features included; a licence ($19, one time, no account, checked on your PC and never sent anywhere) supports the project and keeps those features for you when they start asking for a key.
- A paragraph with a bold or italic word in it (as Word and most programs write them) now edits as one paragraph: the word keeps its look, and new bold or italic text uses the PDF's own bold or italic font when it has one.
- The paragraph editor's font list now has every font installed on your PC, not just the common fourteen.
- A rewritten paragraph keeps the kerning its letters had, so edited lines look as tight as the ones you didn't touch. A word hyphenated at a line end stays as typed ("respon-sible"); a soft hyphen the line break added goes away.
- Editing a single line of text now draws characters its font doesn't have from the closest font on your PC, as paragraph editing does, and says so under the editor.
- Edit Text & Images now edits text inside reused drawings (form XObjects: stamped or flattened pages, and the blocks some programs make), as paragraphs or line by line. A drawing shown more than once, or on several pages, is copied for the place you clicked, so the others don't change.

## 1.2.1
- Once you've saved a few documents with Inkvolt PDF over at least two days, it asks one time whether you'd like to rate it in the Microsoft Store, in the Store's own window. It never asks again, whatever you choose.

## 1.2.0
- Edit Text & Images: click text to edit its whole paragraph. What you type rewraps in the paragraph's box with its alignment and line spacing, and you're asked first when it would run into what follows.
- Paragraph editing: characters the PDF's copy of a font doesn't have (an embedded font usually holds only the letters the document used) are now drawn from the closest font on your PC, named under the editor; the rest of the paragraph stays in its own font.
- Paragraph editing: give part of a paragraph another font, size, color, bold or italic from the bar above the editor. Edit the paragraph again later and those looks are still there.
- Paragraph editing is more careful: right-to-left paragraphs and paragraphs with a footnote mark or symbol inside them are edited line by line, and spaces drawn on their own go with the text they belonged to.
- What's in This PDF (Review menu, also in Document Properties and Sanitize): one report of everything a PDF carries besides its pages and what it does when opened: scripts and what they call, every web address, file and program it can reach (marked when no click is needed), attached files, authors and other metadata, signatures, earlier versions and what they still show, hidden layers and text, form values. Save it as a web page or JSON. Nothing in the file is contacted. Also a Batch action.

## 1.1.0
- Update check: when a new version is ready in the Microsoft Store, an Update button appears at the top of the window (Help › Check for Updates… looks now). You can turn it off in Settings.
- Accessibility check (Review › Accessibility Check…): checks a PDF against PDF/UA, the standard for PDFs people with screen readers can use, on your PC. Each problem says what is wrong, where (click it to see it on the page) and how to fix it; a checklist covers what only a person can judge, such as reading order and whether image descriptions make sense. Save the report as a web page. Also a Batch action, with a report beside each file.
- Comments in and out (Review menu): export all comments as XFDF or FDF for Acrobat and other PDF apps, or as a CSV for a spreadsheet, with replies, colors, authors, dates and stamp and drawing appearances; import them into another copy without duplicating the ones already there. Summarize Comments makes a PDF with each page beside its comments, numbered and connected.
- Form data in and out (Edit › Forms): export a form's values as XFDF, FDF, CSV or JSON and fill a form from any of them. Fill Forms from CSV fills one copy of the form per row of a spreadsheet and lists the rows it couldn't fill and why. Also in Batch, and from a terminal: inkvoltpdf --fill.
- Batch presets: save the list of Batch actions under a name and pick it next time; export a preset to share it, import one from someone else (a plain JSON file). New Batch action: Save as PDF/A.
- Watched folders (Batch › Watched Folders…): drop PDFs or images into a folder and Inkvolt PDF runs a preset on each one once it has finished copying, then moves the original to "done" or "failed" and logs a line for it.
- Command line: inkvoltpdf --batch runs a preset on files or folders without a window, and inkvoltpdf --watch watches a folder from a terminal or a scheduled task (inkvoltpdf --help).
- Redaction check: after you apply redactions, Inkvolt PDF checks that nothing of what you redacted is left anywhere in the file (other pages, comments, form fields, bookmarks, properties, attached files, hidden layers, earlier versions) and offers to fix what it finds. Review › Check Redaction… checks any PDF for text still under black boxes or highlights, unapplied redaction marks and more. Also a Batch action.
- Redact by Pattern (Review menu): find and mark Social Security, phone and card numbers, email addresses, dates, bank account numbers (IBAN), IP addresses, your own words or your own pattern, on all pages or some; check the marks, then apply. Also a Batch action for many files at once.

## 1.0.8
- Steadier: a few specially made PDFs could hang or close Inkvolt PDF (when deleting pages, reducing size, sanitizing, redacting or filling a form); they no longer do.
- Closing never drops changes made while it asks about another document, and recovery copies are kept when a restore or a write fails.
- Remove Protection works on files that only have restrictions (no open password).

## 1.0.7
- Tools on the start page: Fill & sign, Edit, Export to Word, Combine, Compare, Reduce size, Protect, Redact, OCR, Organize, Batch and Create a PDF, one click each (pick a PDF and it opens straight in the tool).
- Organize pages has a bar with the page actions: rotate, delete, duplicate, extract, move, insert, crop.

## 1.0.6
- Recovery copies: if Inkvolt PDF closes unexpectedly (a crash, a power cut), the next start offers your unsaved changes back.
- Tabs: right-click a tab for Close Others, Close Tabs to the Right, Copy Path, Show in Folder and Reopen Closed Tab; tabs with the same name show which file is which.
- Settings › Reset to defaults.
- Help › What's New, and Help › Report a Problem: copies the details a report needs, with file paths and your names masked, to paste into a GitHub issue. Nothing is sent by the app.
## 1.0.5
- Steadier editing: every page change, form edit and signature goes through one tested path that keeps a protected file protected and a signed file's signatures, with the same undo history.
- Export to Word, Excel and text uses one tested path, the same for single files and Batch.

## 1.0.3
- Edit text and images right on the page.
- Prepare Form: create text fields, check boxes, radio buttons, lists, signature fields and buttons, or detect fields on a page automatically.
- Compare two versions of a PDF, text and visual.
- Export to Word, Excel or plain text, with text recognition for scanned pages. Forms keep their layout in Word: fill-in lines, labels and boxes where they were.
- Make PDFs from Office files (with your installed Microsoft Office) and from web pages.
- Save as PDF/A-2b for archiving.
- Measure distances, perimeters and areas, with a drawing scale or calibration.
- Batch: run the same actions on many files at once.
- Split view: two places of the same document side by side.
- Sanitize Document: remove hidden data such as metadata, scripts, hidden layers and attachments.
- Headers and footers (with Bates numbers), watermarks, stamps, pictures and links.
- Print preview in the Windows print dialog, with page sizing (actual size or fit to paper) right there.
- Print with Options: pages per sheet, booklet and poster.
- Optional AI assistant, bring your own (off by default): summarize, ask about a document or explain a passage with Ollama, LM Studio or a service you choose. Answers are AI-generated and may be wrong. You see exactly what is sent, and where, before anything goes.
- Filled forms look the same in every viewer, new icons, and many fixes.
- Fixed: opening files failed on PCs without the Visual C++ runtime.
