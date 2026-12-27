# Architecture: C# engine, WinUI presentation

Status: agreed direction, 2026-10-30; changed to an all-C# product on
2026-11-01. The engine libraries and the application are in development.
[Product scope](../PRODUCT.md) and the implementation plan are separate
authorities.

## Process and source ownership

pSyCo is one C#/WinUI 3 application process. Its file engine, folder listings,
viewer reads, archives and search client are C# libraries in this repository
([ADR 0001](adr/0001-no-rust.md)). This repository has no Rust.
C or C++ is used only where C# cannot do a job, such as an existing native
library. There is no additional engine executable, background host, Windows
service or new file-operation pipe.

gozler-ui keeps its own Rust engine in the goz repository. The two products
share no engine code, so a fix in one is not a fix in the other. Both run
operations with their own user token, have separate queues and do not
coordinate disk scheduling.

The existing indexing service, gozlerd, keeps indexing, search and its trust
contract. It gains no copy, move or delete commands. pSyCo talks to
it through its existing pipe protocol, with a C# client.

```text
pSyCo process, all C#
    WinUI application --> Presentation --> Syno.Files: operations, queue, recovery,
                                           listings, watching, viewers, comparison, archives
                                       --> Syno.Index: query parsing, pipe protocol
Syno.Files --> filesystem, with the person's token
Syno.Files --> Syno.Index for supported indexed reads
Syno.Index --> the installed gozlerd service, unchanged
```

**The [goz repository](https://github.com/SynoSoftware/gozler) is the
specification, not a dependency.** goz
`docs/DESIGN.md` ("The copy, move and delete engine", "File operations",
"Device admission", "Synchronize folders"), its research
(`docs/research/fast-copy-delete.md`, `ssd-copy-scheduling.md`) and its
measurements (`docs/BENCHMARKS.md`) give the behavior, the integrity rules and
the methods. The Rust code is a reference for edge cases.
pSyCo does not translate it line by line, copy its tests or import
its history. It writes its own tests from the specification. Where this
product's rules differ, such as the Delete lane or the Mirror question, this
document wins.

## Responsibility map

| Owner | Responsibilities |
| --- | --- |
| `Syno.Files`: file operations | Preparation, validation, conflicts, destination rules, copy/move/delete/rename/new folder, Sync and Mirror, scheduling in two lanes, progress, reports, recovery and speed values |
| `Syno.Files`: listings and document reads | Folder listing, selection of the read source, watching, file identity and folder sizes; archive enumeration, bounded viewer and compare reads, decoding, text/hex comparison and explicit compare saves |
| `Syno.Files`: archives | The archive interface and its format modules |
| `Syno.Index` | gozler's query syntax, request construction, the pipe protocol and its trust checks, result snapshots, matching metadata, export semantics and service diagnostics |
| C# presentation | Windows, panels/tabs, navigation history, focus/selection, command routing, dialogs, localized text, view state and accessibility |
| C# Windows integration | Clipboard and drag/drop, shell launch, app activation, notification area and global shortcuts |
| C# persistence | pSyCo settings and window/tab state; recovery records belong to `Syno.Files` |

The engine libraries have no WinUI and no presentation code. All P/Invoke and
`unsafe` code is inside them, each declaration beside the owner that uses it.
The one other place is `Services.Desktop`, for the shell and OLE calls that
WinUI does not wrap, such as the shell's drag and the OLE clipboard (lead
decision, 2026-11-01).
Batch-rename masks and checksum algorithms also belong to `Syno.Files` as their
features land; a preview and its rename call the same function. External
tools retain their own implementation. The UI gathers intent and presents
outcomes.

**The query parser is a port with checks.** gozlerd's pipe carries a parsed
query (goz `crates/gozler-core/src/proto/types.rs`), so the client parses.
`Syno.Index` ports the parser and the binary protocol to C#. Its checks are
built from goz's query tests and the query help's examples. Changing gozlerd
to parse query text would keep one parser, but it needs Rust work, which the
owner ruled out (lead decision, 2026-11-01).

The daemon accepts its own wire version at `Hello`. In that version, optional
reply fields can be absent, and the daemon can report skipped query terms or
requested values or refuse a request it cannot interpret. `Syno.Index` exposes
those outcomes with the affected result or request. Missing optional data is
unknown, and skipped terms stay visible in search and in the export outcome.
Destructive commands keep the exact captured scope and never retry with a
wider query. On a version refusal B20 shows the client version and the
daemon's diagnostic. Folder browsing and local operations remain available.

`Syno.Index` targets the released gozler line for the installed service. Use
the latest release on that line when reviewing compatibility and name its tag
and commit explicitly. A repository-wide tag sort can select another line.
`IndexChecks` records the targeted release's `PROTO_VERSION` and hashes for
the parser/query examples it uses. Keep fake-pipe fixtures in this repository
for ordinary builds and use the explicitly selected release for the source
drift check. Review query and optional-field changes even when the protocol
number is unchanged.

**Archives are format modules behind one archive interface** (owner ruling,
2026-11-01; [ADR 0004](adr/0004-archive-format-modules.md)). The interface is
a C# interface in `Syno.Files`. A module lists, reads and, where its format
allows, creates archives:

- ZIP, TAR and TGZ use .NET's `ZipArchive`, `TarReader`, `TarWriter` and
  `GZipStream`.
- 7z and RAR reading uses SharpCompress (MIT license). RAR is read only in
  every library.
- 7z creation uses SharpCompress. Its current release writes non-solid 7z
  with LZMA or LZMA2; stage 6 recorded the check, so no `7z.dll` is needed.

The engine lists an archive the same way it lists a folder, so a panel shows
an archive folder with the same kind of result set. An encrypted archive's
password is asked for when it opens, is held in memory only while it is open
and is never saved. Design the interface with the `codebase-design` skill
before the first module.

## Engine libraries

`Syno.Files` and `Syno.Index` are in-process libraries with ordinary C# APIs.
Their API follows these rules:

- **Delivery.** The engine runs its own threads and publishes snapshots of its
  state. It never calls into WinUI or into a presentation lock. After each
  change it signals once; `Services.Engine` takes the latest snapshot and the
  replies off the UI thread and posts one apply. Terminal states and failures
  stay observable even when intermediate progress is coalesced.
- **The index is a dependency of the engine.** `Syno.Files` receives the gozlerd
  reader or runs with its filesystem reader alone. The
  [read source rules](#index-first-reads) own when each source is usable.
  Engine checks use a fake pipe or the filesystem with a temporary folder.
- **Requests have identities and can be cancelled.** A result has an explicit
  release. A cancelled observation does not imply that an accepted filesystem
  change was rolled back.
- **One failed step never drops other work.** A worker completion, a
  delivery or one operation's step that throws is logged and ends only that
  step; its owner records a failed outcome for it, so none of its state stays
  in progress, and the rest of its batch runs. Without this rule, one throw can
  end the engine without its Exit save and leave probes and queries stuck.
- **Close is ordered and bounded.** The engine saves each running operation's
  recovery record before the operation changes a file (goz DESIGN
  "Interrupted operations"), so close never waits to write one. Engine close
  refuses new work, requests every stop and returns a task that ends when its
  threads end; the caller waits for it off the UI thread. Exit ends within 10
  seconds of the person's choice: at 10 seconds the process ends, whatever
  still runs. Engine threads are background threads, so a thread stuck in a
  call to a share that does not answer never keeps the process alive.
- **Native calls** follow .NET's
  [native interop guidance](https://learn.microsoft.com/en-us/dotnet/standard/native-interop/best-practices):
  `LibraryImport` where suitable, `SafeHandle` for every native handle, and
  checked lengths. A Windows path stays a .NET string, which can hold the
  unpaired surrogates that NTFS allows; path, display text and shell command
  text stay distinct types.

gozler-ui restructured its engine boundary several times.
These rules keep what those changes established:

- **A range-read list reads an engine-held result set.** The engine keeps a
  result generation for each search or listing, and the UI reads pages from
  that generation through a handle with a defined release. A row whose file
  is gone keeps its place and reads as gone. A refresh publishes a new
  generation, and the consumer rejects pages from the previous generation.
  A result the engine dropped makes the UI ask again.
  Without a held result, rows of different pages came from different moments
  and the list stopped at 100,000 rows (goz `result-snapshot.md`, `b2bca38`,
  `4f670e2`).
- **gozlerd keeps at most 2 search result snapshots per user** and drops the
  one read least recently (goz DESIGN "Result snapshots"). gozler-ui under
  the same user counts too. So, as in gozler-ui, a search list makes a
  snapshot only when it reads past its first page, and a new snapshot
  replaces the list's earlier one. gozlerd has no request that releases a
  snapshot, so a panel that leaves its search only forgets the snapshot's
  identity. A list whose snapshot was dropped runs its query again. It keeps the
  focused entry and the marks by path where they are still in the new result,
  and it says how many marks it could not keep (lead decision, 2026-11-01).
  For live search, `Syno.Index` follows the released snapshot change and
  update contract. The Search owner accepts a replacement generation only
  for its current query and restores focus, marks and scroll by identity
  where possible. It preserves the last usable rows while the refresh runs.
- **A location that does not answer stops only its own work** (goz
  `docs/plans/locations-that-do-not-answer.md`, which is not yet in goz
  DESIGN.md, so these rules are written out here). A location is the drive
  or server a path really reaches, through links, `subst` and mapped letters;
  the engine finds it without opening through a link.
  - Only an operation that moves holds a disk. One whose byte and item
    counts have not changed for 3 seconds holds none, so the next operation
    on that disk starts. When it moves again, it finishes its current file
    and asks for admission before the next one.
  - When an operation goes still, the engine opens the roots of its source
    and its destination, each on a thread of its own. A location does not
    answer while that open has not returned. An error that says the location
    went away, such as a network name that no longer exists, marks it at
    once. A location answers only when the open of its root returns
    success, access denied or a sharing violation, because a person may
    have rights only in a folder below the root (lead decision, 2026-11-01). The root is opened
    through the path as written: through its letter, including a `subst` or
    mapped letter, and through its links. An open that returns any other
    error means the location went away, and the location
    is looked up again after a failure, so a removed `subst` or mapped
    letter is found gone, not answering through the folder it named. A
    location whose open has not returned gets no second open, and it
    stays watched while none of its operations runs. The open of a link that
    exists but cannot be followed, such as a junction to a removed drive,
    means that the link's target does not answer; the engine never walks past
    the link to its parent, which answers.
  - **A missing entry is missing only while its location answers.** Windows reports a drive or share that does not answer, and a
    link whose target is gone, with the same codes as a missing file, and
    with many other codes:
    2, 3, 15, 21, 53, 55, 64, 67, 121, 240, 1006, 1167, 1231, 1232, 1235 and
    2250. So no code alone decides. A failed call asks its location again,
    after the failure: only when the location answers is the error the
    entry's own, such as "not found". Otherwise the entry waits for its
    location. This covers every place where "not found" changes what the
    engine does: a Delete or Move that counts an entry as already gone, a
    copy that lists a source as not found, and a Sync or Mirror comparison
    that reads a side as missing, which would otherwise copy everything or
    delete what the source still holds.
  - **The rest of the work goes on, as a compiler goes on after an error**
    (owner ruling, 2026-11-01). The entries that need a location that does
    not answer or went away are set aside, and the operation goes on with
    its other entries; a Delete whose entries lie on several locations, such
    as one from a search list, does each location's part on its own thread. Only when no remaining entry can run does the
    operation become SetAside, as the operation state type says.
    Every other operation, in both lanes, runs as usual. The status item
    names the location, such as "Waiting for \\\\nas\\media", and the report
    lists what is not done. A hung call keeps its thread, and the
    operation's other entries go on, on another thread. The hung call's
    result still decides its own file when Windows returns it.
  - A file that cannot be read, such as one on a bad sector, fails once and
    is listed, not tried again.
  - When the root open returns, or a location that went away answers one of
    its tries (after 1 second, then twice as long each time, up to 30
    seconds), its entries resume as Continue does. An
    entry whose hung call has not returned waits for that call alone,
    because both would write the same file. One the person paused stays
    paused.
  - **A resume happens once by itself; it never loops.** Progress is counted per location's part of the
    operation, because the operation's entries elsewhere keep adding bytes.
    When that part fails again after its location's root open succeeded,
    and before the part got further (more bytes or items done), the engine
    does not resume it again, whatever error the files report: its entries
    go to the question list with Retry, and the operation goes on with its
    other entries. So a share whose root opens but whose files keep failing
    with "network name deleted" is not retried every 30 seconds without
    end. Time does not decide, because Windows can take minutes to report
    an error from a share that hangs.
  - **A recovery record names each end's volume, not only its letter.**
    Continue checks that each path still reaches the volume, by its GUID, or
    the server it reached when saved. When another volume now holds the
    letter, such as another USB drive, the operation waits for its own
    volume as for a location that does not answer, and never writes to the
    other one.
  - Exit never waits for a location. An operation that waits for its
    location after it started is saved at Exit and offered as Interrupted;
    one that never started changed no file and is not saved.
- **Paths keep the engine's meaning.** The presentation does not normalize,
  resolve, or rewrite paths, and it does not touch the disk to make a search
  work. Where
  the UI needs a derived value, such as match highlights, it calls the same
  engine function. A client-side path rewrite was deleted for that reason
  (goz `paths-through-links.md`, `9c1d086`).
- **The engine returns whole answers and exposes its limits as data.** A page
  carries its rows, the total and its completeness. Limits such as counts and
  ranges come from the engine, not from constants in the presentation (goz
  `d52b4ff`).
  Sequences that take locks stay inside one engine call (`4f670e2`).
- **Last-known state is shown at once and marked as not yet confirmed.** An
  unavailable location is "unavailable", not an empty listing. Work that
  changes files waits for confirmed state.
- **Operations report bytes and per-item completion,** so progress never shows
  a dash while work runs.
- **Requests have identities and can be cancelled from the first version.** A
  streaming result keeps only its latest value for each key. A request
  never waits for the reply to an earlier one.

Stage 1 settles the concrete engine API with the first operation slice.

### Index-first reads

For a folder listing, use an indexed reader over `Syno.Index` and a
filesystem reader under one `Syno.Files` listing owner. Both answer the
same direct-child request and publish the same held result, including its
source and completeness. The owner chooses the reader, sets its deadline and
rejects late replies. Local browse results use a single streamed index reply
or the filesystem, leaving gozlerd's shared result-snapshot slots to Search.

- Ask gozlerd first for supported listings and indexed metadata. A listing
  must use the caller's own listing permissions and an exact direct-child
  scope. Verify that the requested folder was covered and the reply was
  complete before accepting the listing, including an empty result. Gozlerd's
  Include rules can omit names from a ready volume. A ready status alone
  therefore cannot establish folder coverage. The live index can lag disk
  changes. Use local change notification where available and confirmed
  operation results to invalidate the affected listing.
- When the watch reports a disk change, refresh the affected panel directly
  from the filesystem so it reflects the change even if the index is catching
  up. Keep the last usable rows during the refresh and reopen the watch with
  the new listing. A busy folder's events coalesce into one refresh at a time.
- Fall back to the filesystem for the same request when the service is
  unavailable, too slow, incompatible, or cannot prove coverage or listing
  permissions. Keep the last usable rows while it reads. If the filesystem is
  also unavailable, present that state and preserve the last known rows.
  Confirm empty results on disk while gozlerd's protocol can return zero
  rows for both an empty folder and a folder its access check hid.
  Indexed facts with no equivalent on disk, such as indexed write history,
  stay unknown. Avoid enumerating the same folder through both sources when
  the preferred reply is usable.
- Folder sizes follow gozler-ui's fast path. Ask gozlerd in one direct-child
  batch for the recursive sizes and counts it already holds in memory.
  Publish the panel rows as soon as the listing is usable. A disk refresh of
  the same visit keeps pending size reads and applies their replies only to
  rows that survive the refresh. Navigation ends the visit and cancels its
  reads. Match exact names first and fall back to a case-insensitive match
  only when it is unambiguous.
  A slow or failed reply leaves matching values from the last accepted batch
  visible and missing sizes unknown. When size is the active sort, reorder
  off the UI thread and keep marks, focus and the focused row's screen
  position. Request sizes for new and changed folders seen in a refreshed
  listing, and refresh visible rows in bounded batches while the panel is
  open. Refresh after operations that affect them. A20's cancellable on-demand
  size command owns recursive disk reads for unindexed folders.
- Global and scoped Search prefer gozlerd. A filesystem walk can continue
  the same query for an explicit scope where it supports every predicate,
  with cancellation and visible coverage. If the query needs index-only
  predicates or an unscoped walk, explain what cannot be answered and offer
  a scoped search. Never broaden the query or substitute a narrower scope
  without a choice from the person.
- Filesystem reads confirm state needed by commands before they open, write,
  move or remove entries. Operations, Mirror comparison and deletion checks,
  archive contents, and viewer or Compare file contents use the real files.
  The same operation engine runs when gozlerd is unavailable.

## WinUI application structure

[Product scope](../PRODUCT.md) owns what each region must do.

Use a single WinUI project in `src/` and app checks in `tests/`.
The [application folders](#application-folders) define the placement of
pSyCo code.
The structure of gozler-ui's window comes from goz `docs/DESIGN.md`: Main
window, Commander mode's window, The key bar and File transfers. The checked
revision is goz `e1b5b8b`; the queue, result
snapshot, taken-entry and running-window rules were read at goz `dfd65c0`.

### Projects

| Project | Location | Role | Depends on |
| --- | --- | --- | --- |
| pSyCo | `src/pSyCo.csproj` | The WinUI app with feature views, presentation owners and Windows integration (`Services.Desktop`) | Files, Index, Settings, TableView, Glyphs, WinUI, .NET |
| PresentationChecks | `tests/PresentationChecks.csproj` | Console checks of the app's presentation owners, without a window | pSyCo |
| Settings | `lib/Settings/src` | `Syno.Settings`, the settings presentation library | WinUI, Glyphs |
| SettingsSample, SettingsChecks | `lib/Settings/sample`, `lib/Settings/tests` | Settings development host and model checks | Settings |
| TableView | `lib/TableView/src`, a submodule of the TableView repository | The only table control | WinUI |
| Glyphs | `lib/Glyphs/src` | Names for the glyphs of Windows' icon font | WinUI |
| Files | `lib/Files/src` | `Syno.Files`: file operations, the queue, recovery, listings, watching, viewer reads, content comparison and archives ([engine libraries](#engine-libraries)) | Index, .NET, SharpCompress; Windows through P/Invoke |
| FilesChecks | `lib/Files/tests` | Checks of `Syno.Files` on real temporary folders, written from goz `docs/DESIGN.md`, and the speed measurements against goz `docs/BENCHMARKS.md` | Files |
| Index | `lib/Index/src` | `Syno.Index`: the gozlerd client, its query parser and pipe protocol | .NET |
| IndexChecks | `lib/Index/tests` | Parser and protocol checks with a fake pipe server, verification of filesystem fallback, and source drift checks against the selected gozler release ([query parser](#responsibility-map)) | Index, Files |

Settings presentation belongs to `Syno.Settings`, whose
[contract](../lib/Settings/docs/contract.md) owns declarations, layout and commit
mechanics. Hosts supply content, typed bindings and persistence. Ordinary
preferences apply individually; coherent values use transaction forms; complex
work such as speed testing uses a registered workflow in the shared shell. Its
development plan precedes main application
integration.

TableView is a Git submodule at `lib/TableView`, pinned to one commit of the
TableView repository, so a library change reaches this product only when a
commit here moves the pin. In a new clone or worktree, `Build.ps1` fetches the
copy; Visual Studio needs `git submodule update --init` first. Each checkout sets
`git config submodule.recurse true`, because without it `pull` and `switch`
leave the copy on the old commit, and `git config push.recurseSubmodules check`,
so Git refuses to push a pin to a commit that GitHub does not hold.

To take a TableView change:

1. Commit it in the TableView repository and push it.
2. In `lib/TableView`, run `git fetch` and `git checkout <commit>`.
3. Commit the moved pin here with the changes that need it.

Glyphs owns the Segoe icon vocabulary and its platform fallback. It holds only
the icons that this repository uses.

**pSyCo does not depend on TinyTorrent2** (owner ruling, 2026-12-26). The only
source that the two products share is TableView, which has its own repository.

`pSyCo.sln` gains the product project. `Build.ps1` stays the one
build entry point and gains the product build and launch.

The application and its libraries use the latest released Windows App SDK
installed on the development machine (owner ruling, 2026-11-01). The
project files hold the version number, and no document repeats it, so an
upgrade on the machine changes only the project files. One release serves
the application and its installer. A WinUI source checkout, where one
exists, is for reading: to trace a WinUI bug or to learn how a control is
meant to be used. It is checked out at the tag of the release the build
uses (`winui3/release/<version>`), and the build never uses it.

### Application folders

Group the app by role in `src/`. The project file, `App`, manifest,
`Enums.cs`, `Strings.cs` and `Catalogue.cs` live at the source root. Put all app enums in `Enums.cs` in the
app's root namespace. Start folders flat and group related files when the
folder grows. When a type needs several files, keep its parts under a folder
named for the type and retain its namespace, as in `Views/MainWindow/Chrome.cs`.

Presentation owners use .NET types. Windows, views, reusable `Controls`
and `Services.Desktop` hold WinUI and Windows integration. `Services.Engine` and
`Services.Work` are the only owners that move work to the UI thread. They do it
through one small interface that the WinUI application implements with the
window's `DispatcherQueue`, because the UI thread is a real external
dependency. Owners therefore receive deliveries already on the UI thread.
`PresentationChecks` drives the owners with a synchronous implementation of
that interface and asserts what a person would see: rows, focus, marks,
availability and the order of effects. This follows `SettingsChecks`, which
already checks Settings' model without WinUI, and gozler-ui's window rule 21:
pure rules need no window. A check that needs real WinUI behavior gets one
bounded check in the running application, not a permanent suite.

| Folder | Owns |
| --- | --- |
| `Views/` | Windows, pages, panels and dialog content with their XAML and code-behind. The main window composes the app and coordinates window lifetime. |
| `ViewModels/` | Window and feature state, including navigation, panels, search results, the inspector, operations and Settings. |
| `Commands/` | The shared command table and its keyboard shortcuts. Menus, keys and buttons call the same command. |
| `Models/` | App data contracts such as saved view state. |
| `Services/` | Background work, engine delivery, persistence and Windows integration. `Engine/` holds the engine instance and its delivery. `Storage/` holds settings and view-state files. `Desktop/` owns clipboard, drag/drop, shell launch, notification area, activation, global shortcuts and taskbar progress. It retains a single-threaded OLE apartment because the clipboard refuses multithreaded pool threads. It reads drop data through an agile reference. `Work` tracks those calls as tasks. |
| `Controls/` | Reusable app controls and their interaction state. Shared TableView remains a referenced library. |
| `Assets/`, `Resources/`, `Properties/` | App assets, language catalogues starting with `en.json`, and platform configuration. |

The role folders set file placement. Each feature still owns its behavior.
A panel tab showing search results uses the same results owner as the
Search page, including paging, highlights and the selection snapshot.
Implementation may refine planned type names under the
[naming rules](../AGENTS.md#naming-and-structure).

### Main window

**Owner rulings, 2026-11-01:** one main window shows one page at a time
([ADR 0002](adr/0002-one-window-of-pages.md)). The Commander page is home.
The Search page (`Alt+F7`), the Multi-Rename page (`Ctrl+M`), the File
operations page and Settings are secondary pages. Viewer and Compare by
content windows have their own document lifetime. F4 starts the external
editor. The window always opens on the Commander page.

```text
+----------------------------------------------------------------------+
| Caption: [Back] menus (File ... Help)  [search]  [EN] [theme] [_][#][X] |
+----------------------------------+-----------------------------------+
| Left panel                       | Right panel, or Quick View        |
|  [tabs, stage 6]                 |                                   |
|  drive button | path box         |                                   |
|  TableView: Name Ext Size Date   |          (splitter, A16)          |
|  summary: marks, sizes, free     |                                   |
+----------------------------------+-----------------------------------+
| Command line: C:\Work>  [                                          ] |
| Key bar: F2 F3 F5 F6 F7 F8 | Status bar: Copying 42 % [x] [Operations]|
+----------------------------------------------------------------------+
```

The Search page replaces the panels with the search strip, the filter pane,
the results table and the inspector below the results. It has the key bar
and no command line. The caption and operation status are shared across pages.

**Owner direction, 2026-12-04.** Everyday chrome is for navigation, commands,
and useful state. Start the caption with Back when available and the menus.
Keep the application name in the window title used by Windows and assistive
technology. Leave the visible drag area free of the product name and branding.
Let focus and the active panel show where commands act, and keep the status
bar for actual work and actionable messages. Give each control one useful
label and preserve its accessible name.

| Region | WinUI composition |
| --- | --- |
| Title bar | Its own caption, not WinUI's `TitleBar` control (owner ruling, 2026-11-01). The window extends its content into the title bar with the tall height, and a `Grid` in the window's first row is the caption, with inset columns from `AppWindow.TitleBar` and drag rectangles around its controls. It holds the Back button, the menus, the title bar search (`Views.TitleSearchBox`) centred in the window, and at the right the language button and then the theme button that switches between Light and Dark, and the Administrator button while elevated. The language button shows the tag of the language the text is in, such as EN or NL, in caption text, and its menu, filled as it opens, lists the language choices with the person's choice checked ([Language](#language)). The caption buttons use pSyCo's caption button style, and the drag region leaves out the Back button, the menus, the search and both buttons. Windows draws the minimize, maximize and close buttons, with transparent backgrounds and the preferred theme set from the window's actual theme. The search finds commands and folders, and hands a text to the Search page; in a window too narrow for it, a button shows it in place of the menus. |
| Pages | One `Grid` row. Each page is one `UserControl`, created when it first shows and then kept loaded, so returning keeps focus, scroll and selection. A hidden page's owners are inactive ([publication and activity](#publication-and-activity)). |
| Panel path row | A `DropDownButton` with a `MenuFlyout` for drives and recent folders, and an `AutoSuggestBox` for the editable path and its completion. |
| Panel listing | `Syno.TableView` `Table`, bound to the active tab's rows. An archive folder uses the same table. |
| Panel summary | Text: marked count and size, totals, free space. |
| Between panels | A vertical splitter. Its position is saved. |
| Quick View | `Ctrl+Q` replaces the other panel's listing with the inspector and the A18 preview. Closing it shows the other panel again. |
| Folder tabs | Each Commander panel owns its own tab strip above its path row (A07). The other pages have no tabs. |
| Left pane | A `controls:Pane` docked left, 196 px, with a header, a full-width first action and a close button. A page puts its own controls in it, so the left side looks and behaves the same on every page (owner direction, 2026-12-05). Search shows its filters there: Clear filters, then one row per filter with its count. Multi-Rename shows its rename rules there, with Reset as the first action, in a 320 px pane, because a mask field and its Insert button do not fit in 196 px. The Commander page has no left pane: its two panels use the width. |
| Inspector | A pane below a page's table behind a horizontal splitter, with remembered visibility and height. Search shows it below the results; on the Commander page, Quick View shows it in place of the other panel. |
| Command line | An editor with the working folder as its visible label (PRODUCT.md, Command line behavior). |
| Key bar | Buttons that invoke the command table's commands. They show its icon, key and availability. A22 shows it on the Commander page and the Search page. |
| Multi-Rename page | The left pane holds the rename rules: name and extension masks, search and replace, case and counter. The table of old and new names fills the rest of the page, and its command row is below it. |
| Status bar | One item for the transfer that works and one for the delete that works, each with its name, a stock `ProgressBar`, its percent and its own Stop button; a press on an item opens its tab of File operations. After them stand the buttons for the files that were not done, the questions and the unfinished operations, such as "3 operations", which open File operations. On the File operations page the bar shows none of this. |
| Dialogs | `ContentDialog`, one at a time, through one `MainWindow` entry point. |
| Viewer and comparison windows | One `Window` per viewer or comparison, with its own state, commands and placement (B17, B23). |

Page navigation follows these rules:

- Opening a page that is already in the history returns to that entry and
  drops the entries after it, so no page appears twice. Opening the Commander
  page clears the history. Commander, then Search, then Settings goes back to
  Search, then to Commander.
- Back is the title bar's Back button, `Alt+Left` on a secondary page and the
  mouse back button. The Back button shows only while the
  history has an entry to return to, so it is hidden on the Commander page. On the
  Commander page `Alt+Left` is folder history (A04).
- Every secondary page has a menu item that shows its key, because the menu
  is the one visible list of pages.
- Esc never navigates ([keyboard input](#keyboard-input)).

Regions use native WinUI controls and theme resources. A custom control needs
a demonstrated gap; gozler-ui's Win32 painting approvals do not carry over.
Light, Dark and High Contrast each have explicit resources. WinUI does not size a window to
its content, so the first window gets an explicit size of at least the
measured minimum. gozler-ui calculates its Commander minimum at about 833 DIP
wide in English; that figure is not measured. After the first start, the
window uses its saved placement.

Start the prototype with stock WinUI controls and the existing
shared components. Keep each pane's state with its presentation owner and build
menus from `CommandTable`.

### Tables

Every list uses `Syno.TableView.Table`. At the checked revision it gives this
product:

- Columns declared in XAML, with typed row keys and sort keys through
  `Schema<TRow>`. A folder row's key is its folder and name, so marks and focus
  survive a re-read, and another folder is a different list that starts at the
  top even where both folders hold an entry of the same name.
- `Selection(items, current)`, in which `Current` is separate from the
  selected items. The table owns interactive selection; the tab accepts or
  refuses it.
- `ItemInvoked` for Enter and double-click, and `ItemContextRequested` for the
  host's context menu.
- `Layout` for column order, visibility and sort, and `Placeholder` for the
  Empty, Loading and NoResults states.
- No handling of typed characters. Quick search therefore belongs to the panel,
  which moves `Current`.

A host updates a table by its changes. It does not publish a whole new list
or call `RefreshView` for each engine update, because each publish reads every
row. A row raises `PropertyChanged` for the property that changed, never
`PropertyChanged("")`, which makes every realized row evaluate every binding
again (performance plan L7).

Column widths follow TableView's owner ruling (contract §10): each table fits
and fills its width, a manual resize lasts for that table's lifetime, and
widths are never saved. gozler-ui behaves the same way.

The [TableView contract](../lib/TableView/docs/tableview-contract.md) owns table
performance and source behavior. Its current `ItemsSource` contract enumerates the source,
even though the control virtualizes visuals. Stage 2 measures a large folder
against that contract. Stage 4 needs range reads with bounded materialization
and selection, including selecting every match.

The product needs three things that `Table` does not have and that the
performance plan does not cover. Each is changed in TableView's own
repository, so there is still one table implementation.

| Gap | Product requirement | Needed by | Recommended change |
| --- | --- | --- | --- |
| `ItemsSource` enumerates the source. | B08: every row in a large result with bounded memory, including selection and external sorting. | Stage 4 | Agree a range-read source and a compact selection with the TableView owner. Reuse its existing `SortMode.External`. Prove an earlier stage's local-table callers still behave as before. |
| `Extended` mode uses Windows selection keys. | B04: cursor keys move focus, and Insert, Space and selection keys change the marks. | Stage 2 | Extend TableView's input owner. Cover a click on an unmarked row, a click on a marked row, a drag of the marked set and distinct Search mouse behavior. Reuse the table's focus, range and accessibility behavior. |
| Reordering is local to a table. | B11 drag-out and A06 drops onto a folder or a panel. | Stage 2 | Row drag-out and target hit testing belong to TableView. The host owns the data package and the copy or move intent. Preserve the marked set until a pointer gesture resolves to a click or a drag. |

### Delivery to the window

`Services.Engine` keeps the latest
delivery of each kind, queues at most one apply on the `DispatcherQueue`, and
discards a delivery whose sequence is not newer than the last one applied.
Terminal operation states are never coalesced away, as the
[engine libraries](#engine-libraries) require.

### Presentation owners

WinUI uses MVVM with `INotifyPropertyChanged` and `ICommand` directly, without
an MVVM framework. View models own presentation state and
requests. Views keep native controls, focus, scrolling and window lifetime.

| Owner | Owns |
| --- | --- |
| `App` | Startup, single-instance handoff, creation and closing of the engine session, and the main window. |
| `Shell.MainWindow` | Chrome, the page views, dialogs, focus movement between regions, splitter mechanics and the order of the Close and Exit steps. |
| `ViewModels.MainViewModel` | The shown page, its navigation history and the active list: the active panel's tab on the Commander page, or the results on the Search page. Also the context for command availability, the message bar and the model steps of Close and Exit. |
| `ViewModels.StatusBar`, `Views.WorkStatus` | The status bar. The model reads the ordered operations and the problems, and chooses the one thing the bar says: a refusal, the transfer and the delete that work, the interrupted operations, or the latest result. On the File operations page it says only a refusal. The view owns only how they look, the widths and the focus. |
| `ViewModels.WriteWarnings`, `Views.WarningBar` | The warnings about writing. The index service watches the limits while the model waits for its answer. The model decides what warns, so that one thing warns once, and keeps that in the settings file. The view shows one warning over the end of the page. |
| `ViewModels.DriveHealth` | The health that the physical drives report, read from the index service while the Drives and service page shows. |
| `CommandTable` | The one command table: identity, which names the caption ([Language](#language)), the icon's identity (the view maps it to a Glyphs glyph, because Glyphs is a WinUI library), default keys, availability and the owner that runs each command. The menu bar, context menus, key bar and keyboard accelerators are built from it. Configured shortcuts replace the default keys. |
| `ViewModels.Inspector` | The inspector's activity, observation of the active list's accepted selection, subject, displayed content and the lifetime of its reads, under the rules of [publication and activity](#publication-and-activity). |
| `Panels.Commander` | Both `Panel`s, the active side and Swap (A10). The other panel's folder is the default destination for Copy and Move. It also owns what covers the side opposite the active panel, and the two covers as its parts: the Quick View inspector and the folder tree. One rule decides which tabs are active and which tab each cover follows; the Commander page only places the panes and moves focus. |
| `Panels.Panel` | One side: its ordered tabs and the active tab. |
| `ViewModels.Tab` | One retained view. Its location is a folder, with its accepted rows, or a scoped search, with its `Search.Results`. It also holds history, sort, quick filter, focus, marks, scroll place and a generation number that rejects late results. |
| `ViewModels.CommandLine` | The draft, history, completion requests, standalone `cd`, and launch through `Services.Desktop`. |
| `Operations.State` | The queue snapshot, reports and the entries that waiting and running operations have taken. It builds one status item per operation from the engine's snapshot and asks the Mirror question. |
| `Operations.Page` | The File operations page: the transfer and Delete lists and selection in them. Reorder, Pause, Stop, Cancel all copies and Cancel all deletes are requests to the engine. |
| `ViewModels.Problems` | The problems of the window's Copies, Moves and Unpacks, what became of each, and the one way to answer them. It follows the operations as long as the window lives, so the status bar and the Not done tabs show the same number. |
| `ViewModels.DriveCards`, `Views.DriveStrip` | A card for each drive and server that an operation works on or waits for: its speed and IOPS now, each against the most that the drive ever did. The model reads each disk once a second on a thread of its own, only while the page is open and an operation uses the disk, so a disk that hangs holds up only its own card. |
| `ViewModels.ProblemReview` | The Find, open reasons, selection and folder grid of the File operations page's Not done tabs. It builds the groups and folders on a worker, and only while a Not done tab shows. |
| `Operations` drafts | The unfinished choices of one Copy, Move, Delete, New folder, Sync, Mirror or Multi-Rename request, until the engine accepts or refuses it. |
| `Viewers.Viewer` | One viewer window's `Syno.Files` viewer reader, bounded reads and placement. |
| `Settings` | Catalogue declarations for `Syno.Settings` and the typed preferences they bind. |
| `Services.Engine` | The `Syno.Files` engine instance and delivery of its snapshots to the dispatcher. |
| `Services.Work` | The policy for UI background work: off-thread execution, replacement by purpose, separation by location, slowness, delivery only while the task's window is open, and exit without waiting ([window rules](#window-rules)). It also owns the status item type that it and `Operations.State` supply: identity, label, progress, whether it can stop, outcome, owning page and start order. |
| `Services.Storage` | Preferences and view state in pSyCo's data directory. It writes only the values that changed, so one save never undoes another owner's change (goz `0ed6c44`). `SavedFile` owns how a file is read and replaced: a file that could not be read is moved aside before the next save, never overwritten with defaults. The main window saves the whole view state every 10 seconds while it is active, when it stops being active and at Exit, so a crash or the end of the Windows session loses at most the last seconds; a state that did not change writes nothing. `ErrorLog` writes every warning and error given to `Trace`, and what ended a crashed process, to `errors.log` in the data directory; at 1 MB the file becomes `errors.previous.log`. It stays on the computer and can hold file paths. The engine's recovery records stay in `Syno.Files`' own store. |

The model holds facts and identities, not display strings. Views format sizes,
dates and captions from the current language and region.

### Language

The window's text lives in one catalogue, `src/Resources/en.json`, embedded in
the assembly. Another language is `<tag>.json` with the same keys. Keys are
grouped by surface in one level, in snake_case, such as `menu.file`. A message
is one whole key with numbered placeholders, `{0}`, so a translation can
reorder them. A counted message has `_one` and `_other` forms. An access key is
its own message, `menu.file_key`. A command's caption is `commands.<its
CommandId in snake_case>`.

- **One reader and one decision.** `Strings` (`src/Strings.cs`) reads the
  catalogues, looks a message up in the language and then its parent language,
  and shows the dotted key when both lack it. `Strings.Apply` decides the
  language from the `language` setting: the saved tag or its parent, else the
  first Windows display language that ships or its parent, else English. A saved
  tag that does not ship counts as Windows default. A catalogue that does not
  parse, or repeats a key, fails `LanguageChecks`, which also finds every key the
  C# calls and the XAML bindings ask for. It fails too when a shipped catalogue
  is missing, lacks an English key, holds a key English lacks, has other
  placeholders than English, or has an access key longer than one character.
- **Shipped languages:** English, Spanish, Dutch and Turkish, in that order
  (`Strings.Languages`). Each language list names a language in the current
  language with its own name in brackets when that differs, such as
  "Dutch (Nederlands)". The current language's catalogue holds the names
  (`languages.<tag>`), and the own name comes from Windows
  (`CultureInfo.NativeName`), so listing the languages reads no other
  catalogue. A new language needs its `<tag>.json`, its tag in
  `Strings.Languages` and its name in every catalogue.
- **Two places choose it:** the title bar's language button and the first row
  of Settings > General. Both list
  `Strings.LanguageChoices`, Windows default and then every shipped language,
  named by `Strings.LanguageName`, and both write the same setting.
- **Plural forms:** `_one` for a count of 1 and `_other` for every other count.
  That rule holds for every shipped language; Turkish holds the same text in
  both forms. A language with other plural forms needs its rule first.
- **Key names** in menus, tooltips and the shortcut editor come from one
  function, `Strings.ShortcutText`, with the names that Windows translates,
  such as Delete and Home, in the `keys` group. A key named inside a sentence
  stays part of that sentence's message.
- **The engine gives facts, the presentation words them.** The engine gives a
  fact, a code or a typed outcome, never a sentence for the person. A view model
  asks the catalogue for the text that follows from its state; a view asks for
  its captions, tooltips and accessible names.
- **A change of language changes every caption at once, and nothing else.** XAML
  keeps a fixed caption at its element as
  `{x:Bind Catalogue.Text.Get('menu', 'file'), Mode=OneWay}`, where `Catalogue`
  is the view's member that returns `Catalogue.Shared`. On `Strings.Changed`, `Catalogue` announces `Text`, so x:Bind
  reads again only the bindings whose path holds it. Text that code builds, such
  as menus made in code, text that depends on state and a tooltip with a
  shortcut, is set in the view's one `ApplyText` method, which also runs on
  `Strings.Changed`. No folder is read again and no search runs, and the
  selection, the scroll position and the focus stay. The Settings page takes
  the new language the next time it shows. A lookup is two dictionary reads, and
  no text is looked up per frame; rows look their text up again only when the
  language changes.
- **What stays English:** the search syntax, which means the same in every
  language; the index service report, because a bug report quotes it, which
  `Strings.InEnglish` words from the English catalogue that stays loaded while
  the service page follows the language; paths, names and other data; the
  messages Windows and libraries give; and Windows' own dialogs. Numbers and dates follow the Windows region,
  which the language does not change.
- **The pseudo-language** `qps-ploc` exists only in Debug builds: English with
  accented letters, made longer, with placeholders and access keys kept. Choose
  it with the title bar's language button to find clipped controls.

### One process, one main window

The main window and the viewer windows run on the one UI thread, so an owner
that a viewer also reads needs no lock and no thread hop. gozler-ui made the
same decision ("No thread per top-level window") in its window-architecture
plan.

There is one process per data folder and one main window in it, with one
engine session and one queue, so two sessions never resume one recovery
record.

- **A second launch hands its request to the running process,** such as
  `--search`, `--location`, `--reveal` or `--open`, and ends. The request
  goes through a per-user, per-data-folder named pipe whose access list
  admits the same user at medium integrity, so a normal start reaches an
  elevated process. Windows App SDK `AppInstance` redirection across
  integrity levels is not verified; use it only if a check proves it.
- **A process without a window still holds the data folder** while it starts
  or while Exit ends it. When the person has confirmed Exit, which also
  starts the 10-second bound, the process closes its request pipe first, so
  a second launch never hands its request to a process that is ending. A
  person who chooses to stay open keeps the pipe. A second launch waits up
  to 10 seconds for it, off any UI thread: it hands its request to the window that appears, or it
  becomes the first process when the data folder is free, so a start just
  after Exit still shows a window (goz DESIGN "Running windows"). After 10
  seconds it says that the earlier pSyCo has not ended yet.
- **An elevated start that finds a normal process** sends it the request and
  Exit. The running process runs its normal Exit, including the operations
  question. If the person keeps the operations, or a dialog is open, the
  running window comes forward and the elevated start ends. Otherwise the
  elevated start waits off the UI thread for the old process to end, then
  takes the data folder.
- **Elevation is for the whole window** (owner ruling, 2026-11-01; Total
  Commander elevates only the one operation). When Windows refuses a single
  action, such as a Rename or a New folder, with access denied, its reply
  asks at that point, as Total Commander does. A refused entry of an
  operation does not stop the operation: its question goes into the question
  list, the operation goes on with its other entries, and the refused
  entries stay in its recovery record (nothing waits for the person, owner
  ruling, 2026-11-01). The question offers "Restart as administrator" in place
  of Total Commander's "As Administrator", beside Total Commander's other
  answers. A standard account gets the offer too, as in Total Commander
  (owner ruling, 2026-11-01): Windows asks for an administrator's password,
  and the new process runs as that administrator, with that account's data
  folder. So the start request carries the refused operation's recovery
  record itself, not a reference to the first account's data folder, and the
  new process saves it in its own. The first account's other saved
  operations stay in its own data folder and are offered at its next start.
  The Administrator button starts the normal process with the signed-in
  person's token, so it returns to the first account.
- **The window stays elevated until the person returns it.** While elevated,
  the title bar shows an Administrator button, and the File menu has the
  same command. It restarts pSyCo as a normal process. An
  elevated process starts a normal one with the person's normal token, such
  as the shell's; stage 5 checks the method. While elevated, Windows blocks
  drops from programs that are not elevated, such as File Explorer.
- **A restart in either direction is one owner's sequence** (lead decision,
  2026-11-01):
  1. The running process asks the operations question of Exit; a person who
     stays open cancels the restart.
  2. With its pipe still open, it starts the new process, which shows the
     Windows elevation prompt. The start request says "take over", so the new
     process never hands its request back; it carries the panels' folders
     and tabs, the running process's id, and the refused action, with a
     refused operation's recovery record. If the person declines the prompt
     or the start fails, the restart is cancelled: the window stays as it
     was, its operations are untouched, and the refused entries' question
     stays in the question list.
  3. Only when the new process has started does the running process stop its
     operations, close its pipe, save its view state and end, within the
     10-second bound that starts then. The hand-over moves the refused
     operation's recovery record: the running process removes it from its
     own saved operations and does not save it at Exit, so only the new
     process can continue it.
  4. The new process waits for the running process, by its id, to end, with
     a bound longer than that process's 10 seconds, so it never gives up
     before a forced end. Then it takes the data folder and opens on those
     folders. As part of recovery, before any new
     request, it continues the refused operation from its recovery record,
     as Continue does, which reaches its refused entries, and opens a refused
     folder again.
     An action that had changed nothing runs again from its captured request
     as part of that recovery. Other saved operations are offered as
     Interrupted, as after any Exit.
- **A viewer window** holds only `Viewers.Viewer`. Closing it ends its
  deliveries and reads; it never keeps the process alive.
- **A comparison window** owns its own document session, including the active
  request and unsaved changes. The shell coordinates Exit through that owner
  before tearing down windows. Both command launch and `--compare` use the
  same comparison session and save rules. An external handoff uses the same
  captured targets and the existing shell launch owner.

### Keyboard input

A key goes to the first of these that owns it:

1. An open popup, flyout or menu, or a text composition in progress.
2. A focused text editor: the path box, the command line, the search box or a
   dialog field. It keeps characters, Enter, Esc, Tab, Backspace, Delete, the
   arrows, Home, End and Ctrl+A, C, V, X and Z.
3. The open dialog.
4. The focused table: the navigation and marks keys (contract §13 and the
   marks mode in [Tables](#tables)), Enter through `ItemInvoked`, and Menu or
   Shift+F10 for the context menu.
5. The focused panel: typed characters start quick search, Backspace opens
   the parent folder and Tab moves to the other panel.
6. The window's accelerators from `CommandTable`: function keys and Alt and
   Ctrl chords. F6 is Move, as in Total Commander, not Windows' move between
   regions.

`CommandTable` resolves keys. Each command declares its key and whether it
also runs while a text editor has focus. Function keys and the page keys (F3
to F8, Alt+F7, Ctrl+M) run there; keys that an editor uses never do. A key
has one owner at each level. Settings refuses a configured shortcut that a
lower level already owns, and says which owner has it (B19).

**Esc closes temporary UI only** (owner decision, 2026-11-01, from
Microsoft's [keyboard interactions](https://learn.microsoft.com/en-us/windows/apps/develop/input/keyboard-interactions)
guidance). It closes the open dialog, menu or popup, and a dialog waiting
behind it then shows. A text editor keeps its own Esc; on the Search page Esc
clears the search box, and in the command line Esc clears it and returns
focus to the panel, as in Total Commander. In the path box Esc puts back the
current folder's path and returns focus to the listing; a path that opens
returns focus there too. Esc never navigates back, never stops an operation and
never asks whether to stop one.

One key map serves every page (owner decision, 2026-11-01). Total Commander's
key is kept unless the table says otherwise.

| Key | Commander page | Search page | Other pages |
| --- | --- | --- | --- |
| F2 | Rename (A03); Total Commander uses it for refresh | Rename | — |
| F3 / F4 | View / Edit with the external editor | View / Edit | — |
| F5 / F6 | Copy / Move or rename, through the Copy dialog | Copy / Move | — |
| Shift+F6 | Rename in place | — | — |
| F7 | New folder | — | — |
| F8, Delete | Delete, permanently | Delete | — |
| Shift+F2 | Mark differences between the panels (A21) | — | — |
| Alt+F1 / Alt+F2 | Left / right drive menu | — | — |
| Alt+F7 | Search page | — | Search page |
| Alt+Shift+F7 | Search page scoped to the active panel's folder | — | — |
| Ctrl+M | Multi-Rename page with the captured marks | Same | — |
| Ctrl+F | Search in the active panel | Focus the search box | — |
| Ctrl+Q | Quick View | — | — |
| Ctrl+R | Refresh | Run the search again | Refresh where the page has one |
| Ctrl+S | Quick filter | — | — |
| Ctrl+L | Path box | Search box | — |
| Alt+Left / Alt+Right | Folder history back / forward (A04) | Back | Back |
| Alt+Down | Folder history list | — | — |
| Alt+Shift+Enter | Size all folders in the panel (A20) | — | — |
| Ctrl+D | Favorites | — | — |
| Ctrl+E | Title bar search | Same | Same |
| Ctrl+T / Ctrl+W / Ctrl+Tab | New / close / next tab (A07) | — | — |
| Ctrl+U | Swap panels (A10) | — | — |
| Ctrl+C / X / V | File clipboard (A02); text in a text editor | Same | — |
| Ctrl+Enter / Ctrl+Shift+Enter / Ctrl+P | Insert name / full path / current path into the command line (A01) | — | — |
| Insert, Space, Num+, Num−, Num* | Mark, mark, select mask, unselect mask, invert (A11) | Mark | — |
| Alt+Enter | Properties | Properties | — |
| Tab | Other panel | Next control | Next control |
| Esc | Closes quick search or the quick filter; in the command line, clears it and returns to the panel | Clears the search box | Closes temporary UI only |

The File operations page has no default key, as in Total Commander; the
status bar's operations button and the menu open it. Its Not done tabs have no
default key either: the page opens on them when only files that were not done
are left, and the status bar's problems button and the menu open them. FTP is
not planned, so
Total Commander's FTP keys, such as Ctrl+F, are free.

### Publication and activity

**Owner ruling, 2026-11-01:** an owner publishes its accepted state, and each
consumer decides its own work. In the opposite design, the selection calls the
inspector. Then each selection loads and resets the inspector, and a closed
inspector still does work.

- A publisher, such as a selection, listing or operation owner, commits its
  accepted state and raises its change notification. It names no consumer and
  starts no consumer's reads.
- Each consumer owns its activity. It derives activity from its own facts: the
  page shown, the pane open, its tab current, the window minimized. While
  active, it observes. When it becomes inactive, it detaches and cancels its
  work once. When it becomes active again, it reads the current state and does
  not replay the changes it missed.
- A notification handler cancels obsolete work and schedules the latest
  request after the publishing change has rendered. Loading, parsing and
  collection work stay out of the publisher's call.
- A consumer has one activity rule, whatever content it shows.

| Publisher and state | Consumers that observe it |
| --- | --- |
| `ViewModels.Tab` and Search results: accepted selection and focus | `ViewModels.Inspector`, `CommandTable` availability, the status bar |
| `Panels.Commander`: active side, cover and whether the Commander page shows | each tab's activity, and which tab Quick View and the folder tree follow |
| `ViewModels.MainViewModel`: shown page and active list | `ViewModels.Inspector`, `CommandTable`, `Panels.Commander`, which derives each tab's activity |
| `ViewModels.MainViewModel`: visible page, which is no page while the window is in the notification area | `Search`, `Operations.Page` and the Settings page's index viewer, which each work only while their page is visible |
| `Services.Engine`: accepted and finished operations with their affected folders | `Operations.State`, which publishes the queue, the status items and the taken entries |
| `Operations.State`: queue, status items, reports and taken entries | `Views.WorkStatus` on every page, `Operations.Page` while it shows, and each `ViewModels.Tab` for its rows and its own folder |

A tab is active while the Commander page shows and it is its panel's current
tab. An inactive tab stops watching its folder and starts no reads, as
gozler-ui's panels do while Search shows. A tab that becomes active shows its
last rows as not yet confirmed and reads its folder again. One read is not
bound to this rule: a Find in folder or Branch view that the person started
runs to its end while its tab is inactive, because stopping it would discard
a search the person is waiting for.

### Window rules

**Owner ruling, 2026-11-01: the window never blocks.** This is the first
window rule. The UI thread never waits for a disk, the network, the index
service, the engine, another process or a lock. No later plan, feature,
measurement or convenience weakens this rule. A design that needs a wait on
the UI thread is redesigned; it does not get an exception. gozler-ui exists
because other file tools freeze while they work, so a frozen window defeats
the product.

gozler-ui's window needed a planned refactoring: goz
`docs/plans/window-architecture.md`, from `a2daf14` to `c698a56`, 21–25
October 2026. Its causes were structural, not specific to Rust or Win32. These
rules carry the lessons into C# and WinUI, so this product does not need the
same refactoring. The plan's painting and message-loop rules do not apply,
because XAML owns rendering.

| Rule | What went wrong in gozler-ui |
| --- | --- |
| **Nothing on the UI thread waits.** No file, registry, shell, clipboard, pipe or service call, no `Thread.Sleep`, and no `.Wait()`, `.Result` or `GetAwaiter().GetResult()` on the UI thread. | Five filed waits froze the window: drive labels every 2 seconds, a folder check after each key, the shell calls of Open, Explore and Properties, the save of `ui.json`, and clipboard retries (#140–#144). |
| **One owner for UI background work,** `Services.Work`. It runs a task off the UI thread, marks a task slow after one shared threshold, and delivers only while the task's window is open. A newer request cancels interest in the older one of the same purpose and never waits for it. Feature owners keep their request identity and cancellation; the engine keeps its scheduler. | About 19 places in 12 files started threads, each with its own rules for cancelling, waking the window and exit. |
| **A call that has not returned holds nothing that other work needs.** Work that can hang on a location, such as a share, a drive or a prompt, is separated by location, not only by purpose. The person sees the named cause, such as "Waiting for \\\\nas", and unrelated work continues. | Work slots were "per purpose, not per location", and a cancelled call kept its slot until Windows returned. One hung share blocked the next Open, the panel's next read and the free-space read (goz `locations-that-do-not-answer.md`, `7e3ccba`). |
| **A derived fact about a large collection is computed once by its owner, off the UI thread, and carried in the snapshot.** A view model does not recompute it in a getter, a timer or a refresh. | The window recomputed an operation's common source folder from every source on each update until `dd13c78` moved it into the operation snapshot. |
| **A suspected cost is measured before it is fixed.** | Most suspected waits in goz `window-responsiveness.md` were cheap when timed; "Each fix below was built only because its cost was measured" (`f6a8e7e`). |
| **A pass over many items has a bound.** A pass over a selection, a listing, a search page or an operation's sources runs inline up to one shared size, and otherwise as a `Services.Work` task over a snapshot. | A 60 ms pass over 100,000 rows on the UI thread, and about 300,000 messages for one whole-selection deselect. |
| **Features own their state; the shell composes.** A new feature adds its own owner and view. `MainWindow` and `MainViewModel` gain only the line that composes it. Another owner reads a fact from its owner, never from a copy. | `main_window.rs` and `main_window/panels.rs` grew to 7,900 lines, `model.rs` to 3,700 and `panel.rs` to 4,050, because every feature added to them. |
| **A lifecycle belongs to its owner, not to each caller.** A task or subscription receives its cancellation and release from its owner when it is created. Correct behavior never depends on a call that each caller must remember to make. | Every group of goz background tasks forwarded `tick`, `take_retired` and `close_delivery` by hand; a forgotten call compiled, and the task never timed out (goz `maintainability.md`). |
| **A state is a type, not a flag or a stand-in value.** `null` means "not received yet"; an enum holds states that exclude each other. | gozler-ui `0e82a1f` replaced an `Option` and an empty string in the inspector's captions with an enum. |
| **A notification names the fact that changed.** Captions, availability and visibility are derived from facts by their owner, not set by another handler. `PropertyChanged` is raised only when a value changed. | One `Change` result had 23 overlapping arms. `Status` refreshed the status bar, the locations, the message and both panels, and also acted. |
| **The control owns selection, focus, scroll, caret, typed text and column widths and order.** A view model changes them only as an explicit effect, such as focusing an entry after navigation or emptying the text for Clear, never during a refresh. | A refresh that set these values undid a column drag, or showed old rows for a new search with the same total. |
| **After every `await`, and in every handler of an event that our own set raised, check that the result still belongs to the current request** (its generation or owner identity) before applying it. | A control set dispatched a newer update before the outer one resumed, so old effects undid newer state. |
| **Before the focused element is hidden or disabled, its owner moves focus on purpose.** | Windows drops the focus of a control that it disables, so the plan had to order structure changes, refresh and focus. |
| **A dialog started by an engine event or a reply waits behind the open dialog,** through the one dialog entry point. | Dialogs that replies opened ran before older replies were applied (window rule 13). WinUI also throws when a second `ContentDialog` opens. |
| **Exit hides the window, stops deliveries, requests cancellation and lets essential writes finish off the UI thread, within the 10-second bound of [engine libraries](#engine-libraries).** | Exit joined threads that waited for a dead share or a permission prompt. |
| **A page, a Settings section or a viewer window is created when it first shows.** | Opening Settings took 325 ms and the main window 627 ms before first show, until `32cfeb4` created pages and the File operations window on first use. |
| **Page and pane state is model state.** The shown page, the navigation history and the Search inspector pane's open state and height live in `ViewModels.MainViewModel`, not in a control. What covers the side opposite the active panel (nothing, Quick View or the folder tree) is one state in `ViewModels.Commander`, because covering a side changes which tab is active and `Commander` owns that rule. | A page that keeps its own splitter, height and maximized state, or leaves one of them in the pane's control, gives one fact several owners. This is a design rule, not a gozler-ui defect. |

The plan's main finding was that nothing enforced these rules. Here they are
enforced from the first commit of the product:

- **At build time:** [WindowRules.props](../WindowRules.props) installs the
  threading and banned API analyzers in the WinUI application.
  `VSTHRD002`, `VSTHRD100` and `RS0030` are errors. Keep exceptions for required
  framework event signatures at the handler boundary. `VSTHRD003` is off: it
  warns of a deadlock that needs a blocked thread, which these errors forbid.
- **At run time:** a Debug-build stall detector, like gozler-ui's watchdog. A
  background thread records each time the UI dispatcher does not answer
  within 200 ms, with the work that was running.
- **In the plan:** a list of every Windows call that the C# side makes and that
  can wait, each with its owner. The list is kept current before each feature
  lands.

### Operations in the window

gozler-ui restructured how an operation's lifecycle meets the presentation in
`3b307e5` (+2,892/−1,178) and `8ec9f8c`. These rules follow from those changes.

- **The engine's operation state is the authority.** Presentation keeps a
  snapshot for rendering, never a second operation state machine. The UI
  requests pause, cancel and reorder and shows the state that the engine
  reports.
- **A row is never flagged for an operation.** A panel's rows are its listing
  minus the entries that waiting and running operations have taken. An entry
  is released when the first complete listing after the operation's end is
  applied. With a flag, every reader of a row must remember to check it.
- **The Search page shows a taken entry struck through at once** and keeps
  gozlerd's count and positions, because gozlerd renumbers its results when
  it applies the change. At an operation's end it shows again the entries
  still on disk. It keeps the rest struck through until its own next answer,
  because gozlerd lists a removed file until it applies the change, so one
  list's search never shows another list's deleted files as present again
  (goz DESIGN "The person never waits for the disk").
- **A panel's search list removes taken rows,** whichever panel or page
  started the operation. At the operation's end it shows again, in their
  places, the rows whose entries are still on disk.
- In both search lists, an entry below a taken folder counts as taken. Marks
  leave taken entries out.
- **One owner decides the operation's presentation lifecycle,** in
  `Operations`. A person's acknowledgement of a report never delays the
  release of taken entries or the panel's re-read. gozler-ui had released
  them only after the person reported the failures (`copy-behaviour.md`).
- **A batch action is one engine request.** Cancel all copies and Cancel all
  deletes are each one request over the captured operations of one lane, not
  a loop of single stops.
- **A command reports what the engine did.** A cut and Paste shows "moved"
  only after the engine reports the move, not at submission.
- **Progress never opens a page or takes focus.** Starting an operation keeps
  the current page.

The scheduling rules are the engine's; these owner rulings of 2026-11-01 say
what it must do ([ADR 0003](adr/0003-copy-and-delete-lanes.md)):

- **Two lanes, one scheduler.** Transfers (Copy, a Move to another volume, Sync, Mirror) and
  Deletes wait in separate lanes. A Delete never waits for a transfer's disk
  and a transfer never waits for a Delete. In each lane, one operation at a
  time holds a disk, because two on one disk only share its speed. An SSD
  that works with a slower drive is not held: the slower drive sets the
  speed. A virtual disk counts as the disk that holds its file. In goz a
  Delete takes no disk and never waits (`prepare.rs`); here the Delete lane
  is part of the engine from the start.
- **Files in use order two transfers also across disks.** A transfer that
  reads what another one writes, or writes what another one reads or writes,
  waits for it, so nobody copies a half-filled folder. The one that stands
  first in the queue goes first; one that has started goes before one that
  has not, unless the person puts that one before it. Of two that started
  and stand still, the one that ran last goes first. A paused transfer, and
  one that waits for a drive or an answer, holds up nobody.
- **New folder, Rename and a same-volume Move take no disk and never wait.**
  F2, Shift+F6 and F6 with a new name in the same folder rename at once
  (A03). A Move within one volume renames its entries, so it also starts at
  once, with its own status item and Stop. goz admits a rename and a
  same-volume move like a transfer, so
  an F2 would wait behind a running copy (lead decision, 2026-11-01).
- **A Delete waits for a transfer only for the entries the person queues**
  (owner ruling, 2026-11-01, which replaces the earlier ruling that
  the lanes never order one against the other). A Copy, Move, Sync or Mirror
  reads its sources when it runs (goz D11). So when the person deletes
  entries that a transfer that has not ended still reads or writes, the
  one Delete question the person already gets says so, such as "12 of these
  items are queued to be copied to D:\Backup" or "3 of these items belong to
  the interrupted Move to D:\Photos", below its usual text. The
  buttons are aligned right, in the order Queue, Delete, Cancel. Queue and
  the note appear only when entries are queued, and then Queue is the
  default, so Enter queues. When the engine cannot hold the entries, such as
  in a folder whose ID it could not read, the note appears without Queue.
  Without Queue the question shows Delete and Cancel, with Delete as the
  default. Because the buttons are aligned right, Delete
  and Cancel keep their places in both cases (owner rulings, 2026-11-01). The
  question shows the facts of the moment it opened and does not change while
  it is open; a Queue whose transfer ended meanwhile deletes at once. The
  person is asked once, never a second time. With Delete or Queue, the Delete's other entries are deleted
  at once.
  - **The shared part of the tree.** An entry is used by a transfer when it
    is, lies inside or contains one of the transfer's sources or the
    destination entries it writes; for a Mirror, its whole destination
    folder. Example: a queued Copy reads `C:\Work\Photos`, and the person
    deletes `C:\Work` and chooses Queue. The Delete removes everything in
    `C:\Work` except `C:\Work\Photos`, and `C:\Work` stays because it is
    not empty (goz D3). After the Copy, the Delete removes
    `C:\Work\Photos`, and then `C:\Work`. The engine compares identities it already holds, those of
    the panel's folder and of each transfer's captured entries, so the check
    reads no disk except the recovery records of interrupted transfers.
  - **Queue** keeps the held part in the Delete's own operation,
    whose status item says what it waits for, such as "Waiting for the copy
    to D:\Backup". It holds no disk and blocks nothing while it waits.
    When the transfer ends, the Delete deletes the held entries that the
    transfer writes, whatever its outcome, and of the entries it reads only
    those it finished. A read entry the transfer failed, skipped or never
    reached, because it was stopped or failed, stays on disk, and the
    Delete's report lists it as kept because its copy did not finish. The
    Delete's recovery record keeps the held part with its transfer, so at
    the next start it follows that transfer: it waits again if the person
    continues the transfer. If the transfer is dismissed or was not saved,
    the Delete deletes the held entries the transfer writes and keeps the
    entries it reads.
    A held entry that several transfers use waits for each of them, and is
    deleted only when every one of their rules allows it. So an entry that
    one transfer writes and another has still to read stays until the
    reader has finished it.
  - **Delete** deletes those entries too, and the transfer's report
    lists them as not found.
  - A transfer that has not ended is one in any mode except Ended,
    Interrupted included. The held part waits for it whatever its mode,
    because the held entries are the only work that waits, and the
    person chose Queue.
  - A Rename or a same-volume Move of such an entry runs at once, as in
    Total Commander, and the transfer's report lists the entry as not found.
- **The person orders the queue; the engine decides the threads.** Moving a
  waiting operation ahead of a running one in the same lane on the same disk
  starts it and pauses the running one, which resumes, with its progress, when
  its turn comes. An operation yields only to an operation ahead of it that
  can start on its disk now, so moving a running operation down is the same
  request as moving the one below it ahead, and an operation that waits for
  another disk takes nothing. Work on other disks is not affected. goz
  `Queue::move_waiting` is the reference for waiting transfers; here Deletes
  and a running operation move the same way. pSyCo shows no speed presets.
- **The engine decides how many files a copy has at once.** The kinds of the
  two drives give the numbers, and the slower drive decides. Only for a share,
  and for a disk that does not tell what it is, the engine measures: it starts
  at 16 and keeps another number only when that one is 10 % faster twice.
  The person can set another number for a drive, or let the engine measure it
  again, in the menu Files at once of the drive's card and of an operation. A
  running copy follows at once. That number is for files that are not large.
  `drives.json` in the recovery directory keeps the numbers and the highest
  speed and IOPS of each drive for the next session.
- **The list of files that were not done survives a restart.** When pSyCo
  closes, `left.json` in the recovery directory gets the files that an ended
  Copy or Move still lists and that need no recovery record, above all those
  that a rule kept. The next session shows them as an ended operation, with
  Retry, Replace and Keep both. A transfer with a record is offered as
  interrupted instead, and Continue lists its files again.
  A file of 32 MiB or more goes past Windows' file cache.
- **What a copy costs comes from one listing and one question to the index.**
  The Copy dialog reads the destination folder once and asks the index once
  for the selected folders. It opens no file. An amount that is not known is
  said as "at least" or "not known", and stops nothing.
- **goz DESIGN "Device admission" gives the remaining queue rules, in both
  lanes.** Ready work is
  scanned in queue order, and blocked work reserves no disk. Pause releases an
  operation's disks only after it is quiet, and Resume asks for admission
  again. A yielded operation returns by itself when the work ahead ends; one
  the person paused stays paused. Nested moves keep their return order. A
  cancelled waiting operation removes its unfinished output without its
  disks, because that is a few calls.
- **An unfinished file is known by its date.** After one second of copying,
  the destination file gets the last-write time 1980-03-24 13:57:46 UTC, and
  its true time when its data is complete. Every rule replaces such a file
  without a question. The date is gozler's, so each program knows the
  other's. A Replace of a file of 32 MiB or more writes
  `name.psyco-part` beside the old file, and renames it over the old one when
  the data is complete and on the disk. So a copy that fails or is cut leaves
  the old file.
- **Stop keeps finished work.** Each operation's status bar item has its own
  Stop. The report says how far the operation got, such as "Stopped: 37 of
  120 copied". Stop asks nothing.
- **A full destination ends the transfer.** The first copy that Windows
  refuses for lack of space ends it, with one reason in the report. The
  finished copies stay, and Continue can take the rest. When the total is
  known, a transfer that cannot fit ends early. It does so only when nothing
  at the destination is replaced and every byte needs new space, because
  otherwise the total does not prove that the drive is too small. The first
  copy never waits for the total.
- **A link is copied as a link.** A junction or symbolic link gets the same
  target text at the destination. No transfer enters a link or changes what
  it leads to. Two links are the same when they are of one kind and have the
  same target, whatever their dates. A link and an ordinary file or folder of
  one name are a conflict. Mirror counts and deletes a link as one entry.
- **A Move does not check first whether it can delete a source.** When
  another program keeps the source from being deleted, the file is copied,
  the original stays, and the report says so. The report follows from the
  work; a check would cost every file an extra open.
- **A held file never holds the others.** A file that another program has
  open is set aside at once and tried again after all other files. Scanners
  usually release it by then. Files refused within the last 200 ms wait for
  the rest of that time together, so the wait does not grow with their number.
- **A created folder keeps its source folder's attributes and date.** The
  attributes are set when the folder is created, and the date after its last
  entry. A folder that existed keeps its own.
- **A file that the destination cannot hold is refused before its data is
  written,** such as a file of 4 GB on a FAT32 drive. The other files go on.
- **Unlock finishes a Delete or Move that met items in use.** Only after the
  operation ended does `Syno.Files` look for the programs that use what it
  left, once for all items and in the background. It asks gozlerd's
  `Holders`; when the service cannot answer, or for a network share, it looks
  itself, which leaves out programs that run as administrator. The status bar
  and the report then offer one button; nothing opens by itself. When every
  program only reads the items or stands in their folder, the button frees
  them and finishes at once, and the programs keep running. If one does not
  let go, the freed items are finished and the dialog opens for what is left.
  `ViewModels.UnlockOffer` owns the button's state and command, and
  `ViewModels.UnlockPlan` the choices and the act; their views only bind, move
  the focus and open menus. For any other use the button opens the dialog. It
  shows each program with the gentlest safe way: a program that can
  write is closed and asks to save, and what can lose work or stops a service
  waits for the person to check it. The finishing run takes only what the
  first one left; a file that a Move already copied is not copied again.
  Before pSyCo closes a file inside another program, it checks that the
  handle still names that file with the same rights. Programs of an
  administrator are released by a second pSyCo process, started with
  `--unlock`, so Windows asks once; it runs only orders whose hash is on its
  command line. The accepted remaining risk: a program that only reads a file
  can show an error or, rarely, stop when the file is taken from it.
- **Retry does the files that Windows denied as administrator.** They run in a
  second pSyCo process without a window, started with
  `--retry-as-administrator`, so Windows asks once for each operation. A
  person whose account has no such rights gives the password of an
  administrator. To the queue it is a retry like any other: the window's engine
  holds the drives and settles the report. Only the other process opens the
  folders, because Windows can refuse them to the window, and it does the work
  with the same engine. It gets the drive letters of the person's session that
  the paths need, and ends before it changes a file when a letter is another
  folder for it. It also gets the target of each link in the paths that only
  the person or an administrator can have made, because Windows refuses it a
  junction that an ordinary program made. A link that another user can write
  to stays refused, also when the person owns it.
  Before it starts, the window's engine gives its entries their
  names at the destination, so no other retry of the request replaces them.
  No record says which name a retry gave. So where several selected entries want
  one name, Continue replaces no file that it finds there, and adds a number.
  This also holds for `a (2).txt` when `a.txt` is selected, because another
  entry can have got that number.
  After a No the files stay listed as they were. What a server
  denied is left out, because it decides by its own rules.
- **A refused folder does not end the operation.** When Windows refuses a source
  folder or the destination, or does not find it, the run lists each selected
  entry as one that failed, so Retry does it once the person gave the rights or
  brought the drive back. A Sync lists its folder. What a Sync or Mirror could
  not do later is listed too, and its retry is a Copy with Update changed that
  compares files by the rule of the Sync, also after Continue.
  Only Continue ends with an error, because its record names the folders that it
  must find.
- **The administrator process gives the person's other programs nothing.**
  Only an administrator can open its pipe, the window hands the orders only to
  the process that Windows started for it, and that process accepts only the
  orders whose hash is on its command line, from a pipe that this same program
  file made. Windows refuses it every junction
  that a program without administrator rights made
  (`ProcessRedirectionTrustPolicy`, from Windows 10 22H2; before it, Retry is an
  ordinary one). The accepted remaining risk: with Windows' Developer Mode on, a
  program can make symbolic links without those rights, and that rule does not
  cover them.
- **Transfer reports count routine outcomes.** Keep the outcomes of selected
  roots and the descendants that need attention. Count completed, already-current
  and skipped descendants without retaining a detail row for each one.
- **Nothing waits for the person** (owner rulings, 2026-11-01 and 2026-12-04).
  Open setup immediately using the captured selection and current settings.
  Ask for the destination, existing-file policy and any consent the command
  already knows it needs. Setup and submission never wait for a source or
  destination scan. Discover unresolved facts on the engine worker while
  dispatching items whose prerequisites are ready. An item that needs a later
  answer stays intact and in the recovery record. Its question goes to the
  list owned by `Operations.State`, with a quiet notification. Work
  in both lanes continues. Once no item can run, the operation becomes
  SetAside. Its status names what it needs, and the report shows what finished
  and what remains. An answer resumes only its own items. Browsing, Stop and
  Exit stay responsive, and a hung call holds only its own entry under the
  [location rules](#engine-libraries).
- **Mirror asks once before it deletes, and copies meanwhile.** When a
  Mirror's comparison ends with entries to delete, its question goes into
  the question list, and the Mirror does its copies and updates while the
  question waits. It deletes only after Delete them, and only after every
  required copy succeeded (goz D13). The question:
  - Title: "Mirror C:\Work to D:\Backup\Work".
  - Text: "Mirror will permanently delete 1,240 files and 85 folders (3.2 GB)
    from D:\Backup\Work because they aren't in C:\Work." It includes any
    protection categories found by the review.
  - Buttons: Delete them, Cancel Mirror, and Keep them as the default Close
    button, so Enter and Esc delete nothing. Keep them ends the Mirror as a
    Sync of the same comparison; Cancel Mirror stops it as Stop does.

  A Mirror with nothing to delete never asks. The engine's per-file checks
  before each deletion still run after the answer, so a destination that
  changed meanwhile loses nothing it should keep. The comparison's summary
  carries the file count, the folder count and the bytes to delete; goz's
  `ComparisonSummary` counts files and folders together and has no bytes.

  Stop and Cancel all copies end a Mirror and withdraw its question. An
  answer that arrives after the Mirror ended is refused and does nothing. A
  Mirror saved at Exit keeps its roots and its intent, not its answer, so
  Continue compares again and asks again (goz DESIGN "Saved operations").
- **An operation is saved at Exit when it has a recovery record,** that is,
  once it has started to change files, whatever its mode: running, yielded,
  paused or set aside. These are offered as
  Interrupted at the next start (B16). An operation that has changed no
  file, such as one that waits for its turn or one paused before it started,
  is not saved, as in goz DESIGN "Interrupted operations"; the Exit question
  lists it as not going to run.
- **Continue keeps the names of the selected entries.** A Move leaves no
  source to compare with, so a file at the destination can be the only copy
  of another selected entry with the same name. The first such entry in the
  selection has the name, unless the recovery record names another holder.
  The record also names each numbered folder, and Continue adds to it.
- **One state type holds each operation's mode.** In `Syno.Files` an
  operation is Preparing, Waiting, Running, Yielded, SetAside (no remaining
  entry can run, because each waits for an answer, for its location, or
  for the transfers it was queued behind; it
  moves to the end of its lane, holds no disk and blocks nothing, and when
  an entry can run again it asks for admission from there, as Resume does;
  its status item names what it waits for, such as "Waiting for
  \\\\nas\\media" or "Waiting for your answer"), Stopping, Ended or
  Interrupted (after a
  restart, until Continue or Dismiss). The person's pause, the entries that
  wait for a location and the existence of a recovery record are separate
  facts. One function changes the mode. `FilesChecks` runs sequences of the
  events above (Stop, Cancel all, pause, resume, a move up or down, an answer from the question list, a location that stops and
  starts answering, the end of a transfer that a queued Delete part waits
  for, Exit, Continue,
  Dismiss, a new request while interrupted records wait) and checks after each step: no
  lane runs two moving operations on a disk, except while an operation that
  makes room finishes its current file; a person's pause survives every event except Stop and Cancel
  all; an entry that waits for an answer or for its location never keeps
  another entry or operation from running; no location's part of an
  operation resumes by itself a second time after its root opened and
  without progress of that part in between; a
  Mirror deletes nothing before its answer; Exit saves exactly the operations
  with a recovery record, except one handed to a restarted process; one
  recovery record is held by one process only; the interrupted records are
  read before the engine accepts its first request, and new work runs beside
  them; a Delete of entries that an interrupted transfer still holds asks, as
  for a transfer that has not ended; every
  ended operation has a report.
- **An action that outlives its dialog belongs to an owner that outlives the
  dialog,** and it ends in a typed outcome: done, cancelled, refused, or failed
  with a reason. gozler-ui's service fixes ran and were forgotten, so a
  refused prompt showed nothing (`service-repair.md`).

### Drag and drop

A drag follows the window rules: no step of it waits on the UI thread, and
no step reads every dragged file before it is needed (lead decision,
2026-11-01).

- **A drag captures its entries once,** when it starts, as a command does:
  the marked entries, or the entry under the pointer, and their folder. The
  drag owns that capture until it ends, so a refresh or a new listing during
  the drag never changes what it carries (B11 "source lifetime").
- **A drag out of pSyCo is File Explorer's drag, built without
  reading the disk,** as gozler-ui builds it (goz DESIGN "Dragging";
  `window-responsiveness.md` rank 7, issue #87, fixed in `89891df`).
  `SHParseDisplayName` names each path through a bind context whose
  `STR_FILE_SYS_BIND_DATA` carries the row's find data: the folder
  attribute, the attributes, the size and the date modified, which the
  listing already read. So the shell does not read each entry: goz measured
  685–1,130 ms for 1,000 files without the find data and 9.6 ms with it.
  `SHCreateDataObject` makes the shell's own data object, so the target gets
  `CF_HDROP` and the Shell IDList Array, as from File Explorer, and
  `SHDoDragDrop` runs the drag with the shell's drag image. WinUI's
  `DataPackage.SetStorageItems` is not used, because it needs one
  `StorageFile` per entry, and each one asks the file system. A deleted
  entry is dragged too, and the target reports it; a path the shell cannot
  name is left out, and the window reports it after the drop.
- **A drag has no entry limit,** as in Total Commander; gozler-ui's limit of
  1,000 is not copied. Naming costs about 10 µs per entry, so up to the
  window rules' shared size for a pass the window names the entries inline.
  A larger drag names them as a `Services.Work` task over the capture, and the
  drag starts when the data object is ready, if the button is still down.
  A drag of a selection that is still being read drags nothing.
- **A drag inside pSyCo takes the captured entries directly,**
  from a panel or the search results to a panel, a folder row or a tab. The
  drop reads nothing back from the data package.
- **The drop effect shown while the pointer moves uses only facts the window
  already holds:** the row under the pointer, its kind from the listing, the
  dragged paths and the modifier keys. For a drag from another program, the
  paths are the ones its data offers when the pointer enters. Data without
  file paths, such as an e-mail attachment, shows "not allowed". The effect
  never reads the disk. The targets, effects, modifier keys and defaults
  follow Total Commander, as stage 2 records them.
- **An incoming drop from another program follows gozler-ui's drop rules**
  (goz DESIGN "Dragging", "Dropping into Gozler"; `b974bcb`, `c90aa4d`).
  These come from real sources and are not obvious:
  - The drop reads the paths again after the button is released, on a
    thread of its own through an agile reference, because a source such as
    7-Zip makes its files only then. The window starts the operation when
    the paths arrive and never waits for the source.
  - pSyCo moves the files itself, so a move is reported to the
    source as an optimized move, never as move, which would make the source
    delete its originals too.
  - A source that works synchronously deletes the files it made for the drag
    as soon as the drop returns. So its drop returns only when the operation
    ends, while the window keeps running. That source stays frozen as long
    as the operation lasts, also while an entry waits for an answer or for
    its location, so the operation's status item and its questions name the
    held program, such as "7-Zip waits until this copy ends".
  - A source that works asynchronously gets `StartOperation` at once and
    `EndOperation` with the effect when the operation ends, called off the
    UI thread.
  - The window's own drag is never held, because its files are the
    person's and no source deletes them. The shell's data object it carries
    reports no asynchronous capability, so the drop recognizes it by COM
    identity (`IUnknown`) against the drag's own object.
  - While a modal dialog is open, the window accepts no drop.
  - The list scrolls while the pointer rests near its top or bottom edge.

  WinUI's drop events may not reach all of this: an optimized move, a drop
  held until its operation ends, and the source's asynchronous capability.
  Stage 2 checks them and records the result. Where WinUI cannot, the window
  takes the drop through the shell's OLE drop target in `Services.Desktop`, as
  gozler-ui does. Its `DragEnter` runs on the UI thread, so it reads the
  source's file list on `Services.Desktop`'s thread and shows "not allowed"
  until the list arrives.
- **A drop request goes to the engine as a command does,** with the captured
  entries and the folder under the pointer. A drop onto a location that does
  not answer waits in the engine, not in the window.

### Flow of a listing and a command

A folder listing:

1. `ViewModels.Tab` asks `Services.Engine` to read its folder and gives the request
   a new generation number. The UI thread does not wait.
2. `Syno.Files` reads and sorts the folder off the UI thread, using the
   [index-first read policy](#index-first-reads), and delivers a snapshot or
   pages for a large result.
3. `Services.Engine` posts the delivery to the window's `DispatcherQueue`.
4. The tab discards a delivery that has an old generation or arrives after the
   tab closed. Otherwise it replaces its rows in one update and keeps focus,
   marks and scroll place by entry name.
5. `Table` shows the rows. The old rows stay visible until the new rows arrive.

A command:

1. A menu item, context menu, key bar button or key resolves to one entry in
   `CommandTable`.
2. The command captures its target once: the origin tab, its folder, the marked
   entries or else the focused entry, and the default destination.
3. The owning feature opens its draft or dialog, or sends the request to the
   engine.
4. `Operations.State` presents the engine's state in the status bar and on the
   File operations page. A finished operation names its affected folders. Each active tab that shows one of them reads
   it again; an inactive tab reads when it becomes active.

A later change of the active panel cannot redirect a captured command.

## Lifetime, persistence and recovery

One engine session owns the application's operation queue. Panel/tab/viewer
lifetime is independent of accepted operations. Closing a tab or search view
releases observations and cancels its reads, not unrelated transfers.

Restore engine recovery state before enabling new mutations. `Syno.Files`
writes recovery records in its own format; `Services.Storage` writes
presentation settings. pSyCo uses its
own data directory and never opens gozler-ui's live queue as its own. A
second launch hands off to the running process instead of opening its own
engine session ([one process, one main window](#one-process-one-main-window)),
so two processes never resume one record.

Closing behavior is explicit:

- Hiding to the notification area, when enabled, keeps the same application
  process and engine running.
- Actual Exit during work offers to remain open or stop safely and exit.
  Engine work cannot continue after process termination. Exit ends within 10
  seconds ([engine libraries](#engine-libraries)).
- Shutdown rejects new requests, invalidates UI deliveries, requests engine
  cancellation and completes required persistence off the UI thread. Preserve
  the engine's guarantees about unfinished outputs and interrupted work.
- Dispose delivery subscriptions before releasing their targets. Release
  every native handle through its `SafeHandle` after the engine thread that
  uses it has ended, or leave it to the process end at the 10-second bound.
  Finalizers are a fallback, not a blocking shutdown path.
- Session end and process crashes may interrupt writes; atomic recovery state
  and truthful next-start reporting matter more than promising completion.

The stop protocol follows goz `docs/DESIGN.md`'s copy cancellation and
unfinished-output rules: a stopped copy removes only its own unfinished file,
and an interrupted copy resumes inside the file. A Move across volumes also
flushes each copied file to disk before it deletes that file's source
(lead decision, 2026-11-01). Without the flush, a
power loss can keep the source's deletion and lose the copy's data, which
was still in the cache. This departs from goz, whose D10 flushes no normal
copy and whose Move does not flush either; a Copy here keeps goz's rule,
because its source stays. Stage 1 measures what the flush costs a Move of
small files.

## Dependency and release contract

pSyCo is an unpackaged desktop application, delivered as a per-user Inno Setup `.exe`
installer through GitHub Releases. The installer checks the required .NET and
Windows App Runtime versions and obtains missing prerequisites. Installer
generation and publication are separate actions.

Build shared C# libraries through project references to their original source
owners. The application release includes their assemblies, any native library,
XAML resources, fonts, assets and the required license notices. Separate NuGet/native package publication and a package feed are not
prerequisites for reuse or release. Third-party NuGet dependencies, such as
SharpCompress, keep their normal restore workflow.

One product release version identifies the application and installer. Record
the shared source revisions, architecture and checksums in release metadata.
Load a native library only from the controlled installation directory; do not
search PATH or the current folder for a substitute.

Plan a root `Release.cmd` entry point and `installer/Build.ps1`, which
build, publish, validate, optionally sign and stage the installer.
Use pSyCo's own identity and operation-safe upgrade/shutdown behavior.
The installer carries the application and its in-process libraries, with no
additional engine executable or service. These release tools are not implemented
yet. The current Settings sample is a development host and does not
establish the production distribution model.

The initial vertical slice targets x64. Choose supported Windows/.NET/Windows
App SDK versions and runtime requirements from verified toolchain/platform
requirements in the foundation stage. Each additional architecture needs its
matching binaries.

A missing or incompatible native library, such as `7z.dll`, disables only the
feature that needs it, with the reason; it never stops startup.
Missing/incompatible indexing service affects indexed features;
ordinary folder browsing and file operations remain useful. Shared helpers
must tolerate index absence rather than introducing an implicit service
requirement for copy/delete.

Testing covers the engine libraries with their own checks on real temporary
folders and a fake gozlerd pipe, and C# presentation behavior separately.
Measure representative operations against goz `docs/BENCHMARKS.md` on the same
machine before claiming parity of speed or memory use with gozler-ui.
