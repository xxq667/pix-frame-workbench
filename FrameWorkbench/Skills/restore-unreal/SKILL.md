---
name: restore-unreal
description: 将 PIX D3D12 捕获中的指定效果还原为 UE 5.6 或 5.8 的可编辑资产、关卡和渲染输出。
metadata: {"pix":{"schema":1,"version":"1.1.0","title":"UE 画面还原","include":["UE 画面还原","提交 UE 还原","编辑 UE 关卡","写入 Unreal","自动还原到 UE"],"exclude":["只读取证","研究包","实验建议","不要修改 UE"],"requires":[],"recommends":["project-assets"],"conflicts":[],"risk":"project-write","defaultReferences":[]}}
---

# UE 画面还原

仅供明确要求使用 PIX 完整模式操作工程的任务。RE9 研究默认把证据、待验证参数与单变量实验交给桌面 Codex。不要因提到 UE 版本或实验设计就执行操作。

1. 用 `pix_get_project` 和 `pix_inspect_unreal_project` 确认用户在 PIX 设置中选择的 Unreal 工程。需要探测运行时能力时提交 `mode=probe`，用 `pix_get_unreal_job` 读取结果。
2. 从选定效果追踪对应的 Draw、Shader、绑定和输出。使用 `pix_get_pipeline_state` 查看 Root Signature，使用 `pix_find_event_bindings` 反查 Draw 或 Dispatch。用 `pix_list_queue_sync` 对照不同队列的 Signal 和 Wait，比较同一个 fence 对象及其值。队列中的行顺序只描述本队列。
3. 用 `pix_export_resource` 保存网格 GLB、可导入的原生 PNG、常量缓冲区和 HDR DDS 参考。把导出 ID 交给 `pix_create_restoration_bundle`，在 `missing` 中记录缺失的原始数据、无法确认的变换或只读取到的部分属性。需要核对资源和 Shader 表示时，读取 [D3D12 取证参考](references/d3d12.md)。
4. 用 `pix_get_unreal_recipe` 获取配方格式，按 [UE 资产与渲染参考](references/recipe.md) 组织多 Draw、材质、纹理、相机和灯光。用户要求还原时，提交配方、当前工程 ID 和还原包 ID。
5. 用 `pix_get_unreal_job` 查询持久化作业。输出包含作业 ID、UE 资产或关卡路径及实际生成的渲染文件。用户修改保存后的关卡可用 `pix_render_unreal_restoration` 重新渲染，使用新作业 ID 查询输出。
6. 对照已保存的 UE 关卡时，用当前回放的原生纹理导出 ID 调用 `pix_compare_unreal_render`。明确保存的相机、参考 Pass、色彩空间和帧状态。`display-srgb` 对应 SDR 显示颜色，`scene-linear` 对应场景线性颜色，`final-linear` 对应后期的线性最终颜色。线性参考使用浮点 DDS，显示参考使用原生 8 位 PNG。必要时提供左上角为原点的 `[x,y,width,height]` 区域。用作业回执的 `image=difference` 查看差异，再结合均值、P95、P99 和最差位置定位下一轮调整。报告尚未对齐的视角、色彩变换和时域状态。
7. 用 `pix_query_unreal_editor` 的 `capabilities` 获取已运行编辑器上的操作。编辑已有关卡、材质、相机、蓝图和 Sequencer 时，用 `pix_edit_unreal_editor` 预览后应用，在 `save_packages` 中列出用户要求保存的具体包。编译检查通过后才保存，再用编辑器查询核对参数和引用。用户开启本会话 UE Python 后，可通过 `pix_run_unreal_python` 执行现有命令未覆盖的操作。回执未确认时先查询工程当前状态。
