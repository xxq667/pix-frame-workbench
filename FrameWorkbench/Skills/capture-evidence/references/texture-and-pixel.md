# 纹理与像素

用 pix_get_event 查对应事件的已绑定视图。pix_get_texture_evidence 的 PNG 是 PIX 默认色阶下的预览。HDR、高精度和深度数值优先看 pix_get_pixel 的原生读数。像素坐标以所选 Mip 的左上角为原点。

pix_get_pixel_history 返回原生记录、写入前后位模式和丢弃原因。保留 PIX 返回的范围和状态。部分历史可以支持已出现的写入证据。跨队列分析仍需要 Fence 或其他同步记录。
