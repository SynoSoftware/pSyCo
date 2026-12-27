# pSyCo product plan

Status: in development. Scope and shared-library direction agreed with the owner on
2026-10-30; feature ordering below is the proposed delivery sequence.
This document owns product scope. [Architecture](docs/ARCHITECTURE.md) owns
implementation responsibilities; the implementation plan owns stage completion.

## Purpose and scope

**Insanely fast. Sometimes smart.**

pSyCo reads as Synapse Commander. The lowercase p belongs to the written
name and stands for no word. Code names use `SyCo`, as in the namespace
`Syno.SyCo`, because .NET names start with a capital letter.

Use pSyCo for the Windows title. Show the product name and tagline in About.
Keep the Commander's working area focused on files and commands.

pSyCo is a responsive Windows file manager for finding, organizing,
transferring and inspecting files, with two folder panels, indexed search
and a command line for work in the active folder.

The baseline is **all working gozler-ui capabilities**, not a smaller replacement
MVP. Add the improvements below. Stages make delivery manageable; completing
an early stage does not mean feature parity or release readiness.

Parity means the same useful tasks, data integrity and responsiveness. Rebuild
their presentation with WinUI 3; native Win32 layout, internal identifiers,
paint techniques and inherited implementation constraints are not requirements.
A disabled placeholder is not a working feature: F4 Edit is an addition.

## Vocabulary

[CONTEXT.md](CONTEXT.md) defines the product's terms, such as page, panel,
marks, operation, Stop, Sync and Mirror. Use its words in this document.

## How the window works

Total Commander is the reference for how the window works: two panels, tabs,
the key bar, the command line and keyboard-first use. WinUI 3 and Fluent 2
decide the controls, visuals and accessibility. gozler-ui's strengths that
Total Commander lacks stay at least as fast and direct: instant search, fast
copy, fast delete, Mirror and Sync (owner rulings, 2026-11-01).

- **One main window of pages.** The Commander page is home. Search, the
  Multi-Rename page, the File operations page and Settings
  are secondary pages with a Back arrow. Viewers, Compare by content and editors use their
  own windows.
- **Operations never move the person.** Starting Copy, Move, Sync, Mirror or
  Delete keeps the current page. The transfer that works and the delete that
  works each show as a status bar item with progress and Stop, on every page
  but File operations. The File operations page is where operations
  are inspected, reordered and scheduled; a start never opens it.
- **What an operation could not do is settled in one place.** The File
  operations page lists the files that were not done on its Not done tab,
  grouped by reason or by folder. When only such files of a Copy, Move or
  Unpack are left, the page opens once on that tab, and the tab stays open
  after the last file is settled. Files that a rule of the person kept are
  listed and do not open the page. It opens when no operation works and the
  person has given no key, click or pointer movement for two seconds. It does
  not open while the person types, has a menu or dialog open, or is on a page
  other than Commander and File operations; the status bar shows the number of
  files meanwhile.
- **The index is the first read source.** Folder browsing and name search
  prefer gozlerd. The same folder can open through the filesystem when the
  index cannot answer it. Search can use the filesystem for a chosen scope
  when it can evaluate the full query. See the
  [read source rules](docs/ARCHITECTURE.md#index-first-reads).

## Baseline inventory

Every row is required for parity. Preserve the behaviors described by the
source references, resolving actual conflicts against explicit new product
decisions rather than silently dropping a feature.

| ID | Capability | Required behavior |
| --- | --- | --- |
| B01 | Application lifetime | Page navigation, activation, single-instance handoff to the one main window, notification-area behavior, global activation shortcuts, startup preference, own-product update checking and About |
| B02 | Two panels | Independent folders, active side, editable paths, parent/root navigation, drive and recent-folder menus, remembered folders and view state |
| B03 | Live folder views | Async index-first listing with filesystem fallback, watching and refresh, rename/change handling, inaccessible or removed drives, safe removable-drive release and retry |
| B04 | Selection | Focus separate from marks, mouse and keyboard ranges, select/clear all, masks, file/folder and name/extension/folder rules, mark-and-move, save/restore marks and import/export marks, counts and sizes, stable captured command targets |
| B05 | File presentation | Icons and link overlays, sortable columns, order and visibility, fitting, full-value tooltips, regional sizes/dates, indexed folder sizes and file/folder counts with truthful unknown values |
| B06 | Name search | Search as you type or explicit submission, case/path matching, word-start/name-start/anywhere/whole-word/regex modes, plus the query functions and syntax errors of the supported gozler release. Use filesystem fallback in a chosen scope when it supports the whole query |
| B07 | Search filters | Kind, location/direct-child scope, modified date and custom ranges, size and custom ranges, attributes, clear filters and syntax help |
| B08 | Large search results | Virtualized/paged results, match highlighting, sorting and live refresh with retained focus, marks and scroll position, bounded memory, truthful incomplete/indexing/unavailable state including skipped query parts |
| B09 | Inspector | Single-entry metadata, multi-selection totals, copyable names/paths/folders and direct file actions; shown as Quick View in the other panel on the Commander page and below the results on the Search page, with remembered visibility |
| B10 | Open and shell actions | Open, locate, show in Commander, Explorer and Properties; configured external open commands; captured targets and reported launch failures |
| B11 | Existing clipboard and drag/drop | Search Cut/Copy/Paste and text copies, drag-out, drop onto supported Search folder targets, source lifetime and copy/move intent |
| B12 | Copy, move and creation | Fast engine paths with the engine's automatic speed values, same-volume move, cross-volume move, rename via Move, new folder, explicit destinations and existing-file policies |
| B13 | Permanent delete | Fast delete, explicit confirmation and scope, Deletes waiting in their own lane, Stop, partial failure reports and clear irreversible behavior |
| B14 | Synchronization | One-way Sync and Mirror started from the Copy dialog, conflict refusal, a Mirror question with counts before any deletion, verified Mirror deletions and fresh comparison on recovery |
| B15 | Operation control | One operation of each lane at a time on a drive, queue order including placing an operation ahead of a running one, pause/resume, Stop, Cancel all copies and Cancel all deletes, byte/item progress, current file, rates and taskbar progress |
| B16 | Reports and recovery | Durable started work (waiting operations are listed at Exit and not saved), interrupted-operation Continue/Dismiss, recovery before new submissions, retained reports, skipped/failed/successful distinctions, panel refresh after completion |
| B17 | Text and Hex viewers | Independent windows, marked-file navigation, focused-file and external viewing, bounded large-file reads, encoding choice, reload, text caret and selection, copy limits, wrap, zoom, retry/removal handling and remembered placement. Text and hex find share the A17 delivery |
| B18 | Export | All matching results to CSV/TSV/TXT, shared query/output semantics, background execution, cancellation and write failures |
| B19 | Personal settings | Searchable settings pages, individual ordinary commits, atomic transaction dialogs and reset; General, Search, Context menu, Keyboard and File operations; persistence, Commander key bar visibility, shortcut remapping and conflict handling, command-line aliases and operation confirmations |
| B20 | Index administration | Drives/service status, diagnostic report, supported repair actions, Include/Visibility settings with proper permissions, date-created availability, optional memory figures and NTFS memory notices, missing/version-mismatched service handling |
| B21 | Language and help | English, Dutch, Spanish and Turkish coverage, language switching, Windows language fallback, regional formatting, search syntax and accessible messages |
| B22 | Responsiveness and access | No blocking UI work, bounded large collections, keyboard and pointer access, light/dark/high contrast, DPI scaling, focus restoration and clear errors |
| B23 | Compare by content | Built-in text and binary comparison with difference navigation, edit/merge and explicit saves, cancellable large-file handling, and direct launch with two paths. The same command can use the configured external tool (A13) |
| B24 | Disk health and writes | Read-only drive health and index-backed write figures, live Writes/Written where supported, and notices for sustained writes or a transfer into its own source tree. Browse and operate on files when data is unavailable |

### Command coverage checkpoint

The source command table contains 77 identifiers at the current snapshot.
The following mapping accounts for each, including commands reached outside the
menu. It is a coverage checkpoint, not a promise to preserve Rust identifiers
or shortcut conflicts in the C# product.

| Source identifiers | Scope |
| --- | --- |
| Open, OpenFileLocation, ShowInCommander, Explore, Properties | B10 |
| ExportResults | B18 |
| Cancel, FileOperations | B15 |
| Settings | B19 |
| Exit, ShowSearch, ShowCommander, Commander, Update, About | B01 |
| Copy, CopyAsPath, CopyName, CopyFolder, Cut, Paste | B11 |
| SelectAll, ClearSelection, SelectFiles, UnselectFiles | B04 |
| SearchInThisFolder, Find, Match | B06 |
| Filters, ClearFilters | B07 |
| Inspector | B09 |
| Columns, SortBy | B05 |
| Language, SearchSyntax | B21 |
| Refresh | B03, B08 |
| CopyToFolder, MoveToFolder, NewFolder | B12 |
| Delete | B13 |
| Synchronize | B14 |
| View | B17 |
| Edit | A08; disabled in the baseline source |
| DarkMode | B19, B22 |
| Compare | B23, A13 |
| MultiRename | A12; working parity at the current snapshot |
| RestoreSelection, InvertSelection, SelectSameExtension, UnselectSameExtension | B04, A11 |
| SelectOnlyFiles, SelectOnlyFolders, SelectFilesAndFolders, UnselectOnlyFiles, UnselectOnlyFolders, SelectByExtension, UnselectByExtension, SelectAllFiles, SelectAllFolders, UnselectAllFiles, UnselectAllFolders, InvertOnlyFiles, InvertOnlyFolders, InvertFilesAndFolders | B04 |
| SelectSameName, UnselectSameName, SelectSameNameAndExtension, UnselectSameNameAndExtension, SelectSameFolder, UnselectSameFolder, SelectAndMoveDown, UnselectAndMoveDown, ToggleAndMoveDown | B04 |
| SaveSelection, SaveSelectionToFile, LoadSelectionFromFile, LoadSelectionFromClipboard | B04 |

Settings, viewers, queue actions and list gestures expose behavior beyond this
table. Stage 0 checks their coverage too; counting commands alone cannot prove
parity.

## Additions

All listed additions belong to the target scope. Their priority is the order
below, after or alongside the baseline area they extend. Their completion
criteria refine implementation scope without reducing the baseline.

| ID | Task | First complete delivery |
| --- | --- | --- |
| A01 | Run commands here | Editable command line, terminal launch, bounded history/draft recall, path completion and focused name/path insertion |
| A02 | Use familiar file clipboard actions | Cut/Copy/Paste and name/path copying in folder panels and empty-area menus, sharing the existing operation route |
| A03 | Rename directly | Discoverable Rename and F2; select the stem by default, preserve the parent, refuse unintended replacement |
| A04 | Return to places | Per-panel/tab Back/Forward and history, saved favorites, visible commands and keyboard access |
| A05 | Narrow this folder | Local quick filter with explicit scope/counts, Esc restoration and safe visible-selection targeting |
| A06 | Drop files into panels | Incoming Explorer and inter-panel drops onto the intended folder or panel background, with correct copy/move feedback |
| A07 | Keep places open | Folder tabs on both sides, each retaining navigation, filter, focus, sort and scroll |
| A08 | Open and create documents | Open with, Show in File Explorer, functioning F4 external editor and New text file without overwrite |
| A09 | Use archives as folders | Open ZIP, TAR, TGZ, 7z and RAR archives in a panel as read-only folders; view and copy out of them; create ZIP, 7z, TAR and TGZ archives; safe paths, collisions, progress, Stop and partial failure. RAR is read only. A password is asked for when an encrypted archive opens and is never saved |
| A10 | Arrange the panels | Swap complete panel views and show the active folder on the other side |
| A11 | Select related files | Invert visible selection and select/unselect by focused extension |
| A12 | Rename a batch | Preview names/collisions, then execute through the engine with cycle handling, partial results and recovery |
| A13 | Compare two files | Launch a configured external comparison tool with captured, correctly quoted paths |
| A14 | Check file contents | Create/verify checksum files with cancellable reads, mismatch reporting and readable partial failures |
| A15 | List descendants together | Indexed branch view with coverage/completeness visible |
| A16 | Keep a useful layout | Adjustable panel splitter with a remembered position. Columns fit and fill as TableView does; a manual column resize is not saved (owner decision, 2026-11-01) |
| A17 | Find within a viewed file | Cancellable text/hex find, next/previous and position reporting without loading the whole file |
| A18 | Preview common documents | Image preview and a PDF opening/preview workflow in Quick View; external viewing first where it serves the task |
| A19 | Show hidden files | One remembered switch for hidden and system files in both panels. Show them by default. |
| A20 | Size folders on demand | Calculate the size of the focused or marked folders, with Stop, when the index does not know it |
| A21 | Mark differences | Compare the two panels and mark the entries that are new or newer on each side |
| A22 | Use the key bar | The function-key bar on the Commander page, below the command line, and on the Search page, with one key map for every page |

A09 changes no existing archive: copying into an archive, or deleting or
renaming inside one, is later work. F3 on a file in an archive opens it at
once, with no question (owner, 2026-12-06). The viewer shows the unpacking
progress and can close at any time, also for a very large file or a slow
share. A TAR link is copied out as Total Commander writes it (owner,
2026-12-06): a link to a file that the same copy out already wrote gets a
copy of that file; any other link becomes a text file that names its target.
No Windows link is created. A13 covers the external handoff for Compare
by content (B23). A18 does not require hosting arbitrary shell preview
extensions. Search uses the gozler index only: it never looks inside files or
archives. FTP is not planned. Archive formats are format modules built into
the engine, not runtime plugins. Cloud-provider abstractions, full Total
Commander command compatibility and general Undo need separate product
decisions.

Each of Total Commander's 441 commands has a decision: implement, covered
another way, later or not. Multi-Rename Undo covers the last batch only (A12).

### Command line behavior

Place the editable command line below the two panels and above the key bar. Show the active working folder. Use native WinUI editing, history and
focus behavior rather than an embedded terminal.

- Enter captures the active panel's underlying folder and the command. Launch
  through the command prompt in a visible console whose output remains
  available. Open terminal uses the same launch owner.
- Standalone cd/chdir, including quoted paths and cd /d, navigates the active
  panel. The standalone form is `cd` or `chdir`, an optional `/d`, and one
  path. A path can be absolute or relative to the captured folder. One pair
  of outer quotes protects shell punctuation. The shorthand `cd..` also
  opens the parent. Forms with no path, a bare drive, a drive-relative path,
  an unrecognized switch, a percent sign, unquoted shell operators or
  redirection go unchanged to the command prompt.
- Recall retains the current draft. Blank input does nothing; launch failure
  retains text. Esc clears the command line and returns focus to the panel,
  as in Total Commander (owner ruling, 2026-11-01).
- Insert the focused name or full path at the caret. Shell quoting must cover
  metacharacters as well as spaces; insertion must not accidentally execute text.
- Complete paths asynchronously. A changed draft, folder or tab invalidates old
  completion results. Typing in a panel retains quick search.
- Assign shortcuts after auditing focus and existing reservations. Text editing
  keeps its own Enter, Esc, Tab and clipboard semantics.

A launched terminal or user-selected editor is an explicit user action, not an
additional engine process or installed service.

## Integrity and product decisions

Delete is permanent and fast only (B13). Recycle Bin deletion is not
supported for now (owner ruling, 2026-11-01), so every delete question says
that the delete is permanent. Recovery is not Undo, and equal size/date is not
content verification.

One transfer and one Delete at a time hold a disk, because two on one disk
only share its speed. There is no setting for it: the owner removed Transfers
per device and Deletes per device on 2026-12-25, as gozler did. How many
files one operation copies at once is the engine's decision.

Preserve engine conflict and Mirror integrity guarantees. Product defaults for
delete, tray behavior, opening search results and column sizing are chosen for
pSyCo; source defaults are reference, not inherited owner rulings.
Record a changed behavior explicitly before implementing it.

A local folder remains browsable and file operations remain available when the
indexing service is absent. Search-dependent features explain their missing
prerequisite without disabling unrelated tasks.

## Evidence and parity tracking

Source review on 2026-12-04: [gozler](https://github.com/SynoSoftware/gozler),
`main` at `a19349b66dc138bec791483fda3b86e86b934c18`, tagged `v0.6.3`,
with a clean working tree. The original 43-command inventory was reviewed on
2026-10-30 at `451fccf` with local changes. This review used source and
documentation. Runtime and accessibility checks belong to their delivery stages.

Key source anchors:

- `docs/DESIGN.md`: The window, Commander mode, File operations, and The copy,
  move and delete engine.
- `crates/gozler-ui/src/core/commands.rs`: command identifiers and availability.
- `crates/gozler-ui/resources/en.json`: dialogs and settings beyond menus.
- `crates/gozler-fileops/src/lib.rs` and `queue.rs`: actual engine ownership.
- `docs/WHATS-NEW.md` for 0.6.1–0.6.3 and `docs/DESIGN.md` sections on wire
  compatibility, result snapshots, disk health, selection, Viewer, Compare by
  content and Multi-Rename for the updated coverage.
- Existing `docs/plans/commander-features.md` in that checkout: earlier task
  research transferred to goz.

SHA-256 at review: commands.rs
`3D7F467300F976931F5AD4F6C38761F5E3C2F0699C8631CB13EECDB906898B85`;
DESIGN.md
`EF537131FB277B9FC523BED6A05A85821FD344FEA82FE6B34B0578FA841393D2`.

Before each baseline stage, check the corresponding current source surfaces.
Record any source changes separately from this baseline; do not silently expand
a moving target. Track implemented IDs and evidence in the implementation plan.
An ID is complete only when its full behavior works, not when its button exists.

The [Total Commander command reference](https://www.ghisler.ch/wiki/index.php?title=List_of_internal_commands)
informed additions such as history, filtering, tabs, batch rename and checksums.
It is an idea source, not a requirement for identical command IDs or behavior.
