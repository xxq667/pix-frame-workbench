---
name: capture-evidence
description: 在 PIX 中按事件、资源视图和子资源采集可复查的图像、像素、缓冲区证据。
metadata: {"pix":{"schema":1,"version":"1.1.0","title":"捕获取证","include":["区域统计","直方图","像素取样","批量采样","ROI","原始码值","纹理测量","像素历史","边缘剖面"],"exclude":["预览图配色"],"requires":[],"recommends":["trace-resource"],"conflicts":[],"risk":"read-only","defaultReferences":[]}}
---

# 捕获取证

已有原生视图时用 pix_measure_texture_regions 测相同选区。1×1 区域可批量取点，decode 可传 oct、field 等假设。记录域、掩码、分母、无效像素与复测差异。遇到导出请求再使用资源导出。

- 用 pix_get_context 确定捕获、回放版本和队列。用 pix_get_event 确认精确回放事件、资源 ID 和槽位。同一资源有多个视图时同时指定资源 ID 和槽位。
- 用 pix_get_texture_evidence 获取 PIX 回放预览。在答案中可通过 pix-view 图像卡引用 attachmentId。单像素值用 pix_get_pixel，修改历史用 pix_get_pixel_history。保留 Mip、数组切片、深度切片、样本和像素坐标。
- 用 pix_get_buffer_data 查看绑定的原始字节。解释常量或顶点数据前，先找对应的反射、输入布局或字节偏移证据。
- 用 [Global ID 数字] 引用经过验证的回放事件。需要从 RT 追踪后续用途时，配合 pix_get_resource_history。

通过 pix_load_skill 按需加载 [纹理与像素](references/texture-and-pixel.md) 或 [缓冲区](references/buffers.md)。

整帧流程图的纹理取证传入 flowId。保留 evidenceId、队列、原生行、子资源、显示范围和哈希。通道选择和 PNG 仅用于显示。
