using ETS2LA.Backend;
using ETS2LA.Logging;

namespace DevHost.IntegrationTests;

public sealed class NavigationLogIntegrationTests(LocalHostFixture fixture) : IClassFixture<LocalHostFixture>
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task EnabledPluginLogsReadinessAndStartsReplayOnlyWithTheWindow(bool navigationOnly, bool missingSpeechWorker)
    {
        _ = fixture.Network;
        var handler = new PluginHandler();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var missing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe(Tuple<string, string> entry)
        {
            if (!entry.Item2.Contains("[LinkEts2Nav]")) return;
            if (entry.Item2.Contains("后台扫描已启动")) started.TrySetResult();
            if (entry.Item2.Contains("等待 ETS2 当前地图就绪")) waiting.TrySetResult();
            if (entry.Item2.Contains("后台扫描已停止")) stopped.TrySetResult();
            if (entry.Item2.Contains("缺少随导航安装的语音工具 DLL")) missing.TrySetResult();
        }
        const string mode = "LinkEts2Nav.NavigationOnly";
        AppContext.TryGetSwitch(mode, out bool previousMode);
        AppContext.SetSwitch(mode, navigationOnly);
        string config = Path.Combine(AppContext.BaseDirectory, "Settings", "LinkEts2Nav.Speech.json");
        byte[]? original = missingSpeechWorker && File.Exists(config) ? File.ReadAllBytes(config) : null;
        Logger.OnLog += Observe;
        try
        {
            if (missingSpeechWorker)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(config)!);
                File.WriteAllText(config, """{"enabled":true,"workerPath":"Tools/LinkEts2Nav.Speech-008e84d089f3/LinkEts2Nav.Speech.dll"}""");
            }
            handler.LoadPlugins();
            var plugin = Assert.Single(handler.LoadedPlugins);
            plugin.OnEnable();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            if (missingSpeechWorker)
            {
                await missing.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                Assert.True(plugin._IsRunning);
            }
            var replay = plugin.GetType().Assembly.GetType("LinkEts2Nav.Runtime.ReplayCapture", throwOnError: true)!;
            Assert.Equal(!navigationOnly, Assert.IsType<bool>(replay.GetProperty("IsAvailable")!.GetValue(null)));
            plugin.OnDisable();
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.False(plugin._IsRunning);
        }
        finally
        {
            handler.UnloadPlugins();
            Logger.OnLog -= Observe;
            AppContext.SetSwitch(mode, previousMode);
            if (missingSpeechWorker)
            {
                if (original is null) File.Delete(config);
                else File.WriteAllBytes(config, original);
            }
        }
    }
}
