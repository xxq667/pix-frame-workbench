[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $McpExecutable
)

$ErrorActionPreference = 'Stop'
$start = [Diagnostics.ProcessStartInfo]::new((Resolve-Path -LiteralPath $McpExecutable).ProviderPath)
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardInput = $true
$start.RedirectStandardOutput = $true
$start.ArgumentList.Add('PixFrameWorkbench.Chat.' + [Guid]::NewGuid().ToString('N'))
$process = [Diagnostics.Process]::Start($start)
$requestId = 0

function Invoke-Mcp([string] $method, [hashtable] $parameters = @{}) {
    $script:requestId++
    $request = @{jsonrpc='2.0'; id=$script:requestId; method=$method; params=$parameters}
    $process.StandardInput.WriteLine(($request | ConvertTo-Json -Depth 12 -Compress))
    $process.StandardInput.Flush()
    $line = $process.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(8)).GetAwaiter().GetResult()
    if (!$line) { throw "MCP closed during $method." }
    $reply = ConvertFrom-Json $line
    if ($reply.id -ne $script:requestId -or $reply.jsonrpc -ne '2.0' -or $reply.error) {
        throw "Invalid reply to $method ($line)"
    }
    return $reply.result
}

try {
    $initialize = Invoke-Mcp initialize @{protocolVersion='2025-11-25'}
    if ($initialize.serverInfo.name -ne 'pix_capture' -or $initialize.protocolVersion -ne '2025-11-25') {
        throw 'PIX MCP handshake failed.'
    }
    $list = (Invoke-Mcp 'tools/list').tools
    if (@($list.name | Sort-Object -Unique).Count -ne $list.Count) { throw 'Duplicate tool registration.' }
    foreach ($tool in 'pix_get_context', 'pix_list_events', 'pix_get_frame_outline', 'pix_get_event',
        'pix_get_resource_history', 'pix_get_shader', 'pix_list_skills', 'pix_load_skill',
        'pix_get_texture_evidence', 'pix_index_project_assets', 'pix_compile_shader_workspace', 'pix_open_frame_render_flow',
        'pix_prepare_frame_render_flow', 'pix_get_frame_render_flow', 'pix_inspect_frame_render_stage',
        'pix_validate_frame_render_flow', 'pix_publish_frame_render_flow', 'pix_render_frame_render_flow_diagram',
        'pix_open_shader_workspace', 'pix_get_shader_workspace', 'pix_recover_shader_workspace', 'pix_write_shader_workspace',
        'pix_publish_shader_workspace_review', 'pix_apply_shader_candidate', 'pix_restore_shader_replay', 'pix_get_shader_workspace_job',
        'pix_set_shader_workspace_watch', 'pix_shader_rt_preview', 'pix_shader_debug_snapshot',
        'pix_inspect_unreal_level_materials', 'pix_copy_unreal_level_materials', 'pix_compare_unreal_render',
        'pix_run_unreal_python', 'pix_query_unreal_editor', 'pix_edit_unreal_editor') {
        if ($tool -cnotin $list.name) { throw "Missing tool $tool." }
    }

    $flowExport = $list | Where-Object name -ceq 'pix_render_frame_render_flow_diagram'
    if (($flowExport.inputSchema.properties.view.enum -join ',') -cne 'overview,full') {
        throw 'Missing frame-flow export views.'
    }
    $flowPrepare = $list | Where-Object name -ceq 'pix_prepare_frame_render_flow'
    $flowRead = $list | Where-Object name -ceq 'pix_get_frame_render_flow'
    $shader = $list | Where-Object name -ceq 'pix_get_shader'
    if ($flowPrepare.inputSchema.properties.reanalyze.type -cne 'boolean' -or
        'validation' -cnotin $flowRead.inputSchema.properties.section.enum -or
        'review' -cnotin $flowRead.inputSchema.properties.section.enum -or
        'cards' -cnotin $flowRead.inputSchema.properties.section.enum -or
        $shader.inputSchema.properties.flowId.type -cne 'string') {
        throw 'Missing frame reanalysis, semantic review, or shader evidence interfaces.'
    }

    $invalidCalls = @(
        @{name='unknown_tool'; arguments=@{}},
        @{name='pix_get_context'; arguments=@{unexpected=0}},
        @{name='pix_list_events'; arguments=@{queue=0; count=65}},
        @{name='pix_get_event'; arguments=@{queue=0}},
        @{name='pix_open_frame_render_flow'; arguments=@{action='replace'}},
        @{name='pix_publish_frame_render_flow'; arguments=@{flowId='0'*32; revisionId='1'*32; scope='explanation'}},
        @{name='pix_get_frame_render_flow'; arguments=@{flowId='0'*32; count=65}},
        @{name='pix_prepare_frame_render_flow'; arguments=@{reanalyze='true'}},
        @{name='pix_validate_frame_render_flow'; arguments=@{flowId='0'*32; baseRevision='1'*32; cardReviews=@()}},
        @{name='pix_validate_frame_render_flow'; arguments=@{flowId='0'*32; baseRevision='1'*32; stageUpdates=@{}; cardReviews=@(@{ordinal=0})}},
        @{name='pix_get_shader'; arguments=@{stage='CS'; flowId='bad'}},
        @{name='pix_open_shader_workspace'; arguments=@{stage='PS'; queue=1; show=$true}},
        @{name='pix_open_shader_workspace'; arguments=@{stage='PS'; show='true'}},
        @{name='pix_compile_shader_workspace'; arguments=@{workspaceId='A'*64}},
        @{name='pix_compile_shader_workspace'; arguments=@{workspaceId='A'*64; revision='B'*64; jobId='C'*64}},
        @{name='pix_apply_shader_candidate'; arguments=@{workspaceId='A'*64; revision='B'*64; candidateId='../manifest.json'}},
        @{name='pix_shader_rt_preview'; arguments=@{workspaceId='A'*64; revision='B'*64; offset=0; length=4; slot=8}},
        @{name='pix_shader_debug_snapshot'; arguments=@{workspaceId='A'*64; action='apply'}},
        @{name='pix_inspect_frame_render_stage'; arguments=@{flowId='0'*32; queue=1}},
        @{name='pix_validate_frame_render_flow'; arguments=@{flowId='0'*32; proposal='arbitrary text'}},
        @{name='pix_render_frame_render_flow_diagram'; arguments=@{kind='png'; view='preview'}},
        @{name='pix_get_texture_evidence'; arguments=@{queue=1}},
        @{name='pix_get_pixel'; arguments=@{x=0; y='0'}},
        @{name='pix_get_buffer_data'; arguments=@{resourceId='18446744073709551616'; slot='VB 0'}},
        @{name='pix_inspect_unreal_level_materials'; arguments=@{projectId='0'*64; level='/Game/../Other/Map'}},
        @{name='pix_copy_unreal_level_materials'; arguments=@{projectId='0'*64; level='/Game/Source/Map'; destinationLevel='/Game/V4/Map'; assets=@('/Game/Source/M'); mode='overwrite'}},
        @{name='pix_compare_unreal_render'; arguments=@{projectId='0'*64; referenceExportId='1'*64; level='/Game/V4/Map'; stage='scene-linear'; referenceContext='fixture'; region=@(1,2,3)}},
        @{name='pix_get_unreal_job'; arguments=@{projectId='0'*64; jobId='1'*64; image='../reference-native.dds'}},
        @{name='pix_run_unreal_python'; arguments=@{projectId='0'*64; purpose='validation'; code='x'*32769}},
        @{name='pix_query_unreal_editor'; arguments=@{projectId='0'*64; section='python'}},
        @{name='pix_edit_unreal_editor'; arguments=@{projectId='0'*64; mode='apply'; operation='save_packages'; parameters=@{}; previewToken='invalid'}},
        @{name='pix_get_export_status'; arguments=@{jobId='../manifest.json'}}
    )
    foreach ($call in $invalidCalls) {
        $reply = Invoke-Mcp 'tools/call' $call
        if (!$reply.isError -or $reply.content[0].text -match '连接') {
            throw "Expected validation before contacting PIX for $($call.name)."
        }
    }
    for ($attempt = 0; $attempt -lt 2; $attempt++) {
        if (!(Invoke-Mcp 'tools/call' @{name='pix_get_context'; arguments=@{}}).isError) {
            throw 'A disconnected capture must return a tool error.'
        }
    }
    $null = Invoke-Mcp ping
    Write-Output "Verified PIX MCP handshake, $($list.Count) tool definitions, input validation and disconnected behavior."
}
finally {
    $process.StandardInput.Close()
    if (!$process.WaitForExit(5000)) { $process.Kill() }
    $process.Dispose()
}
