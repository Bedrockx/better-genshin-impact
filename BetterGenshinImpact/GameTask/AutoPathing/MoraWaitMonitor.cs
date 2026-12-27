using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>一场战斗用一个观察器，覆盖战斗、战后拾取和原有节点等待。</summary>
internal sealed class MoraWaitMonitor : IDisposable
{
    private readonly TaskTriggerDispatcher _dispatcher;
    private readonly GameRuntime _runtime;
    private readonly object _sync = new();
    private readonly MoraWaitState _state = new();
    private readonly MoraIconReader _reader = new();
    private const int SampleIntervalMs = 100;
    private const int StaleFrameMs = 750;
    private long _lastSample;
    private bool _stopped;

    private MoraWaitMonitor(TaskTriggerDispatcher dispatcher, GameRuntime runtime)
    {
        _dispatcher = dispatcher;
        _runtime = runtime;
        _dispatcher.FrameCaptured += OnFrame;
    }

    internal static bool ShouldObserve(string? action, bool segmentEnd, PathingPartyConfig party, AutoFightConfig fallback)
    {
        if (!segmentEnd || action != ActionEnum.Fight.Code) return false;

        // 与 AutoFightHandler 的战斗配置来源一致，不依赖万叶或光柱拾取开关。
        var config = party is { Enabled: true, AutoFightEnabled: true } ? party.AutoFightConfig : fallback;
        return config.WaitForMoraEnabled;
    }

    public static MoraWaitMonitor? Start()
    {
        var dispatcher = TaskTriggerDispatcher.InstanceNullable();
        var runtime = TaskContext.Instance().Runtime;
        if (dispatcher == null || runtime == null) return null;
        try
        {
            return new MoraWaitMonitor(dispatcher, runtime);
        }
        catch (Exception ex)
        {
            TaskControl.Logger.LogWarning(ex, "无法加载获取提示图标，本次战斗跳过摩拉等待");
            return null;
        }
    }

    private void OnFrame(GameRuntime runtime, CaptureContent content, long capturedAt, bool uiChecked)
    {
        lock (_sync)
        {
            if (_stopped) return;
            try
            {
                if (!ReferenceEquals(runtime, _runtime) || RunnerContext.Instance.IsSuspend)
                {
                    _stopped = true;
                    return;
                }

                // 拾取暂停或没有触发器时，调度器未做界面分类，只在需要采样时借同一帧补判。
                var due = capturedAt - _lastSample >= SampleIntervalMs;
                if (!uiChecked && !due) return;
                var ui = uiChecked ? content.CurrentGameUiCategory : Bv.WhichGameUiForTriggers(content.CaptureRectArea);
                if (ui is GameUiCategory.Talk or GameUiCategory.BigMap)
                {
                    _stopped = true;
                    return;
                }

                if (!due) return;
                var image = content.CaptureRectArea.SrcMat;
                if (image.Width < 800 || image.Height < 540) return;
                _lastSample = capturedAt;
                var (icons, duplicate) = _reader.Read(image);
                _state.Observe(icons, capturedAt, duplicate);
            }
            catch (Exception ex)
            {
                // 观察失败不能影响调度器上的拾取和其他触发器。
                _stopped = true;
                TaskControl.Logger.LogWarning(ex, "获取提示图标识别失败，本次战斗跳过摩拉等待");
            }
        }
    }

    public async Task WaitAsync(CancellationToken ct)
    {
        var started = Environment.TickCount64;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int remaining;
            lock (_sync)
            {
                var now = Environment.TickCount64;
                if (_stopped || now - _lastSample > StaleFrameMs || RunnerContext.Instance.IsSuspend ||
                    !ReferenceEquals(_runtime, TaskContext.Instance().Runtime)) return;
                remaining = _state.RemainingMs(now, started);
            }

            if (remaining <= 0) return;
            var window = _runtime.Window;
            if (window.IsMinimized || (window.RequiresForeground && !window.IsForeground)) return;

            // 这里只等已有调度帧，不主动截图或激活窗口。新经验不会重置本节点的额外额度。
            await Task.Delay(Math.Min(remaining, 50), ct);
        }
    }

    public void Dispose()
    {
        _dispatcher.FrameCaptured -= OnFrame;
        lock (_sync)
        {
            _stopped = true;
            _reader.Dispose();
        }
    }
}
