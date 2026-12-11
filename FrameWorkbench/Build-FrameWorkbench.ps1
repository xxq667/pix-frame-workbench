[CmdletBinding()]
param(
    [string] $SourceDirectory = (Join-Path $env:ProgramFiles 'Microsoft PIX/2611.19'),
    [string] $DestinationDirectory = (Join-Path (Split-Path $PSScriptRoot -Parent) 'dist/workbench'),
    [string] $Dotnet = 'dotnet',
    [switch] $EnableIsolatedShaderReplay
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$source = (Resolve-Path -LiteralPath $SourceDirectory).ProviderPath
$destination = [IO.Path]::GetFullPath($DestinationDirectory).TrimEnd([char[]]@('\', '/'))
if (Test-Path -LiteralPath $destination) { throw "The destination already exists: $destination" }
if ($destination.StartsWith($source.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Choose a destination outside the original PIX folder.'
}

$build = Join-Path ([IO.Path]::GetTempPath()) ('PixWorkbenchSource-' + [guid]::NewGuid().ToString('N'))
$payload = Join-Path $build 'payload'
$artifacts = Join-Path $build 'artifacts'
& (Join-Path $root 'scripts/Build-Tools.ps1') -PixDirectory $source -ArtifactsDirectory $artifacts -PayloadDirectory $payload -Dotnet $Dotnet

$staging = $destination + '.staging-' + [guid]::NewGuid().ToString('N')
[IO.Directory]::CreateDirectory((Split-Path $destination -Parent)) | Out-Null
& robocopy $source $staging /E /XJ /COPY:DAT /DCOPY:DAT /R:1 /W:1 /NFL /NDL /NP /NJH /XD 'PIX on WindowsState' /XF '*.wpix' '*.wpix.tmp' '*.bak'
if ($LASTEXITCODE -ge 8) { throw "Failed to copy PIX into $staging" }

& $Dotnet (Join-Path $payload 'localizer/PixLocalization.dll') apply $source (Join-Path $payload 'catalog.json') $staging
if ($LASTEXITCODE -ne 0) { throw "Localization failed in $staging" }
& $Dotnet (Join-Path $payload 'patcher/FrameWorkbench.Patcher.dll') $staging (Join-Path $payload 'FrameWorkbench.UI.dll')
if ($LASTEXITCODE -ne 0) { throw "Workbench patch failed in $staging" }
$licenses = Join-Path $staging 'Licenses/FrameWorkbench'
[IO.Directory]::CreateDirectory($licenses) | Out-Null
Copy-Item (Join-Path $payload 'licenses/*') $licenses
if ($EnableIsolatedShaderReplay) {
    & (Join-Path $PSScriptRoot 'ShaderReplay/Build-IsolatedReplay.ps1') -SourceDirectory $source `
        -DestinationDirectory (Join-Path $staging 'ShaderReplay') -BuildDirectory $build
}
[IO.Directory]::Move($staging, $destination)
Write-Output (Join-Path $destination 'WinPix.exe')
