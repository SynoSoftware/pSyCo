param(
    [Parameter(Mandatory)] [string] $ComponentsRoot,
    [switch] $Launch,
    [switch] $LaunchCommander,
    [string] $DataDirectory
)

$ErrorActionPreference = 'Stop'
if ($Launch -and $LaunchCommander) { throw 'Choose either -Launch or -LaunchCommander.' }
(Get-Process -Id $PID).PriorityClass = 'BelowNormal'
$components = (Resolve-Path -LiteralPath $ComponentsRoot).Path
if (-not (Test-Path -LiteralPath (Join-Path $components 'lib\TableView\src\TableView.csproj')) -or
    -not (Test-Path -LiteralPath (Join-Path $components 'lib\Glyphs\src\Glyphs.csproj'))) {
    throw 'ComponentsRoot must name the TinyTorrent2 checkout containing TableView and Glyphs.'
}
$solution = Join-Path $PSScriptRoot 'SynapseCommander.sln'
$settingsSample = Join-Path $PSScriptRoot 'lib\Settings\sample\SettingsSample.csproj'
$commander = Join-Path $PSScriptRoot 'src\SynapseCommander.csproj'
$checks = Join-Path $PSScriptRoot 'lib\Settings\tests\SettingsChecks.csproj'
$presentationChecks = Join-Path $PSScriptRoot 'tests\PresentationChecks.csproj'
$filesChecks = Join-Path $PSScriptRoot 'lib\Files\tests\FilesChecks.csproj'
$indexChecks = Join-Path $PSScriptRoot 'lib\Index\tests\IndexChecks.csproj'
$artifacts = Join-Path $PSScriptRoot 'artifacts'
$properties = @("-p:ComponentsRoot=$components", "-p:ArtifactsPath=$artifacts", '-p:Platform=x64')

dotnet build $solution @properties -c Debug --nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw 'Solution build failed.' }
dotnet run --project $checks "-p:ArtifactsPath=$artifacts" -p:Platform=x64 -c Debug --no-build --no-restore
if ($LASTEXITCODE -ne 0) { throw 'Settings contract checks failed.' }
dotnet run --project $presentationChecks @properties -c Debug --no-build --no-restore
if ($LASTEXITCODE -ne 0) { throw 'Presentation checks failed.' }
dotnet run --project $filesChecks "-p:ArtifactsPath=$artifacts" -p:Platform=x64 -c Debug --no-build --no-restore
if ($LASTEXITCODE -ne 0) { throw 'Files checks failed.' }
dotnet run --project $indexChecks "-p:ArtifactsPath=$artifacts" -p:Platform=x64 -c Debug --no-build --no-restore
if ($LASTEXITCODE -ne 0) { throw 'Index checks failed.' }

if ($Launch -or $LaunchCommander) {
    $project = if ($LaunchCommander) { $commander } else { $settingsSample }
    $arguments = @('run', $project, '--no-build', '--no-restore', '--arch', 'x64',
        '-p', "ComponentsRoot=$components", '-p', "ArtifactsPath=$artifacts", '--detach', '--json')
    if ($DataDirectory) { $arguments += @('--args', ('--data-dir "' + $DataDirectory + '"')) }
    winapp @arguments
    if ($LASTEXITCODE -ne 0) { throw "Launch failed for $project." }
}
