using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.Helpers;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>复用界面恢复流程。默认沿用宿主操作，有独立绑定和超时的调用方可提供本次任务的输入与等待。</summary>
internal class JobUiContext
{
    internal static JobUiContext Default { get; } = new();
    internal virtual DateTimeOffset ServerTime => ServerTimeHelper.GetServerTimeNow();
    internal virtual ImageRegion CaptureToRectArea() => TaskControl.CaptureToRectArea();
    internal virtual Task Delay(int ms, CancellationToken ct) => TaskControl.Delay(ms, ct);
    internal virtual void PressKey(User32.VK key) => InputHub.Foreground.Keyboard.KeyPress(key);

    internal virtual Task ClickRegionAsync(Region region, CancellationToken ct)
    {
        region.Click();
        return Task.CompletedTask;
    }

    internal virtual async Task DoubleClick1080PAsync(double x, double y, bool first, CancellationToken ct)
    {
        if (first) GameCaptureRegion.GameRegion1080PPosMove(x, y);
        GameCaptureRegion.GameRegion1080PPosClick(x, y);
        await Task.Delay(100, ct);
        GameCaptureRegion.GameRegion1080PPosClick(x, y);
    }
}
