# What's new in Inkvolt Print for Mac

The App Store's "What's New in This Version" for each update is made from these notes (`assets/store/listing.json`'s
`whatsNew`, which `asc-listing.mjs apply` sends). Each release gets a `## x.y` heading before it's submitted; `## Next`
collects what's done since the last release. Short lines, in the user's words. `WHATS-NEW.es.md` is their Spanish, line
for line, for the es-MX listing (`listing.json`'s `localizations`): an English line needs its Spanish there (`PdfStringsTests`).

## Next

## 1.6.0
- Scanning many pages is smoother: the scan review keeps up as a feeder's pages arrive, each page's preview takes a third of the memory, and that memory goes back to your Mac once the pages are saved or cleared.
- The window no longer waits while settings and unsaved scans are saved, or while scans left from before a crash are found and put back.
- Less work in the menu bar: its icon and menu change only when a printer's alert does.

## 1.5.0
- Scan in black and white: the Color choice offers Black and white when the scanner does, and saves those pages in black and white for a much smaller PDF.
- Print a PDF straight to the printer: a network printer macOS has no printer set up for, that prints without a driver (IPP Everywhere, AirPrint or Mopria), gets the pages from Inkvolt Print itself. Choose copies, paper, both sides and color; a small window follows the job until it's printed, with Cancel.
- Scan from the printer's button: on an HP printer that offers Scan to Computer, turn it on in the Scan tab and this Mac appears on the printer's panel; choose it there and press Scan, and your chosen scan preset runs here while Inkvolt Print or its menu bar icon is running. A USB scanner's button does the same when macOS sends its presses to Inkvolt Print; a printer with neither says so.
- Copy with the printer itself: an HP printer that takes copy requests copies on its own when you press Copy in the Print menu's Copy on the Printer…, with the settings on its control panel, and needs no macOS queue.
- Copy: scan and print in one step from the Print menu. Copies, color or grey, the glass or the feeder, both sides (by hand on a printer that prints one side), actual size or fit to the paper, 2 or 4 pages per sheet, collated or not, and a preview before printing.
- Open PDFs and pictures from Finder with Inkvolt Print (Open With), or drop them on its window: a PDF goes to Print a PDF, pictures to Print Photos.
- Scan with a preset from anywhere: Scan With in the menu bar item and the File menu (⌘1 to ⌘9), and in the Dock icon's menu.
- The command palette (⌘K): type a few letters to run any command, show a printer or scan with a preset.
- Help › Inkvolt Print Help (⌘?): the keyboard shortcuts, and what to do when a printer isn't found.
- Each printer's alerts come in a notification of their own, with Open Printer and Pause Alerts.
- Printers and scanners that need their driver: a USB printer or scanner macOS can't use yet is listed under your printers as Plugged in, needs its driver, with what to do. Get the driver finds the maker's own driver for it and this Mac on Epson's, Canon's, HP's, Brother's or PFU's website and opens its download in your browser; Inkvolt Print says when the printer or scanner is ready.
- Everything prints straight to the printer when it should: Copy, Print Photos, Batch Print, a scan preset's print step and Print a PDF's layouts go to a network printer that prints without a driver when macOS has no printer set up for it, when you choose Print straight to the printer in the Print menu, or when macOS stopped its printer because its driver failed (a printer you paused keeps its jobs). Its job list and alerts come from the printer itself, and `print --printer` does the same from Terminal.
- Share a scanner on the network: other computers and phones on your network can scan from a scanner connected to this Mac. Sharing stays on only on the network you turned it on in; on any other network (a café's Wi-Fi, say) it pauses until you turn it on there.
- Scanning with a USB scanner, or one macOS lists under Printers & Scanners, returns its pages again (a scan could end with none), and a scan that ends without a page says so.
- A scan preset another app asks Inkvolt Print to run now asks you first; presets you start yourself run at once.

## 1.4.0
- Both sides on a feeder that scans one side: turn on Both sides: turn the stack over (or the scan preset's option), scan the fronts, turn the stack over when asked, and the backs go in page order. Backs in the Other Order is one click for a scanner whose tray reverses the stack, and Undo puts them back.
- Pages turned upright on their own: a page fed upside down or lying sideways is turned when its text shows clearly which way is up, and says Turned upright. Undo turns them back; Turn pages upright in Scan settings and in each scan preset turns it off.
- Smaller file (black and white) in a scan preset: its PDF's pages are saved in black and white, so a page of text takes a tenth of the space or less.
- Clean up drops a color and removes punch holes: a red form's lines, a blue pen's notes or a stamp turn white while the black print stays (red, green, blue, or a color you pick off the page), and the round shadows of punch holes near the edges take the paper's color. In Scan settings, each scan preset, and Clean Up… on a page.
- Join two halves: for an original too big for the glass, scan one half, then the other with an inch or so of overlap, and choose Join with the Next Page… on the first. Inkvolt Print finds where they overlap (either way up, on any side) and shows the joined page; when it isn't sure, move the second half with the arrows. Undo splits them again.
- A scan named from its first page: {text-date}, {text-title} and {text-number} in a scan preset's file name take a date, the heading and an invoice or order number from the page's text. With Stop on the pages to review them before saving, the name shows beside Save, to change before saving.
- Scan straight to Word or text: a scan preset saves the text read from the pages as a Word document (.docx), headings and paragraphs ready to edit and photos as pictures, or as a plain text file (.txt).
- Print log: Window › Print Log lists every job this Mac printed, from macOS's own list of finished jobs, with each month's pages per printer and per person. Kept on this Mac only, for 13 months; turn it off or clear it there. Export… saves it as CSV (an Inkvolt Pro feature).
- Scan with a camera: Use a Camera… beside Scan opens your webcam's, document camera's or iPhone's live picture; each Capture Page (or Space) takes the page in view, found on the desk, straightened flat and sized as its paper, into the review with the scan settings or a scan preset's.
- Scan with your phone: Use Your Phone… beside Use a Camera… shows a code; point any phone's camera at it, open the page it shows (its browser warns once about the Mac's own certificate), and take a photo of each page. They come straight into the review, found on the table, straightened flat and sized as their paper. Only the first phone to open the page can send, over your own Wi-Fi only, and only while the window is open.
- Recent Scans… in the Scan tab lists the last 20 scans saved on this Mac, from every scanner: open one, show it in Finder, email it again, print it again or remove it from the list. Files deleted or moved drop out by themselves.
- Print the Clipboard (⇧⌘V, in the Print menu): copied text is laid out on pages and printed, a copied picture opens in Print Photos, and PDFs and pictures copied in Finder print as they are.
- Both sides by hand on a printer that prints one side: Print a PDF on Both Sides by Hand…, Batch Print's Two-sided and Print a PDF's booklet print the fronts, show how to put the stack back (printed side down or up, an odd last sheet set aside), then print the backs in the order the stack feeds them.
- Cards, calendars and collages in Print Photos: a folded card (two to a sheet, the photo on the front, your message inside), a month or year calendar under each photo in the app's language, and a collage of 2 to 9 photos in rows, columns or one large. Save as PDF… saves any layout as it prints.
- PDF/A and passwords in scan presets: a PDF preset can save PDF/A, meant to open the same way for years, or put a password on the PDF (AES-256, as Inkvolt PDF protects files). The password is asked the first time the preset saves, and kept in your keychain if you choose.
- Print a PDF's Layout, under the file list: several pages per sheet (2, 4, 6, 9 or 16), a booklet printed on both sides in the order a folded stack reads, or a poster from 150 to 400 % over sheets that overlap by ¼ in, with cut marks to trim them.
- Supplies show the pages left and how many pages a full cartridge is rated for on more printers: newer HP printers, and other brands' printers that count their toner in pages. Their pages printed, and pages since each cartridge went in, show too.
- SNMP Access… with an SNMPv3 user (Inkvolt Pro) works with more printers: choose the protocol the printer uses beside each passphrase, SHA-256, SHA-1 or MD5 for authentication and AES-128, AES-192, AES-256 or DES for privacy.
- The printer's status shows what its control panel says, when that tells you more than the status does.
- A printer added, removed or renamed in macOS shows on the printer list, goes or takes its new name within a second or two, instead of at the next check.
- A printer's Details say what it answers (IPP, eSCL, AirPrint, Mopria) and whether it needs its maker's driver at all, and warn when a scanner works only through its maker's driver, which a macOS update can leave behind.
- Share a printer with phones: File › Share a Printer with Phones… and each printer's Share with phones card say whether macOS shares it and open Printer Sharing in System Settings, so iPhones, iPads and other computers on your network print to it with AirPrint.
- Set up a new printer's Wi-Fi (File › Set Up a New Printer's Wi-Fi…): for a printer still out of the box, Inkvolt Print finds its setup network nearby, you join it in the Wi-Fi menu, enter your Wi-Fi on the printer's own page, and go back to your network. It asks for location access once, because macOS shows Wi-Fi names only to apps that have it; it never sees a Wi-Fi password.
- A printer whose web page is on a port of its own can be added by that address (for example http://192.168.1.20:8080), and one that announces its page on the network is read there by itself.
- A printer that refuses its SNMPv3 login now notifies you as that, and shows red in the menu bar's list as on its card. A refusal that may not come from your printer (another device at its address, or one sent by someone else on the network) shows it can't be reached instead, and SNMP Access… lets you save the login anyway.
- Batch scanning splits at QR codes too: a sheet with a QR code or barcode that says PATCHT (as Paperless-ngx prints them) starts a new file, like a patch code sheet. The separator sheet Inkvolt Print saves for you now carries one beside its bars.

## 1.3.1
- A scan named COM0 or LPT0 gets an underscore, like the other names Windows keeps for its devices, so it opens on a PC too.

## 1.3
- Inkvolt Print speaks Spanish: the whole app, its alerts and messages follow the language you choose for it in macOS (System Settings › General › Language & Region › Applications) or in Settings › Language.
- SNMP access: a printer that answers only SNMP and whose administrator changed its read community can be added with that community (Add a Printer › Know its address? › SNMP access) and changed later (SNMP Access… in the printer's menu in the sidebar). It's kept in your keychain and used only to read the printer.
- SNMPv3: the same SNMP access fields take a printer's SNMPv3 user and its two passphrases (SHA-256 authentication, AES-128 privacy). Every request is signed and encrypted, only reads, and a wrong user name or passphrase is named (an Inkvolt Pro feature, free for now).
- A damaged PDF from a scanner no longer stops or freezes Inkvolt Print, and a very long ink and toner history opens quickly.
- A scanned page too large to edit (over 300 million pixels) is saved just as the scanner sent it, and its note says it wasn't straightened, cropped or turned, instead of filling your Mac's memory.

## 1.2
- Scan clean up (Scan settings › Clean up, and in each preset): crop to the paper, whiten the background, descreen printed pictures, restore faded colors. Clean Up… on a page shows it large to try each one, Show as scanned to compare, and All Pages; Undo puts a clean up back.
- Searchable PDFs keep text in every language your Mac reads, Russian, Arabic, Chinese, Japanese and Korean included, so Preview and other PDF apps find it; choose the Text language for a scan or a preset.
- USB printers that print without a driver (IPP over USB) show their own ink or toner levels and status, read from the printer itself; the status card says where its status came from, and a printer that reports no levels says so.
- Job notifications (Settings › Alerts, off until you turn them on): when your own print job fails or stops moving, a notification names the document and the printer, with Open the Queue and Pause Alerts. Other people's jobs never raise one.
- Ink and toner history: Inkvolt Print keeps a reading a day on your Mac and shows a chart of the levels over the last year, about how many days each cartridge has left, and how many pages you've printed since it went in. Low-ink alerts say how many days are left too. Export history… saves it all as one spreadsheet file (an Inkvolt Pro feature, free for now).
- Firmware watch: when a printer's firmware changes, its status card says so. HP printers: Keep My Cartridges Working, in the Settings tab, turns automatic firmware updates off, so an update that blocks non-HP cartridges can't install by itself.
- Scanners that send only PDF work, and a scan saved untouched is kept exactly as the scanner sent it.
- Help › Inkvolt Pro…: enter an Inkvolt Pro key; Inkvolt PDF on this Mac finds it too.
- Inkvolt PDF on this Mac shows the status and toner of your printers here when you print, and warns before printing to one that's off or jammed.
- Help › Report a Problem…: the details a bug report needs, with addresses, serial numbers and your names masked, to copy into a GitHub issue. Record This Printer saves what the printer shown answers, read only and with what identifies it taken out, as a .zip to attach. Nothing is sent.
- Fleet, at the top of the sidebar (View › Fleet): every printer on one page, the ones in trouble first, with each one's ink or toner, page count, firmware and when it was last read; a printer that isn't answering shows what it last said. Export… saves the list as a spreadsheet or JSON, and Fix All resumes paused printers and lets them accept jobs again, asking before each one (Inkvolt Pro features, free for now). From Terminal, `Inkvolt Print status --all --json` lists every printer for a script.
- Batch Print (File › Batch Print…): add PDFs and pictures, or a whole folder, put them in order and see how many sheets each one takes before anything prints. Print sends them to the printer one by one, asks first when a batch comes to more than 100 sheets, and Stop stops between files; a file that changed or needs a password is never printed by surprise. Save a list to print again, print a folder as files land in it, save the results as a spreadsheet, and print a list from Terminal with `Inkvolt Print print --list` (Inkvolt Pro features, free for now).
- Open in Inkvolt PDF, when it's installed on this Mac: a scan preset can open its PDFs there, Settings › General's Open scans in Inkvolt PDF opens each saved scan, and the save bar offers it after a PDF is saved.

1.0 and 1.1 (build 5, live 2026-11-06) had their notes in `listing.json` only.
