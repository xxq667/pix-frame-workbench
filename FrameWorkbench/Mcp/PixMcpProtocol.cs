using System.Text.Json.Nodes;
using System.Text.Json;
using System.Globalization;
using System.Text.RegularExpressions;

namespace FrameWorkbench;

internal enum PixProfile { Legacy, Research, Frame, Full, Live }

internal enum PixTool
{
    GetContext, ListEvents, GetFrameOutline, GetEvent, GetResourceHistory, GetShader,
    ListSkills, LoadSkill, ListCapabilities, GetPixelHistory, GetTextureEvidence, GetPixel, GetBufferData,
    ExportResource, GetExportStatus, GetPipelineState, GetConstantBuffer, GetProject, IndexProjectAssets, QueryProjectAssets,
    GetShaderMetadata, PrepareShaderWorkspace, CompileShaderWorkspace, GetMeshInput, GetEventTiming, GetDebugMessages,
    DeliverProjectExport, GetProjectDelivery, ListGpuCounters, GetEventCounter, GetShaderDebugSession, StepShaderDebugSession,
    FindEventBindings, ListQueueSync, CompileDxilCandidate, CreateRestorationBundle,
    InspectUnrealProject, GetUnrealRecipe, SubmitUnrealRestoration, GetUnrealJob, CancelUnrealJob, RenderUnrealRestoration,
    InspectUnrealLevelMaterials, CopyUnrealLevelMaterials, CompareUnrealRender, RunUnrealPython, QueryUnrealEditor, EditUnrealEditor,
    OpenFrameRenderFlow, PrepareFrameRenderFlow, GetFrameRenderFlow, InspectFrameRenderStage,
    ValidateFrameRenderFlow, PublishFrameRenderFlow, RenderFrameRenderFlowDiagram,
    SearchSkills, DescribeSkill, ActivateSkills, ListCaptures, FrameSummary, FindShaderMatches, SearchKnowledge, ReadKnowledge,
    GetRenderStudy, TraceShaderValue, TraceResourceChain, MeasureTextureRegions,
    OpenShaderWorkspace, GetShaderWorkspace, RecoverShaderWorkspace, WriteShaderWorkspace, PublishShaderWorkspaceReview,
    ApplyShaderCandidate, RestoreShaderReplay, GetShaderWorkspaceJob, SetShaderWorkspaceWatch, ShaderRtPreview, ShaderDebugSnapshot,
}

internal static class PixMcpProtocol
{
    internal const string Server = "pix_capture";
    internal const string PipePrefix = "PixFrameWorkbench.Chat.";
    internal const string Executable = "FrameWorkbench.Mcp.exe";
    internal const int MaximumCallChars = 128 * 1024;
    internal const int CodexTimeoutSeconds = 210;

    internal static int HostTimeout(JsonObject call) => IsFlowCall(call) || call["name"]?.ToString() is
        "pix_open_frame_render_flow" or "pix_inspect_frame_render_stage" ? 180 :
        call["name"]?.ToString() is "pix_open_shader_workspace" or "pix_get_shader" or "pix_get_shader_metadata"
        or "pix_get_pixel_history" or "pix_export_resource" or "pix_get_texture_evidence"
        or "pix_get_constant_buffer" or "pix_trace_shader_value" or "pix_measure_texture_regions"
        or "pix_trace_resource_chain" or "pix_get_render_study" or "pix_get_resource_history" ? 90 : 40;
    internal static int ClientTimeout(JsonObject call) => HostTimeout(call) + 10;

    internal static bool Allowed(PixTool tool, PixProfile profile)
    {
        if (profile == PixProfile.Full) return true;
        if (profile == PixProfile.Legacy) return tool is < PixTool.SearchSkills or > PixTool.MeasureTextureRegions;
        if (tool is PixTool.GetContext or PixTool.ListEvents or PixTool.GetFrameOutline or PixTool.GetEvent
            or PixTool.GetPipelineState or PixTool.GetResourceHistory or PixTool.GetShader or PixTool.GetShaderMetadata
            or PixTool.GetPixel or PixTool.GetBufferData or PixTool.GetConstantBuffer or PixTool.GetPixelHistory
            or PixTool.FindEventBindings or PixTool.ListQueueSync or PixTool.GetRenderStudy or PixTool.TraceShaderValue
            or PixTool.TraceResourceChain or PixTool.MeasureTextureRegions)
            return true;
        if (profile == PixProfile.Live) return false;
        return tool is PixTool.ListSkills or PixTool.LoadSkill or PixTool.ListCapabilities or PixTool.GetTextureEvidence
            or PixTool.ExportResource or PixTool.GetExportStatus or PixTool.GetMeshInput or PixTool.GetEventTiming
            or PixTool.GetDebugMessages or PixTool.ListGpuCounters or PixTool.GetEventCounter
            or >= PixTool.SearchSkills and <= PixTool.ReadKnowledge ||
            profile == PixProfile.Frame && tool is >= PixTool.OpenFrameRenderFlow and <= PixTool.RenderFrameRenderFlowDiagram;
    }

    internal static bool IsFlowCall(JsonObject call) => call["arguments"]?["flowId"] != null || call["arguments"]?["findingKey"] != null ||
        call["name"]?.ToString().Contains("frame_render_flow", StringComparison.Ordinal) == true;

    private static readonly Dictionary<string, PixTool> ToolNames = Enum.GetValues<PixTool>().ToDictionary(
        tool => "pix_" + JsonNamingPolicy.SnakeCaseLower.ConvertName(tool.ToString()), StringComparer.Ordinal);
    private static readonly JsonObject Definitions = ReadDefinitions();
    private static readonly Dictionary<string, JsonObject> Schemas = Definitions["tools"]!.AsArray().OfType<JsonObject>()
        .ToDictionary(tool => tool["name"]!.GetValue<string>(), tool => tool["inputSchema"]!.AsObject(), StringComparer.Ordinal);

    internal static JsonObject ToolList(PixProfile profile = PixProfile.Full)
    {
        var result = (JsonObject)Definitions.DeepClone();
        var tools = result["tools"]!.AsArray();
        for (int i = tools.Count - 1; i >= 0; i--)
        {
            var item = tools[i]!;
            if (!Allowed(ToolNames[item["name"]!.ToString()], profile))
            {
                tools.RemoveAt(i);
                continue;
            }
            if (profile is PixProfile.Research or PixProfile.Live)
            {
                var props = item["inputSchema"]!["properties"]!.AsObject();
                props.Remove("flowId");
                props.Remove("findingKey");
            }
        }
        return result;
    }

    private static JsonObject ReadDefinitions()
    {
        var result = JsonNode.Parse("""
        {"tools":[
          {"name":"pix_get_context","description":"Read the frozen PIX selection, available GPU queues and replay status for this turn.","inputSchema":{"type":"object","properties":{},"additionalProperties":false}},
          {"name":"pix_list_events","description":"Page native rows on one GPU queue using nextIndex. Use replayGlobalId for citations and queue with index to inspect rows sharing a Global ID.","inputSchema":{"type":"object","properties":{"queue":{"type":"integer","minimum":0},"startIndex":{"type":"integer","minimum":0},"count":{"type":"integer","minimum":1,"maximum":64}},"required":["queue"],"additionalProperties":false}},
          {"name":"pix_get_frame_outline","description":"Page a read-only native outline on one GPU queue. Published diagram labels are available separately in stages.","inputSchema":{"type":"object","properties":{"queue":{"type":"integer","minimum":0},"offset":{"type":"integer","minimum":0},"count":{"type":"integer","minimum":1,"maximum":64,"default":32}},"required":["queue"],"additionalProperties":false}},
          {"name":"pix_open_frame_render_flow","description":"Show the saved PIX flow. generate is a compatibility alias for pix_prepare_frame_render_flow.","inputSchema":{"type":"object","properties":{"action":{"type":"string","enum":["show","generate"]}},"required":["action"],"additionalProperties":false}},
          {"name":"pix_prepare_frame_render_flow","description":"Prepare the current native frame workflow or return its usable checkpoint. Set reanalyze for a fresh assessment. Read all candidates, then trace the actual Present through its producers. If a validated revision is returned, use its review before publishing.","inputSchema":{"type":"object","properties":{"reanalyze":{"type":"boolean"}},"additionalProperties":false}},
          {"name":"pix_get_frame_render_flow","description":"Page native candidates, actions, stages, replay gaps, semantic review findings, missing coverage ranges, or retained texture evidence using nextOffset. Candidate bounds define coverage, including Copy, Resolve and Present. Read actions when a boundary needs clarification. The evidence section provides evidenceIds for reuse. Use section=validation to wait briefly and read the current validation progress or result.","inputSchema":{"type":"object","properties":{"flowId":{"type":"string","pattern":"^[a-f0-9]{32}$"},"section":{"type":"string","enum":["actions","candidates","stages","quality","evidence","review","review-groups","audit","coverage","cards","card-media","validation"]},"queue":{"type":"integer","minimum":0},"offset":{"type":"integer","minimum":0},"count":{"type":"integer","minimum":1,"maximum":64}},"additionalProperties":false,"required":["flowId"]}},
          {"name":"pix_inspect_frame_render_stage","description":"Save exact PIX read/write bindings and output attachments. Supply index for one event (paged full detail), or indices for a short batch of representative action rows in the same queue (compact outputs and Shader fingerprints).","inputSchema":{"type":"object","properties":{"flowId":{"type":"string","pattern":"^[a-f0-9]{32}$"},"queue":{"type":"integer","minimum":0},"index":{"type":"integer","minimum":0},"indices":{"type":"array","minItems":1,"maxItems":8,"items":{"type":"integer","minimum":0}},"globalId":{"type":"integer","minimum":0},"offset":{"type":"integer","minimum":0}},"required":["flowId","queue"],"oneOf":[{"required":["index"]},{"required":["indices"]}],"additionalProperties":false}},
          {"name":"pix_validate_frame_render_flow","description":"Start validation of a frame-flow draft. If state is running, poll pix_get_frame_render_flow with section=validation until validated or failed. Submit the proposal once. Pass proposal {title,summary,outcome?,stages:[{queue,firstIndex,lastIndex,title,summary,technical?,gap?,evidence:[row],steps?:[{index,title,calculation,source,anchor?}],images?:[{evidenceId,title?,description?,presentation?,compareWith?,channels?:[{channel,label,description,evidenceIndex,anchor,evidenceQueue?}]}],algorithm?:{inputs:[{index,resourceId,slot,purpose,use?}],outputs:[{index,resourceId,slot,purpose,use?}],omissions?:[{index,resourceId,slot,reason,anchor}]}}],links?:[{fromQueue,fromIndex,toQueue,toIndex,resourceId,toResourceId?}]}. To revise fields in selected stages supply baseRevision and stageUpdates keyed by zero-based ordinal, plus links to replace or addLinks to append verified edge proposals. Page section=review. Evidence sources are api, pipeline, shader or preview. Mark known external inputs or terminal Present explicitly. Unproved links become actionable review gaps. After machineComplete, page section=cards and section=card-media (the actual preview images in row-major order), then submit baseRevision and cardReviews [{ordinal,conclusion,evidenceIndex,visibleText,evidenceQuote}] for each inspected visible card. Correct deficient cards through stageUpdates. Each edit requires fresh review.","inputSchema":{"type":"object","properties":{"flowId":{"type":"string","pattern":"^[a-f0-9]{32}$"},"proposal":{"type":"object"},"baseRevision":{"type":"string","pattern":"^[a-f0-9]{32}$"},"stageUpdates":{"type":"object"},"addLinks":{"type":"array","maxItems":128,"items":{"type":"object"}},"cardReviews":{"type":"array","minItems":1,"maxItems":64,"items":{"type":"object"}},"links":{"type":"array","maxItems":128,"items":{"type":"object"}}},"required":["flowId"],"oneOf":[{"required":["proposal"]},{"required":["baseRevision","stageUpdates"]},{"required":["baseRevision","cardReviews"]}],"additionalProperties":false}},
          {"name":"pix_publish_frame_render_flow","description":"Only for an explicit whole-frame diagram request. Publish a validated revision and open the native PIX Frame Flow tab. A structurally valid revision with verified media and links can be saved and opened as incomplete. Check analysisComplete separately from coverageComplete, persisted, and windowOpened. Invalid or stale evidence must be repaired before publication.","inputSchema":{"type":"object","properties":{"flowId":{"type":"string","pattern":"^[a-f0-9]{32}$"},"revisionId":{"type":"string","pattern":"^[a-f0-9]{32}$"},"scope":{"type":"string","enum":["frame"]}},"additionalProperties":false,"required":["flowId","revisionId","scope"]}},
          {"name":"pix_render_frame_render_flow_diagram","description":"Export the published frame flow using the managed PIX export store. The default view=overview uses representative images and summarizes auxiliary events; view=full includes all stages and technical evidence. PNG paginates. SVG kinds are pass-overview, resource-flow and pipeline-stage (supply globalId for the single-event SVG, which always uses full). Poll with jobId.","inputSchema":{"type":"object","properties":{"kind":{"type":"string","enum":["png","pass-overview","resource-flow","pipeline-stage"]},"view":{"type":"string","enum":["overview","full"]},"globalId":{"type":"integer","minimum":0},"jobId":{"type":"string","pattern":"^[a-f0-9]{32}$"}},"additionalProperties":false}},
          {"name":"pix_get_event","description":"Read a native row by queue and index, a replay event by globalId, or the frozen selection. When combined, the Global ID must belong to the row. Bindings and citations require an exact replay mapping. Use nextOffset to page bindings.","inputSchema":{"type":"object","properties":{"globalId":{"type":"integer","minimum":0},"queue":{"type":"integer","minimum":0},"index":{"type":"integer","minimum":0},"offset":{"type":"integer","minimum":0}},"dependentRequired":{"queue":["index"],"index":["queue"]},"additionalProperties":false}},
          {"name":"pix_get_resource_history","description":"Read recorded accesses for a resource bound at the anchor Global ID. Resource IDs are decimal strings. Omit globalId and resourceId for the frozen texture. Follow nextOffset with the same filters. Use replayGlobalId for citations. Cross-queue ordering requires sync evidence. For before/after the anchor is its exact queue/index and ordering is queue-local. Pass flowId to retain resource history evidence for validating transfers.","inputSchema":{"type":"object","properties":{"globalId":{"type":"integer","minimum":0},"resourceId":{"type":"string","pattern":"^[0-9]+$"},"queue":{"type":"integer","minimum":0},"access":{"type":"string","enum":["Clear","Barrier","Read","Write","ReadWrite"]},"offset":{"type":"integer","minimum":0},"flowId":{"type":"string","pattern":"^[a-f0-9]{32}$"},"direction":{"type":"string","enum":["all","before","after"]},"order":{"type":"string","enum":["execution","nearest"]},"anchorQueue":{"type":"integer","minimum":0,"maximum":4294967295},"anchorIndex":{"type":"integer","minimum":0}},"additionalProperties":false,"dependentRequired":{"anchorQueue":["anchorIndex"],"anchorIndex":["anchorQueue"]}}},
          {"name":"pix_get_shader","description":"Read the bound Shader. Auto prefers captured source then IL. Follow nextOffset with the same representation. Pass flowId to retain the exact event as frame-analysis evidence.","inputSchema":{"type":"object","properties":{"globalId":{"type":"integer","minimum":0},"stage":{"type":"string","description":"Stage from pix_get_event, e.g. PS, VS, CS or PIX_STAGE_PS."},"representation":{"type":"string","enum":["auto","source","il"],"default":"auto"},"flowId":{"type":"string","pattern":"^[a-f0-9]{32}$"},"offset":{"type":"integer","minimum":0},"queue":{"type":"integer","minimum":0},"index":{"type":"integer","minimum":0}},"required":["stage"],"additionalProperties":false,"dependentRequired":{"queue":["index"],"index":["queue"]}}},
          {"name":"pix_list_skills","description":"List workflows built into PIX for event, resource and Shader analysis.","inputSchema":{"type":"object","properties":{},"additionalProperties":false}},
          {"name":"pix_load_skill","description":"Read a PIX Skill or one of its reference pages. Use the IDs returned by pix_list_skills.","inputSchema":{"type":"object","properties":{"id":{"type":"string"},"reference":{"type":"string"}},"required":["id"],"additionalProperties":false}},
          {"name":"pix_list_capabilities","description":"Discover the tools, inputs and skill workflows available to PIX AI Chat.","inputSchema":{"type":"object","properties":{},"additionalProperties":false}},
          {"name":"pix_get_pixel_history","description":"Read PIX pixel modifications at a bound texture and exact replay event. Get the texture resourceId and slot from pix_get_event. Result includes native before/after bits and kill reason. Use nextOffset for the same request.","inputSchema":{"type":"object","properties":{"globalId":{"type":"integer","minimum":0},"resourceId":{"type":"string","pattern":"^[0-9]+$"},"slot":{"type":"string"},"x":{"type":"integer","minimum":0},"y":{"type":"integer","minimum":0},"mip":{"type":"integer","minimum":0},"slice":{"type":"integer","minimum":0},"depth":{"type":"integer","minimum":0},"sample":{"type":"integer","minimum":0},"offset":{"type":"integer","minimum":0}},"required":["x","y"],"additionalProperties":false}},
          {"name":"pix_get_texture_evidence","description":"Render a bound texture at an exact PIX replay event to PNG. Returns an attachment ID for pix-view. Omit parameters to use the frozen texture selection. For a frame diagram pass flowId and the exact globalId, queue, index, resourceId and slot. The tool returns evidenceId with subresource, display mapping and SHA-256. Use delivery=inline to inspect selected previews in the chat.","inputSchema":{"type":"object","properties":{"globalId":{"type":"integer","minimum":0},"resourceId":{"type":"string","pattern":"^[0-9]+$"},"slot":{"type":"string"},"mip":{"type":"integer","minimum":0},"slice":{"type":"integer","minimum":0},"depth":{"type":"integer","minimum":0},"sample":{"type":"integer","minimum":0},"flowId":{"type":"string","pattern":"^[a-f0-9]{32}$"},"queue":{"type":"integer","minimum":0},"index":{"type":"integer","minimum":0},"channel":{"type":"string","enum":["rgba","rg","ba","r","g","b","a","depth"]},"range":{"type":"string","enum":["auto","unit"]},"delivery":{"type":"string","enum":["managed","inline"]}},"additionalProperties":false,"dependentRequired":{"queue":["index"],"index":["queue"]}}},
          {"name":"pix_get_pixel","description":"Read the native texel value at an exact event and bound texture view. Coordinates use the selected mip's pixel grid.","inputSchema":{"type":"object","properties":{"globalId":{"type":"integer","minimum":0},"resourceId":{"type":"string","pattern":"^[0-9]+$"},"slot":{"type":"string"},"x":{"type":"integer","minimum":0},"y":{"type":"integer","minimum":0},"mip":{"type":"integer","minimum":0},"slice":{"type":"integer","minimum":0},"depth":{"type":"integer","minimum":0},"sample":{"type":"integer","minimum":0}},"required":["x","y"],"additionalProperties":false}},
          {"name":"pix_get_buffer_data","description":"Read a bounded byte range of a buffer binding at an exact event. Use resourceId and slot from pix_get_event. Byte offsets are relative to the bound view. Returns Base64 and byte range coverage.","inputSchema":{"type":"object","properties":{"globalId":{"type":"integer","minimum":0},"resourceId":{"type":"string","pattern":"^[0-9]+$"},"slot":{"type":"string"},"byteOffset":{"type":"string","pattern":"^[0-9]+$"},"byteCount":{"type":"integer","minimum":1,"maximum":4096}},"required":["resourceId","slot"],"additionalProperties":false}},
          {"name":"pix_export_resource","description":"Export a PIX replay resource to the managed folder. Use png-native for a native importable PNG, dds for native DDS evidence and png for an on-screen preview. Buffer writes bound bytes, shader writes source, IL or bytecode, and mesh writes a triangle-list GLB with readable IA attributes.","inputSchema":{"type":"object","properties":{"meshLayout":{"type":"string","enum":["standard","ue-local"],"description":"Use ue-local for a confirmed Unreal Local Vertex Factory."},"kind":{"type":"string","enum":["texture","buffer","shader","mesh"]},"globalId":{"type":"integer","minimum":0},"resourceId":{"type":"string","pattern":"^[0-9]+$"},"slot":{"type":"string"},"stage":{"type":"string"},"representation":{"type":"string","enum":["auto","source","il","binary"]},"textureFormat":{"type":"string","enum":["png","png-native","dds"]},"mip":{"type":"integer","minimum":0},"slice":{"type":"integer","minimum":0},"depth":{"type":"integer","minimum":0},"sample":{"type":"integer","minimum":0}},"required":["kind"],"additionalProperties":false}},
          {"name":"pix_get_export_status","description":"Verify an existing PIX export receipt and its artifact bytes for this capture. Use the exact job ID returned by pix_export_resource.","inputSchema":{"type":"object","properties":{"jobId":{"type":"string","pattern":"^[A-F0-9]{64}$"}},"required":["jobId"],"additionalProperties":false}},
          {"name":"pix_get_pipeline_state","description":"Read exact event bindings and matching native PSO state when available. Includes IA bindings, input layout, graphics rasterizer/depth descriptors, and outputs. Dynamic state can require separate event evidence.","inputSchema":{"type":"object","properties":{"globalId":{"type":"integer","minimum":0},"offset":{"type":"integer","minimum":0}},"additionalProperties":false}},
          {"name":"pix_get_constant_buffer","description":"Read live 32-bit constant-buffer values from an exact CBV and byte offset. Supply a scalar interpretation only after checking Shader code or layout evidence. Root constants and inferred member layouts require other evidence.","inputSchema":{"type":"object","properties":{"globalId":{"type":"integer","minimum":0},"resourceId":{"type":"string","pattern":"^[0-9]+$"},"slot":{"type":"string"},"byteOffset":{"type":"integer","minimum":0},"wordCount":{"type":"integer","minimum":1,"maximum":64},"scalarType":{"type":"string","enum":["uint32","int32","float32"]}},"required":["resourceId","slot"],"additionalProperties":false}},
          {"name":"pix_get_project","description":"Report the project selected by the user in PIX and the current asset snapshot ID.","inputSchema":{"type":"object","properties":{},"additionalProperties":false}},
          {"name":"pix_index_project_assets","description":"Build a bounded inventory of assets in the PIX-selected project. Use the projectId from pix_get_project. The snapshot stores relative paths and metadata.","inputSchema":{"type":"object","properties":{"projectId":{"type":"string","pattern":"^[A-F0-9]{64}$"}},"required":["projectId"],"additionalProperties":false}},
          {"name":"pix_query_project_assets","description":"Search a fixed project asset snapshot by relative path or file extension and page through matches.","inputSchema":{"type":"object","properties":{"projectId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"snapshotId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"query":{"type":"string"},"extension":{"type":"string"},"offset":{"type":"integer","minimum":0},"count":{"type":"integer","minimum":1,"maximum":64}},"required":["projectId","snapshotId"],"additionalProperties":false}},
          {"name":"pix_get_shader_metadata","description":"Read PIX native Shader bytecode identity, compilation profile, root signature hash and recorded resource-use mappings. The recorded bindings are independent evidence from source/IL.","inputSchema":{"type":"object","properties":{"globalId":{"type":"integer","minimum":0},"stage":{"type":"string"},"queue":{"type":"integer","minimum":0},"index":{"type":"integer","minimum":0}},"required":["stage"],"additionalProperties":false,"dependentRequired":{"queue":["index"],"index":["queue"]}}},
          {"name":"pix_prepare_shader_workspace","description":"Save a self-contained HLSL draft for an exact PIX DXBC SM5 binding. Use captured source or an explicitly supplied draft. Returns the pinned capture, original bytecode hash and draft job ID.","inputSchema":{"type":"object","properties":{"globalId":{"type":"integer","minimum":0},"stage":{"type":"string"},"entryPoint":{"type":"string","maxLength":128},"source":{"type":"string","maxLength":16000}},"required":["stage"],"additionalProperties":false}},
          {"name":"pix_compile_shader_workspace","description":"For an open workspace, supply workspaceId and revision to queue DXBC or DXIL compilation and interface validation. Poll pix_get_shader_workspace_job. The legacy DXBC draft call still accepts jobId.","inputSchema":{"type":"object","properties":{"jobId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"workspaceId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"revision":{"type":"string","pattern":"^[A-F0-9]{64}$"}},"oneOf":[{"required":["jobId"]},{"required":["workspaceId","revision"]}],"additionalProperties":false}},
          {"name":"pix_open_shader_workspace","description":"Open the exact Shader bound to the selected native PIX event. For ambiguous Global IDs require queue and index. Set show to open the Shader Workbench.","inputSchema":{"type":"object","properties":{"globalId":{"type":"integer","minimum":0},"queue":{"type":"integer","minimum":0},"index":{"type":"integer","minimum":0},"stage":{"type":"string","maxLength":32},"show":{"type":"boolean"}},"required":["stage"],"additionalProperties":false,"dependentRequired":{"queue":["index"],"index":["queue"]}}},
          {"name":"pix_get_shader_workspace","description":"Read workbench status, paged source/IL, calculation outline, flow, bindings, Shader uses or RT snapshots.","inputSchema":{"type":"object","properties":{"workspaceId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"section":{"type":"string","enum":["status","source","il","outline","flow","bindings","uses","snapshots"]},"offset":{"type":"integer","minimum":0}},"required":["workspaceId"],"additionalProperties":false}},
          {"name":"pix_recover_shader_workspace","description":"Queue HLSL recovery for the exact captured DXIL. Pass the existing revision only if explicitly replacing that draft. Poll the returned job ID.","inputSchema":{"type":"object","properties":{"workspaceId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"revision":{"type":"string","pattern":"^[A-F0-9]{64}$"}},"required":["workspaceId"],"additionalProperties":false}},
          {"name":"pix_write_shader_workspace","description":"Save a complete HLSL draft for the expected current revision. Omit revision only when there is no saved source. This does not change replay.","inputSchema":{"type":"object","properties":{"workspaceId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"revision":{"type":"string","pattern":"^[A-F0-9]{64}$"},"source":{"type":"string","maxLength":64000}},"required":["workspaceId","source"],"additionalProperties":false}},
          {"name":"pix_publish_shader_workspace_review","description":"Publish a source-bound summary and binding aliases in the Shader Workbench. Review is {summary, sections?: [{function, title, summary}], aliases?: [{slot, resourceId, name, evidence}]}.","inputSchema":{"type":"object","properties":{"workspaceId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"revision":{"type":"string","pattern":"^[A-F0-9]{64}$"},"review":{"type":"object"}},"required":["workspaceId","revision","review"],"additionalProperties":false}},
          {"name":"pix_apply_shader_candidate","description":"Queue verified replay replacement when requested by the user. PIX presents the affected scope for confirmation. Poll the returned job ID.","inputSchema":{"type":"object","properties":{"workspaceId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"revision":{"type":"string","pattern":"^[A-F0-9]{64}$"},"candidateId":{"type":"string","pattern":"^[A-F0-9]{64}$"}},"required":["workspaceId","revision","candidateId"],"additionalProperties":false}},
          {"name":"pix_restore_shader_replay","description":"Queue restore of an explicitly requested Shader edit or RT preview. Scope preview restores the state before debugging.","inputSchema":{"type":"object","properties":{"workspaceId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"scope":{"type":"string","enum":["preview","original"]}},"required":["workspaceId","scope"],"additionalProperties":false}},
          {"name":"pix_get_shader_workspace_job","description":"Read the current workbench job, including evidence or the concrete reason a replay change failed.","inputSchema":{"type":"object","properties":{"jobId":{"type":"string","pattern":"^[a-f0-9]{32}$"}},"required":["jobId"],"additionalProperties":false}},
          {"name":"pix_set_shader_workspace_watch","description":"Start, stop or inspect the external HLSL editor watch. Saving compiles the draft. Auto-apply follows the PIX workbench setting.","inputSchema":{"type":"object","properties":{"workspaceId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"action":{"type":"string","enum":["start","stop","status"]}},"required":["workspaceId","action"],"additionalProperties":false}},
          {"name":"pix_shader_rt_preview","description":"Queue output of a selected source value to the confirmed PIX PS output slot. Submit its text range relative to the entire source revision.","inputSchema":{"type":"object","properties":{"workspaceId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"revision":{"type":"string","pattern":"^[A-F0-9]{64}$"},"offset":{"type":"integer","minimum":0},"length":{"type":"integer","minimum":1,"maximum":256},"slot":{"type":"integer","minimum":0,"maximum":7}},"required":["workspaceId","revision","offset","length","slot"],"additionalProperties":false}},
          {"name":"pix_shader_debug_snapshot","description":"Save the current RT preview, list saved snapshots or open a verified snapshot in PIX without changing the replay.","inputSchema":{"type":"object","properties":{"workspaceId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"action":{"type":"string","enum":["save","list","open"]},"snapshotId":{"type":"string","pattern":"^[A-F0-9]{64}$"}},"required":["workspaceId","action"],"additionalProperties":false}},
          {"name":"pix_get_mesh_input","description":"Read PIX native input-assembler mesh metadata for an exact draw. Includes vertex streams, index data identity, position layout and primitive topology.","inputSchema":{"type":"object","properties":{"meshLayout":{"type":"string","enum":["standard","ue-local"],"description":"Use ue-local for a confirmed Unreal Local Vertex Factory."},"globalId":{"type":"integer","minimum":0}},"additionalProperties":false}},
          {"name":"pix_get_event_timing","description":"Read the timing values PIX has already collected for an exact event and active replay modification. Collection is controlled by PIX.","inputSchema":{"type":"object","properties":{"globalId":{"type":"integer","minimum":0}},"additionalProperties":false}},
          {"name":"pix_get_debug_messages","description":"Page detected capture warnings and SDK messages already available in the PIX document.","inputSchema":{"type":"object","properties":{"offset":{"type":"integer","minimum":0},"count":{"type":"integer","minimum":1,"maximum":64}},"additionalProperties":false}},
          {"name":"pix_deliver_project_export","description":"When requested by the user, place a verified PIX export and its manifest into the selected project's editor-specific source folder. Returns a project-relative receipt. Editor import status requires separate observation.","inputSchema":{"type":"object","properties":{"projectId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"jobId":{"type":"string","pattern":"^[A-F0-9]{64}$"}},"required":["projectId","jobId"],"additionalProperties":false}},
          {"name":"pix_get_project_delivery","description":"Verify that an export and its manifest are already present in the selected project. Use before retrying an interrupted delivery.","inputSchema":{"type":"object","properties":{"projectId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"jobId":{"type":"string","pattern":"^[A-F0-9]{64}$"}},"required":["projectId","jobId"],"additionalProperties":false}},
          {"name":"pix_list_gpu_counters","description":"Page GPU counters the current PIX device exposes. A listed counter may still require collection in PIX.","inputSchema":{"type":"object","properties":{"offset":{"type":"integer","minimum":0},"count":{"type":"integer","minimum":1,"maximum":64}},"additionalProperties":false}},
          {"name":"pix_get_event_counter","description":"Read an already-collected GPU counter at an exact event. Use a counterId from pix_list_gpu_counters.","inputSchema":{"type":"object","properties":{"globalId":{"type":"integer","minimum":0},"counterId":{"type":"integer","minimum":0,"maximum":4294967295}},"required":["counterId"],"additionalProperties":false}},
          {"name":"pix_get_shader_debug_session","description":"Read the location and invocation of the active native PIX Shader debugger. The user starts the session in PIX.","inputSchema":{"type":"object","properties":{},"additionalProperties":false}},
          {"name":"pix_step_shader_debug_session","description":"When the user explicitly asks to step, move the active PIX debugger by one step. Supply the current Global ID, instructionOffset and invocation from pix_get_shader_debug_session.","inputSchema":{"type":"object","properties":{"globalId":{"type":"integer","minimum":0},"instructionOffset":{"type":"string","pattern":"^[0-9]+$"},"invocation":{"type":"string"},"direction":{"type":"string","enum":["in","over","out","back"]}},"required":["globalId","instructionOffset","invocation","direction"],"additionalProperties":false}},
          {"name":"pix_find_event_bindings","description":"Find uses of a capture-local resource or Shader resource ID in Draw and Dispatch rows on a D3D12 queue. Continue with nextIndex on the same queue.","inputSchema":{"type":"object","properties":{"queue":{"type":"integer","minimum":0},"resourceId":{"type":"string","pattern":"^[0-9]+$"},"stage":{"type":"string","maxLength":32},"startIndex":{"type":"integer","minimum":0},"count":{"type":"integer","minimum":1,"maximum":128}},"required":["queue","resourceId"],"additionalProperties":false}},
          {"name":"pix_list_queue_sync","description":"Page native D3D12 queue Signal and Wait evidence, including captured fence object IDs and values. Query producer and consumer queues independently. Row order is local to each queue.","inputSchema":{"type":"object","properties":{"queue":{"type":"integer","minimum":0},"fenceId":{"type":"string","pattern":"^[0-9]+$"},"startIndex":{"type":"integer","minimum":0},"count":{"type":"integer","minimum":1,"maximum":4096}},"required":["queue"],"additionalProperties":false}},
          {"name":"pix_compile_dxil_candidate","description":"Compile self-contained HLSL for an exact captured DXIL SM6 Shader with recorded DXC arguments. Returns diagnostics and a candidate export, without applying it to PIX.","inputSchema":{"type":"object","properties":{"globalId":{"type":"integer","minimum":0},"stage":{"type":"string","maxLength":32},"source":{"type":"string","maxLength":64000}},"required":["stage"],"additionalProperties":false}},
          {"name":"pix_create_restoration_bundle","description":"Assemble export receipts from the current capture and replay version into a UE restoration bundle. Include each requested mesh, texture, constant buffer and HDR reference by export ID, and record unavailable evidence.","inputSchema":{"type":"object","properties":{"exportIds":{"type":"array","minItems":1,"maxItems":128,"items":{"type":"string","pattern":"^[A-F0-9]{64}$"}},"missing":{"type":"array","maxItems":64,"items":{"type":"string","maxLength":500}}},"required":["exportIds"],"additionalProperties":false}},
          {"name":"pix_inspect_unreal_project","description":"Resolve the PIX-selected .uproject and its associated Editor. static reads installed capabilities; probe starts an asynchronous UE D3D12 capability job.","inputSchema":{"type":"object","properties":{"projectId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"mode":{"type":"string","enum":["static","probe"]}},"required":["projectId"],"additionalProperties":false}},
          {"name":"pix_run_unreal_python","description":"When this PIX chat has an active UE Python grant, queue Python in the bound running Unreal Editor. Set result to a small JSON value and explicitly save only assets requested by the user. Poll pix_get_unreal_job. Check UE state before retrying an unconfirmed write.","inputSchema":{"type":"object","properties":{"projectId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"purpose":{"type":"string","maxLength":400},"code":{"type":"string","maxLength":32768}},"required":["projectId","purpose","code"],"additionalProperties":false}},
          {"name":"pix_query_unreal_editor","description":"Query the bound live editor. capabilities returns actual UE APIs plus input contracts for available edit operations. level and actors return the active saved level and actor/resource paths. material, blueprint and sequence take a /Game asset package in target. Actor listings support query, offset and count.","inputSchema":{"type":"object","properties":{"projectId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"section":{"type":"string","enum":["capabilities","level","actors","material","blueprint","sequence"]},"target":{"type":"string","maxLength":320},"query":{"type":"string","maxLength":120},"offset":{"type":"integer","minimum":0},"count":{"type":"integer","minimum":1,"maximum":32}},"required":["projectId","section"],"additionalProperties":false}},
          {"name":"pix_edit_unreal_editor","description":"Use an operation and structured parameters advertised by pix_query_unreal_editor capabilities. Call preview first, then apply with its previewToken and the identical arguments when the user requests the edit. Use save_packages to compile and save the exact package paths returned by edits. Poll pix_get_unreal_job for apply results and readback.","inputSchema":{"type":"object","properties":{"projectId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"mode":{"type":"string","enum":["preview","apply"]},"operation":{"type":"string","maxLength":48},"parameters":{"type":"object"},"previewToken":{"type":"string","pattern":"^[A-F0-9]{64}$"}},"required":["projectId","mode","operation","parameters"],"additionalProperties":false}},
          {"name":"pix_inspect_unreal_level_materials","description":"Read the mesh material slots, parent materials and effective Subsurface Profile in a saved level of the open, bound UE project. Use a /Game package path without an extension. Filter by mesh, actor, material or profile name and page with nextOffset. Does not switch the active level.","inputSchema":{"type":"object","properties":{"projectId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"level":{"type":"string","pattern":"^/Game/(?:[\\p{L}\\p{N}_]+/)*[\\p{L}\\p{N}_]+$","maxLength":220},"query":{"type":"string","maxLength":120},"offset":{"type":"integer","minimum":0},"count":{"type":"integer","minimum":1,"maximum":32}},"required":["projectId","level"],"additionalProperties":false}},
          {"name":"pix_copy_unreal_level_materials","description":"Preview or queue a copy of a saved UE level and explicitly selected Material, MaterialInstanceConstant and SubsurfaceProfile packages. Copies into a new /Game package path and rebinds matching mesh slots, parents and profiles on the copies. Other assets are shared. Use mode=preview to review the plan, and mode=apply only when the user requests the write. Poll pix_get_unreal_job with the returned ID. Do not retry an unconfirmed write before checking the destination.","inputSchema":{"type":"object","properties":{"projectId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"level":{"type":"string","pattern":"^/Game/(?:[\\p{L}\\p{N}_]+/)*[\\p{L}\\p{N}_]+$","maxLength":220},"destinationLevel":{"type":"string","pattern":"^/Game/(?:[\\p{L}\\p{N}_]+/)+[\\p{L}\\p{N}_]+$","maxLength":220},"assets":{"type":"array","minItems":1,"maxItems":16,"items":{"type":"string","pattern":"^/Game/(?:[\\p{L}\\p{N}_]+/)*[\\p{L}\\p{N}_]+$","maxLength":220}},"mode":{"type":"string","enum":["preview","apply"]}},"required":["projectId","level","destinationLevel","assets","mode"],"additionalProperties":false}},
          {"name":"pix_get_unreal_recipe","description":"Get the recipe schema for editable UE restoration from a verified PIX capture bundle.","inputSchema":{"type":"object","properties":{},"additionalProperties":false}},
          {"name":"pix_submit_unreal_restoration","description":"When requested, queue an editable Unreal restoration from a PIX bundle in the selected project. Read pix_get_unreal_recipe first.","inputSchema":{"type":"object","properties":{"projectId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"bundleId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"recipe":{"type":"object"}},"required":["projectId","bundleId","recipe"],"additionalProperties":false}},
          {"name":"pix_compare_unreal_render","description":"Queue an offscreen render from a saved UE level and camera and compare pixels against a verified native texture export from the current PIX replay. Select a matching stage: display-srgb requires confirmed SDR display encoding (8-bit or 16-bit native PNG, including R10 expanded to 16 bits; never infer encoding from bit depth), scene-linear or final-linear uses RGBA16F, RGBA32F or R11G11B10_FLOAT DDS. Supply the reference's stage, view, color and temporal alignment in referenceContext. Optional region is [x,y,width,height] in full-resolution pixels. PIX waits for submitted jobs and resumes the task with the receipt.","inputSchema":{"type":"object","properties":{"projectId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"referenceExportId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"level":{"type":"string","pattern":"^/Game/(?:[\\p{L}\\p{N}_]+/)*[\\p{L}\\p{N}_]+$","maxLength":220},"camera":{"type":"string","maxLength":240,"description":"Exact camera actor name, label or path. May be omitted when the level has exactly one camera."},"stage":{"type":"string","enum":["display-srgb","scene-linear","final-linear"]},"referenceContext":{"type":"string","maxLength":600,"description":"Record the reference pass, matching camera/framing, RGB color space/display transform and temporal state. Mention any unverified alignment; comparison measures differences without declaring equivalence."},"region":{"type":"array","minItems":4,"maxItems":4,"items":{"type":"integer","minimum":0,"maximum":8192}},"exposureBiasTenths":{"type":"integer","minimum":-160,"maximum":160},"warmupCaptures":{"type":"integer","minimum":0,"maximum":16}},"required":["projectId","referenceExportId","level","stage","referenceContext"],"additionalProperties":false}},
          {"name":"pix_get_unreal_job","description":"Read a persistent Unreal job receipt in the selected project. For a completed comparison, optionally request the reference, render or difference preview image.","inputSchema":{"type":"object","properties":{"projectId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"jobId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"image":{"type":"string","enum":["reference","render","difference"]}},"required":["projectId","jobId"],"additionalProperties":false}},
          {"name":"pix_cancel_unreal_job","description":"When requested, cancel an active workbench-owned Unreal job for the selected project.","inputSchema":{"type":"object","properties":{"projectId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"jobId":{"type":"string","pattern":"^[A-F0-9]{64}$"}},"required":["projectId","jobId"],"additionalProperties":false}},
          {"name":"pix_render_unreal_restoration","description":"Queue a new render from the saved level and camera of a completed Unreal restoration job.","inputSchema":{"type":"object","properties":{"projectId":{"type":"string","pattern":"^[A-F0-9]{64}$"},"jobId":{"type":"string","pattern":"^[A-F0-9]{64}$"}},"required":["projectId","jobId"],"additionalProperties":false}}
        ]}
        """)!.AsObject();
        using var stream = typeof(PixMcpProtocol).Assembly.GetManifestResourceStream("PixResearch/ResearchTools.json")
            ?? throw new InvalidOperationException("缺少 PIX 研究工具清单。");
        foreach (var item in JsonNode.Parse(stream)!.AsArray())
            result["tools"]!.AsArray().Add(item!.DeepClone());
        foreach (var tool in result["tools"]!.AsArray().OfType<JsonObject>())
        {
            if (tool["name"]!.ToString() is "pix_inspect_frame_render_stage" or "pix_get_event" or "pix_get_pipeline_state" or
                "pix_find_event_bindings" or "pix_get_shader" or "pix_get_shader_metadata" or "pix_get_resource_history" or
                "pix_list_queue_sync" or "pix_get_texture_evidence" or "pix_get_pixel_history" or "pix_get_buffer_data" or "pix_get_pixel" or "pix_get_constant_buffer")
                tool["inputSchema"]!["properties"]!["findingKey"] = new JsonObject { ["type"] = "string", ["maxLength"] = 300,
                    ["description"] = "Issue key from the current frame-flow review when gathering evidence for that finding." };
            tool["annotations"] = new JsonObject
            {
                ["readOnlyHint"] = tool["name"]!.GetValue<string>() is not ("pix_export_resource" or "pix_index_project_assets"
                    or "pix_open_shader_workspace" or "pix_recover_shader_workspace" or "pix_write_shader_workspace"
                    or "pix_publish_shader_workspace_review" or "pix_apply_shader_candidate" or "pix_restore_shader_replay"
                    or "pix_set_shader_workspace_watch" or "pix_shader_rt_preview" or "pix_shader_debug_snapshot"
                    or "pix_prepare_shader_workspace" or "pix_compile_shader_workspace" or "pix_deliver_project_export" or "pix_step_shader_debug_session"
                    or "pix_compile_dxil_candidate" or "pix_create_restoration_bundle" or "pix_inspect_unreal_project"
                    or "pix_submit_unreal_restoration" or "pix_cancel_unreal_job" or "pix_render_unreal_restoration" or "pix_copy_unreal_level_materials" or "pix_compare_unreal_render"
                    or "pix_run_unreal_python" or "pix_edit_unreal_editor"
                    or "pix_prepare_frame_render_flow" or "pix_validate_frame_render_flow" or "pix_publish_frame_render_flow"
                    or "pix_open_frame_render_flow" or "pix_render_frame_render_flow_diagram"),
                ["destructiveHint"] = false, ["openWorldHint"] = false,
                ["idempotentHint"] = tool["name"]!.GetValue<string>() is not ("pix_step_shader_debug_session"
                    or "pix_apply_shader_candidate" or "pix_restore_shader_replay" or "pix_shader_rt_preview"
                    or "pix_inspect_unreal_project" or "pix_submit_unreal_restoration" or "pix_render_unreal_restoration" or "pix_copy_unreal_level_materials" or "pix_compare_unreal_render"
                    or "pix_run_unreal_python" or "pix_edit_unreal_editor"),
            };
        }
        if (!ToolNames.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(result["tools"]!.AsArray().Select(tool => tool!["name"]!.GetValue<string>())))
            throw new InvalidOperationException("PIX MCP tool definitions and dispatch IDs are inconsistent.");
        return result;
    }

    internal static (PixTool Tool, JsonObject Arguments) Validate(JsonObject call, PixProfile profile = PixProfile.Full)
    {
        if (call["name"] is not JsonValue value || !value.TryGetValue<string>(out string? name) || !ToolNames.TryGetValue(name, out var tool))
            throw new ArgumentException("未知的 PIX 工具。");
        var arguments = call["arguments"] switch
        {
            null => new JsonObject(),
            JsonObject obj => obj,
            _ => throw new ArgumentException("PIX 工具参数必须是对象。"),
        };
        if (!Allowed(tool, profile) || profile is PixProfile.Live or PixProfile.Research &&
            (arguments.ContainsKey("flowId") || arguments.ContainsKey("findingKey")))
            throw new ArgumentException("当前 PIX 工具模式未开放该操作。");
        var schema = Schemas[name];
        var properties = schema["properties"]!.AsObject();
        if (schema["required"] is JsonArray required)
            Require(required);
        if (schema["oneOf"] is JsonArray choices && choices.Count(choice =>
                choice!["required"]!.AsArray().All(key => arguments.ContainsKey(key!.GetValue<string>()))) != 1)
            throw new ArgumentException("请提供一种有效的 PIX 工具参数组合。");
        if (schema["dependentRequired"] is JsonObject dependencies)
            foreach (var (key, keys) in dependencies)
                if (arguments.ContainsKey(key)) Require(keys!.AsArray());
        foreach (var (key, argument) in arguments)
        {
            if (properties[key] is not JsonObject property)
                throw new ArgumentException($"未知的 PIX 工具参数 {key}。");
            ValidateValue(key, argument, property);
        }
        return (tool, arguments);

        void Require(JsonArray keys)
        {
            foreach (var node in keys)
            {
                string key = node!.GetValue<string>();
                if (!arguments.ContainsKey(key)) throw new ArgumentException($"需要 PIX 工具参数 {key}。");
            }
        }
    }

    private static void ValidateValue(string key, JsonNode? argument, JsonObject property)
    {
        string type = property["type"]!.GetValue<string>();
        if (type == "object" && argument is JsonObject obj)
        {
            if (property["properties"] is JsonObject fields)
            {
                if (property["required"] is JsonArray required && required.Any(k => !obj.ContainsKey(k!.ToString())))
                    throw new ArgumentException($"PIX 工具参数 {key} 缺少必要字段。");
                foreach (var (field, value) in obj)
                {
                    if (fields[field] is not JsonObject schema)
                        throw new ArgumentException($"未知的 PIX 工具参数 {key}.{field}。");
                    ValidateValue(field, value, schema);
                }
            }
            return;
        }
        if (type == "boolean" && argument is JsonValue boolean && boolean.TryGetValue<bool>(out _))
            return;
        if (type == "array" && argument is JsonArray array &&
            array.Count >= (property["minItems"]?.GetValue<int>() ?? 0) && array.Count <= property["maxItems"]!.GetValue<int>())
        {
            foreach (var item in array)
                ValidateValue(key, item, property["items"]!.AsObject());
            return;
        }
        if (argument is not JsonValue scalar)
            throw new ArgumentException($"PIX 工具参数 {key} 的类型无效。");
        if (type == "integer")
        {
            long minimum = property["minimum"]?.GetValue<long>() ?? 0;
            long maximum = property["maximum"]?.GetValue<long>() ?? (key is "globalId" or "queue" ? uint.MaxValue : int.MaxValue);
            if (!long.TryParse(scalar.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
                || number < minimum || number > maximum)
                throw new ArgumentException($"PIX 工具参数 {key} 超出整数范围。");
        }
        else if (type != "string" || !scalar.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text)
            || property["maxLength"] is JsonValue maximumLength && text.Length > maximumLength.GetValue<int>()
            || property["enum"] is JsonArray options && !options.Any(option => option!.GetValue<string>() == text)
            || property["pattern"] is JsonValue pattern &&
                (!Regex.IsMatch(text, pattern.GetValue<string>(), RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))
                || pattern.GetValue<string>() == "^[0-9]+$" && !ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
            throw new ArgumentException($"PIX 工具参数 {key} 的值无效。");
    }

    internal static JsonObject ToolResult(JsonNode payload, bool error = false, byte[]? png = null)
    {
        var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = payload.ToJsonString() });
        if (png != null)
            content.Add(new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["data"] = Convert.ToBase64String(png) });
        var result = new JsonObject { ["content"] = content, ["isError"] = error };
        if (payload is JsonObject) result["structuredContent"] = payload.DeepClone();
        return result;
    }

    internal static JsonObject ToolError(string message) => ToolResult(new JsonObject { ["error"] = message }, true);
}
