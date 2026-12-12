# PIX Frame Workbench

A D3D12 frame-debugging workspace for graphics programmers and technical artists. It adds a Pass and resource timeline, a compact event browser, and a texture-first layout to Microsoft PIX **2611.19 x64**.

In the source build, **Channel Analysis** (通道分析) lets you inspect native texels across render targets, decode normals, extract packed fields and compare regions. **Effect Topics** (效果专题) groups selected draws, dispatches, textures and channel observations alongside notes for Unreal Engine experiments. Both features work without AI. See the [Chinese usage guide](FrameWorkbench/Usage.zh-CN.md#gbuffer-解码与通道分析).

AI Chat uses the ChatGPT subscription signed in to your local Codex installation. It includes PIX Skills and an MCP server for capture events, pipeline bindings, resource history, shader inspection, texture and pixel evidence, and managed exports.

[简体中文](README.md)

## Install and run

1. Download **PIX-Frame-Workbench-Setup-x64.exe** from [GitHub Releases](https://github.com/xxq667/pix-frame-workbench/releases/latest) and double-click it. The release includes `SHA256SUMS.txt`.
2. Setup can use a matching PIX installation, let you select its folder, or launch the Microsoft installer. Complete the Microsoft wizard when prompted. Setup creates a separate local workbench and launches it.
3. Open a `.wpix` GPU capture. Click a Pass to jump to its first action. Click a resource mark to jump to the nearest event. Use **Layout → Apply Layout → Default** for the original PIX layout.

The workbench lives under `%LOCALAPPDATA%\PixFrameWorkbench\releases\<version>`. Run the same setup to reopen it. Diagnostic logs are in `%LOCALAPPDATA%\PixFrameWorkbench\install.log`.

## Build

On Windows x64, install the .NET 10 SDK and official PIX 2611.19 x64, then run:

```powershell
.\scripts\Build-Release.ps1 -PixDirectory 'C:\Program Files\Microsoft PIX\2611.19'
```

The setup and checksum are written to `dist\`. The project uses the [MIT license](LICENSE) with separate [ILSpy](Localization/ILSpy-LICENSE.txt) and [Mono.Cecil](licenses/Mono.Cecil-LICENSE.txt) notices. The Microsoft installer is fetched directly from Microsoft. The patches are applied on your machine. This is a community project. [Microsoft PIX downloads](https://devblogs.microsoft.com/pix/download/)
