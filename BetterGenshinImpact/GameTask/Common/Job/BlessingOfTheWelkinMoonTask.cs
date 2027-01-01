using BetterGenshinImpact.GameTask.Common.BgiVision;
using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using Microsoft.Extensions.Logging;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>
/// 跳过月卡
/// </summary>
public class BlessingOfTheWelkinMoonTask
{
    public string Name => "自动点击空月祝福";

    public Task Start(CancellationToken ct) => Start(ct, JobUiContext.Default);

    internal async Task<bool> Start(CancellationToken ct, JobUiContext ui)
    {
        bool handled = false;
        try
        {
            var t = ui.ServerTime.AddMinutes(5);
            if (t.Hour == 4 && t.Minute < 10)
            {
                using var ra = ui.CaptureToRectArea();
                if (HasReward(ra))
                {
                    Logger.LogInformation("检测到空月祝福界面，自动点击");
                    handled = true;
                    for (int i = 0, j = 0; i < 20 && j < 3; ++i)
                    {
                        if (j == 0)
                        {
                            // 双击快速跳过
                            await ui.DoubleClick1080PAsync(100, 100, i == 0, ct);
                        }
                        await ui.Delay(500, ct);
                        using var ra2 = ui.CaptureToRectArea();
                        if (HasReward(ra2))
                        {
                            // 仍在空月祝福或原石界面
                            j = 0;
                        }
                        else
                        {
                            // 连续3次没检测到才认为处理完毕，避免淡出/淡入特效影响
                            ++j;
                        }
                    }
                    Logger.LogInformation("空月祝福处理完毕");
                }
            }
        }
        catch (Exception e) when (ReferenceEquals(ui, JobUiContext.Default)
                                  || e is not OperationCanceledException and not NormalEndException and not RetryException)
        {
            Logger.LogError("月卡判断异常：" + e.Message);
        }
        return handled;
    }

    private static bool HasReward(ImageRegion frame)
    {
        if (Bv.IsInBlessingOfTheWelkinMoon(frame)) return true;
        using var primogem = frame.Find(ElementRecognition.Get("Primogem", frame));
        return primogem.IsExist();
    }
}
