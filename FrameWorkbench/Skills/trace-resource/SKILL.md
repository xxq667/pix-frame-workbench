---
name: trace-resource
description: 在 PIX 中追查指定事件或纹理的写入者、读者与后续使用位置。
metadata: {"pix":{"schema":1,"version":"1.1.0","title":"资源追踪","include":["资源历史","写入者","消费者","资源版本","资源别名","读写链","跨队列","最后写入","覆盖写","资源追踪"],"exclude":["工程资源路径"],"requires":[],"recommends":["capture-evidence","analyze-shader"],"conflicts":[],"risk":"read-only","defaultReferences":[]}}
---

# 资源追踪

研究模式用 pix_trace_resource_chain 以 GID 和槽位定位。比较物理对象及视图重叠、丢弃和后续部分覆盖。同步顺序仅证明先后。问到像素归属时转像素历史与通道取证。

- 从 `pix_get_context` 的纹理选择或 `pix_get_event` 的槽位确定资源。使用工具返回的十进制字符串 ID。记录关联事件、绑定位置、格式和已知视图范围。
- 用 `pix_get_resource_history` 查询访问记录。先查看主要写入者和后续读取，再对照代表事件的绑定，区分 Clear、Barrier、Read、Write 和 ReadWrite。
- 沿同一队列的事件索引解释访问。跨队列的因果先后需要单独的同步证据。子资源范围以实际记录为准。对可以定位的关键访问使用 `[Global ID 数字]`。

需要确认 Pass 之间的资源交接、部分写入或子资源时，通过 `pix_load_skill` 加载本 Skill 的 `resource-handoffs` [参考页](references/resource-handoffs.md)。

整帧交接使用 direction=before／after 和 order=nearest，从精确原生行追溯。核对绑定的 Mip／切片及实际读写，跨队列另查 D3D12 fence 和可能的竞争写入。
