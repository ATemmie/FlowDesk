# FlowDesk 带宽台

FlowDesk 是一款 Windows x64 桌面带宽管理工具。下载占满带宽时，你可以只给下载程序设上限，给视频通话或其他应用留出带宽。同一个程序的多条代理连接共享一个上限。

**[下载 Windows x64 完整包 · v2.0.0](https://github.com/ATemmie/FlowDesk/releases/download/v2.0.0/FlowDesk-v2.0.0-win-x64.zip)** · [独立 EXE](https://github.com/ATemmie/FlowDesk/releases/download/v2.0.0/FlowDesk.exe) · [校验值](https://github.com/ATemmie/FlowDesk/releases/download/v2.0.0/SHA256SUMS.txt) · [更新日志](CHANGELOG.md)

![FlowDesk 浅色界面，两个测试程序同时传输数据，橙线为下载，蓝线为上传](docs/preview.png)

[查看深色界面](docs/dark.png) · [性能对比与测试范围](docs/testing.md)

## 第一次使用

1. 解压完整包，双击 `FlowDesk.exe`。程序自带 .NET 运行时，默认模式使用普通用户权限即可。
2. 点击 **打开限速浏览器**。FlowDesk 会用独立的浏览器资料目录打开 Edge 或 Chrome。首次创建浏览器规则时，默认下载上限为 1 MiB/s。
3. 在专用浏览器里开始下载。选中对应程序，选择 KiB/s 或 MiB/s，填写上限，点击 **应用规则**。某个方向留空表示该方向不限速。

从 1.0 升级时，先正常退出旧版，再解压新版。FlowDesk 会继续读取 `%LOCALAPPDATA%\FlowDesk\rules.json`，无需重新添加规则。

## 2.0 使用技巧

- **查找程序**　按 `Ctrl+K` 或 `Ctrl+F` 搜索名称或路径，按回车选择首条结果。要给尚未启动的程序设限，可按 `Ctrl+O` 选择可执行文件。
- **修改规则**　打开「已设规则」集中查看上限。选择预设只会填入对应方向的值，按 `Ctrl+S` 或在输入框按回车才会应用。切换程序会暂存草稿，退出时不保留。
- **撤销误操作**　在输入框按 `Esc` 或点「还原」放弃草稿。移除规则后，可以在下一次提交前点击底栏的「撤销移除」。
- **查看流量**　切换最近 1、5 或 15 分钟，悬停查看采样值。累计量从启用当前连接方式时算起。右上角可切换明暗主题。

## 给其他程序限速

| 你想做什么 | 在 FlowDesk 中怎么做 |
| --- | --- |
| 给支持 HTTP 代理的应用分别限制下载和上传 | 选择 **浏览器与代理**，点击主界面上的地址复制，填到目标应用的 HTTP 代理设置里。HTTPS 连接通过 CONNECT 隧道传输。 |
| 让使用 Windows 系统代理的应用一起接入 | 点击 **接入日常应用** 并确认。应用重新建立连接后，按可执行文件分别设限。用完可点击 **恢复系统代理**，正常退出也会恢复原配置。 |
| 限制直接联网程序的上传 | 选择 **连接方式 → Windows 应用上传**，按提示授予管理员权限。该模式使用 Windows QoS，暂停规则或退出时撤回临时策略。 |
| 限制直接联网程序的下载和上传 | **系统全局双向** 可调用已安装且具有有效授权的 NetLimiter 5 服务。服务不可用时，界面会显示原因。此可选集成的实际双向吞吐尚待验证。 |

浏览器与代理模式只统计经过本地 HTTP / HTTPS 代理的流量。直连游戏和 UDP 流量可选 Windows 应用上传模式。已有手动 HTTP 上游代理可继续使用。启用 PAC、自动发现、SOCKS 回退或需要上游凭据时，「接入日常应用」会提示限制。

## 性能与测速

在同一台 Windows 电脑上，「全部进程」刷新到布局完成的中位耗时从 74.91 ms 降到 17.24 ms。每次刷新产生的托管分配量从 4,522,696 字节降到 27,416 字节，减少 99.39%。常驻内存和网络吞吐受其他因素影响。[查看测试方法与结果](docs/testing.md)

点击 **本机测速** 可以在本机回环连接上验证代理收发速度和数据完整性。这个测试不测宽带运营商提供的网速。

## 从源码构建

准备 Windows x64 和 .NET 10 SDK，在仓库根目录打开 PowerShell，运行以下命令。首次构建需要访问 NuGet。

```powershell
.\bandwidth\build.ps1
```

生成的独立可执行文件位于 `bandwidth/build/publish/FlowDesk.exe`。代理与流量控制位于 [Flow.Core](bandwidth/src/Flow.Core/)，桌面界面和 Windows 集成位于 [Flow.Desktop](bandwidth/src/Flow.Desktop/)。[运行测试与性能基准](verification/README.md)

## 开源许可

FlowDesk 的原创代码和文档采用 MIT 许可证，授权也适用于 v1.0.0。你可以使用、修改、分发和商用这些内容，包括将其集成到闭源产品中。分发副本或其中的重要部分时，请保留版权声明和完整许可文本。软件按现状提供。[查看 MIT 许可证](LICENSE)

随附的字体、.NET 运行时和诊断组件分别适用各自的条款。可选的 NetLimiter 5 集成需要独立取得原厂授权。[查看第三方许可](third-party/)
