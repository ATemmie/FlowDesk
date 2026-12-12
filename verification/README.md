# 运行验证

以下命令从仓库根目录运行。使用 Windows x64、.NET 10 SDK 和 Python 3，浏览器测试还需要安装 Microsoft Edge。测速在临时浏览器资料目录和本机测试服务器之间传输数据。

```powershell
dotnet build .\bandwidth\tests\Flow.ProbeHost
$probe = '.\bandwidth\tests\Flow.ProbeHost\bin\Debug\net10.0\Flow.ProbeHost.dll'
python .\verification\edge_integration.py $probe
```

如果需要验证上游代理，可以在最后一行加上 `--windows-upstream`。并发下载、上传、暂停和恢复等集成用例使用系统中的 curl 及 OpenSSL，运行 `python .\verification\flow_integration.py $probe`。

| 目录或脚本 | 验证内容 |
| --- | --- |
| `proxychain/` | HTTP 上游、HTTPS 隧道和连接收尾 |
| `leaseprobe/` | 代理设置保存、守护进程与恢复 |
| `presets/` | 桌面限速预设和小窗口布局 |
| `meter/`、`qos/` | Windows 系统流量事件、临时上传策略和清理，需管理员权限 |
| `validate-exe.ps1` | 从独立目录启动发布程序，操作内置测速并检查退出后的端口 |

## 桌面回归与性能基准

安装 Edge、Python 3 和 Windows 自带的 curl，使用普通用户权限在仓库根目录运行。测试会打开临时窗口，使用独立的规则文件和本机回环连接。

```powershell
dotnet run --project .\bandwidth\tests\Flow.UiChecks -c Release -- .\verification
dotnet run --project .\bandwidth\tests\Flow.Bench -c Release -- .\verification\bench.json 0
dotnet run --project .\bandwidth\tests\Flow.Bench -c Release -- .\verification\bench-500.json 500 --quick
```

最后一条命令临时加入 500 条规则，跳过空闲测量。输出 JSON 中的 `refreshMs` 包含进程扫描和布局，`refreshBytes` 记录全进程在此期间的托管分配量。界面测试产生的截图和 JSON 可能包含本机信息，请勿直接上传。

[查看 v2.0.0 实测记录](../docs/testing.md) · [v1.0.0 存档](../docs/testing-v1.md)
