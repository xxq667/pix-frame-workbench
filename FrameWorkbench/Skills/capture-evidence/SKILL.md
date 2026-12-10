---
name: capture-evidence
description: 在 PIX 中按事件、资源视图和子资源采集可复查的图像、像素、缓冲区证据。
---

# 捕获取证

- 用 pix_get_context 确定捕获、回放版本和队列。用 pix_get_event 确认精确回放事件、资源 ID 和槽位。同一资源有多个视图时同时指定资源 ID 和槽位。
- 用 pix_get_texture_evidence 获取 PIX 回放预览。在答案中可通过 pix-view 图像卡引用 attachmentId。单像素值用 pix_get_pixel，修改历史用 pix_get_pixel_history。保留 Mip、数组切片、深度切片、样本和像素坐标。
- 用 pix_get_buffer_data 查看绑定的原始字节。解释常量或顶点数据前，先找对应的反射、输入布局或字节偏移证据。
- 用 [Global ID 数字] 引用经过验证的回放事件。需要从 RT 追踪后续用途时，配合 pix_get_resource_history。

通过 pix_load_skill 按需加载 [纹理与像素](references/texture-and-pixel.md) 或 [缓冲区](references/buffers.md)。

整帧流程图的纹理取证传入 flowId。保留 evidenceId、队列、原生行、子资源、显示范围和哈希。通道选择和 PNG 仅用于显示。
