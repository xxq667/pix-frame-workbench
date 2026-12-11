[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $PixDirectory,
    [string] $Dotnet = 'dotnet',
    [string] $ShaderReplaySuite,
    [string[]] $ShaderReplayFixture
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
if ([bool]$ShaderReplaySuite -ne [bool]$ShaderReplayFixture -or ($ShaderReplayFixture -and $ShaderReplayFixture.Count -ne 4)) {
    throw 'Provide the isolated suite and the four fixture paths together.'
}
$runner = Join-Path $output 'bin/FrameWorkbench.UI/release/FrameWorkbench.UI.dll'
if ($ShaderReplaySuite) {
    $link = Join-Path (Split-Path $runner -Parent) 'ShaderReplay'
    $suite = (Resolve-Path -LiteralPath $ShaderReplaySuite).Path
    New-Item -ItemType Junction -Path $link -Target $suite | Out-Null
}
& $Dotnet $runner $pix @ShaderReplayFixture
if ($LASTEXITCODE -ne 0) { throw 'Frame-flow acceptance regression.' }
