---
name: restore-unreal
description: 将 PIX D3D12 捕获中的指定效果还原为 UE 5.6 或 5.8 的可编辑资产、关卡和渲染输出。
---

# UE 画面还原

1. 用 `pix_get_project` 和 `pix_inspect_unreal_project` 确认用户在 PIX 设置中选择的 Unreal 工程。需要探测运行时能力时提交 `mode=probe`，用 `pix_get_unreal_job` 读取结果。
2. 从选定效果追踪对应的 Draw、Shader、绑定和输出。使用 `pix_get_pipeline_state` 查看 Root Signature，使用 `pix_find_event_bindings` 反查 Draw 或 Dispatch。用 `pix_list_queue_sync` 对照不同队列的 Signal 和 Wait，比较同一个 fence 对象及其值。队列中的行顺序只描述本队列。
3. 用 `pix_export_resource` 保存网格 GLB、可导入的原生 PNG、常量缓冲区和 HDR DDS 参考。把导出 ID 交给 `pix_create_restoration_bundle`，在 `missing` 中记录缺失的原始数据、无法确认的变换或只读取到的部分属性。需要核对资源和 Shader 表示时，读取 [D3D12 取证参考](references/d3d12.md)。
4. 用 `pix_get_unreal_recipe` 获取配方格式，按 [UE 资产与渲染参考](references/recipe.md) 组织多 Draw、材质、纹理、相机和灯光。用户要求还原时，提交配方、当前工程 ID 和还原包 ID。
5. 用 `pix_get_unreal_job` 查询持久化作业。输出包含作业 ID、UE 资产或关卡路径及实际生成的渲染文件。用户修改保存后的关卡可用 `pix_render_unreal_restoration` 重新渲染，使用新作业 ID 查询输出。
