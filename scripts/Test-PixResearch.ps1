#requires -Version 7.0
# Offline regression for the configured RE9 workspace. Does not launch PIX or UE.
[CmdletBinding()]
param(
    [string]$PixDirectory = (Join-Path $PSScriptRoot '..\..\2611.19'),
    [string]$McpExecutable = (Join-Path $env:LOCALAPPDATA 'PixFrameWorkbench\debug\re9-research-2611.19\FrameWorkbench.Mcp.exe'),
    [string]$Dotnet = 'dotnet',
    [ValidateRange(0,80)][int]$DelaySeconds = 26
)
$ErrorActionPreference = 'Stop'
$PixDirectory = (Resolve-Path -LiteralPath $PixDirectory).ProviderPath
$McpExecutable = (Resolve-Path -LiteralPath $McpExecutable).ProviderPath
$Dotnet = (Get-Command -Name $Dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$sdk = & $Dotnet --version
if ($LASTEXITCODE -ne 0 -or $sdk -notmatch '^(\d+)\.' -or [int]$Matches[1] -lt 10) {
    throw "A .NET 10 or later SDK is required. Pass -Dotnet with the path to dotnet.exe. Found $sdk at $Dotnet"
}
Write-Output "PIX $PixDirectory · MCP $McpExecutable · .NET SDK $sdk"
$store = Join-Path $env:LOCALAPPDATA 'PixFrameWorkbench'
$config = Get-Content -Raw -Encoding utf8 -LiteralPath (Join-Path $store 'Research.json') | ConvertFrom-Json
$workspace = (Resolve-Path -LiteralPath $config.Workspace).ProviderPath
$fw = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\FrameWorkbench')).ProviderPath
$server = (Resolve-Path -LiteralPath (Join-Path $fw 'Research\server.py')).ProviderPath
if ((Resolve-Path -LiteralPath $config.Server).ProviderPath -ne $server) { throw 'Configured worker belongs to another checkout.' }
$cap = '1CEF7C958E05DEC1E1896C4CEAF23F2C5F1994FD9F70B2F78556B38CD14D94D3'
$catalog = Join-Path $workspace "RE9Knowledge\PIX\Captures\$cap\pix.generated.json"
$inventory = Get-Content -Raw -LiteralPath $catalog -Encoding utf8 | ConvertFrom-Json -AsHashtable -Depth 64
if ($inventory.capture -cne $cap -or $inventory.name -cne 'RE9_20261210_151702_223194.wpix') {
    throw 'The 151702 sample inventory is missing or does not match the expected capture.'
}
function Find-ResearchFixture([string]$Prefix, [string]$Name) {
    $selected = @($inventory.textures | Where-Object { $_.jobId.StartsWith($Prefix) })
    if ($selected.Count -ne 1 -or $selected[0].jobId -cnotmatch '^[0-9A-F]{64}$') {
        throw "Expected exactly one $Prefix receipt"
    }
    $path = Join-Path $store "Exports\$($selected[0].jobId)\$Name"
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -cne $selected[0].sha256) {
        throw "Native export changed $Prefix"
    }
    return $path
}
$fixtures = @{
    PIX_RESEARCH_TEST_WORKSPACE=$workspace
    PIX_RESEARCH_TEST_STORE=$store
    PIX_STUDY_FLOW=Join-Path $workspace "RE9Capture\Captures\$($inventory.name).frame-flow\current.json"
    PIX_STUDY_RTV1=Find-ResearchFixture '5302EF1C' 'event-650.dds'
    PIX_STUDY_RTV2=Find-ResearchFixture '31DCB648' 'event-650.dds'
    PIX_STUDY_PNG16=Find-ResearchFixture '164A2E47' 'event-1711.png'
}
if (!(Test-Path -LiteralPath $fixtures.PIX_STUDY_FLOW -PathType Leaf)) { throw 'Missing published 151702 flow.' }
if ((Get-FileHash -LiteralPath $fixtures.PIX_STUDY_FLOW -Algorithm SHA256).Hash -cne $inventory.sources.published.sha256) {
    throw 'The published 151702 flow differs from the indexed source. Inspect the revision before testing.'
}
$previous = @{}
try {
    foreach($key in $fixtures.Keys) {
        $previous[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
        [Environment]::SetEnvironmentVariable($key, $fixtures[$key], 'Process')
    }
    & $config.Python -I -B -X utf8 "$fw\Tests\test_research.py"
    if ($LASTEXITCODE -ne 0) { throw 'Research regression failed.' }
    & "$PSScriptRoot\Test-FrameFlowAcceptance.ps1" -PixDirectory $PixDirectory -Dotnet $Dotnet
    & "$PSScriptRoot\Test-PixMcp.ps1" -McpExecutable $McpExecutable
    & "$PSScriptRoot\Test-PixResearchPipe.ps1" -McpExecutable $McpExecutable -DelaySeconds $DelaySeconds
    Write-Output 'PIX research regression completed.'
} finally {
    foreach($key in $previous.Keys) {
        [Environment]::SetEnvironmentVariable($key, $previous[$key], 'Process')
    }
}
