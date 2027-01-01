using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.BgiVision;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.Common.Job;

public class ReturnMainUiTask
{
    public string Name => "返回主界面";

    public Task Start(CancellationToken ct) => Start(ct, JobUiContext.Default);

    internal async Task Start(CancellationToken ct, JobUiContext ui)
    {
        using var initialCapture = ui.CaptureToRectArea();
        if (Bv.IsInMainUi(initialCapture))
        {
            return;
        }

        for (var i = 0; i < 8; i++)
        {
            ui.PressKey(User32.VK.VK_ESCAPE);
            await ui.Delay(900, ct);

            var region = ui.CaptureToRectArea();

            try
            {
                using var exitDoor = region.Find(ElementRecognition.Get("BtnExitDoor", region));
                if (exitDoor.IsExist())
                {
                    await ui.ClickRegionAsync(exitDoor, ct);
                    await ui.Delay(5000, ct);
                    region.Dispose();
                    region = ui.CaptureToRectArea();
                }

                if (Bv.IsInMainUi(region))
                {
                    return;
                }
            }
            finally
            {
                region.Dispose();
            }
        }
        await ui.Delay(500, ct);
        ui.PressKey(User32.VK.VK_RETURN);
        await ui.Delay(500, ct);
        ui.PressKey(User32.VK.VK_ESCAPE);
    }
}
