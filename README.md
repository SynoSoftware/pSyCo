# SynapseCommander

SynapseCommander is a new C#/WinUI 3 file manager for Windows, developed by
SynoSoftware. Its baseline is the complete working feature set of gozler-ui,
with the everyday improvements in the product plan.

SynapseCommander is all C#: its file engine, listings, viewers, archives and
search client are libraries in this repository, with no Rust. There is no
additional engine executable or service. The existing indexing service remains
responsible for indexing and search.

## Visual Studio

Open [SynapseCommander.sln](SynapseCommander.sln), select **Debug | x64**, and
set **SettingsSample** as the startup project. The solution contains the
Settings sample and the file manager's window-free presentation foundation
and checks. The Commander shell prototype is ready for review as a standalone
[preview](app/prototypes/commander.html).
See the [sample setup](lib/Settings/README.md#visual-studio) for shared dependencies.

## Start here

- [Product and feature inventory](PRODUCT.md): existing capabilities, additions
  and the scope of parity.
- [Architecture](docs/ARCHITECTURE.md): ownership, the engine libraries, the
  [WinUI application structure](docs/ARCHITECTURE.md#winui-application-structure)
  and application lifetime.
- [Glossary](CONTEXT.md) and [decision records](docs/adr): the product's words
  and the decisions that are hard to reverse.
- [Implementation plan](docs/plans/synapsecommander.md): ordered stages,
  dependencies and completion criteria. Start with the
  [first implementation task](docs/plans/synapsecommander.md#first-implementation-task).
- [Contributor guidance](AGENTS.md): coding, naming and verification.
- [Settings component](lib/Settings/README.md): the current WinUI library trial,
  its shared presentation language, sample and TableView integration.
- [Total Commander command reference](docs/total-commander-commands.md):
  command-by-command decisions. The feature research in `docs/specs` supplies
  interaction cases. Product scope and the architecture govern what ships.

The reusable Settings component and sample are being developed here. Stage 0
has started on the C# presentation foundation. The WinUI product window and
engine libraries follow the implementation plan.

gozler-ui's design, research and measurements in the separate goz working
folder, `C:\SynoSoftware\TinyTorrent2\3rdParty\goz`, are the specification for
the engine. SynapseCommander does not copy goz's code or import its history.
Existing license notices remain with any reused code.

Distribution will follow TinyTorrent2: a per-user Inno Setup `.exe` installer
published through GitHub Releases. Shared libraries ship with the application;
publishing them as separate packages is not required. The
[architecture](docs/ARCHITECTURE.md#dependency-and-release-contract) owns the
release design; the installer is not implemented yet.
