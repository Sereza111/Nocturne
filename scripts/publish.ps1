[CmdletBinding()]
param([string] $OutputDirectory = (Join-Path $PSScriptRoot '../artifacts/win-x64'))

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '../src/Nocturne.Desktop/Nocturne.Desktop.csproj'
dotnet publish $project --configuration Release --runtime win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false `
    --output $OutputDirectory
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Get-Item (Join-Path $OutputDirectory 'Nocturne.exe')
