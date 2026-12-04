param(
    [Parameter(Mandatory)] [string] $ComponentsRoot,
    [switch] $Launch,
    [string] $DataDirectory
)

$ErrorActionPreference = 'Stop'
(Get-Process -Id $PID).PriorityClass = 'BelowNormal'
$components = (Resolve-Path -LiteralPath $ComponentsRoot).Path
if (-not (Test-Path -LiteralPath (Join-Path $components 'lib\TableView\src\TableView.csproj')) -or
    -not (Test-Path -LiteralPath (Join-Path $components 'lib\Glyphs\src\Glyphs.csproj'))) {
    throw 'ComponentsRoot must name the TinyTorrent2 checkout containing TableView and Glyphs.'
}
$solution = Join-Path $PSScriptRoot 'SynapseCommander.sln'
$project = Join-Path $PSScriptRoot 'lib\Settings\sample\SettingsSample.csproj'
$checks = Join-Path $PSScriptRoot 'lib\Settings\tests\SettingsChecks.csproj'
$presentationChecks = Join-Path $PSScriptRoot 'app\tests\PresentationChecks.csproj'
$artifacts = Join-Path $PSScriptRoot 'artifacts'
$properties = @("-p:ComponentsRoot=$components", "-p:ArtifactsPath=$artifacts", '-p:Platform=x64')

dotnet build $solution @properties -c Debug --nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw 'Solution build failed.' }
dotnet run --project $checks "-p:ArtifactsPath=$artifacts" -p:Platform=x64 -c Debug --no-build --no-restore
if ($LASTEXITCODE -ne 0) { throw 'Settings contract checks failed.' }
dotnet run --project $presentationChecks "-p:ArtifactsPath=$artifacts" -p:Platform=x64 -c Debug --no-build --no-restore
if ($LASTEXITCODE -ne 0) { throw 'Presentation checks failed.' }

if ($Launch) {
    $arguments = @('run', $project, '--no-build', '--no-restore', '--arch', 'x64',
        '-p', "ComponentsRoot=$components", '-p', "ArtifactsPath=$artifacts", '--detach', '--json')
    if ($DataDirectory) { $arguments += @('--args', ('--data-dir "' + $DataDirectory + '"')) }
    winapp @arguments
    if ($LASTEXITCODE -ne 0) { throw 'Settings sample launch failed.' }
}
