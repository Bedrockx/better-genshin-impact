using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Model.Assets;
using BetterGenshinImpact.GameTask.Runtime;
using Fischless.GameCapture;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.AutoFight.KazuhaPickupPolicy;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoFight;

/// <summary>两种战斗策略在切换万叶、等待技能冷却后共用的战后动作，每次拾取独立计时。</summary>
internal sealed class KazuhaPickup(Avatar picker, CancellationToken ct)
{
    private readonly IInputBackend _backend = InputHub.Backend;
    private readonly KeyId _key = GIActions.ElementalSkill.ToActionKey();
    private readonly GameRuntime? _runtime = TaskContext.Instance().Runtime;
    private readonly int _pauseVersion = RunnerContext.Instance.PauseVersion;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private DateTime _lastSkill = picker.LastSkillTime;
    private long _released;
    private long Now => _clock.Elapsed.Ticks / 10; // 微秒

    private bool Allowed()
    {
        ct.ThrowIfCancellationRequested();
        return _runtime != null && ReferenceEquals(_runtime, TaskContext.Instance().Runtime) &&
               ReferenceEquals(_runtime.Input, _backend) && ReferenceEquals(_backend, InputHub.Backend) &&
               picker.Name == "枫原万叶" && picker.LastSkillTime == _lastSkill &&
               _key is not (KeyId.None or KeyId.Unknown) && _key == GIActions.ElementalSkill.ToActionKey() &&
               !RunnerContext.Instance.IsSuspend && _pauseVersion == RunnerContext.Instance.PauseVersion &&
               !_runtime.Window.IsMinimized && (!_runtime.Window.RequiresForeground || _runtime.Window.IsForeground);
    }

    // 通用截图的空帧重试会等待解除暂停和恢复焦点。这里每次只取一帧，失败就放弃本次动作。
    internal static CaptureContent? CaptureOnce(IGameCapture? source, Func<bool> allowed, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!allowed()) return null;
        var image = source?.Capture()?.Frame;
        try
        {
            token.ThrowIfCancellationRequested();
            if (image == null || !allowed() || image.Empty()) return null;
            var content = new CaptureContent(image, 0, 0);
            image = null; // 已交由 CaptureContent 管理，包括大于 1080p 时的缩放。
            return content;
        }
        finally
        {
            image?.Dispose();
        }
    }

    private bool ReadFinal()
    {
        try
        {
            using var content = CaptureOnce(_runtime?.Capture, Allowed, ct);
            return content != null && Allowed() && picker.AfterKazuhaPickup(content.CaptureRectArea);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or RetryException or NormalEndException or RetryNoCountException))
        {
            Logger.LogWarning(ex, "万叶长 E 拾取状态识别异常，跳过重试");
            return false;
        }
    }

    private Sample? Inspect(bool before = false)
    {
        try
        {
            var taken = Now;
            using var content = CaptureOnce(_runtime?.Capture, Allowed, ct);
            if (content == null) return null;
            var frame = content.CaptureRectArea;
            var size = CaptureSize.From(frame);
            using var hud = new Mat(frame.SrcMat, HudRect(size));
            var sum = Cv2.Sum(hud);
            var signature = HashCode.Combine(sum.Val0, sum.Val1, sum.Val2);
            using var key = frame.Find(ElementRecognition.Get("SpaceKey", frame));
            var space = key.IsExist();
            var ground = Avatar.PeekKazuhaSkill(frame, 0);
            var right = space || ground.Score <= .7f || !ground.Name.StartsWith("S Kazuha 01 ", StringComparison.Ordinal)
                ? Avatar.PeekKazuhaSkill(frame, (int)(120 * size.AssetScale)) : (Name: "", Score: 0f);
            var mark = Classify(ground.Name, ground.Score, space, right.Name, right.Score, HasRing(hud));
            if (before && mark == Signal.Ready && !Bv.IsInMainUi(frame)) mark = Signal.Unknown;
            return new Sample(mark, signature, taken, Now);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or RetryException or NormalEndException or RetryNoCountException))
        {
            Logger.LogWarning(ex, "万叶拾取识别异常，停止本次动作");
            return null;
        }
    }

    private async Task<bool> WaitReadyAsync()
    {
        var gate = new Before();
        var deadline = Now + 1_200_000;
        var channel = _backend.Foreground;
        for (var i = 0; i < 12 && Now < deadline; i++)
        {
            if (!Allowed() || Inspect(before: true) is not { } s || !Allowed()) return false;
            if (gate.Feed(s) && Now <= deadline && Now - s.Taken <= 180_000)
            {
                if (channel.IsKeyDown(_key.ToVK())) return false;
                channel.Mouse.LeftButtonUp();
                await Task.Delay(10, ct);
                return !channel.IsKeyDown(_key.ToVK()) && Allowed() && Now - s.Taken <= 180_000;
            }
            if (s.Signal is Signal.Air or Signal.Conflict) return false;
            await Task.Delay(75, ct);
        }
        return false;
    }

    // 按住期间不能进入会等待恢复前台或解除暂停的通用延迟。始终在原通道上抬起原键。
    internal static async Task<bool> HoldAsync(Action down, Action up, int milliseconds, Func<bool> allowed, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!allowed()) return false;
        try
        {
            down();
            var start = Stopwatch.GetTimestamp();
            while (allowed())
            {
                token.ThrowIfCancellationRequested();
                var left = milliseconds - (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (left <= 0) return true;
                await Task.Delay(Math.Min(25, left), token);
            }
            return false;
        }
        finally
        {
            up();
        }
    }

    private async Task<Decision?> AfterReleaseAsync()
    {
        var gate = new After(_released);
        await Task.Delay(50, ct);
        for (var i = 0; i < 10 && Now - _released <= 720_000; i++)
        {
            if (!Allowed() || Inspect() is not { } s || !Allowed()) return null;
            var answer = gate.Feed(s);
            if (answer != Decision.Wait) return answer;
            await Task.Delay(75, ct);
        }
        return Decision.Stop;
    }

    private async Task<bool> PlungeAsync()
    {
        var mouse = _backend.Foreground.Mouse;
        for (var i = 0; i < 6; i++)
        {
            if (!Allowed()) return false;
            mouse.LeftButtonUp();
            await Task.Delay(10, ct);
            // 识别较迟时不把剩余点击顺延到地面。
            if (!Allowed()) return false;
            if (Now - _released > 900_000) return i > 0;
            if (!await HoldAsync(() => mouse.LeftButtonDown(), () => mouse.LeftButtonUp(), 35, Allowed, ct))
                return false;
            await Task.Delay(50, ct);
        }
        return true;
    }

    private async Task FinishAsync(bool firstPlunge)
    {
        // 首次下落保留原拾取时间。其余情况等地面布局恢复后再记录技能冷却。
        if (firstPlunge) await Task.Delay(1500, ct);
        else
        {
            var left = _released + 1_050_000 - Now;
            if (left > 0) await Task.Delay((int)((left + 999) / 1000), ct);
        }
        for (var i = 0; i < 5 && Allowed(); i++)
        {
            if (Inspect() is not { } s) return;
            if (s.Signal is Signal.Ready or Signal.Cooldown)
            {
                ReadFinal();
                return;
            }
            await Task.Delay(80, ct);
        }
    }

    internal async Task RunAsync()
    {
        for (var ordinal = 1; ordinal <= 2; ordinal++)
        {
            if (!await WaitReadyAsync() || !Allowed())
            {
                Logger.LogInformation("万叶拾取未确认连续就绪或执行环境已变化，跳过第 {Round} 次长 E", ordinal);
                return;
            }

            var keyboard = _backend.Foreground.Keyboard;
            var vk = _key.ToVK();
            var start = Now;
            if (!await HoldAsync(() =>
                {
                    _lastSkill = picker.LastSkillTime = DateTime.UtcNow;
                    keyboard.KeyDown(vk);
                }, () => keyboard.KeyUp(vk), 800, Allowed, ct)) return;
            _released = Now;
            if (!Allowed() || _released - start is < 790_000 or > 1_200_000) return;

            if (await AfterReleaseAsync() is not { } decision || !Allowed()) return;
            if (decision == Decision.Plunge)
            {
                if (await PlungeAsync() && Allowed()) await FinishAsync(ordinal == 1);
                return;
            }
            if (decision != Decision.VerifyReady)
            {
                Logger.LogInformation("万叶拾取未确认新冷却、腾空或持续就绪，停止输入");
                await FinishAsync(false);
                return;
            }

            // 松开后已观察至少 500ms，再用完整技能读取确认。下一轮必须重新取得两张就绪画面。
            var verified = ReadFinal();
            if (!MayRepeat(ordinal, decision, Allowed(), verified)) return;
            Logger.LogInformation("万叶长 E 释放后仍就绪，准备重试一次");
        }
    }
}
