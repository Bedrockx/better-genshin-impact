using BetterGenshinImpact.GameTask.AutoTrackPath;
using System;

namespace BetterGI.Plugin.GeminiTeleport;

internal enum InputInterval { DragStep, Slider, ClickHold, DragBefore, DragAfter }
internal enum InputFeedback { Unknown, Clean, Risk }

/// <summary>一次只试短一个间隔。可靠值、确认进度和回退次数按输入项独立保存。</summary>
internal readonly struct GeminiInterval
{
    private readonly int _required;
    private readonly int _confirmations;
    private readonly GeminiDragTimingState _before;

    internal GeminiDragTimingState Restart => _before with { Clean = 0, Passed = 0 };
    internal bool Recheck => _before.Recheck;
    internal int Reliable => _before.IntervalMs;
    internal bool Ready => _before.Clean >= _required && Reliable > 0;
    internal int Request => Ready ? Reliable - 1 : Reliable;

    // 滑块的同一个间隔使用三次。直点和起手只省一次等待，补点或补拖的代价更大。
    internal static (int Opportunities, int Confirmations) Policy(int level, InputInterval input)
    {
        var (count, passes) = GeminiDragTiming.Policy(level);
        return input is InputInterval.DragStep or InputInterval.Slider
            ? (count, passes) : (count + (count + 1) / 2, passes + 1);
    }

    internal GeminiInterval(GeminiTeleportSettings settings, InputInterval input, int initial,
        GeminiDragTimingState? prior)
    {
        // 仅受非负整毫秒的表示范围约束。跨等待分支时，执行器按实际请求选择分支。
        _before = new() { Multiplier = settings.InputIntervalMultiplier, Level = settings.LearningLevel, IntervalMs = initial };
        if (prior is not null && prior.Multiplier == settings.InputIntervalMultiplier
            && prior.IntervalMs >= 0 && prior.Level is >= 0 and <= 5
            && (!prior.Recheck || (input is InputInterval.DragBefore or InputInterval.DragAfter)
                && prior.IntervalMs < int.MaxValue && prior.Clean == 0 && prior.Passed == 0)
            && prior.Setbacks is >= 0 and <= 3 && prior.Clean >= 0 && prior.Passed >= 0)
        {
            var (count, passes) = Policy(prior.Level, input);
            int threshold = count << prior.Setbacks;
            if (prior.Clean <= threshold && prior.Passed < passes
                && (prior.Passed == 0 || prior.Clean == threshold && prior.IntervalMs > 0))
                _before = prior.Level == settings.LearningLevel ? prior
                    : prior with { Level = settings.LearningLevel, Clean = 0, Passed = 0 };
        }

        var policy = Policy(settings.LearningLevel, input);
        _required = policy.Opportunities << _before.Setbacks;
        _confirmations = policy.Confirmations;
    }

    // 仅在实际执行后结算。被其他试项占用的机会不能算作本项确认。
    internal GeminiDragTimingState? Result(InputFeedback feedback)
    {
        var p = _before;
        if (feedback == InputFeedback.Risk)
        {
            int safer = Ready || Reliable == int.MaxValue ? Reliable : Reliable + 1;
            return p with { Recheck = false, IntervalMs = safer, Clean = 0, Passed = 0, Setbacks = Math.Min(3, p.Setbacks + 1) };
        }
        if (feedback != InputFeedback.Clean)
        {
            // 起手复核未经确认时恢复上个值。中途停止本身不足以给起手或步间记一次失败。
            if (Recheck) return p with { Recheck = false, IntervalMs = Reliable + 1 };
            return Ready ? p with { Clean = _required - 1, Passed = 0 } : null;
        }
        if (Recheck) return p with { Recheck = false };
        if (!Ready)
            return Reliable > 0 ? p with { Clean = Math.Min(_required, p.Clean + 1) } : null;
        if (p.Passed + 1 < _confirmations) return p with { Passed = p.Passed + 1 };
        return p with { IntervalMs = Request, Clean = 0, Passed = 0, Setbacks = Math.Max(0, p.Setbacks - 1) };
    }
}
