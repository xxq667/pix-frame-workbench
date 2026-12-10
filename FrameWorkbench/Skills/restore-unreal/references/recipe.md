# UE 资产与渲染配方

- 从 MCP 读取当前配方。每个网格和纹理引用还原包内的导出 ID。材质以参数和按依赖顺序列出的 Material Function 构成，在 UE 中生成 Material、Material Instance 和静态网格 Actor。Custom 表达式用局部、可读的 HLSL 表达捕获中的计算。
- 相机、灯光、网格位置用 UE 厘米，角度按 roll、pitch、yaw 的顺序使用度。GLB 保留捕获的 IA 数值，UE Interchange 按 glTF 坐标和单位解释它。根据已知源空间在网格配方中给出旋转、位移和缩放，并记录需要用户补充的变换。
- 用 `color`、`linear`、`normal` 指定纹理角色，按取证填写寻址和过滤。常量从包内的缓冲区证据读取后写成命名参数。捕获的阴影、环境光、后处理及其他引擎依赖需要各自的证据。
- 批处理使用关联的 UE 编辑器和 D3D12。目标工程打开时先保存并关闭，再重新提交。作业输出位于回执中的目录，项目内的资产位于 `/Game/PixRestoration` 下。PNG 与 HDR EXR 各有独立文件和哈希。
