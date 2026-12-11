# RenderDocBread 到 PIX 的迁移对照

来源为本机 RenderDocBread `d147cc2e2` 的实际 MCP 注册。下表覆盖服务器中的 243 个注册工具及 3 个 AI 对话入口。同一 PIX 工具可覆盖多个 Bread 工作流的一部分；验收列描述对应场景。

## PIX + Unreal 画面还原

| 工作流 | PIX 工作台入口 | 产物 |
| --- | --- | --- |
| D3D12 Draw、Shader 与跨队列取证 | `pix_find_event_bindings`、`pix_get_pipeline_state`、`pix_list_queue_sync`、`pix_get_shader_metadata` | 原生绑定、Root Signature 参数、fence 对象和值、DXIL 编译元数据 |
| DXIL 候选编译 | `pix_compile_dxil_candidate` | 捕获绑定、DXC 版本及诊断、HLSL 和 DXIL 导出回执 |
| 多资源交付 | `pix_export_resource`、`pix_create_restoration_bundle` | 网格、纹理、常量、HDR 参考和带来源、版本、哈希及缺项的还原包 |
| UE 工程探测 | `pix_inspect_unreal_project`、`pix_get_unreal_job` | 关联 Editor、安装插件、D3D12 启动记录和编辑器能力 |
| UE 可编辑还原 | `pix_get_unreal_recipe`、`pix_submit_unreal_restoration` | UE 网格、纹理、材质函数、材质实例、相机、灯光和关卡 |
| UE 作业与重新渲染 | `pix_get_unreal_job`、`pix_cancel_unreal_job`、`pix_render_unreal_restoration` | 作业回执和渲染文件，支持重新打开已保存关卡 |
| 保存相机的静帧对比 | `pix_compare_unreal_render`、`pix_get_unreal_job` | 同尺寸 SDR 或线性 RGB 对比、区域统计、参考与差异预览及溯源回执 |

工作台的 `restore-unreal` Skill 衔接以上入口。目标是 Windows D3D12 与 UE 5.6/5.8。捕获包可以来自 PIX 支持的 D3D12 程序。

## 领域 Skill

| Bread | PIX | 对应工作流 |
| --- | --- | --- |
| `replaylab-core` | `capture-evidence` | 捕获身份、工具发现和可复查证据 |
| `renderdoc-explain-event` | `explain-event`、`trace-resource` | 原生行、Pass 和资源交接 |
| `renderdoc-shader-workbench` | `analyze-shader`、`shader-workspace` | 源码和 IL、D3D12 恢复与整理、编译、回放实验和快照 |
| `renderdoc-resource-export` | `export-resource` | 有清单的单资源导出 |
| `renderdoc-unpacked-asset-intelligence` | `project-assets` | 选定项目的有界文件索引 |

## PIX 着色器工作区

工作区以捕获指纹、队列、原生行、Global ID、Shader 阶段及字节码指纹定位。UI 和 MCP 共用保存的源码版本、候选回执、渲染目录和快照。「@着色器工作区」串联源码恢复、计算整理、接口验证和实测回放。

对具有单份可编辑捕获源码的 Shader，使用当前 PIX 文档的原生编辑。独立构建可启用 PIX 2611.19 隔离回放适配，支持具有明确 PS、VS 和颜色 RT 的 DXIL 图形管线。只有实际 PSO 命中、候选与回放一致时，工作区才报告生效。变量输出、对比和快照通过 `pix_shader_rt_preview`、`pix_restore_shader_replay` 和 `pix_shader_debug_snapshot` 接入同一面板。

## 工具注册

| Bread 工具 | 阶段 | 对应 PIX 入口 | 验收场景 | 当前限制 |
| --- | --- | --- | --- | --- |
| `ping` | 1 | MCP ping | 与 stdio 握手后调用 ping | 运行于内置 AI 对话 |
| `get_host_runtime_status` | 1 | pix_get_context | 开始与停止 GPU 回放并查询队列 | 范围为本轮绑定的 GPU 捕获 |
| `get_capture_status` | 1 | pix_get_context | 开始与停止 GPU 回放并查询队列 | 范围为本轮绑定的 GPU 捕获 |
| `get_current_renderdoc_context` | 1 | pix_get_context | 开始与停止 GPU 回放并查询队列 | 范围为本轮绑定的 GPU 捕获 |
| `get_application_ui_state` | 1 | pix_get_context | 开始与停止 GPU 回放并查询队列 | 范围为本轮绑定的 GPU 捕获 |
| `control_application_ui` | 范围外 | PIX 原生界面 | 用工作台打开、切换和开始回放 | MCP 固定于用户已打开的捕获 |
| `list_captures` | 1 | pix_get_context | 开始与停止 GPU 回放并查询队列 | 范围为本轮绑定的 GPU 捕获 |
| `open_capture` | 范围外 | PIX 原生界面 | 用工作台打开、切换和开始回放 | MCP 固定于用户已打开的捕获 |
| `debug_vulkan_bindings` | 范围外 | — | PIX GPU 捕获使用 D3D12 | Vulkan 描述符来自 RenderDoc 后端 |
| `analyze_lighting` | 4 | 待接入 | 以 PIX 内置对话及对应捕获核对此能力 | 待验证独立的工具语义和回放适配 |
| `identify_drawcalls` | 2 | 待接入 | 使用对应 PIX 捕获与原生视图复核结果 | 需要对应的原生采样、统计或结构化读回 |
| `launch_renderdoc` | 范围外 | PIX 原生界面 | 用工作台打开、切换和开始回放 | MCP 固定于用户已打开的捕获 |
| `get_draw_calls` | 2 | pix_list_events + pix_get_event | 遍历 Draw 和不同队列的同 ID 原生行 | 返回捕获原生参数摘要 |
| `get_frame_summary` | 2 | pix_list_events + pix_get_event | 遍历 Draw 和不同队列的同 ID 原生行 | 返回捕获原生参数摘要 |
| `get_draw_call_details` | 2 | pix_list_events + pix_get_event | 遍历 Draw 和不同队列的同 ID 原生行 | 返回捕获原生参数摘要 |
| `inspect_event` | 2 | pix_list_events + pix_get_event | 遍历 Draw 和不同队列的同 ID 原生行 | 返回捕获原生参数摘要 |
| `inspect_event_api_parameters` | 2 | pix_list_events + pix_get_event | 遍历 Draw 和不同队列的同 ID 原生行 | 返回捕获原生参数摘要 |
| `get_event_buffer_data` | 2 | pix_get_buffer_data | 对照 PIX 顶点缓冲区的数据页 | 单次返回有界字节范围 |
| `inspect_frame_render_stage` | 2 | pix_inspect_frame_render_stage | 按队列与原生行读取绑定 | 无精确回放时保留原生事件 |
| `inspect_frame_resource_usage` | 2 | pix_get_resource_history | 从原生行按执行顺序或最近访问分页 | 核对实际读写与覆盖；跨队列另查 fence |
| `analyze_pixel` | 2 | pix_get_pixel | 在指定 Mip 和坐标读原生像素 | 一次读取一个样本 |
| `inspect_shader` | 2、4 | pix_get_shader + pix_get_shader_metadata | 对照捕获源码、IL、字节码指纹与资源绑定 | 可读表示取决于 PIX 的捕获和调试信息 |
| `get_replay_health` | 1 | pix_get_context | 开始与停止 GPU 回放并查询队列 | 范围为本轮绑定的 GPU 捕获 |
| `recover_replay` | 范围外 | PIX 原生界面 | 用工作台打开、切换和开始回放 | MCP 固定于用户已打开的捕获 |
| `get_pipeline_state` | 2 | pix_get_pipeline_state + pix_get_event | 对照 PSO 和绑定视图 | 资源查询范围为指定事件的绑定 |
| `get_current_shader_representation` | 2、4 | pix_get_shader + pix_get_shader_metadata | 对照捕获源码、IL、字节码指纹与资源绑定 | 可读表示取决于 PIX 的捕获和调试信息 |
| `get_bound_textures` | 2 | pix_get_pipeline_state + pix_get_event | 对照 PSO 和绑定视图 | 资源查询范围为指定事件的绑定 |
| `find_draws_by_shader` | 4 | pix_find_event_bindings | 查询捕获内相同 Shader 绑定的动作 | 使用捕获内 Shader 资源 ID，按队列分页 |
| `find_draws_by_texture` | 2 | pix_find_event_bindings | 查询纹理绑定的 Draw 或 Dispatch | 按队列分页，回放不可用的行保留缺项 |
| `find_draws_by_resource` | 2 | pix_find_event_bindings | 查询资源绑定的 Draw 或 Dispatch | 按队列分页，回放不可用的行保留缺项 |
| `get_textures` | 2 | pix_get_pipeline_state + pix_get_event | 对照 PSO 和绑定视图 | 资源查询范围为指定事件的绑定 |
| `get_buffers` | 2 | pix_get_pipeline_state + pix_get_event | 对照 PSO 和绑定视图 | 资源查询范围为指定事件的绑定 |
| `get_resources` | 2 | pix_get_pipeline_state + pix_get_event | 对照 PSO 和绑定视图 | 资源查询范围为指定事件的绑定 |
| `get_texture_info` | 2 | pix_get_pipeline_state + pix_get_event | 对照 PSO 和绑定视图 | 资源查询范围为指定事件的绑定 |
| `get_texture_data` | 2 | pix_get_texture_evidence | 取一张 RTV 图并从聊天定位回放 | PNG 为显示预览 |
| `get_buffer_contents` | 2 | pix_get_buffer_data | 对照 PIX 顶点缓冲区的数据页 | 单次返回有界字节范围 |
| `pick_pixel` | 2 | pix_get_pixel | 在指定 Mip 和坐标读原生像素 | 一次读取一个样本 |
| `capture_event_texture_evidence` | 2 | pix_get_texture_evidence | 回执绑定事件、槽位、子资源、通道与 SHA-256 | PNG 为显示预览，bindless 以 PIX 返回的记录为准 |
| `fingerprint_event_outputs` | 4 | pix_get_texture_evidence 的 SHA-256 | 校验指定预览的内容哈希 | 回执哈希标识显示图，原始纹理全量指纹待接入 |
| `get_texture_minmax` | 4 | pix_get_texture_evidence 的 auto／unit 显示范围 | 回执记录实际预览映射 | 精确原始全分量 min/max 待接入 |
| `pixel_history` | 2 | pix_get_pixel_history | 核对颜色目标的写入历史和重放锚点 | 返回 PIX 写入记录，像素对象归因待迁移 |
| `inspect_pixel_object` | 2 | pix_get_pixel_history | 核对颜色目标的写入历史和重放锚点 | 返回 PIX 写入记录，像素对象归因待迁移 |
| `debug_pixel` | 4 | pix_get_shader_debug_session + pix_step_shader_debug_session | 对照 PIX 的像素 Shader 单步位置和原生调用 | PIX 负责启动调试，自动启停和完整轨迹待迁移 |
| `debug_vertex` | 4 | pix_get_shader_debug_session + pix_step_shader_debug_session | 核对 PIX 调试会话的事件、阶段和步进位置 | 由 PIX 提供已启动的调试会话 |
| `enumerate_counters` | 4 | pix_list_gpu_counters | 比对当前 PIX 设备可见计数器 | 由回放设备决定可用计数器 |
| `fetch_counters` | 4 | pix_get_event_counter | 对照指定事件的已采集计数器值 | 采集动作由 PIX 界面控制 |
| `get_post_vs_data` | 4 | 待接入 | 以 PIX 内置对话及对应捕获核对此能力 | 待验证独立的工具语义和回放适配 |
| `get_debug_messages` | 4 | pix_get_debug_messages | 分页核对 PIX 捕获警告 | 范围为当前文档已采集的消息 |
| `get_action_timings` | 4 | pix_get_event_timing | 对照事件已采集的 TOP→EOP 和 EOP→EOP | 计时采集由 PIX 控制 |
| `export_capture_symbol_catalog` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `scan_asset_symbols` | 3 | pix_get_project + pix_index_project_assets | 扫描项目根并生成快照 | 索引包含相对路径和文件元数据 |
| `inspect_asset_shader_recovery` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `match_capture_assets` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `resolve_capture_symbols` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `get_symbol_match_cases` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `get_symbol_match_evidence` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `list_symbol_matches` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `submit_symbol_match` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `export_symbol_alias_table` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `apply_symbol_alias_table` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `rollback_symbol_alias_table` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `get_shader_repair_context` | 4 | `pix_get_shader_workspace` | 读取源码、诊断、接口检查和上一次候选 | 绑定当前工作区和源码版本 |
| `get_shader_toolchain_capabilities` | 4 | `pix_get_shader_workspace` | 核对本机 DXC、RenoDX、原生与隔离回放能力 | PIX 2611.19 D3D12 |
| `plan_shader_toolchain_route` | 4 | `pix_get_shader_workspace` | 根据捕获 Profile 选择 D3DCompile、DXC 或 RenoDX | 支持路线取决于本机安装 |
| `plan_shader_recovery` | 4 | `pix_get_shader_workspace`、`pix_recover_shader_workspace` | 读取捕获 IL 并查验恢复编译路线 | 恢复稿保留独立来源 |
| `run_shader_toolchain_round_trip_smoke` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `create_shader_workspace` | 4 | `pix_open_shader_workspace` | 以原生行、Shader 指纹和捕获创建工作区 | 支持 DXBC SM5、DXIL SM6 和只读 IL |
| `try_shader_workspace_recovery_candidate` | 4 | `pix_recover_shader_workspace`、`pix_compile_shader_workspace` | 恢复后验证编译和接口 | RenoDX 运行于本机且须匹配工具指纹 |
| `prepare_shader_workspace` | 4 | `pix_open_shader_workspace` | 以原生行、Shader 指纹和捕获打开工作区 | 旧 DXBC 草稿接口仍接受原有参数 |
| `decompile_shader_workspace` | 4 | `pix_recover_shader_workspace` | 读回 RenoDX 恢复稿和作业状态 | 支持本机 DXIL 恢复路线 |
| `validate_shader_workspace_delivery` | 4 | `pix_compile_shader_workspace`、`pix_get_shader_workspace_job` | 对照编译、接口与回放回执 | 回放实验由应用与恢复操作验证 |
| `get_shader_workspace_representation` | 2、4 | pix_get_shader + pix_get_shader_metadata | 对照捕获源码、IL、字节码指纹与资源绑定 | 可读表示取决于 PIX 的捕获和调试信息 |
| `promote_shader_workspace_explanation` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `diagnose_shader_organization_candidate` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `compile_shader_workspace` | 4 | `pix_compile_shader_workspace`、`pix_get_shader_workspace_job` | 核查编译成功、失败及接口差异 | 支持工作区版本，保留旧 DXBC 作业接口 |
| `convert_shader_workspace_to_hlsl` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `migrate_shader_workspace_toolchain` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `get_shader_workspace_status` | 4 | `pix_get_shader_workspace`、`pix_get_shader_workspace_job` | 读取已保存源码、监视、候选和回放状态 | 回放区分活动文档和独立 PIX 分析 |
| `show_shader_workspace_source` | 2、4 | `pix_open_shader_workspace` | 从当前事件打开着色器工作区 | 用 `show=true` 打开面板 |
| `read_shader_workspace_source` | 2、4 | `pix_get_shader_workspace` | 分页读取当前完整源码或 IL | 受保存版本和表示类型约束 |
| `get_shader_workspace_ui_state` | 4 | `pix_get_shader_workspace` | 核对源码、草稿、候选和证据状态 | 面板和 MCP 读取同一工作区 |
| `begin_shader_workspace_organization` | 4 | `pix_open_shader_workspace`、`pix_get_shader_workspace` | 打开并读取当前草稿、绑定和调用关系 | 源码整理按工作区版本进行 |
| `repair_shader_workspace_source_abi` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `finish_shader_workspace_organization` | 4 | `pix_write_shader_workspace`、`pix_compile_shader_workspace`、`pix_publish_shader_workspace_review` | 保存并发布有编译证据的渲染目录 | 回放按用户指定的操作执行 |
| `read_shader_workspace_file` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `get_shader_workspace_outline` | 4 | `pix_get_shader_workspace` | 定位当前函数范围及对应的调用关系 | 可读取源代码或 IL 的已知关系 |
| `record_task_review` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `record_shader_organization_review` | 4 | `pix_publish_shader_workspace_review` | 将审阅说明关联到当前已验证源码版本 | 同时核对编译接口回执 |
| `get_shader_semantic_overview_context` | 4 | `pix_get_shader_workspace` | 返回渲染目录、计算调用和绑定 | 说明关联着色器与源码版本 |
| `update_shader_semantic_overview` | 4 | `pix_publish_shader_workspace_review` | 发布与函数和源码版本一致的说明 | 着色器工作区显示已发布目录 |
| `record_shader_resource_naming_review` | 4 | `pix_publish_shader_workspace_review` | 核查每个别名的证据、资源 ID 和槽位 | 别名在当前工作区内显示 |
| `write_shader_workspace_organization_file` | 4 | `pix_write_shader_workspace` | 使用预期版本保存 HLSL | 保留先前版本 |
| `restructure_shader_workspace_source` | 4 | `@着色器工作区`、`pix_write_shader_workspace` | AI 阅读源码和绑定，提交可复查的整理稿 | 工作台存储源码和编译证据 |
| `rename_shader_workspace_symbols` | 3 | `@着色器工作区`、`pix_write_shader_workspace` | 根据 Shader 数学和实际绑定整理符号 | 重命名后可重新验证 ABI |
| `get_shader_workspace_mutation_status` | 4 | `pix_get_shader_workspace`、`pix_get_shader_workspace_job` | 读取当前版本和作业结果 | 作用域为本次捕获的工作区 |
| `validate_shader_workspace_candidate` | 4 | `pix_compile_shader_workspace`、`pix_get_shader_workspace_job` | 核对 Shader 签名和资源接口 | 还需读取实际回放结果 |
| `apply_shader_workspace_candidate` | 4 | `pix_apply_shader_candidate`、「使用编译后的 HLSL」 | 核对候选、生效范围和前后 RT | 原生可编辑源码，或明确图形管线的隔离 DXIL PS |
| `list_shader_workspace_family_uses` | 4 | `pix_get_shader_workspace`、`pix_find_event_bindings` | 返回活动捕获中的已确认使用事件 | 以原始着色器绑定和原生行定位 |
| `apply_shader_workspace_candidate_family` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `apply_shader_workspace_shared_resource` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `register_active_project_shader_replacement` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `rollback_shader_workspace_shared_resource` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `rollback_shader_workspace_override` | 4 | `pix_restore_shader_replay`、「切回原始着色器」 | 核对恢复的原始指令或隔离回放 RT | 限于工作区拥有的替换 |
| `rollback_shader_workspace_override_family` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `prepare_material_session` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `list_material_sessions` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `get_material_session_status` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `update_material_parameter` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `update_material_parameters` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `register_active_project_material_session` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `rollback_material_session` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `clear_all_material_sessions` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `start_shader_workspace_watch` | 4 | `pix_set_shader_workspace_watch`、 「监视外部编辑器」 | 外部保存草稿后重新生成候选 | 默认只编译，自动应用沿用当前回放设置 |
| `poll_shader_workspace_watch` | 4 | `pix_set_shader_workspace_watch`、`pix_get_shader_workspace` | 查询监视状态和当前候选 | 监视由当前工作区拥有 |
| `stop_shader_workspace_watch` | 4 | `pix_set_shader_workspace_watch`、 「停止监视」 | 确认后续外部保存不再触发编译 | 监视由当前工作区拥有 |
| `start_shader_workspace_live_edit` | 4 | 「保存后应用」 | 确认目标范围后启用当前回放的自动应用 | 保存、编译、核对版本并应用 |
| `poll_shader_workspace_live_edit` | 4 | `pix_get_shader_workspace`、`pix_get_shader_workspace_job` | 当前回放版本、候选与状态 | 当前工作区和文档有效 |
| `list_shader_workspace_live_edits` | 4 | `pix_get_shader_workspace` | 检查当前工作区的自动应用状态 | 按打开的工作区读取 |
| `migrate_shader_workspace_live_edit_authorization` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `stop_shader_workspace_live_edit` | 4 | 关闭「保存后应用」 | 后续保存继续生成候选 | 已应用版本可显式恢复 |
| `release_task_shader_occupancy` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `inspect_shader_resource_occupancy` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `ensure_active_replay_project` | 3 | PIX 项目设置 + pix_get_project | 在当前捕获设置中绑定项目后读取项目 ID | 多捕获项目和可复用知识库待迁移 |
| `get_active_replay_project_status` | 3 | PIX 项目设置 + pix_get_project | 在当前捕获设置中绑定项目后读取项目 ID | 多捕获项目和可复用知识库待迁移 |
| `get_active_capture_catalog_binding_status` | 4 | 待接入 | 以 PIX 内置对话及对应捕获核对此能力 | 待验证独立的工具语义和回放适配 |
| `configure_active_replay_project` | 3 | PIX 项目设置 + pix_get_project | 在当前捕获设置中绑定项目后读取项目 ID | 多捕获项目和可复用知识库待迁移 |
| `configure_active_project_asset_root` | 3 | PIX 项目设置 + pix_get_project | 在当前捕获设置中绑定项目后读取项目 ID | 多捕获项目和可复用知识库待迁移 |
| `get_unpacked_asset_index_capabilities` | 3 | pix_get_project + pix_index_project_assets | 扫描项目根并生成快照 | 索引包含相对路径和文件元数据 |
| `get_active_unpacked_asset_index_status` | 3 | pix_get_project + pix_index_project_assets | 扫描项目根并生成快照 | 索引包含相对路径和文件元数据 |
| `index_active_unpacked_assets` | 3 | pix_get_project + pix_index_project_assets | 扫描项目根并生成快照 | 索引包含相对路径和文件元数据 |
| `query_active_unpacked_assets` | 3 | pix_query_project_assets | 以同一快照 ID 搜索和续页 | 引擎对象与关系解析待迁移 |
| `get_bread_configuration` | 范围外 | PIX 内置 AI 对话设置 | 通过 PIX 设置检查 Codex 连接和模型 | 本轮工具清单仅含 pix_capture |
| `update_bread_configuration` | 范围外 | PIX 内置 AI 对话设置 | 通过 PIX 设置检查 Codex 连接和模型 | 本轮工具清单仅含 pix_capture |
| `discover_tool_interface` | 1 | pix_list_capabilities | 比对 tools/list 和能力列表 | 只列工作台本轮工具 |
| `verify_unpacked_asset_readers` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `discover_asset_readers` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `list_bread_tools` | 1 | pix_list_capabilities | 比对 tools/list 和能力列表 | 只列工作台本轮工具 |
| `test_tool_connection` | 范围外 | PIX 内置 AI 对话设置 | 通过 PIX 设置检查 Codex 连接和模型 | 本轮工具清单仅含 pix_capture |
| `describe_unpacked_asset` | 3 | pix_query_project_assets | 以同一快照 ID 搜索和续页 | 引擎对象与关系解析待迁移 |
| `find_unpacked_asset_relations` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `search_unpacked_assets` | 3 | pix_query_project_assets | 以同一快照 ID 搜索和续页 | 引擎对象与关系解析待迁移 |
| `profile_unpacked_asset_directories` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `hydrate_unpacked_asset_scope` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `set_unpacked_asset_engine_version` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `list_unpacked_asset_directory` | 3 | pix_query_project_assets | 以同一快照 ID 搜索和续页 | 引擎对象与关系解析待迁移 |
| `read_unpacked_asset` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `wait_for_unpacked_asset_index` | 3 | pix_get_project + pix_index_project_assets | 扫描项目根并生成快照 | 索引包含相对路径和文件元数据 |
| `retrieve_shader_asset_candidates` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `profile_constant_buffer_variance` | 2、4 | pix_get_constant_buffer | 对照绑定的 CBV 字节与标量值 | 自动成员识别和跨帧统计待迁移 |
| `propose_shader_names_from_asset` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `decode_material_shader_outputs` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `publish_shader_resource_names` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `publish_cbuffer_aliases` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `submit_shader_asset_resolution` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `forget_shader_asset_resolution` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `resolve_active_unpacked_asset` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `get_unpacked_asset_provider_capabilities` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `get_unpacked_asset_provider_decisions` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `query_unpacked_asset_inventory_assets` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `start_unpacked_asset_report` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `start_unpacked_asset_blender_export` | 3 | 待接入 | 在指定编辑器重新打开交付产物并核对渲染或资源状态 | 需要目标编辑器及项目范围的原生适配器 |
| `continue_unpacked_asset_blender_export` | 3 | 待接入 | 在指定编辑器重新打开交付产物并核对渲染或资源状态 | 需要目标编辑器及项目范围的原生适配器 |
| `get_unpacked_asset_job_status` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `activate_active_replay_project` | 3 | PIX 项目设置 + pix_get_project | 在当前捕获设置中绑定项目后读取项目 ID | 多捕获项目和可复用知识库待迁移 |
| `prepare_active_capture_project` | 3 | PIX 项目设置 + pix_get_project | 在当前捕获设置中绑定项目后读取项目 ID | 多捕获项目和可复用知识库待迁移 |
| `query_active_shader_asset_evidence` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `get_active_shader_workspace_path` | 4 | `pix_set_shader_workspace_watch` | 打开外部 HLSL 副本 | 文件处于 PIX 管理的工作区 |
| `register_active_project_workspace` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `get_active_project_future_frame_plan` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `seed_active_shader_workspace` | 4 | pix_prepare_shader_workspace | 固定事件与 Shader 哈希后生成草稿 | 当前编译路线支持自包含 DXBC SM5 |
| `restore_current_shader` | 4 | `pix_restore_shader_replay` | 恢复调试前或原始回放 | 核实目标和恢复结果 |
| `prepare_frame_render_flow` | 2 | pix_prepare_frame_render_flow | 核对捕获绑定、队列和动作数 | 快照作用于本次对话回合 |
| `get_frame_render_flow` | 2 | pix_get_frame_render_flow | 分页读取候选、原生动作、阶段及缺口 | Global ID 可共享，队列和行索引区分 |
| `validate_frame_render_flow` | 2 | pix_validate_frame_render_flow | 检查动作覆盖、媒体回执和资源交接 | 验证通过返回可发布修订 ID |
| `publish_frame_render_flow` | 2 | pix_publish_frame_render_flow | 从对话发布并重新打开同一捕获 | 发布前核对当前快照，原始回放按内容指纹恢复 |
| `analyze_current_frame_flow` | 2 | pix_prepare_frame_render_flow + pix_get_frame_render_flow | 核对原生动作和范围 | 候选仅用作调查依据 |
| `render_current_frame_flow_diagram` | 2 | pix_render_frame_render_flow_diagram | 打开受管的 PNG 或 SVG 并核对回执 | PNG 可分页，默认画面流程，可选 `view=full`。SVG 支持 Pass 概览、资源流和单事件管线 |
| `classify_current_frame_passes` | 2 | pix_get_frame_render_flow（candidates） | 核对按队列的原生工作分组 | PIX 候选由 Marker 和原生动作生成 |
| `apply_current_frame_pass_ai_proposals` | 2 | pix_validate_frame_render_flow + pix_publish_frame_render_flow | 对照阶段草稿、已核实证据与独立流程图面板 | 原生事件树保留 PIX 分组 |
| `create_replay_project` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `get_replay_project_status` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `import_replay_project_capture` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `register_replay_project_workspace` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `register_replay_project_alias_table` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `save_replay_project_material_knowledge` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `get_replay_project_reuse_plan` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `seed_shader_workspace_from_replay_project` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `get_resource_export_capabilities` | 3 | pix_export_resource + pix_get_event | 导出单个纹理、缓冲区或 Shader 并核对回执 | 整 Draw 网格包和目标适配器待迁移 |
| `inspect_resource_export` | 3 | pix_export_resource + pix_get_event | 导出单个纹理、缓冲区或 Shader 并核对回执 | 整 Draw 网格包和目标适配器待迁移 |
| `prepare_resource_export` | 3 | pix_export_resource + pix_get_event | 导出单个纹理、缓冲区或 Shader 并核对回执 | 整 Draw 网格包和目标适配器待迁移 |
| `get_event_resource_graph` | 2 | pix_get_event + pix_get_resource_history | 对照 Clear、读写记录和屏障 | 跨队列先后需要同步记录 |
| `get_resource_export_payload` | 3 | pix_export_resource + pix_get_event | 导出单个纹理、缓冲区或 Shader 并核对回执 | 整 Draw 网格包和目标适配器待迁移 |
| `find_reusable_shader_work` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `publish_shader_work` | 4 | 待接入 | 用 PIX 修改和回放前后证据验证该操作的效果 | 需要独立的回放修改、校验和回滚验收 |
| `get_shared_shader_library` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `plan_capture_shader_reuse` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `record_shader_reuse_applied` | 3 | 待接入 | 核验资源来源、目录快照与实际项目状态 | 需要文档化的引擎解析或多捕获项目状态 |
| `list_asset_tool_operations` | 3 | 待接入 | 在指定编辑器重新打开交付产物并核对渲染或资源状态 | 需要目标编辑器及项目范围的原生适配器 |
| `run_asset_tool_operation` | 3 | 待接入 | 在指定编辑器重新打开交付产物并核对渲染或资源状态 | 需要目标编辑器及项目范围的原生适配器 |
| `uex_material_shader_maps` | 3 | 待接入 | 在指定编辑器重新打开交付产物并核对渲染或资源状态 | 需要目标编辑器及项目范围的原生适配器 |
| `record_asset_tool_operation` | 3 | 待接入 | 在指定编辑器重新打开交付产物并核对渲染或资源状态 | 需要目标编辑器及项目范围的原生适配器 |
| `read_evidence_file` | 3 | pix_get_export_status | 复核产物字节、哈希与捕获指纹 | 仅访问工作台管理的作业 |
| `capture_texture_image` | 2 | pix_get_texture_evidence | 取一张 RTV 图并从聊天定位回放 | PNG 为显示预览 |
| `capture_mesh_image` | 2 | 待接入 | 使用对应 PIX 捕获与原生视图复核结果 | 需要对应的原生采样、统计或结构化读回 |
| `capture_draw_image` | 2 | pix_get_texture_evidence | 取一张 RTV 图并从聊天定位回放 | PNG 为显示预览 |
| `record_draw_intent` | 2 | 待接入 | 使用对应 PIX 捕获与原生视图复核结果 | 需要对应的原生采样、统计或结构化读回 |
| `get_draw_intent` | 2 | 待接入 | 使用对应 PIX 捕获与原生视图复核结果 | 需要对应的原生采样、统计或结构化读回 |
| `verify_draw_intent` | 2 | 待接入 | 使用对应 PIX 捕获与原生视图复核结果 | 需要对应的原生采样、统计或结构化读回 |
| `analyze_vertex_input_roles` | 2 | 待接入 | 使用对应 PIX 捕获与原生视图复核结果 | 需要对应的原生采样、统计或结构化读回 |
| `export_draw_resources` | 3 | pix_export_resource + pix_get_event + pix_get_mesh_input | 导出单个绑定或 IA 三角形网格并核对回执 | 整 Draw 材质包和变换数据待迁移 |
| `get_resource_export_spec_template` | 3 | 待接入 | 重新打开文件并复核格式、内容和哈希 | 需要与该产物格式匹配的导出和验证 |
| `finalize_resource_export` | 3 | pix_export_resource + pix_get_event | 导出单个纹理、缓冲区或 Shader 并核对回执 | 整 Draw 网格包和目标适配器待迁移 |
| `get_resource_export_status` | 3 | pix_get_export_status | 复核产物字节、哈希与捕获指纹 | 仅访问工作台管理的作业 |
| `run_resource_export_target_validation` | 3 | 待接入 | 重新打开文件并复核格式、内容和哈希 | 需要与该产物格式匹配的导出和验证 |
| `validate_resource_export` | 3 | pix_get_export_status | 复核产物字节、哈希与捕获指纹 | 仅访问工作台管理的作业 |
| `inspect_unity_project` | 范围外 | — | — | 编辑器适配目标为 Unreal |
| `start_unity_project_connection` | 范围外 | — | — | 编辑器适配目标为 Unreal |
| `get_unity_integration_job` | 范围外 | — | — | 编辑器适配目标为 Unreal |
| `cancel_unity_integration_job` | 范围外 | — | — | 编辑器适配目标为 Unreal |
| `call_unity_project_tool` | 范围外 | — | — | 编辑器适配目标为 Unreal |
| `import_resource_export_to_unity` | 范围外 | — | — | 编辑器适配目标为 Unreal |
| `inspect_unreal_project` | 3 | pix_inspect_unreal_project | 解析 .uproject 和匹配的安装 | UE 5.6/5.8 |
| `probe_unreal_rendering` | 3 | pix_inspect_unreal_project + pix_get_unreal_job | 在实际 Editor 中查询 D3D12 及渲染能力 | 批处理 |
| `start_unreal_project_connection` | 3 | pix_inspect_unreal_project | 启动项目专属探测 | 批处理连接 |
| `get_unreal_integration_job` | 3 | pix_get_unreal_job | 查询队列、运行状态、资产和渲染文件 | 按选定工程和作业 ID 查找 |
| `call_unreal_project_tool` | 3 | pix_submit_unreal_restoration + pix_render_unreal_restoration | 执行还原配方及重新渲染 | 项目内固定操作 |
| `get_unreal_restoration_recipe_schema` | 3 | pix_get_unreal_recipe | 获取多网格、纹理角色及材质图输入格式 | 工作台 UE 配方 |
| `import_resource_export_to_unreal` | 3 | pix_submit_unreal_restoration + pix_get_unreal_job | 生成可编辑资产及预览关卡 | GLB 静态网格与原生 PNG |
| `render_unreal_restoration` | 3 | pix_render_unreal_restoration | 从保存的 UE 相机与关卡重新渲染 | PNG 与 HDR EXR |
| `preflight_unreal_materials` | 3 | 待接入 | 在指定编辑器重新打开交付产物并核对渲染或资源状态 | 需要目标编辑器及项目范围的原生适配器 |
| `get_unreal_validation_schema` | 3 | 待接入 | 在指定编辑器重新打开交付产物并核对渲染或资源状态 | 需要目标编辑器及项目范围的原生适配器 |
| `review_unreal_hdr_sequence` | 3 | 待接入 | 在指定编辑器重新打开交付产物并核对渲染或资源状态 | 需要目标编辑器及项目范围的原生适配器 |
| `compare_unreal_restoration` | 3 | `pix_compare_unreal_render`、`pix_get_unreal_job` | 从已保存 UE 相机出一帧，对照当前 PIX 回放的同阶段纹理 | 静帧 SDR 或原生浮点 DDS，可指定像素区域 |
| `review_unreal_restoration_layers` | 3 | 待接入 | 在指定编辑器重新打开交付产物并核对渲染或资源状态 | 需要目标编辑器及项目范围的原生适配器 |
| `validate_unity_render_plan` | 范围外 | — | — | 编辑器适配目标为 Unreal |
| `compare_unity_render_images` | 范围外 | — | — | 编辑器适配目标为 Unreal |
| `get_draw_workflow_plan` | 2 | 待接入 | 使用对应 PIX 捕获与原生视图复核结果 | 需要对应的原生采样、统计或结构化读回 |
| `inspect_vertex_effect_scope` | 2 | 待接入 | 使用对应 PIX 捕获与原生视图复核结果 | 需要对应的原生采样、统计或结构化读回 |
| `run_shader_effect_experiment` | 4 | `@着色器工作区`、`pix_apply_shader_candidate`、`pix_shader_rt_preview`、`pix_shader_debug_snapshot` | 取同一事件和同一子资源的前后画面 | PIX 图形 PS 可视化限于支持的颜色输出 |
| `get_cbuffer_parameter_link` | 2、4 | pix_get_constant_buffer | 对照绑定的 CBV 字节与标量值 | 自动成员识别和跨帧统计待迁移 |
| `get_mesh_uv_link` | 2 | 待接入 | 使用对应 PIX 捕获与原生视图复核结果 | 需要对应的原生采样、统计或结构化读回 |
| `capture_mesh_uv_evidence` | 2 | 待接入 | 使用对应 PIX 捕获与原生视图复核结果 | 需要对应的原生采样、统计或结构化读回 |
| `publish_visual_reply` | 2 | pix_get_texture_evidence + 对话 pix-view | 验证取证附件可定位和比较 | 局部回答显示在聊天中 |
| `list_bread_capabilities` | 1 | pix_list_capabilities | 比对 tools/list 和能力列表 | 只列工作台本轮工具 |
| `load_bread_skill` | 1 | pix_list_skills + pix_load_skill | 加载各 Skill 的入口和参考页 | 只加载内置领域 Skill |
| `invoke_bread_tool` | 范围外 | PIX 内置 AI 对话设置 | 通过 PIX 设置检查 Codex 连接和模型 | 本轮工具清单仅含 pix_capture |
