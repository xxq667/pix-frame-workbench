[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $PixDirectory,
    [Parameter(Mandatory)] [string] $ArtifactsDirectory,
    [Parameter(Mandatory)] [string] $PayloadDirectory,
    [string] $Dotnet = 'dotnet'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$source = (Resolve-Path -LiteralPath $PixDirectory).ProviderPath
[xml] $spec = Get-Content -LiteralPath (Join-Path $root 'release.xml') -Raw
[xml] $version = Get-Content -LiteralPath (Join-Path $source 'version.xml') -Raw
if ($version.PixVersion.Version -cne $spec.Release.PixVersion -or $version.PixVersion.Build -cne $spec.Release.PixBuild) {
    throw "Use the official PIX $($spec.Release.PixVersion) x64 installation."
}
foreach ($file in $spec.Release.File) {
    if ((Get-FileHash -LiteralPath (Join-Path $source $file.Name)).Hash -cne $file.SHA256) {
        throw "Unexpected SHA-256 for $($file.Name)."
    }
}

function Build-Project([string] $project, [string] $assembly, [string[]] $properties = @()) {
    & $Dotnet build (Join-Path $root $project) --configuration Release --nologo --artifacts-path $ArtifactsDirectory @properties | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $project" }
    $output = Join-Path $ArtifactsDirectory "bin/$assembly/release/$assembly.dll"
    if (!(Test-Path -LiteralPath $output -PathType Leaf)) { throw "Missing build output: $output" }
    return $output
}

$localizer = Build-Project 'Localization/src/PixLocalization.csproj' 'PixLocalization'
$patcher = Build-Project 'FrameWorkbench/Patcher/FrameWorkbench.Patcher.csproj' 'FrameWorkbench.Patcher'
$workbench = Build-Project 'FrameWorkbench/UI/FrameWorkbench.UI.csproj' 'FrameWorkbench.UI' @("-p:PixDirectory=$source")
$mcp = Build-Project 'FrameWorkbench/Mcp/FrameWorkbench.Mcp.csproj' 'FrameWorkbench.Mcp' @('-p:PlatformTarget=x64')

foreach ($tool in @(@{Dir='localizer'; Assembly=$localizer}, @{Dir='patcher'; Assembly=$patcher})) {
    $target = Join-Path $PayloadDirectory $tool.Dir
    [IO.Directory]::CreateDirectory($target) | Out-Null
    $name = [IO.Path]::GetFileNameWithoutExtension($tool.Assembly)
    foreach ($file in "$name.dll", "$name.runtimeconfig.json", "$name.deps.json", 'Mono.Cecil.dll') {
        Copy-Item -LiteralPath (Join-Path (Split-Path $tool.Assembly -Parent) $file) -Destination $target
    }
}
Copy-Item -LiteralPath $workbench -Destination $PayloadDirectory
foreach ($file in 'FrameWorkbench.Mcp.exe', 'FrameWorkbench.Mcp.dll', 'FrameWorkbench.Mcp.deps.json', 'FrameWorkbench.Mcp.runtimeconfig.json') {
    Copy-Item -LiteralPath (Join-Path (Split-Path $mcp -Parent) $file) -Destination $PayloadDirectory
}
Copy-Item -LiteralPath (Join-Path $root 'Localization/catalog.json') -Destination $PayloadDirectory
$licenses = Join-Path $PayloadDirectory 'licenses'
[IO.Directory]::CreateDirectory($licenses) | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'LICENSE'),(Join-Path $root 'Localization/ILSpy-LICENSE.txt'),(Join-Path $root 'licenses/Mono.Cecil-LICENSE.txt') -Destination $licenses
