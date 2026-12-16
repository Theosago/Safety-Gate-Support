# Gate Command

Gate Command (version 9) is the new desktop app for the plant's safety gates. It is built on the
same engineering library as Safety Gate Support, so both apps can run side by side while people
switch. Printed QR labels, Google Drive folders, MaintainX links, drawings and archives are shared
and unchanged.

## Install or upgrade

1. Download **GateCommand-Windows-x64** from the latest successful
   [Build and validate Windows app](https://github.com/Theosago/Safety-Gate-Support/actions/workflows/validate.yml) run.
2. Extract the whole ZIP into a folder (for example `C:\Tools\GateCommand`).
3. Run **GateCommand.exe**.

Nothing else needs setting up on a PC that already ran Safety Gate Support: Gate Command reads the
same per-user settings (library folder, stockroom plant, Google sign-in and MaintainX key). On a new
PC, choose **Plant setup** and connect the shared library (normally `Q:\SafetyGateSupport`).

## What is new

- **Overview** — the plant at a glance: units without drawings, QR guides published or failing,
  open and overdue MaintainX work orders, Library Doctor findings, pinned and recent units, and the
  latest changes made by coworkers.
- **Search everything with Ctrl+K** (or just start typing). Asset and unit numbers (`1225 10`),
  drawing names, parts, Item IDs, manuals, help topics and commands. Typos are tolerated.
- **Drawing-first unit page** — the print fills the page with a sharp high-detail render, Ctrl +
  mouse wheel zoom where you point, drag to pan, rotate, page thumbnails, automatic reading
  direction, PDF/DWG pair status, which units the print covers, and **earlier revisions** from the
  archive for comparison. Photo, unit details, shared notes, work orders and the QR folder sit beside
  it (hide them with **Details** for a full-width print).
- **Shared notes save automatically** and refresh when a coworker edits them. If two people edit at
  once, nothing is lost: you choose to keep yours or see theirs, and the other text is kept as a
  recovery copy.
- **Works offline.** After each load Gate Command keeps a local copy of shared records, current
  drawing PDFs, photos, notes, part photos and (optionally) manuals. If the Q: drive cannot be
  reached, the app opens that copy read-only so prints still open at the gate. Superseded drawings
  are removed from the copy.
- **Library Doctor** — a read-only check that lists units without drawings, PDFs without DWGs or
  changed outside a paired upload, missing photos and manual files, failed QR publishing and phone
  notes, units not linked to MaintainX, parts without bins, and identical prints stored more than
  once. Each finding opens the place where it is fixed. It runs automatically once a day.
- **Work orders** — read-only MaintainX work orders across every linked unit, with overdue and
  high-priority filters, plus the list of units not yet linked.
- **Parts & stock** — the catalog with stockroom quantities, bins and which units use each part.
- **Activity** — every recorded change, grouped by day, filterable by person or text.
- **Live updates** — when someone else changes the shared library, a banner offers to reload.
- **Pin** the units you look after; they stay at the top of the Overview.
- Light and dark themes.

Uploading drawings and configuration pairs, Publish & print QR, MaintainX settings, Plant setup and
the Siemens, Hokuyo and PLC tools use the same tested workflows as Safety Gate Support, shown inside
Gate Command.

## Moving the library to MaintainX (9.4)

**Export for MaintainX** (left sidebar, above Publish & Print QR) asks for a folder, then writes a
`MaintainX export <date>` folder there and opens it. The library itself isn't changed.

- **1 MaintainX assets.csv** — every asset, then its numbered units as sub-assets (Parent Asset). An
  asset without numbered units is one row. Columns use MaintainX's names: Asset, Parent Asset,
  Description (manufacturer, area, PLC), Asset Type, Model, Location. Names are unique, as MaintainX
  needs for the parent links.
- **2 MaintainX parts.csv** — each part with its number, stockroom, bin and last count, linked to every
  asset or unit that uses it through the Assets column (names separated by `|`).
- **Attachments** — one folder per asset, with a subfolder per unit, named exactly like the asset in
  MaintainX: the identification photo, current drawing PDF and DWG, signal column files, scanner
  configuration and manuals. The asset's PLC backup sits in the asset's own folder.
- **3 Attachment checklist.csv** lists every file and the asset it goes on; **Read me first.txt** has
  the steps.
- **4 Missing items.csv** — one row per asset or unit with Yes / MISSING for drawing PDF, drawing DWG,
  signal column config, PLC backup, scanner config, photo, manuals and spare parts, plus a "Missing"
  summary. Units missing something are listed first. Assets marked "has no print" show "Not needed"
  for the drawing. Open it in Excel and filter any column for MISSING.

Import order matters: assets first, then parts (they link to the assets by name), then drag each
folder's files onto its asset. Every MaintainX import creates new assets, so remove rows for anything
already in MaintainX before importing.

## Adding files (9.3)

There's one way to add any file to a unit: **Add Files…** at the top of the unit page (also on the
empty drawing page, the Manuals tab and the Signal Column tool), or drop files anywhere on the unit
page. A panel lists every file with what it was recognised as:

| You add | It becomes |
|---|---|
| `name.pdf` + `name.dwg` | Electrical drawing (both are needed) |
| `name.signal` + `name.pdf` | Signal column configuration (both are needed) |
| A file with "PLC", "DirectSOFT" or "backup" in the name, or a PLC project file | PLC backup (covers the whole asset) |
| A non-PDF file with "scanner", "UAM" or "Hokuyo" in the name | Scanner configuration |
| PDFs (on their own) and Word documents | Manual, added to the unit's manuals straight away |
| An image | Identification photo for this unit |

- Change any row's type in its dropdown (a PDF can also be a **Phone guide print**, shown in the unit guide on phones).
  Anything the app can't place says **What is this?** until you choose.
- A file with the same name as a current drawing, configuration or backup is set to **Replace** it
  (the old one is archived). Switch it to **Add as new** if it's a different file.
- On assets with more than one unit, choose where new files go: this unit, every unit, or chosen units.
  Replacements keep the units the old file already covered.
- Problems (a DWG without its PDF, an unknown file) show on the row before anything is saved. If one
  row fails while saving, the others still save and the failed row stays with its reason.

The older file windows (PLC Files, Scanner Configuration Files and so on) are still there for managing
and removing files.

## Progress bar

Anything that takes more than a moment (adding files, updating Google Drive, saving a photo, loading
the library) shows a thin bar under the search box and a short status in the bottom-left corner, for
example "Updating Google Drive · 3 of 12 · Asset 1225 / Unit 10". The Publish & print QR window shows
its own bar while it works.

## What a unit's QR folder holds (9.2)

Scanning a unit's QR label opens a short folder:

- **1 Unit guide.pdf** — the one main document: photo, unit details, the electrical drawing pages, any
  supplemental prints and the light column chart, with links to everything else.
- **2 Report a print problem.pdf** — the form for reporting a print that doesn't match (when phone
  reporting is set up).
- **Files** — the actual files:
  - **Electrical drawing** — the PDF and its DWG
  - **Signal column** — the `.signal` configuration and its PDF sheet
  - **PLC** — the asset's PLC backup (every unit on the asset gets it)
  - **Scanner** — the safety scanner configuration
  - **Spare parts.pdf** and **Operator notes** (the phone notes document)

**From phone to laptop:** the unit guide has a **Send these files to my laptop** link next to the report
link. Tapping it opens the phone's email app with the unit's name, a link to its **Files** folder and a
link to the top folder already filled in. Send it to your own work email, open it on the laptop and
download the PLC backup, scanner configuration or `.signal` file. Nothing to install and no sign-in.

Only the current revision of each file is on Drive; older revisions stay in the Archive on Q:. Anyone
with the QR link can open and download these files, the same as the guide.

**Upgrading:** the first publish with 9.2 tidies each existing QR folder. The old electrical PDF, spare
parts list and notes move into **Files** and keep their Drive IDs, so printed QR labels and any saved
links still work.

### Editing files on Drive (two-way)

Someone with **edit** access to the Drive folder can change a file there, for example open the DWG with
Google Drive for desktop, edit it in AutoCAD and save. Within about a minute the publishing PC:

- makes the Drive version the current file in the Q: library and archives the previous one, the same as
  a replacement made in the app. Gate Command shows the change; other units that use the same file
  (a shared print or the asset's PLC backup) get the new version on Drive too.
- for a DWG saved without its PDF, keeps the "DWG changed, but the PDF has not" warning on the unit
  until the matching PDF is saved too. Save both and they're recorded as a matched pair again.
- adds new files dropped into **PLC** or **Scanner** to that unit. New drawings need the PDF and DWG
  with the same name, and new signal configurations the `.signal` and its PDF; a file on its own is left
  on Drive and noted once in **Activity**.
- if the same file was changed on Q: and on Drive since the last sync, keeps the Q: version current and
  saves the Drive version in the Q: archive as "… Google Drive edit not applied …", so nothing is lost.

Files deleted on Drive are put back from the library; files removed from a unit in the library are moved
to the Drive trash. Converting a file to a Google format (for example opening a PDF as a Google Doc and
saving) isn't synced. Drive edits are only picked up while a publishing PC is running.

## Identification photos (9.1.1)

Click the photo on a unit's page to view it, **Choose Photo…** / **Replace Photo…**, or **Paste Image**
(after Win + Shift + S), or drop an image file on it. The photo is saved right away, for an asset with
no units the same as for a numbered unit; there is no Save step. The previous photo is archived.

In Plant setup, an asset with no numbered units now opens with its whole-asset record selected, and a
photo chosen for a unit that already exists is saved at once. **Save unit** is only needed for a unit
you are adding with **+ Unit**, or for other changes such as the unit number.

## Choosing spare parts and manuals (9.1.2)

**Choose Spare Parts…** and **Choose Manuals…** have **Select All** and **Deselect All**. With a search
typed, they change only the matching rows (the buttons read **Select All Shown** / **Deselect All
Shown**), so you can, for example, search "photo eye" and tick every match at once. To give every unit
on the asset the same list, pick **Every unit on [asset]** under **Apply to** before saving.

## Equipment without a print

Some assets have no electrical drawing. Mark them so they stop showing up as missing one:

- On the unit's empty drawing page, click **This Asset Has No Print**, or use **More → Asset Has No
  Print**. When adding equipment, tick **This equipment has no electrical print** in **Add Asset**.
- The mark is on the asset, so it covers every unit of that asset and every PC sees it. The unit shows
  **No print needed** instead of **No drawing**, and it is left out of the Overview's "Units Without a
  Drawing" count, the **Needs a Drawing** filter and Library Doctor.
- To undo it, click **It Needs a Print** on the drawing page or use **More → Asset Needs a Print**. A
  drawing can still be uploaded at any time.

## Saving while others work (9.1)

The shared library lets one save happen at a time. Before 9.1 a save that arrived while another was
running (from a coworker's PC, or from the publishing PC's background check every 30 seconds) failed at
once with "Another file update or layout conversion is in progress". Now:

- A save waits for the other one to finish (normally well under a second) and then goes through. Only
  a save that is still blocked after 30 seconds is reported, and nothing is changed.
- The publishing PC's 30-second check first compares the shared records' timestamps. When nothing
  changed it skips reading every unit's drawings, so it no longer occupies the library all day. It
  still reads every unit every 10 minutes, after a drawing or guide PDF is saved, and whenever
  **Publish updates now** is used.
- Background work gives way: when someone is saving, it skips its turn and tries again on the next
  check.

Every PC that saves to the library should run 9.1 or later (Gate Command, or a Safety Gate Support
build from the same branch). An older build still fails right away when the library is busy.

## Prints to Update (report a print from a phone)

When an electrical print doesn't match the equipment, anyone can report it:

- **From a phone:** scan the unit's QR label and tap **2 Report a print problem** in the
  folder (the unit guide has the same link). A short Google Form opens with the unit already filled
  in. Say what doesn't match, optionally add a name, and submit. No app or sign-in is needed.
- **From a PC:** on the unit's drawing, choose **More → Report Print Problem…**.

Reports appear under **Prints to Update** (with a badge in the sidebar), on the Overview, as a
"Print reported" tag on the unit's photo, and as a banner above the unit's drawing. After you upload
the corrected PDF + DWG, Gate Command notes that a new print was uploaded; click **Mark Updated** to
close the report for everyone. Updated reports stay in the list's history.

**One-time setup (about three minutes):** open **Prints to Update → Phone Reporting Setup…** and
follow the steps: create a Google Form with the publishing Google account (questions: Unit, What
doesn't match the print?, Your name), turn off sign-in, link it to a response spreadsheet, and paste
the form's pre-filled link (with UNIT typed in the Unit question) and the spreadsheet link. Then
click **Publish updates now** so every QR folder gets its report page. Existing QR links and labels
don't change.

The publishing PC (Gate Command or Safety Gate Support, signed in to Google) reads new answers every
couple of minutes and adds them to `Data/print-requests.json` on the shared library. Answers are
matched to units by a short reference in the pre-filled unit field. If the reporter edits that
field, the report still appears, marked with the unit name they typed.

## Data safety

- A shared record that exists but cannot be read (for example during a network hiccup) is now
  reported instead of being treated as empty, so it can never be saved over with an empty list.
  Brief file locks from another PC are retried first.
- Each save uses its own temporary file, so two PCs saving at once cannot collide.
- Fields written by a different app version are kept when records are saved.
- The offline copy is never written back to the shared library.

## Keyboard

| Keys | Action |
| --- | --- |
| Ctrl+K, Ctrl+F, or start typing | Search and commands |
| Alt+Left, mouse back button | Back |
| F5 | Reload the shared library |
| Ctrl + mouse wheel, + / − | Zoom the drawing |
| 0 | Fit the drawing |
| R | Rotate the drawing |
| Page Up / Page Down | Previous / next drawing page |
| Ctrl+Alt+Shift+A | Plant setup |

## Files on this PC

Gate Command keeps its own preferences, offline copy and Library Doctor results in
`%LOCALAPPDATA%\GateCommand`. Library settings, Google sign-in and the MaintainX key stay in
`%LOCALAPPDATA%\SafetyGateSupport`, shared with Safety Gate Support.

## Scheduled spare-parts refresh

If **Refresh daily with app closed** is turned on from Gate Command's Publish & print QR window,
Windows Task Scheduler runs `GateCommand.exe --publish-spare-parts`. Re-register it if you move the
program folder.
