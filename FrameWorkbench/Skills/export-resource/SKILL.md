---
name: export-resource
description: 导出 PIX 已绑定资源及可复核清单。
metadata: {"pix":{"schema":1,"version":"1.1.0","title":"资源导出","include":["导出资源","原生导出","导出 DDS","导出纹理","导出 Shader","导出回执"],"exclude":["只看预览","不要导出","不导出"],"requires":[],"recommends":["capture-evidence"],"conflicts":[],"risk":"local-export","defaultReferences":[]}}
---

# 资源导出

明确要求写入时才导出，保留原生行、视图、回放版本、文件哈希与作业 ID。DDS 表示可读视图，无法推定未记载的子资源。超时后先核对回执。

- 用 pix_get_event 查用户指定 Draw 或 Dispatch 的 Global ID、资源 ID 和槽位。对 Shader 用 pix_get_shader 确认阶段和可读的表示。
- 用户要求文件时调用 pix_export_resource。纹理可保存为所选子资源的 PIX 默认显示 PNG 或原生绑定视图的 DDS。缓冲区保存为绑定视图字节；Shader 可导出捕获源码、IL 或回放字节码。
- 用 pix_get_mesh_input 核对网格输入。支持的 IA 三角形列表可导出为只有 POSITION 和索引的 GLB，文件包含 PIX 原生输入位置。
- 用 pix_get_export_status 复核作业。把作业 ID、内容和缺少的信息与用户的需求对应起来。聊天中的导出按钮可打开清单和文件。
