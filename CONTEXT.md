# pSyCo — Synapse Commander

A two-panel Windows file manager in C#, built on gozler-ui's design and
gozler's file index. These are the words its documents, code and interface
use.

## Window and pages

**Main window**:
The one window that holds every page. Viewers, Compare by content and editors
use their own windows.
_Avoid_: Commander window, second window

**Page**:
One full view of the main window. Exactly one page shows at a time.
_Avoid_: Mode, screen, workspace

**Commander page**:
The home page, with the two panels, the command line and the key bar.
_Avoid_: Commander mode

**Secondary page**:
A page opened from another page, with a Back arrow that returns to it: the
Search page, the Multi-Rename page, the File operations page and Settings.
_Avoid_: Peer page, dialog

**Search page**:
The secondary page that searches the index with all match and filter
controls.
_Avoid_: Search mode, Find Files

**File operations page**:
The secondary page that lists every operation for inspection, reordering and
scheduling.
_Avoid_: Transfer manager, operations window, File transfers pane

**Not done tabs**:
The two tabs of the File operations page where the person settles the files
that a Copy, Move or Unpack did not do: Not done by reason and Not done by
folder.
_Avoid_: Problems page, error list, conflict window

**Problem**:
A file or folder that a Copy or Move could not do, or whose name is taken at the
destination of a Copy, Move or Unpack, so that it waits for an answer. What an
Unpack could not do is only in its report.
_Avoid_: Conflict, error

**Viewer**:
A separate window that shows a file as text or hex. From a captured set of
marks, the Viewer can step through the files one at a time.
_Avoid_: Lister

**Compare by content**:
The command that compares two captured files in their own window or opens
the configured external tool. Mark differences compares the two folder
listings and changes their marks.

## Panels

**Panel**:
One side of the Commander page, showing a folder, an archive or scoped search
results.
_Avoid_: Pane, side view

**Active panel**:
The panel that commands act on.
_Avoid_: Source panel, current panel

**Other panel**:
The panel that is not active. Its folder is the default destination; when it
shows an archive, the folder that holds the archive is.
_Avoid_: Target panel, inactive panel

**Tab**:
One retained panel view, with its own navigation, filter, focus, sort and
scroll.

**Focus**:
The one entry under the cursor.
_Avoid_: Current item, selection

**Marks**:
The entries a command acts on. When nothing is marked, a command acts on the
focused entry.
_Avoid_: Selection, checked items

**Quick search**:
Typing in a panel to move the focus to a matching visible name.

**Quick filter**:
A temporary filter that narrows the panel's listing.

**Quick View**:
The inspector and preview shown in place of the other panel.
_Avoid_: Lower pane, preview pane

**Inspector**:
The details of the focused entry or totals of the marks.

**Path box**:
The editor where a person enters a path for a **Panel**. The panel's folder
changes when navigation accepts the entered path.
_Avoid_: Address bar

**Command line**:
The editable box below the panels that runs commands in the active panel's
folder.
_Avoid_: Command bar, console

**Key bar**:
The row of function-key buttons below the command line.
_Avoid_: Button bar, F-key strip

**Title bar search**:
The box in the title bar that finds commands and folders, and hands a text to
the Search page.
_Avoid_: Command palette, Search page, quick search

**Archive folder**:
An archive opened in a panel and browsed like a read-only folder.
_Avoid_: Packed folder, virtual folder

**Format module**:
The engine part that reads, and where supported creates, one archive format.
_Avoid_: Plugin, packer

## Operations

**Operation**:
One accepted file request, with its own progress and its own Stop: Copy, Move,
Sync, Mirror, Delete, Rename, a change of attributes, a checksum, Pack, Unpack
or an archive test. A Rename and a Move within one volume never wait in a lane.
_Avoid_: Process, job, task, transfer

**Transfer**:
An operation that copies data: Copy, a Move to another volume, Sync or Mirror.

**Lane**:
One of the two queues for disk admission: transfers or Deletes. A queued
Delete can also [hold entries a transfer still uses](docs/ARCHITECTURE.md#operations-in-the-window).
_Avoid_: Queue type, priority class

**Transfers per device**:
The person's limit on how many transfers may use one disk at the same time.

**Deletes per device**:
The person's limit on how many Deletes may run on one disk at the same time.

**Stop**:
Ending an operation early. The work it finished stays, and its report says how
far it got.
_Avoid_: Cancel, abort

**Sync**:
Copying new and changed files from a source folder to a destination folder,
keeping files that only the destination has.
_Avoid_: Update, two-way sync

**Mirror**:
A Sync that also permanently deletes the files that only the destination has.
_Avoid_: Clone, exact copy

**Comparison**:
The engine's reading of both folders that decides what a Sync or Mirror will
do.
_Avoid_: Preview, scan

**Taken entry**:
An entry that an accepted Delete or Move will remove. It leaves the folder
panels at once and comes back only if a later listing still finds it. A
search list shows it struck through until that list's next search.

**Question list**:
The one list of the questions that operations have for the person, such as
the Mirror question or an access denied. A question never stops other work.
_Avoid_: Prompt queue, dialog

**Location**:
The drive or the server that a path's work really reaches, through links,
`subst` letters and mapped letters.
_Avoid_: Drive, root (when a link leads elsewhere)

**Report**:
What an operation actually did: done, skipped and failed items, and why.
_Avoid_: Log, result

**Item in use**:
A file or folder that a Delete or Move could not finish with, because a
program has it open, runs from it or stands in it.
_Avoid_: Locked file, blocked file

**Unlock**:
Freeing items in use from the programs that use them. After a Delete or Move
the button that finishes the operation does it. The Unlock command does it for
selected items and changes nothing else.
_Avoid_: Force delete, kill

**Recovery**:
Continuing an interrupted operation after verifying what it already did.
_Avoid_: Undo, resume

**Batch**:
The renames of one Multi-Rename request. Undo reverses the last batch,
newest rename first.
_Avoid_: Job, session

**Temporary name**:
A name in an entry's own folder that a **Batch** gives one entry of a cycle,
such as a swap, so another entry can take its old name. The recovery record
holds it until the entry has its new name or its old name back.
_Avoid_: Scratch name, placeholder

**Status bar item**:
One operation's label, progress and Stop in the status bar.
_Avoid_: Progress button, transfer summary

## Search

**Index**:
The gozler service's record of entries on covered locations. The index is the
preferred read source for folder listings and search.

**Folder listing**:
The direct entries a **Panel** shows for its folder, with their known facts.
The listing comes from the **Index** or from the filesystem.

**Search**:
Finding entries by name and other filesystem facts. Search can read the
**Index** or walk a chosen filesystem scope.
_Avoid_: Find in files, content search
