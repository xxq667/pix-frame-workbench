[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $SourceDirectory,
    [Parameter(Mandatory)] [string] $DestinationDirectory,
    [Parameter(Mandatory)] [string] $BuildDirectory
)

$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath $SourceDirectory).ProviderPath.TrimEnd('\')
$destination = [IO.Path]::GetFullPath($DestinationDirectory)
if ((Test-Path -LiteralPath $destination) -or $destination.StartsWith($source + '\', [StringComparison]::OrdinalIgnoreCase) -or $destination -ieq $source) {
    throw 'The isolated replay must be built into a new directory outside the original PIX install.'
}
$nativeName = 'WinPixCaptureReplay.dll'
$original = Join-Path $source $nativeName
$expected = '97B7196CF428A3CB28DB702A12B804A8ADCE45CD01294CF6898FDA185EA48CE2'
if ((Get-FileHash -LiteralPath $original -Algorithm SHA256).Hash -cne $expected) {
    throw 'This isolated Shader replay adapter requires the matching PIX 2611.19 x64 replay image.'
}

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$vsInstall = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vsInstall) { throw 'The optional isolated Shader replay adapter requires Visual Studio C++ x64 build tools and a Windows SDK.' }
& (Join-Path $vsInstall 'Common7/Tools/Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
$compilation = Join-Path $BuildDirectory 'ShaderReplayHost'
[IO.Directory]::CreateDirectory($compilation) | Out-Null
$shim = Join-Path $compilation 'pix12.dll'
Push-Location -LiteralPath $compilation
try {
    & cl.exe /nologo /std:c++17 /EHsc /W4 /O2 /MT /LD (Join-Path $PSScriptRoot 'ReplayHost.cpp') /link "/DEF:$(Join-Path $PSScriptRoot 'ReplayHost.def')" "/OUT:$shim"
    if ($LASTEXITCODE -ne 0) { throw 'Could not build the isolated Shader replay adapter.' }
}
finally { Pop-Location }

& robocopy $source $destination /E /XJ /COPY:DAT /DCOPY:DAT /R:1 /W:1 /NFL /NDL /NJH /NJS /XD 'PIX on WindowsState' /XF '*.wpix' '*.wpix.tmp' '*.bak'
if ($LASTEXITCODE -ge 8) { throw 'Could not copy the official PIX replay files into the isolated suite.' }

$target = Join-Path $destination $nativeName
$bytes = [IO.File]::ReadAllBytes($target)
$image = [BitConverter]::ToInt32($bytes, 0x3c)
if ([BitConverter]::ToUInt32($bytes, $image) -ne 0x00004550 -or [BitConverter]::ToUInt16($bytes, $image + 24) -ne 0x20b) {
    throw 'The isolated replay image does not have the expected x64 PE layout.'
}
$sectionCount = [BitConverter]::ToUInt16($bytes, $image + 6)
$sectionTable = $image + 24 + [BitConverter]::ToUInt16($bytes, $image + 20)
function Resolve-Rva([uint32]$Address) {
    for ($i = 0; $i -lt $sectionCount; $i++) {
        $entry = $sectionTable + $i * 40
        $from = [BitConverter]::ToUInt32($bytes, $entry + 12)
        $size = [BitConverter]::ToUInt32($bytes, $entry + 16)
        if ($Address -ge $from -and $Address -lt $from + $size) { return [int]([BitConverter]::ToUInt32($bytes, $entry + 20) + $Address - $from) }
    }
    throw 'Invalid import address in the isolated replay image.'
}
$entryOffset = $image + 24 + 112 + 8
$imports = Resolve-Rva ([BitConverter]::ToUInt32($bytes, $entryOffset))
$importSize = [BitConverter]::ToUInt32($bytes, $entryOffset + 4)
$locations = @(
    for ($entry = $imports; $entry -le $imports + $importSize - 20; $entry += 20) {
        $address = [BitConverter]::ToUInt32($bytes, $entry + 12)
        if ($address -eq 0) { break }
        $name = Resolve-Rva $address
        if ([Text.Encoding]::ASCII.GetString($bytes, $name, 10) -ieq ('d3d12.dll' + [char]0)) { $name }
    }
)
if ($locations.Count -ne 1) { throw 'Could not identify the exact D3D12 import in the isolated replay image.' }
[Text.Encoding]::ASCII.GetBytes('pix12.dll').CopyTo($bytes, $locations[0])
[IO.File]::WriteAllBytes($target, $bytes)
Copy-Item -LiteralPath $shim -Destination $destination
$manifest = @{
    pixVersion = '2611.19'
    replaySha256 = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
    adapterSha256 = (Get-FileHash -LiteralPath (Join-Path $destination 'pix12.dll') -Algorithm SHA256).Hash
    toolSha256 = (Get-FileHash -LiteralPath (Join-Path $destination 'pixtool.exe') -Algorithm SHA256).Hash
}
$manifest | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $destination 'ShaderReplay.json') -Encoding utf8
