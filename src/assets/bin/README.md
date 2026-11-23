# 原生二进制资产（不入库）

三个文件来自 [netchx/netch v1.9.7 官方 Releases](https://github.com/netchx/netch/releases/tag/1.9.7)（GPLv3）：

| 文件 | 说明 |
|------|------|
| `Redirector.bin` | netch C++ 透明代理 DLL（基于 NetFilter SDK/nfapi），提供 `aio_*` 导出函数 |
| `nfapi.dll` | Redirector 的运行时依赖（NetFilter SDK 用户态库） |
| `nfdriver.sys` | `netfilter2` 内核驱动（WFP），由 `aio_register("netfilter2")` 安装到 System32\drivers |

`.gitignore` 已屏蔽这三个扩展名（*.bin/*.dll/*.sys），重建方法：
1. 下载 <https://github.com/netchx/netch/releases/download/1.9.7/Netch.7z>
2. 解压，将 `Netch/bin/{Redirector.bin,nfapi.dll,nfdriver.sys}` 复制到本目录

> GPLv3 合规：分发本软件时需遵守 GPL 开源义务并在关于页声明来源。
