using System.Windows;

namespace Flow.Desktop;
public partial class AccessWindow : Window
{
    public AccessMode Selected => Upload.IsChecked == true ? AccessMode.Upload : SystemMode.IsChecked == true ? AccessMode.System : AccessMode.Proxy;
    public AccessWindow(AccessMode mode, int port, bool driverReady,string? serviceReason=null)
    {
        InitializeComponent();
        Proxy.IsChecked = mode == AccessMode.Proxy; Upload.IsChecked = mode == AccessMode.Upload; SystemMode.IsChecked = mode == AccessMode.System;
        EndpointText.Text = port > 0 ? $"http://127.0.0.1:{port}" : "请先启用浏览器与代理模式";
        ShowAvailability(driverReady,serviceReason);
        MaxHeight=Math.Min(MaxHeight,SystemParameters.WorkArea.Height);
    }
    internal void ShowAvailability(bool driverReady,string? serviceReason)
    {
        SystemMode.IsEnabled = driverReady;
        SystemDetail.Text = driverReady ? "使用本机现有 NetLimiter 的官方接口管理自己的规则，适用于直接联网的程序，需有效的原版授权。" : serviceReason ?? "此选项需要本机已有可用的 NetLimiter 5 服务；上面两种方式可独立使用。";
    }
    void Copy_Click(object sender, RoutedEventArgs e) { if (EndpointText.Text.StartsWith("http")) { try { Clipboard.SetText(EndpointText.Text); } catch { EndpointText.SelectAll(); EndpointText.Focus(); } } }
    void Apply_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
