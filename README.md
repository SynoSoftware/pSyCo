<img src="src/Assets/pSyCo.svg" alt="pSyCo icon: a blue folder with a lightning bolt" width="128">

# pSyCo

**Insanely fast. Sometimes smart.**

pSyCo (Synapse Commander) is a two-panel file manager for Windows. It works
like Total Commander: two folders side by side, function keys, tabs and a
command line. It looks like a Windows 11 app, and it finds files through the
[Gozler](https://github.com/SynoSoftware/gozler) index instead of walking your
drives.

It is written in C# with WinUI 3, and it is free and open source.

> [!IMPORTANT]
> pSyCo is in development. There is no installer or release yet, so you
> [build it from source](#build-from-source). Keep a backup of files that
> matter to you.

## What it does

### Browse

- Two panels, each with folder tabs, history, favorites and a path bar.
- Folder sizes and file counts next to each folder, read from the index.
- A folder tree, a quick filter, and a branch view that lists a folder with
  all its subfolders.
- Quick View shows details and a preview, including pictures and PDF pages, in
  the other panel.
- A command line that runs in the active folder.

### Search

- Results while you type, from the Gozler index.
- Filters for kind, location, date, size and attributes, and regular
  expressions.
- Copy, move and delete straight from the results.
- Export of every match to CSV, TSV or text.
- Find duplicates by name, size or content.

### Copy, move and delete

- Operations run in the background. You can pause, stop and reorder them while
  you keep working.
- One file that fails does not stop the others. The Problems page collects
  what is left, so you can retry, replace, skip or keep both.
- An operation that was interrupted can continue at the next start.
- Synchronize shows the differences between two folders before it copies.
  Mirror also deletes extra files, and asks before it does.
- Verify reads each copy back from the disk and compares it with the original.
- Unlock finds the programs that use a file and makes them let go of it.

Delete is permanent. pSyCo does not use the Recycle Bin, and it asks before it
deletes.

### Work with files

- **Archives:** open ZIP, 7z, RAR, TAR and TGZ files like folders. Create ZIP,
  7z, TAR and TGZ files.
- **Multi-Rename:** rename many files by rules, with a preview and an undo of
  the last batch.
- **Viewer:** read files as text, hex or pictures.
- **Compare by content:** see the differences between two files, edit them and
  save.
- **Checksums:** create and verify CRC32, MD5, SHA-1, SHA-2, SHA-3 and BLAKE3.

The interface is available in English, Dutch, Spanish and Turkish, with light
and dark themes.

## Keyboard

These are some of the default keys. You can change them in Settings.

| Key | Action |
| --- | --- |
| `Tab` | Go to the other panel |
| `F2` | Rename |
| `F3` / `F4` | View / Edit |
| `F5` / `F6` | Copy / Move |
| `F7` | New folder |
| `F8` or `Delete` | Delete permanently |
| `Alt+F7` | Search |
| `Alt+F5` / `Alt+F9` | Pack / Unpack |
| `Ctrl+M` | Multi-Rename |
| `Ctrl+Q` | Quick View |
| `Ctrl+S` | Quick filter |
| `Ctrl+T` | New tab |
| `Ctrl+E` | Find a command or folder |

## Requirements

- Windows 10 version 1809 or later, or Windows 11. Development and testing are
  on x64.
- [Gozler](https://github.com/SynoSoftware/gozler/releases/latest) for instant
  search and folder sizes. It installs the index service that pSyCo reads.
  Without it, you can still browse folders and copy, move and delete files.

## Build from source

You need Git, [PowerShell 7](https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-windows)
and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). To
start the app from the build script, you also need the
[Windows App Runtime](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads)
and the Windows App Development CLI:

```powershell
winget install Microsoft.WinAppCli
```

pSyCo shares its icon library with
[TinyTorrent2](https://github.com/SynoSoftware/TinyTorrent2), so clone the two
repositories next to each other:

```powershell
git clone --recurse-submodules https://github.com/SynoSoftware/pSyCo.git
git clone https://github.com/SynoSoftware/TinyTorrent2.git
cd pSyCo
```

Then build the solution, run its checks and start pSyCo:

```powershell
pwsh ./Build.ps1 -ComponentsRoot ../TinyTorrent2 -LaunchCommander
```

Leave out `-LaunchCommander` to build and run the checks only.

### Visual Studio

1. Copy `Directory.Build.local.props.example` to `Directory.Build.local.props`
   and set `ComponentsRoot` to the full path of your TinyTorrent2 folder.
2. Open `pSyCo.sln` and select **Debug** and **x64**.
3. Set **pSyCo** as the startup project and run it.

## Source code

| Folder | Contents |
| --- | --- |
| [`src`](src) | The WinUI 3 app |
| [`lib/Files`](lib/Files) | The file engine: operations, folder listings, archives, viewer and comparison |
| [`lib/Index`](lib/Index) | The client for the Gozler index service |
| [`lib/Settings`](lib/Settings) | The settings pages component, with a sample app |
| `lib/TableView` | The table control, a submodule of [TableView](https://github.com/SynoSoftware/TableView) |
| [`tests`](tests) | Checks of the app. Each library has its own checks beside it. |
| [`prototypes`](prototypes) | HTML sketches of the screens |

To learn more, read:

- [Product plan](PRODUCT.md): what pSyCo does and will do
- [Architecture](docs/ARCHITECTURE.md): how the parts work together
- [Decision records](docs/adr): the choices that are hard to reverse
- [Glossary](CONTEXT.md): the words used in the app and the code
- [Contributor guidance](AGENTS.md): rules for coding, naming and checks

## License

[MIT](LICENSE). Copyright © 2026 Synapse N.V.
