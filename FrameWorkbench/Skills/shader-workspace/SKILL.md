---
name: shader-workspace
description: 在 PIX 中读取、恢复、整理和编译 D3D12 着色器，验证实际回放并对照目标 RT。
metadata: {"pix":{"schema":1,"version":"1.1.0","title":"着色器工作区","include":["着色器工作区","编译 Shader","Shader 回放替换","应用候选","恢复原始指令","变量分布"],"exclude":["只读 Shader","只读分析"],"requires":[],"recommends":["analyze-shader"],"conflicts":[],"risk":"replay-change","defaultReferences":[]}}
---

# 着色器工作区

只读分析优先调用 Shader 分析。用户明确请求编辑、编译或回放实验时才在完整工具模式进入工作区，先确认目标捕获、可支持的阶段和恢复路径。

1. 用 `pix_get_context`、`pix_get_event` 确认此次捕获、队列、原生事件行和阶段。调用 `pix_open_shader_workspace`，传入 `queue`、`index`、`globalId` 和 `stage`。用户要操作面板时传 `show=true`。
2. 解释代码时，调用 `pix_get_shader_workspace` 读取 `source` 或 `il`，按 `nextOffset` 翻页，并对照 `bindings`、`uses` 和实际输出。引用 Global ID 及阶段。区分捕获源码、恢复稿和根据 IL 推导的说明。
3. 用户要求恢复或整理时，读取当前状态和全部源码。缺少 HLSL 且本机提供恢复路线时，调用 `pix_recover_shader_workspace`，用 `pix_get_shader_workspace_job` 等待生成恢复稿。按捕获接口、已知数学和实际数据流组织函数与命名。`pix_write_shader_workspace` 保存草稿，传刚核对的 `revision`。用 `pix_compile_shader_workspace(workspaceId, revision)` 编译并核对 `interfaceMatches`。用 `pix_publish_shader_workspace_review` 保存说明和有证据的绑定别名。
4. 用户要求回放实验时，先检查 `replay` 和 `capabilities`。用同一已验证候选的 `candidateId` 与源码 `revision` 提交 `pix_apply_shader_candidate`，读取作业状态和实际回放结果。用 `pix_shader_rt_preview` 时，传当前源码完整字符范围内的 `offset`、`length` 和 PS 实际的颜色槽 `slot`。输出比较须引用同事件、同子资源和同显示映射的证据。
5. 用户需要快照时用 `pix_shader_debug_snapshot` 保存。恢复时用 `pix_restore_shader_replay` 的 `preview` 或 `original` 范围，再核对作业回执和工作区状态。捕获、绑定或版本变化时重新读取工具状态。编译成功和回放生效是独立的检查结果。
