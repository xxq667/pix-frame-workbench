# DXBC Shader 工作区

调用 `pix_get_shader_metadata` 核对事件、阶段和入口。`pix_prepare_shader_workspace` 将自包含 HLSL 草稿和捕获指纹、回放版本、Shader 字节码指纹绑定。草稿和候选均通过作业 ID 读取。

用 `pix_compile_shader_workspace` 编译 DXBC SM5 草稿。记录编译诊断、接口块比较和候选回执。接口块相符时，可以陈述所检验的资源布局、签名和相关容器块一致。实际效果需要在 PIX 中另行验证，回执的 `replayApplied` 字段表达当前应用状态。

「监视 HLSL 草稿」打开可编辑副本。保存后会生成新候选。对于具备单份可编辑捕获源码和未修改 PIX 回放版本的 Shader，用户可以在聊天的候选卡片选择「检查并应用到 PIX」，复核目标与影响范围后确认。工作台验证 PIX 实际执行的指令和接口，随后提供「撤销 PIX 替换」。
