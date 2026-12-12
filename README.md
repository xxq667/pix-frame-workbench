# PIX Frame Workbench

面向 D3D12 图形程序员和渲染技术美术的 PIX 画面调试工作台。打开 GPU 捕获，先看最终画面，再从事件树、纹理绑定或顶部资源轨道定位问题。基于 Microsoft PIX **2611.19 x64**。

[English quick start](README.en.md) · [工作台操作说明](FrameWorkbench/Usage.zh-CN.md)

本地源码版支持手动分析渲染效果。用[通道分析](FrameWorkbench/Usage.zh-CN.md#gbuffer-解码与通道分析)查看同一绘制的多个输出、锁定像素、解码法线、提取位域并统计选区。右键把事件或通道加入[效果专题](FrameWorkbench/Usage.zh-CN.md#效果专题)，按需整理皮肤、头发、阴影、AO 和 Bloom 的证据及 UE 实验。没有 AI 或整帧图也可使用手动流程。

在内置 AI 对话中发送「绘制整帧渲染流程图」。工作台核对当前捕获的原生事件、资源和回放图，再在 PIX 标签中发布。打开捕获时默认显示输出画面。

「AI 对话」使用本机 Codex 的 ChatGPT 订阅。工作台内置 PIX Skill 和 MCP，可查询事件、管线、资源历史和 Shader，在 RT 上取图、标注、读取像素并跳回捕获证据。资源和 Shader 候选可保存到工作台管理的作业目录。工具对应关系见 [RenderDocBread 迁移对照](FrameWorkbench/RenderDocBread-Migration.zh-CN.md)。

## 下载使用

1. 从 [GitHub Releases](https://github.com/xxq667/pix-frame-workbench/releases/latest) 下载并双击 **PIX-Frame-Workbench-Setup-x64.exe**。同页提供 `SHA256SUMS.txt`。
2. 已安装匹配版本时，启动器会直接生成并打开工作台。首次使用可点击「安装官方 PIX」，在微软安装向导中完成安装。也可以选择含有 `WinPix.exe` 的原版安装目录。
3. 打开 `.wpix` 后进入「画面调试」。顶部 Pass 条显示阶段范围，资源色带可跳转到对应事件。原生布局和时间线可从「布局 → 应用布局 → Default」打开。

工作台生成在 `%LOCALAPPDATA%\PixFrameWorkbench\releases\<版本>`。再次双击同一 Release 的安装程序即可启动。安装日志位于 `%LOCALAPPDATA%\PixFrameWorkbench\install.log`。

## 从源码构建

在 Windows x64 上安装 .NET 10 SDK 和微软官方 PIX 2611.19 x64，然后从仓库根目录运行：

```powershell
.\scripts\Build-Release.ps1 -PixDirectory 'C:\Program Files\Microsoft PIX\2611.19'
```

安装包和校验文件生成在 `dist\`。制作独立工作台副本可运行 `FrameWorkbench\Build-FrameWorkbench.ps1`，并传入原版 PIX 与目标路径。

## 许可证

工作台项目使用 [MIT](LICENSE)。保留 [ILSpy](Localization/ILSpy-LICENSE.txt) 和 [Mono.Cecil](licenses/Mono.Cecil-LICENSE.txt) 的原许可。Microsoft PIX 由微软单独授权，启动器通过微软官方渠道获取，补丁在本机应用。项目由社区维护。[微软 PIX 下载页](https://devblogs.microsoft.com/pix/download/)
