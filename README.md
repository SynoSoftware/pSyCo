# pSyCo

<img src="src/Assets/pSyCo%20Logo.png" alt="pSyCo logo" width="128">

Synapse Commander

**Insanely fast. Sometimes smart.**

pSyCo is a C#/WinUI 3 file manager for Windows, developed by SynoSoftware.
Its baseline is the complete working feature set of gozler-ui, with the
everyday improvements in the product plan.

pSyCo is all C#: its file engine, listings, viewers, archives and
search client are libraries in this repository, with no Rust. There is no
additional engine executable or service. The existing indexing service remains
responsible for indexing and search.

## Visual Studio

Open [pSyCo.sln](pSyCo.sln) and select **Debug | x64**.
Set up the [shared dependencies](lib/Settings/README.md#visual-studio) and
choose **pSyCo** as the startup project for the Commander shell or
**SettingsSample** for the component sample. The approved Commander shell is
also available as a standalone [prototype](prototypes/commander.html).

The repository root corresponds to TinyTorrent2's product `app/` folder.
The WinUI project lives in `src/` with role folders for views, view models,
services, commands and models. App enums live in `src/Enums.cs`, app checks in
`tests/`, and reusable libraries in `lib/`.

From the repository root, use `pwsh ./Build.ps1 -ComponentsRoot <TinyTorrent2 checkout> -LaunchCommander`
to build the solution, run its checks and start the Commander shell. Add
`-DataDirectory <temporary folder>` for isolated view state. In a new clone the
script first fetches the [pinned TableView copy](docs/ARCHITECTURE.md#projects);
before opening the solution in Visual Studio instead, run
`git submodule update --init`.

## Start here

- [Product and feature inventory](PRODUCT.md): existing capabilities, additions
  and the scope of parity.
- [Architecture](docs/ARCHITECTURE.md): ownership, the engine libraries, the
  [WinUI application structure](docs/ARCHITECTURE.md#winui-application-structure)
  and application lifetime.
- [Glossary](CONTEXT.md) and [decision records](docs/adr): the product's words
  and the decisions that are hard to reverse.
- [Implementation plan](docs/plans/psyco.md): ordered stages,
  dependencies and completion criteria. Start with the
  [first implementation task](docs/plans/psyco.md#first-implementation-task).
- [Contributor guidance](AGENTS.md): coding, naming and verification.
- [Settings component](lib/Settings/README.md): the current WinUI library trial,
  its shared presentation language, sample and TableView integration.
- [Total Commander command reference](docs/total-commander-commands.md):
  command-by-command decisions. The feature research in `docs/specs` supplies
  interaction cases. Product scope and the architecture govern what ships.

The reusable Settings component and sample are being developed here. Stage 0
contains the native Commander shell and the C# presentation foundation. The
file engine's filesystem listing reader is in place as the first engine slice.

gozler-ui's design, research and measurements in the separate goz working
folder, `C:\SynoSoftware\TinyTorrent2\3rdParty\goz`, are the specification for
the engine. pSyCo does not copy goz's code or import its history.
Existing license notices remain with any reused code.

Distribution will follow TinyTorrent2: a per-user Inno Setup `.exe` installer
published through GitHub Releases. Shared libraries ship with the application;
publishing them as separate packages is not required. The
[architecture](docs/ARCHITECTURE.md#dependency-and-release-contract) owns the
release design; the installer is not implemented yet.
