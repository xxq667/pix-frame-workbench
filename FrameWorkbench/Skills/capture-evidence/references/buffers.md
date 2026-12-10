# 缓冲区

用 pix_get_event 找到绑定的 stage、register、space 和槽位，用 pix_get_buffer_data 读取页。偏移相对 PIX 返回的缓冲区视图，使用十进制字符串。按 nextByteOffset 翻页。

Base64 解码后按已核实的布局解释具体字段。只有字节和物理偏移时，可以给出十六进制字节或明确请求的类型解释。Shader 源码中的变量名和类型需要与实际读取的位置对应。
