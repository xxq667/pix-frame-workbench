---
name: analyze-shader
description: 在 PIX 中用捕获的源码或 IL 和事件绑定解释 Shader 的计算与数据流。
metadata: {"pix":{"schema":1,"version":"1.1.0","title":"Shader 分析","include":["DXIL","HLSL","Shader 分析","计算过程","SSA","cbuffer","CBV","Shader 数据流","Shader 指令","纹理解码"],"exclude":["编译报错","候选写入"],"requires":[],"recommends":["trace-resource","capture-evidence"],"conflicts":[],"risk":"read-only","defaultReferences":[]}}
---

# Shader 分析

在研究模式优先用 pix_trace_shader_value 指定阶段、寄存器与分量，沿 extractvalue 查到分支或写出。常量用 constants 分区，回放可用时设置 readConstants。对动态堆索引、控制流和纹理坐标保留不确定性。需要实际绑定时转资源追踪。

- 通过 `pix_get_event` 确认可回放的 Global ID，以及实际绑定的 VS、PS、CS 或其他阶段。用 `pix_get_shader` 读取对应阶段的代码和绑定。
- 按局部数据流解释结果，关联资源、寄存器和空间、常量缓冲区绑定以及输出位置。明确结论来自捕获源码、IL 或绑定推断。具体常量值需要独立证据。
- 用 `[Global ID 数字]` 标记可定位的 Shader 事件。代码不可用时，报告已知的阶段、绑定和缺少的证据。

需要指定源码或 IL、翻页或核对寄存器时，通过 `pix_load_skill` 加载本 Skill 的 `source-and-il` [参考页](references/source-and-il.md)。

读取原生字节码指纹或资源指令映射时，使用 `pix_get_shader_metadata`。用户要求编译 DXBC 候选时，通过 `pix_load_skill` 加载 `dxbc-workspace` [参考页](references/dxbc-workspace.md)。

PIX 已开启 Shader 调试时，用 `pix_get_shader_debug_session` 核对事件、阶段、调用和指令。用户明确要求步进时，用 `pix_step_shader_debug_session` 传入刚读取的位置。每次步进后读取新位置再判断。
