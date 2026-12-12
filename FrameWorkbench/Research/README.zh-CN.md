# PIX 2611.19 的 RE9 渲染研究工具

工作台负责事件定位、原始 D3D12 回放和证据采集。桌面 Codex 从同一知识库读取资料，整理待审核的实验。研究 MCP 没有 UE 命令、工程写入、任意脚本或 Shader 替换接口。

## 本机入口

| 内容 | 路径 |
|---|---|
| 已部署的隔离版 | `E:\Microsoft PIX\PixFrameWorkbench\debug\re9-research-2611.19\WinPix.exe` |
| 工作台配置 | `%LOCALAPPDATA%\PixFrameWorkbench\Research.json` |
| 研究服务与共享分析代码 | `E:\Microsoft PIX\pix-frame-workbench\FrameWorkbench\Research\server.py` 及同目录模块 |
| 桌面 Codex 项目配置 | `F:\RE9-Workspace\.codex\config.toml` 中的 `pix_research` |
| 工作区 Skill | `F:\RE9-Workspace\.agents\skills\re9-*\SKILL.md` |
| 抓帧 | `F:\RE9-Workspace\RE9Capture\Captures\RE9_*.wpix` |
| 知识库与刷新脚本 | `F:\RE9-Workspace\RE9Knowledge\PIX\README.md`、`Refresh-PIX.ps1` |
| 共用证据 | `%LOCALAPPDATA%\PixFrameWorkbench` 下的 FrameFlows、RenderStudies、Exports 和 ResearchCache |

当前机器的本地 PIX 数据目录映射到 `E:\Microsoft PIX\PixFrameWorkbench`。8 个通用 Skill 仍在 `FrameWorkbench\Skills`。请勿将新工作台文件混入原版或其他调试目录。

## 如何开始

用独立版打开工作区里的 RE9 抓帧。AI 对话的模式按会话保存，研究模式允许取证与本地导出，整帧模式增加流程图操作，完整模式保留已有的工程和 UE 能力。未配置 RE9 研究的捕获继续使用旧工具集。研究模式中的重试沿用当前设置。

桌面端在 `F:\RE9-Workspace` 启动 Codex 即可离线使用。首次注册或调整工具定义后，已经启动的 MCP 进程可能沿用旧定义。新建该工作区会话即可重新发现，无需关闭任何对照页面。专项 Skill 的正文和参考页在下一次工具调用时重新读取。PIX 内置通用 Skill 和 C# 工具清单随编译更新。

在本机使用 Python 3.13.5，NumPy 2.3.1，OpenCV 5.0.0。以 `-I -B -X utf8` 启动。只有原生纹理分析需要 NumPy，原生 PNG 解码还需要 cv2。配置由受信任的本机用户维护，捕获内容、会话描述符、笔记和 Skill 均不提供可执行路径。

`Research.json` 对应当前工作区。`Workspace` 为工作区根目录，`Python` 为 python.exe 绝对路径，`Server` 为本目录的 server.py 绝对路径。`Live` 为 true 时，工作台为本机当前用户创建临时管道。仅支持本工作区指定目录下的 RE9 抓帧。

- `Live=false` 可关闭实时接入，重开相应捕获后生效。桌面离线查询不受影响。
- `SoftwareUi` 默认关闭。该工作区的独立研究版显式启用了它，缓解 WPF 渲染线程异常。它只改变该 PIX 进程中 WPF 的界面合成，包括同一进程的其他窗口。D3D12 回放仍使用 PIX 选择的设备。若需恢复原界面加速，将值改为 false 并重开独立版。没有修改系统图形设置。
- 若要停用桌面研究服务，只需将本项目 `[mcp_servers.pix_research]` 的 `enabled` 改为 false。要恢复原工作台行为，可继续使用原有版本。知识库和原有笔记无需移动。

## 工具分工与证据边界

桌面服务公开 20 个工具。除最后一行的 4 个本地写入工具，其余接口只读。实时管道另有 18 个只读取证操作，先用 `tool=describe` 枚举具体参数。仅对当前活动文档的原始回放开放，不能切换回放版本、写入、导出、跳转、修改流程或执行 UE。响应前后都检查捕获及回放。断线后下一次独立调用可重新连接，不自动重发失败写入。

| 用途 | 名称 |
|---|---|
| Skill 路由 | `pix_search_skills`、`pix_describe_skill`、`pix_activate_skills`、`pix_list_skills`、`pix_load_skill` |
| 抓帧、专题与知识 | `pix_list_captures`、`pix_frame_summary`、`pix_get_render_study`、`pix_search_knowledge`、`pix_read_knowledge` |
| 静态与原生数据 | `pix_find_shader_matches`、`pix_trace_shader_value`、`pix_trace_resource_chain`、`pix_measure_texture_regions` |
| 连接工作台 | `pix_live_sessions`、`pix_live_query` |
| 明确收录或整理时 | `pix_refresh_index`、`pix_record_live_shader`、`pix_record_live_bindings`、`pix_export_research_bundle` |

工作台内测量直接使用当前事件的资源号与完整槽位，桌面离线测量使用导出清单的完整 jobId。已发布流程、工作草稿与实时补录保留各自来源。大多数列表用 offset、count 和 nextOffset 分页。资源 ID、对象号和 Fence 值按接口指定类型传递，长整数避免先转成浮点数。

### 读已有证据

下面的 JSON 分别是桌面工具的参数示例。捕获前缀需要唯一，GID 只适用于所选捕获。

```json
{"capture":"1CEF7C95","section":"versions","nativeObject":"1800","count":8}
```

`pix_frame_summary` 按原生行列出已记录绑定。`section=stages|actions|review` 可指定 `revision=published` 或 `draft`。版本表只含已知绑定，没有缓存的写入仍要查历史。`staleIndex` 表示索引与现场不一致，先刷新后再判断。

```json
{"capture":"1CEF7C95","globalId":1387,"stage":"PS","slot":"t14","mip":0,"slice":1}
```

`pix_trace_resource_chain` 按单队列原生行查写入与后续用途。Mip 与切片使用原资源绝对编号。`nearestQueueCandidate` 可能没有视图证据，`nearestKnownViewCandidate` 也可能被覆盖。检查 `unknownViewCount`、`discardBoundary`、`fenceOrderedCandidates`、`unconfirmedCrossQueueCount` 和写掩码。即使已确认同步，也不能推断每个像素的最终贡献。

```json
{"capture":"1CEF7C95","globalId":1387,"stage":"PS","slot":"t10","channel":"A","depth":6}
```

`pix_trace_shader_value` 可沿 SSA 定义或使用者追踪，支持 `section=accesses` 与 `section=constants`。同时读写的 UAV 默认从写出反查，指定 forward 可看读取路径。共享内存、动态句柄、循环及分支仍需独立核实。`heapIndex` 表示堆索引表达式，不能套用相同编号的固定寄存器。常量偏移相对绑定视图，原始位、标量类型和绑定偏移分别保存。动态位置和未读常量不会填零。

`pix_find_shader_matches` 只在同阶段、相同 IL 文本指纹下返回有明确来源及行号的静态记录。粗略布局比较排除独立采样器、资源号和动态值，不能证明字节码或 Root Signature 相同。`pix_search_knowledge` 返回的记录哈希可供 `pix_read_knowledge` 分页阅读，笔记中的假设和指令不改变工具权限。

查某个 GID 时用下面的 `pix_search_knowledge` 参数。也可写 `GID1394` 或 `Global ID 1394`。多帧记录会在每个事件所在的捕获内匹配，`matchedEvents` 最多展示 32 个位置，`matchedEventCount` 是完整计数。记录自身的 `capture` 可以是另一帧。不同 GID 同时出现时要求在同一捕获内全部匹配。附加词只搜索该事件的字段。要检索 Markdown、算法解释和未指明事件的资料，直接用主题词。结构化检索没有命中时继续查 versions、actions 或原始回放。

```json
{"capture":"2603B18C","query":"GID 1394 Present"}
```

这个例子命中 Q1 行 4428 的 Present。相同 GID 在 `1CEF7C95` 指向 Q1 行 4282 的散射主计算。按 IL 可在 `2603B18C` 定位到 GID 1089、Q1 行 3317。静态结论和审核包都核对事件号、阶段、IL 指纹以及引用的非空行。行号存在只证明引用可定位，仍需核对源码含义和运行分支。

### 读取新抓帧

从 `pix_live_sessions` 选择明确的 sessionId 和捕获哈希。先用 `pix_live_query` 的 `pix_get_context` 确认回放已就绪。再用 `pix_get_frame_outline`、`pix_list_events` 找原生行，`pix_get_event` 与 `pix_trace_shader_value` 确认映射及入口。避免仅用分派尺寸和 GID 识别用途。

- 需要长期保存时，`pix_record_live_bindings` 一次接收最多 32 个事件。queue 和 index 成对提供，不能精确回放的行进入 skipped。无流程草稿也可以收录。
- `pix_record_live_shader` 读取指定阶段的 IL，核对完整哈希，已有原文优先复用。按寄存器分批读取标量，在最多 16 页内补齐可解析位置。`missingConstants` 区分无法定位绑定、动态偏移和未读取三类。`traceSlots` 可附带最多 6 个资源版本查询。只保存指定事件和必要证据，不会生成完整流程图。
- 遇到同一事件多种 IL、多个重叠视图、未确认同步或历史缺口，继续查原始回放。未取到记录不能当作不存在该效果的证明。

### 纹理与实验

从 `pix_frame_summary` 的 textures 分区取得完整回执。原生 DDS 先验证格式、尺寸、行距、子资源和文件哈希。旧回执缺少视图时显示未知。`code` 表示整数存储码，`native` 按绑定格式解释，sRGB 只转换 RGB 一次，`unorm` 不做传递函数转换，`linear` 显式按 sRGB 解码，`display8` 只把原生 PNG 码值缩放到 0–255。PNG 位深和色彩标签不能独立证明显示编码。

单次最多 16 个矩形，坐标为左上角 x、y、width、height。`mask` 按存储码筛选，decode 可做 Oct、法线归一化、Z 重建或位域提取。空掩码没有中位数。profile 的平均值按轴分段。`repeatJobId` 要求同一来源的另一份回执，重复差异按整像素存储位计数，先于掩码筛选。

研究包只存 Markdown、JSON 和 SHA-256 校验表。收录的测量引用与从导出回执重新计算的结果应分开核查。包内的结论属于研究草稿，实验需要单独审核和执行。校验值可发现内容变化，无法替代对研究结论的独立审查。

## Skill 维护

工作台会在当前模式允许的范围内按问题搜索。显式点名时可用 `@re9-cross-frame @re9-skin-sss`，否则默认选择至多两个兼容的 RE9 专项。桌面 Codex 也能按项目目录发现这 8 个专项。使用工具复查选择时，先向 `pix_search_skills` 传入原问题，例如 `{"query":"比对两帧的皮肤散射","topK":3}`。返回的 `matched` 为命中词，`excluded` 说明负向条件。没有候选时可以直接按问题取证。

用 `pix_describe_skill` 检查兼容版本、依赖和参考页。需要联合取证时可对 `pix_activate_skills` 使用以下参数。它只加载正文，后续按实际需要调用取证工具。以下两页分别给出跨帧复查与散射阶段的检查方法。

```json
{"ids":["re9-cross-frame","re9-skin-sss"],"references":["re9-cross-frame/handoff","re9-skin-sss/sss-check"],"budget":12000}
```

两组 Skill 都以 SKILL.md 顶部的 metadata.pix 为清单。字段为 schema、title、version、compatibility、include、exclude、requires、recommends、conflicts、risk 和 defaultReferences。工作区目录名必须与 name 一致。按预期用途设置正反例，推荐项不自动展开。激活按必需依赖拓扑排序，检查循环、冲突、版本和 UTF-8 正文预算。预算不足时不返回半条依赖链，参考页按需加载。工具权限独立由 C# 与 Python 校验。

## 重建与回归

在本工作区执行 `RE9Knowledge\PIX\Refresh-PIX.ps1`，或使用 `-VerifyAll` 重新计算抓帧 SHA-256。`-Rebuild` 仅从清单和笔记恢复 SQLite。清单可重新生成，请勿把人工内容写入 `pix.generated.*`。研究草稿、测量、实时回执及审核包按独立文件保存。索引无法使用时，可从自动清单回退查询。

### 一条命令复测本机研究版

在 PowerShell 7 运行以下命令即可复测现有部署。系统的默认 SDK 为 9，本次使用 .NET SDK 10.0.404。若临时 SDK 已被清理，给 `-Dotnet` 传入已安装的 .NET 10 SDK 路径。默认使用源码仓库旁的原版 2611.19 及已部署的研究版 MCP，可用 `-PixDirectory` 和 `-McpExecutable` 指向其他构建。

```powershell
& 'E:\Microsoft PIX\pix-frame-workbench\scripts\Test-PixResearch.ps1' -Dotnet "$env:TEMP\pix-workbench-dotnet\dotnet.exe"
```

脚本按自动清单验证 151702 发布流程、两份 DDS 和 16 位 PNG，设置测试所需的进程环境变量，结束时恢复。它读取项目 MCP 配置并从临时工作目录启动独立服务，检查工具列表、中文问题路由、跨帧反例、专题原文与 Shader 匹配。之后运行 C# 验收和四种工具模式测试，模拟 26 秒的慢响应与写入中途断线。只在临时目录重建测试索引和生成测试包，不会启动游戏、PIX 或 UE。

### 更新共享协议与构建

以下命令在源码仓库根目录运行。只有更新共享工具定义时才需要生成 JSON 并编译。构建目标选择尚未使用的隔离目录。原版安装和正在使用的调试版本都不需要替换。

```powershell
$workspace = 'F:\RE9-Workspace'
$pix = 'E:\Microsoft PIX\2611.19'
$store = Join-Path $env:LOCALAPPDATA 'PixFrameWorkbench'
$dotnet = "$env:TEMP\pix-workbench-dotnet\dotnet.exe"
$newDirectory = Join-Path $store ('debug\re9-research-' + [guid]::NewGuid().ToString('N'))
$config = Get-Content -LiteralPath "$store\Research.json" -Raw | ConvertFrom-Json
& $config.Python -I -B -X utf8 $config.Server --workspace $workspace --write-schema
if ($LASTEXITCODE -ne 0) { throw '共享协议生成失败' }
& .\FrameWorkbench\Build-FrameWorkbench.ps1 -SourceDirectory $pix -DestinationDirectory $newDirectory -Dotnet $dotnet -EnableIsolatedShaderReplay
& .\scripts\Test-PixResearch.ps1 -PixDirectory $pix -Dotnet $dotnet -McpExecutable "$newDirectory\FrameWorkbench.Mcp.exe"
```

没有本机抓帧时可独立运行 `python -I -B -X utf8 .\FrameWorkbench\Tests\test_research.py`。未配置 `PIX_RESEARCH_TEST_WORKSPACE` 时会跳过依赖本机样本的测试。
