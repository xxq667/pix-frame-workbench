[CmdletBinding()]
param(
    [string] $PixDirectory = (Join-Path $env:ProgramFiles 'Microsoft PIX/2611.19'),
    [string] $OutputDirectory = (Join-Path (Split-Path $PSScriptRoot -Parent) 'dist'),
    [string] $Dotnet = 'dotnet'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
[xml] $spec = Get-Content -LiteralPath (Join-Path $root 'release.xml') -Raw
$output = [IO.Path]::GetFullPath($OutputDirectory)
$build = Join-Path ([IO.Path]::GetTempPath()) ('PixWorkbenchRelease-' + [guid]::NewGuid().ToString('N'))
$archive = Join-Path $build 'payload.zip'
$payload = Join-Path $build 'payload'
$artifacts = Join-Path $build 'artifacts'

& (Join-Path $PSScriptRoot 'Build-Tools.ps1') -PixDirectory $PixDirectory -ArtifactsDirectory $artifacts -PayloadDirectory $payload -Dotnet $Dotnet

Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($payload, $archive)
$zip = [IO.Compression.ZipFile]::OpenRead($archive)
try {
    $expected = @('FrameWorkbench.UI.dll', 'catalog.json', 'licenses/LICENSE', 'licenses/ILSpy-LICENSE.txt', 'licenses/Mono.Cecil-LICENSE.txt')
    $expected += @('FrameWorkbench.Mcp.exe', 'FrameWorkbench.Mcp.dll', 'FrameWorkbench.Mcp.deps.json', 'FrameWorkbench.Mcp.runtimeconfig.json')
    foreach ($tool in @(@{Dir='localizer'; Name='PixLocalization'}, @{Dir='patcher'; Name='FrameWorkbench.Patcher'})) {
        foreach ($file in "$($tool.Name).dll", "$($tool.Name).deps.json", "$($tool.Name).runtimeconfig.json", 'Mono.Cecil.dll') {
            $expected += "$($tool.Dir)/$file"
        }
    }
    if (Compare-Object ($zip.Entries.FullName.Replace('\', '/') | Sort-Object) ($expected | Sort-Object)) {
        throw 'Unexpected files in the release payload.'
    }
} finally {
    $zip.Dispose()
}

& $Dotnet build (Join-Path $root 'Setup/Setup.csproj') --configuration Release --nologo --artifacts-path $artifacts "-p:Payload=$archive" "-p:Version=$($spec.Release.Version)" | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Setup build failed.' }

[IO.Directory]::CreateDirectory($output) | Out-Null
$name = 'PIX-Frame-Workbench-Setup-x64.exe'
$file = Join-Path $output $name
Copy-Item -LiteralPath (Join-Path $artifacts "bin/Setup/release/$name") -Destination $file -Force
$sum = (Get-FileHash -LiteralPath $file).Hash.ToLowerInvariant()
[IO.File]::WriteAllText((Join-Path $output 'SHA256SUMS.txt'), "$sum  $name" + [Environment]::NewLine)
Write-Output $file
