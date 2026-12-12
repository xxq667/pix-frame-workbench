# Requires PowerShell 7 and the rebuilt local helper. No running PIX or capture is used.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$McpExecutable,
    [ValidateRange(0,80)][int]$DelaySeconds = 26
)
$ErrorActionPreference = 'Stop'
$binary = (Resolve-Path -LiteralPath $McpExecutable).ProviderPath
$utf8 = [Text.UTF8Encoding]::new($false)
$limit = [TimeSpan]::FromSeconds(8)
$script:sequence = 0

function Open-ResearchTestPipe {
    return [IO.Pipes.NamedPipeServerStream]::new($name, [IO.Pipes.PipeDirection]::InOut, 1,
        [IO.Pipes.PipeTransmissionMode]::Byte, [IO.Pipes.PipeOptions]::Asynchronous -bor [IO.Pipes.PipeOptions]::CurrentUserOnly)
}
function Send-ResearchTestRequest([string]$Method, [hashtable]$Parameters = @{}) {
    $script:sequence++
    $wire = @{jsonrpc='2.0'; id=$script:sequence; method=$Method; params=$Parameters}
    $process.StandardInput.WriteLine(($wire | ConvertTo-Json -Depth 12 -Compress))
    $process.StandardInput.Flush()
}
function Receive-ResearchTestReply {
    $raw = $process.StandardOutput.ReadLineAsync().WaitAsync($limit).GetAwaiter().GetResult()
    if (!$raw) { throw 'Unexpected end of MCP output' }
    $reply = ConvertFrom-Json -InputObject $raw -Depth 64
    if ($reply.error -or $reply.id -ne $script:sequence) { throw "Invalid response $raw" }
    return $reply.result
}
function Confirm-ResearchTestCall([string]$Expected) {
    if (!$pipe.IsConnected) {
        $null = $pipe.WaitForConnectionAsync().WaitAsync($limit).GetAwaiter().GetResult()
    }
    $reader = [IO.StreamReader]::new($pipe, $utf8, $false, 1024, $true)
    try {
        $line = $reader.ReadLineAsync().WaitAsync($limit).GetAwaiter().GetResult()
        if (!$line -or (ConvertFrom-Json -InputObject $line).name -cne $Expected) {
            throw "Expected $Expected, received $line"
        }
    } finally { $reader.Dispose() }
}
function Write-ResearchTestResult {
    $bytes = $utf8.GetBytes('{"content":[{"type":"text","text":"test-ok"}],"isError":false}' + [Environment]::NewLine)
    $pipe.Write($bytes, 0, $bytes.Length)
    $pipe.Flush()
    $reply = Receive-ResearchTestReply
    if ($reply.isError -or $reply.content[0].text -ne 'test-ok') { throw "Unexpected tool result $($reply.content[0].text)" }
}
foreach ($profile in 'Legacy','Research','Frame','Full') {
    $name = 'PixFrameWorkbench.Chat.' + [Guid]::NewGuid().ToString('N')
    $start = [Diagnostics.ProcessStartInfo]::new($binary)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.StandardOutputEncoding = $utf8
    $start.ArgumentList.Add($name)
    if ($profile -ne 'Legacy') { $start.ArgumentList.Add($profile) }
    $pipe = Open-ResearchTestPipe
    $process = [Diagnostics.Process]::Start($start)
    try {
        Send-ResearchTestRequest 'tools/list'
        $names = (Receive-ResearchTestReply).tools.name
        if ((('pix_trace_shader_value' -cin $names) -ne ($profile -ne 'Legacy')) -or
            (('pix_publish_frame_render_flow' -cin $names) -ne ($profile -ne 'Research')) -or
            (('pix_run_unreal_python' -cin $names) -ne ($profile -in 'Legacy','Full')) -or
            (('pix_read_knowledge' -cin $names) -ne ($profile -ne 'Legacy')) -or
            ($names.Count -ne @($names | Sort-Object -Unique).Count)) {
            throw "Wrong tools in $profile"
        }
        Write-Output "$profile exposes $($names.Count) tools"
        if ($profile -ne 'Research') { continue }
        Send-ResearchTestRequest 'tools/call' @{name='pix_measure_texture_regions';arguments=@{
            globalId=650;slot='RTV2';resourceId='158';regions=@(@{x=0;y=0;width=0;height=1})}}
        if (!(Receive-ResearchTestReply).isError -or $pipe.IsConnected) { throw 'Malformed input reached PIX' }
        Send-ResearchTestRequest 'tools/call' @{name='pix_get_shader';arguments=@{globalId=650;stage='PS'}}
        Confirm-ResearchTestCall 'pix_get_shader'
        [Threading.Thread]::Sleep(1000 * $DelaySeconds)
        Write-ResearchTestResult
        Write-Output "Received a shader reply after $DelaySeconds seconds"
        Send-ResearchTestRequest 'tools/call' @{name='pix_export_resource';arguments=@{kind='texture'}}
        Confirm-ResearchTestCall 'pix_export_resource'
        $pipe.Dispose()
        $pipe = Open-ResearchTestPipe
        $failed = Receive-ResearchTestReply
        if (!$failed.isError -or $pipe.IsConnected) { throw 'Disconnected export was replayed' }
        Send-ResearchTestRequest 'tools/call' @{name='pix_get_context';arguments=@{}}
        Confirm-ResearchTestCall 'pix_get_context'
        Write-ResearchTestResult
        Write-Output 'The failed write was not retried, the next read reconnected'
    } finally {
        $pipe.Dispose()
        $process.StandardInput.Close()
        if (!$process.WaitForExit(4000)) { $process.Kill($true) }
        $process.Dispose()
    }
}
