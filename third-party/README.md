# 带宽台第三方组件与许可

此目录随 Windows x64 自包含发行包提供。下列版本对应此次发布还原的依赖。实际使用各组件时适用其相应原文条款。运行时包中的单个 Windows 原生文件可能有专门的许可。

## .NET 10.0.12 与 Windows Desktop

| 组件 | 随附文本 | 供应方资料 |
| --- | --- | --- |
| Microsoft.NETCore.App.Runtime.win-x64 10.0.12 | dotnet/Runtime-MIT.txt、Runtime-ThirdPartyNotices.txt | [官方包](https://www.nuget.org/packages/Microsoft.NETCore.App.Runtime.win-x64/10.0.12) |
| Microsoft.WindowsDesktop.App.Runtime.win-x64 10.0.12 | dotnet/WindowsDesktop-MIT.txt、WPF-ThirdPartyNotices.txt、WindowsForms-ThirdPartyNotices.txt | [官方包](https://www.nuget.org/packages/Microsoft.WindowsDesktop.App.Runtime.win-x64/10.0.12) |
| Windows 单文件运行时、部分 WPF 与诊断原生组件 | dotnet/DotNet-Library-Windows.txt、DotNet-WindowsDistribution-Notices.txt | [Windows 二进制许可说明](https://github.com/dotnet/core/blob/main/license-information-windows.md) · [.NET Library License](https://dotnet.microsoft.com/en-us/dotnet_library_license.htm) |
| WPF 使用的 D3DCompiler_47_cor3.dll | dotnet/Windows-SDK-License.txt | [Microsoft Windows SDK 条款](https://learn.microsoft.com/en-us/legal/windows-sdk/license) |

运行时及桌面包的 MIT 文本取自对应的本地 NuGet 包。WPF、Windows Forms 的第三方声明取自这些包记录的源码提交 95017c711e6afc1085133d440e42b4bd78155701。[WPF 声明](https://github.com/dotnet/dotnet/blob/95017c711e6afc1085133d440e42b4bd78155701/src/wpf/THIRD-PARTY-NOTICES.TXT) · [Windows Forms 声明](https://github.com/dotnet/dotnet/blob/95017c711e6afc1085133d440e42b4bd78155701/src/winforms/THIRD-PARTY-NOTICES.TXT)

## 诊断与系统流量计量

| 组件 | 随附文本 | 来源 |
| --- | --- | --- |
| Microsoft.Diagnostics.Tracing.TraceEvent 4.0.0，含 FastSerialization | diagnostics/TraceEvent-MIT.txt | [官方包](https://www.nuget.org/packages/Microsoft.Diagnostics.Tracing.TraceEvent/4.0.0) · [源码提交的许可证](https://github.com/microsoft/perfview/blob/10e5d271cebcdf5d6cf122c6ab9c863860a7a2f1/LICENSE.TXT) |
| Microsoft.Diagnostics.NETCore.Client 0.2.661903 | diagnostics/DiagnosticsClient-MIT.txt、DiagnosticsClient-ThirdPartyNotices.txt | [官方包](https://www.nuget.org/packages/Microsoft.Diagnostics.NETCore.Client/0.2.661903) · [对应源码](https://github.com/dotnet/diagnostics/tree/d7b455b46332b31fd9ba3a3f3e020387984c511a) |
| Microsoft.Extensions.Logging.Abstractions 8.0.3 | diagnostics/Logging-Abstractions-MIT.txt、Logging-Abstractions-ThirdPartyNotices.txt | [官方包](https://www.nuget.org/packages/Microsoft.Extensions.Logging.Abstractions/8.0.3) |
| Microsoft.Extensions.DependencyInjection.Abstractions 8.0.2 | diagnostics/DependencyInjection-Abstractions-MIT.txt、DependencyInjection-Abstractions-ThirdPartyNotices.txt | [官方包](https://www.nuget.org/packages/Microsoft.Extensions.DependencyInjection.Abstractions/8.0.2) |
| System.Reflection.TypeExtensions 4.7.0，兼容性依赖，在本目标框架下无独立运行时 DLL | diagnostics/TypeExtensions-MIT.txt、TypeExtensions-ThirdPartyNotices.txt | [官方包](https://www.nuget.org/packages/System.Reflection.TypeExtensions/4.7.0) |

TraceEvent 官方包还随附 Dia2Lib.dll、TraceReloggerLib.dll，以及 amd64 目录中的 KernelTraceControl.dll 和 msdia140.dll。Windows SDK 条款列明了 KernelTraceControl；Microsoft 的 DIA SDK 再分发清单列有 msdia140。详细要求见供应方原文。[TraceEvent 官方包清单](https://github.com/microsoft/perfview/blob/10e5d271cebcdf5d6cf122c6ab9c863860a7a2f1/src/TraceEvent/Microsoft.Diagnostics.Tracing.TraceEvent.nuspec) · [Windows SDK 条款](https://learn.microsoft.com/en-us/legal/windows-sdk/license) · [DIA SDK 再分发清单](https://learn.microsoft.com/en-us/visualstudio/releases/2022/redistribution#dia-sdk)

## 字体

| 文件 | 权利声明与许可 | 来源 |
| --- | --- | --- |
| BarlowCondensed-Bold.ttf | fonts/Barlow-OFL.txt，SIL Open Font License 1.1，The Barlow Project Authors | [Google Fonts 字体目录](https://github.com/google/fonts/tree/main/ofl/barlowcondensed) |
| IBMPlexMono-Regular.ttf | fonts/IBM-Plex-OFL.txt，SIL Open Font License 1.1，IBM Corp.，保留字体名 Plex | [Google Fonts 字体目录](https://github.com/google/fonts/tree/main/ofl/ibmplexmono) |

可选的 NetLimiter 5 模式连接用户电脑上已安装的商业宿主。本发行包不附带该供应商的程序、SDK、驱动、订阅或许可证。
