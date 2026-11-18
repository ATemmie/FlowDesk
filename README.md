# FlowDesk 带宽台

FlowDesk 是一款 Windows x64 桌面带宽工具。你可以在下载文件或同步数据时，单独给某个程序设一个速度上限。主窗口用橙线显示下载、蓝线显示上传，保留最近 60 秒的变化。

**[下载 Windows x64 完整包 · v1.0.0](https://github.com/ATemmie/FlowDesk/releases/download/v1.0.0/FlowDesk-v1.0.0-win-x64.zip)** · [单独下载 FlowDesk.exe](https://github.com/ATemmie/FlowDesk/releases/latest/download/FlowDesk.exe)

![FlowDesk 实际运行画面，左侧是应用速率和双向流量曲线，右侧是选中应用的限速规则](docs/preview.png)

## 第一次使用

1. 从 Release 下载 `win-x64.zip` 结尾的完整包，解压后双击 `FlowDesk.exe`。包内附有第三方许可，程序自带 .NET 运行时，用普通用户权限打开即可。
2. 点击 **打开限速浏览器**。FlowDesk 会用独立的浏览器资料目录打开 Edge 或 Chrome。首次创建浏览器规则时，下载上限为 1 MiB/s。
3. 在这个浏览器窗口开始下载文件。选中 FlowDesk 里的浏览器，填入下载和上传上限，再点 **应用规则**。如果一个程序同时开了几条代理连接，它们共享该程序的上限。

输入框的单位是 KiB/s，填 `1024` 对应 1 MiB/s，留空表示该方向不限速。点击下载预设只会填入下载框，原来的上传值会保留。

## 给其他程序限速

| 你想做什么 | 在 FlowDesk 中怎么做 |
| --- | --- |
| 给支持 HTTP 代理的应用分别限制下载和上传 | 打开 **连接方式 → 浏览器与代理**，复制界面显示的地址，填到目标应用的 HTTP 代理设置里。HTTPS 连接通过 CONNECT 隧道传输。 |
| 让使用 Windows 系统代理的应用一起接入 | 点击 **接入日常应用** 并确认。应用重新建立连接后，按可执行文件分别设限。用完可点击 **恢复系统代理**，正常退出也会恢复原配置。 |
| 限制直接联网程序的上传 | 选择 **连接方式 → Windows 应用上传**，按提示授予管理员权限。该模式使用 Windows QoS，暂停规则或退出时撤回临时策略。 |
| 限制直接联网程序的下载和上传 | **系统全局双向** 可调用已安装且具有有效授权的 NetLimiter 5 服务。服务不可用时，界面会显示原因。此可选集成的实际双向吞吐尚待验证。 |

浏览器与代理模式只统计经过本地 HTTP / HTTPS 代理的流量。直连游戏和 UDP 流量可选 Windows 应用上传模式。已有手动 HTTP 上游代理可继续使用。启用 PAC、自动发现、SOCKS 回退或需要上游凭据时，「接入日常应用」会提示限制。

## 实测速率

| 测试 | 设定上限 | 实测速度 |
| --- | --- | --- |
| Edge 通过已有上游代理收发各 4 MiB | 下载 1024、上传 512 KiB/s | 下载 974、上传 518 KiB/s，数据校验通过 |
| curl 同时通过两条连接下载文件 | 下载合计 512 KiB/s | 合计约 511 KiB/s |
| Windows QoS 限制独立程序向外网上传 | 上传 128 KiB/s | 122 KiB/s，撤销后恢复至约 3756 KiB/s |

想在自己的机器上验证代理，可以直接点击 **本机测速**。测试会在回环连接上收发数据、校验内容，并同时显示目标速率和实测速率。[查看实测记录](docs/testing.md) · [测试程序](verification/)

## 从源码构建

准备 Windows x64 和 .NET 10 SDK，在仓库根目录打开 PowerShell，运行以下命令。首次构建需要访问 NuGet。

```powershell
.\bandwidth\build.ps1
```

生成的独立可执行文件位于 `bandwidth/build/publish/FlowDesk.exe`。代理与流量控制位于 [Flow.Core](bandwidth/src/Flow.Core/)，桌面界面和 Windows 集成位于 [Flow.Desktop](bandwidth/src/Flow.Desktop/)。

## 开源许可

FlowDesk 的原创代码和文档采用 MIT 许可证，授权也适用于 v1.0.0。你可以使用、修改、分发和商用这些内容，包括将其集成到闭源产品中。分发副本或其中的重要部分时，请保留版权声明和完整许可文本。软件按现状提供。[查看 MIT 许可证](LICENSE)

随附的字体、.NET 运行时和诊断组件分别适用各自的条款。可选的 NetLimiter 5 集成需要独立取得原厂授权。[查看第三方许可](third-party/)
