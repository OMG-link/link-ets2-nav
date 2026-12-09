using ETS2LA.Backend;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace DevHost.IntegrationTests;

public sealed partial class LocalHostTests
{
    [Trait("Group", "CrossModule")]
    [Trait("Interface", "HostPluginLoad")]
    [Fact]
    public void PluginLoader_LoadsOwnPluginAndIgnoresDecoy()
    {
        var handler = new PluginHandler();
        try
        {
            handler.LoadPlugins();
            Assert.Equal("link.ets2.nav", Assert.Single(handler.LoadedPlugins).Info.Id);
        }
        finally
        {
            handler.UnloadPlugins();
        }
    }

    [Trait("Group", "CrossModule")]
    [Trait("Interface", "HostPluginLoad")]
    [Fact]
    public async Task PlayerNavigationPage_LoadsFromPluginAssemblyWithoutGame()
    {
        var handler = new PluginHandler();
        try
        {
            handler.LoadPlugins();
            var plugin = Assert.Single(handler.LoadedPlugins);
            var page = Assert.Single(plugin.GetType().Assembly.GetTypes(), t => t.GetCustomAttributes(typeof(RouteAttribute), false)
                    .Cast<RouteAttribute>().Any(a => a.Template == "/link-ets2-nav"));
            Assert.Contains(page.GetCustomAttributes(typeof(RouteAttribute), false).Cast<RouteAttribute>(),
                route => route.Template == $"/plugins/adjustments/{plugin.Info.Id}");
            await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            await using var renderer = new HtmlRenderer(services,
                services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());
            var html = await renderer.Dispatcher.InvokeAsync(async () =>
                (await renderer.RenderComponentAsync(page, ParameterView.Empty)).ToHtmlString());
            html = System.Net.WebUtility.HtmlDecode(html);
            Assert.Contains("Link ETS2 Nav", html);
            Assert.Contains("驾驶状态", html);
            Assert.Contains("下一条提示", html);
            Assert.Contains("打开导航设置", html);
            Assert.Contains("默认浏览器", html);
            Assert.Contains("/plugins/manager", html);
            Assert.Contains("/link-ets2-nav/diagnostics", html);
            Assert.DoesNotContain("语音使用统计", html);
            Assert.DoesNotContain("车辆世界坐标", html);
            Assert.DoesNotContain("speech-pack-directory", html);
            Assert.Contains(plugin.GetType().Assembly.GetTypes(), type => type.GetCustomAttributes(typeof(RouteAttribute), false)
                .Cast<RouteAttribute>().Any(a => a.Template == "/link-ets2-nav/diagnostics"));
        }
        finally { handler.UnloadPlugins(); }
    }
}
