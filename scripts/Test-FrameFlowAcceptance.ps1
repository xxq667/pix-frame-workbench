[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $PixDirectory,
    [string] $Dotnet = 'dotnet'
)
$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
$project = Join-Path $repository 'FrameWorkbench/UI/FrameWorkbench.UI.csproj'
$targets = Join-Path $repository 'FrameWorkbench/Tests/FrameFlowAcceptance.targets'
$output = Join-Path ([IO.Path]::GetTempPath()) ('PixFlowAcceptance-' + [guid]::NewGuid().ToString('N'))
$pix = (Resolve-Path -LiteralPath $PixDirectory).Path
$properties = @("-p:PixDirectory=$pix", "-p:CustomAfterMicrosoftCommonTargets=$targets", '-p:OutputType=Exe', '-p:StartupObject=FrameWorkbench.AcceptanceTestRunner')
& $Dotnet build $project --configuration Release --artifacts-path $output --nologo @properties
if ($LASTEXITCODE -ne 0) { throw 'Could not build the acceptance fixture.' }
& $Dotnet (Join-Path $output 'bin/FrameWorkbench.UI/release/FrameWorkbench.UI.dll') $pix
if ($LASTEXITCODE -ne 0) { throw 'Frame-flow acceptance regression.' }
