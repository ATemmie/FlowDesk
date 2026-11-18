[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'build/publish')
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'src/Flow.Desktop/Flow.Desktop.csproj'
$publishPath = [IO.Path]::GetFullPath($OutputDirectory)
$dotnet = (Get-Command dotnet -ErrorAction Stop).Source

$options = @(
    'publish', $project,
    '--configuration', 'Release',
    '--runtime', 'win-x64',
    '--self-contained', 'true',
    '--output', $publishPath,
    '-p:RuntimeFrameworkVersion=10.0.12',
    '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:EnableCompressionInSingleFile=true',
    '-p:DebugType=None',
    '-p:DebugSymbols=false'
)
& $dotnet @options
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$executable = Join-Path $publishPath 'FlowDesk.exe'
if (!(Test-Path -LiteralPath $executable -PathType Leaf)) {
    throw "Publish finished without FlowDesk.exe in $publishPath"
}
Get-Item -LiteralPath $executable | Select-Object FullName, Length
