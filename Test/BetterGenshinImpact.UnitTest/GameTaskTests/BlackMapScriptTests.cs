using BetterGenshinImpact.Core.Script.Dependence;
using BetterGenshinImpact.Core.Script.Project;
using BetterGenshinImpact.GameTask.BlackMapNavigation;
using Microsoft.ClearScript.V8;
using System.IO;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class BlackMapScriptTests
{
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "User", "JsScript", "黑图路线追踪");

    private static V8ScriptEngine CreateEngine() => new(V8ScriptEngineFlags.UseCaseInsensitiveMemberBinding |
        V8ScriptEngineFlags.EnableTaskPromiseConversion);

    [Fact]
    public async Task ExampleSelectsEachBundledRouteAndFallsBackToFirst()
    {
        var manifest = Manifest.FromJson(File.ReadAllText(Path.Combine(Root, "manifest.json")));
        manifest.Validate(Root);
        var item = Assert.Single(manifest.LoadSettingItems(Root));
        Assert.Equal("route", item.Name);
        Assert.Equal("select", item.Type);
        Assert.NotNull(item.Options);
        Assert.Equal(3, item.Options.Distinct().Count());
        Assert.Equal(item.Options[0], item.Default?.ToString());
        var script = File.ReadAllText(Path.Combine(Root, manifest.Main));
        using var engine = CreateEngine();
        // 只替代游戏操作，实际执行示例脚本并解析它选择的文件。
        engine.Execute("var chosen; var pathingScript = { runBlackMapFile: async path => { chosen = path; return true; } };");
        foreach (var name in item.Options.Prepend(null))
        {
            if (name != null) engine.Execute($"var settings = {{ route: '{name}' }};");
            var run = Assert.IsAssignableFrom<Task>(engine.Evaluate(script));
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            var path = Assert.IsType<string>(engine.Evaluate("chosen"));
            Assert.Equal($"assets/{name ?? item.Options[0]}.json", path);
            var route = BlackMapRoute.Parse(File.ReadAllText(Path.Combine(Root, path)));
            Assert.NotEmpty(route.IntermediatePoints);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(", false")]
    [InlineData(", false, false")]
    public async Task JsReceivesFileFailureWithOptionalArguments(string arguments)
    {
        using var engine = CreateEngine();
        engine.AddHostObject("pathingScript", new AutoPathingScript(Root, null));
        engine.Execute("var failure;");
        var call = engine.Evaluate($"pathingScript.runBlackMapFile('assets/missing.json'{arguments})" +
                                   ".catch(e => { failure = String(e.message || e); })");
        await Assert.IsAssignableFrom<Task>(call).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("读取黑图路线「assets/missing.json」失败", Assert.IsType<string>(engine.Evaluate("failure")));
    }

    [Theory]
    [InlineData("../outside.json")]
    [InlineData("settings.json")]
    [InlineData("")]
    public async Task InvalidPathOrJsonThrowsBeforeStartingGame(string path)
    {
        var api = new AutoPathingScript(Root, null);
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => api.RunBlackMapFile(path));
        Assert.Contains($"读取黑图路线「{path}」失败", ex.Message);
        Assert.True(ex.Message.Length > $"读取黑图路线「{path}」失败，".Length);
    }
}
