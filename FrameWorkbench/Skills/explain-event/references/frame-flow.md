# 帧渲染流程图

## 清点和拆解

1. 明确要求绘制或重分析整帧时，调用 pix_prepare_frame_render_flow。查看 nativeAudit 与 section=audit，沿 section=candidates 页码浏览全部队列。候选由原生动作、作用域、目标绑定变化和 PSO 切分。候选是取证边界。合并同用途动作，保留用途不同的阶段或步骤。缺原生队列时等候后重新准备。
2. 先把原生动作范围组装为可持续修订的草稿。关注大段中的目标、Shader/PSO 或读写变化，选实际原生行调用 pix_inspect_frame_render_stage。indices 一次检查同一队列的 1–8 个代表行，给出 Shader 标识、输入和所有已观察输出；单行 index 查询有分页详情。无需逐 Draw 读取。捕获很大时先提交覆盖全帧的初稿，然后修订各关键模块。大段未调查时明确写 gap，保留真正的待查范围。
3. 按队列正向清点有产出的分支。从最后的实际 Present 反查输入、覆盖写入和各关键结果的读者。对没有接到 Present 的有实质输出分支，保留已确认的结果和待查消费者。验证跨队列资源须核对 fence。作用域或资源名用于选择调查对象。照明路径、阴影和后处理名称需要 Shader、状态和资源实际用途支持。
4. 取证顺序优先场景颜色形成、显著的输入/输出转换、界面合成、最终呈现。对于尚不明确的大段，先用批量检查缩小范围，再阅读相关 Shader 源码或 IL，Shader 工具传 flowId。优先为可解释的关键输出取图，同时覆盖较早的关键产出事件和关键 MRT 深度。取图传 queue、index、globalId、resourceId 和 slot，主视图优先 primary。补充图可 detail。对照只配对已验证同子资源和显示映射的两个有序快照。多个相邻事件号不代表同一资源流。

## 提案和审阅

- 阶段 title 写已证实的用途，summary 用简短句子说明变化和作用。步骤 steps 记录实际动作行、简短步骤标题、计算说明和证据。source 用 api、pipeline、shader 或 preview；shader 须用带 flowId 的 Shader 读取并填写可核对的 anchor。
- algorithm.inputs 和 outputs 每项写 index、resourceId、slot、purpose。外部或历史输入应有可定位的历史或 API 边界，use 记为 external；终结输出只能在确证的 Present 用 terminal。已核实写入且完整历史中本帧没有后续读者的独立产出，可用 frame-end 记录帧内边界。其他产出追踪下游，必要时 use=unresolved 并记录 gap。对观察到但不需要截图的附件写 algorithm.omissions，精确写 index、resourceId、slot 和 reason。资源 ID 用十进制字符串。每个阶段只记录解释该模块所需的读写和步骤。
- 已确认连线提交 links。字段为 fromQueue/fromIndex/toQueue/toIndex/resourceId，消费端 PIX 资源 ID 确实不同可另填 toResourceId。两端需要唯一绑定、可比较子资源、读写历史和顺序。Host 会把不能证明的边保留为具体审阅缺口。图上的顺序箭头只表达同队列顺序。
- pix_validate_frame_render_flow 首次提交 proposal。若返回 state=running，用 pix_get_frame_render_flow 的 section=validation 等待该修订并读取进度，直到返回 validated 或错误。校验结束后，按 section=review 分页补查。用 baseRevision 与 stageUpdates 更新出问题的阶段，键是 section=stages 给出的 0 起算 ordinal。需要调整全局边时可同时提交 links。拆分或合并阶段时重新提交 proposal。

## 逐卡验收与发布

- 校验器按代表行和输出槽自动取图。在 evidence 分区读取 evidenceId，以 images 为关键图补写实际内容、下游用途和 channels。每个通道组填写 channel、label、description、evidenceIndex、anchor；跨队列另填 evidenceQueue。引用生产或已核实消费者的 Shader 原文，原生颜色或深度可引用精确格式、API 或“槽位 #资源号”。绑定但未写入的附件通过 omissions 引用本事件实际 Shader 片段 anchor 或明确的只读历史。
- 每个连续候选都要有本范围内的代表步骤。核对跨阶段和阶段内写入版本，并检查中间写入、局部更新、累积、队列 fence 以及外部输入。辅助缓冲区可使用原生数据证据。批量代表行读取失败时沿已有进度逐行重试。
- machineComplete 后用 section=cards 分页阅读当前修订的可见内容。核对各卡的用途是否出现在标题或正文、每张关键图的分量及依据、输入来源、实际消费者及其画面贡献。若阶段写作“处理颜色”但计算已明确，用 stageUpdates 修订标题和说明，复核上下游。
- 用 pix_validate_frame_render_flow 提交 baseRevision 和 cardReviews 数组，每项填写 ordinal、conclusion、evidenceIndex、visibleText 和 evidenceQuote。visibleText 摘录卡面可见文字，evidenceQuote 引用该行 Shader 原文、原生 API、绑定格式或“槽位 #资源号”。conclusion 说明卡片对哪项已核实的计算、通道或交接给出了准确说明，evidenceIndex 是卡片内原生行。分批提交直到 analysisComplete。
- 用户明确要求整帧绘图时，用 pix_publish_frame_render_flow(scope=frame) 发布当前已校验的 revisionId。证据有效的未完成版本也可保存、打开和导出。根据回执分别报告 coverageComplete、analysisComplete、persisted 和 windowOpened。needs_review 表示修订或证据完整性需要修复。查看 coverage 分区定位未覆盖原生行，查看 review-groups 汇总同一事件资源版本的待办，查看 review 取得精确槽位和操作建议。

逐卡审阅时分页读取 cards 和 card-media。按行优先顺序对照实际图片、槽位、子资源、通道与上下游说明，再提交 cardReviews。图片无法判读时保留具体缺口。

分析完成条件为全帧覆盖、实质缺口清零以及逐卡审阅通过。review 的 blocking、key、slot 和 impact 定位具体问题。先修影响主流程的项。独立分支的步骤已有 Shader 证据、具体动态资源身份仍未知时，可在该阶段提交 localGaps，每项填写 index、code、reason、anchor，以及对应的 resourceId、slot。说明省略连线后读者如何理解贡献。未参与计算且有 Shader 依据的通道可填 participates=false。局部待核实随卡片一起发布。

主链使用动态描述符且缺少原生绑定时，可以在候选输入和实际输出的相同行列用 pix_get_pixel 取至少两组有区分度的原始值，按当前 Shader 复算。通过后在阶段 comparisons 提交 index、resourceId、slot、sourceIndex、sourceResourceId、sourceSlot、shaderAnchor、explanation。逐卡审阅核对返回的采样值、计算过程和结论，始终标清实际描述符身份待核实。复算不符或主流程仍无法确定时，向 cardReviews 填写 blockingReason，保留草稿。

补证调用使用待办的 findingKey。同一项最多尝试两种不同路径；重复查询须有该项的新线索。每三分钟检查该项的证据，两次无进展结束补查。卡片审阅与发布可以在仍有局部待核实时完成。
