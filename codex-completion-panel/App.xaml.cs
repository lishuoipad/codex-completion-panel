using System.Windows;

namespace CompletionPanel;

public partial class App : Application
{
    private Mutex? instance;
    private CancellationTokenSource? bridgeLifetime;
    internal DateTimeOffset? ResumeMonitoringFrom { get; private set; }

    protected override async void OnStartup(StartupEventArgs e)
    {
        var embedded = e.Args.FirstOrDefault() == "--embedded-host";
        var arguments = embedded ? e.Args[1..] : e.Args;
        instance = new Mutex(true, @"Local\" + PanelBridge.Name, out var firstInstance);
        if (!firstInstance)
        {
            if (!embedded && !await PanelBridge.ShowExisting())
                MessageBox.Show("面板已经打开。请从任务栏切换到原窗口。", "Codex 完工提醒");
            Shutdown();
            return;
        }

        if (arguments is ["--resume-monitor-from", var value] && long.TryParse(value, out var timestamp) &&
            timestamp >= 0 && timestamp <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            ResumeMonitoringFrom = DateTimeOffset.FromUnixTimeMilliseconds(timestamp);

        base.OnStartup(e);
        if (embedded)
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var panel = new MainWindow();
        MainWindow = panel;
        bridgeLifetime = new CancellationTokenSource();
        _ = PanelBridge.Listen(panel, bridgeLifetime.Token);
        if (embedded)
        {
            panel.EnableBackground();
            await panel.StartPanel();
        }
        else
        {
            panel.Show();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        bridgeLifetime?.Cancel();
        bridgeLifetime?.Dispose();
        instance?.Dispose();
        base.OnExit(e);
    }
}
