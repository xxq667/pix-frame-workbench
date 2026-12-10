---
name: explain-event
description: 在 PIX 中根据捕获证据解释 Draw、Dispatch、Pass 或整帧渲染过程。
---

# 事件与整帧解释

- 用 `pix_get_context` 确认本轮捕获、队列和回放状态。针对单个 Draw 或 Dispatch，用 `pix_get_event` 对照调用、参数与绑定。需要解释计算时再读取对应 Shader。
- 针对 Pass 或整帧，调用 `pix_get_frame_outline` 按队列分页定位重要工作。通过范围两侧的代表事件、绑定和资源历史解释效果怎样产生、流向哪里。Marker 和已发布的阶段文案可作为调查线索。结论中标注具体证据和推断。
- 同一 Global ID 可能对应共享回放位置的原生行。按队列和事件索引查看具体行。使用工具验证可跳转的 `[Global ID 数字]` 引用。

用户明确请求绘制或重绘整帧流程图时，通过 `pix_load_skill` 加载本 Skill 的 `frame-flow` [参考页](references/frame-flow.md)。
