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

## Prints to Update (report a print from a phone)

When an electrical print doesn't match the equipment, anyone can report it:

- **From a phone:** scan the unit's QR label and tap **00 Report a print problem** at the top of the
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
