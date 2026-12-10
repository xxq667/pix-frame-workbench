---
name: trace-resource
description: 在 PIX 中追查指定事件或纹理的写入者、读者与后续使用位置。
---

# 资源追踪

- 从 `pix_get_context` 的纹理选择或 `pix_get_event` 的槽位确定资源。使用工具返回的十进制字符串 ID。记录关联事件、绑定位置、格式和已知视图范围。
- 用 `pix_get_resource_history` 查询访问记录。先查看主要写入者和后续读取，再对照代表事件的绑定，区分 Clear、Barrier、Read、Write 和 ReadWrite。
- 沿同一队列的事件索引解释访问。跨队列的因果先后需要单独的同步证据。子资源范围以实际记录为准。对可以定位的关键访问使用 `[Global ID 数字]`。

需要确认 Pass 之间的资源交接、部分写入或子资源时，通过 `pix_load_skill` 加载本 Skill 的 `resource-handoffs` [参考页](references/resource-handoffs.md)。

整帧交接使用 direction=before／after 和 order=nearest，从精确原生行追溯。核对绑定的 Mip／切片及实际读写，跨队列另查 D3D12 fence 和可能的竞争写入。
