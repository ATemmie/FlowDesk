using System.Windows;
namespace Flow.Desktop;

public partial class App : Application
{
    Mutex? singleton;
    bool acquired;
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if(e.Args is ["--proxy-guard",var token]) { Shutdown(DesktopApps.IsAdmin ? 2 : SystemProxyLease.GuardMain(token)); return; }
        var requested = e.Args.Contains("--upload") ? AccessMode.Upload : e.Args.Contains("--system") ? AccessMode.System : AccessMode.Proxy;
        singleton = new Mutex(false, @"Local\FlowDeskDesktop-v1");
        try { acquired = singleton.WaitOne(requested == AccessMode.Proxy ? 0 : 8000); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) { MessageBox.Show("带宽台已经打开，可从任务栏切换到它。", "带宽台"); Shutdown(); return; }
        if(!DesktopApps.IsAdmin)
        {
            try { SystemProxyLease.RecoverPending(); }
            catch(Exception ex) { MessageBox.Show("上次接入时保存的 Windows 代理设置未能恢复。 "+ex.Message,"带宽台"); }
        }
        var window = new MainWindow(requested);
        MainWindow = window;
        window.Show();
    }
    protected override void OnExit(ExitEventArgs e)
    {
        if (acquired) singleton?.ReleaseMutex();
        singleton?.Dispose();
        base.OnExit(e);
    }
}
