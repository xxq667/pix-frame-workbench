---
name: project-assets
description: 在 PIX 当前捕获绑定的项目中查找可关联的资产。
metadata: {"pix":{"schema":1,"version":"1.1.0","title":"工程资产索引","include":["工程资产索引","查找工程资产","项目资产检索","交付工程"],"exclude":["只分析抓帧","仅查看管线"],"requires":[],"recommends":["export-resource"],"conflicts":[],"risk":"project-access","defaultReferences":[]}}
---

# 工程资产索引

仅在完整工具模式且用户要求关联工程时使用。RE9 研究优先检索 pix_search_knowledge，避免启动无关工程任务。

- 用 pix_get_project 查看用户在 PIX 中选择的工程。只有在任务需要工程资产时才建立或刷新索引。
- 用 pix_index_project_assets 生成资产快照，再用 pix_query_project_assets 根据相对路径和扩展名分页查找。用同一快照 ID 翻页。
- 将匹配结果标明为候选。确认捕获资源的来源还需要名称、格式、内容或引擎引用等独立证据。索引报告截断或访问受限时，应在结论中保留该范围。
- 用户要求向工程交付文件时，用 pix_deliver_project_export 提交已验收的导出作业。写入中断时先用 pix_get_project_delivery 核对文件和清单。文件回执表示已落盘，编辑器导入结果需要独立观察。
