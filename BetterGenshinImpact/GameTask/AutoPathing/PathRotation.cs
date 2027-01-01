using System;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>一段连续转向的输入历史。换点和行进分别持有，各自只在首帧估量一次。</summary>
internal struct PathRotation
{
    private int _frames;
    private float _initialDifference;
    private double _previousMove, _earlierMove;
    private bool _disabled;

    internal static bool ValidFrame(float difference, float confidence, double ageMs)
        => float.IsFinite(difference) && float.IsFinite(confidence) && confidence >= 0.2f &&
           ageMs is >= 0 and <= 100;

    internal void Disable() => _disabled = true;

    internal int Next(double original, float difference, double dpi, double? gain, bool stopped)
    {
        var ordinary = (int)Math.Round(original * dpi);
        if (_disabled || _frames >= 12 || !double.IsFinite(dpi) || dpi <= 0) return ordinary;

        var angle = Math.Abs(difference);
        if (angle < 5) return ordinary;
        if (++_frames == 1)
        {
            _initialDifference = difference;
            // 只在匹配的环境中使用实测过的首笔。超过常规范围时还必须已松前进键。
            if (dpi == 1 && angle is >= 20 and <= 160 &&
                gain is >= RotationGain.Minimum and <= RotationGain.Maximum)
            {
                var amount = angle / gain.Value;
                var large = angle > 115.2f;
                if (large ? stopped && amount > 1200 : amount <= 1200)
                {
                    var first = large ? -Math.Sign(difference) * 1200 : (int)Math.Round(-difference / gain.Value);
                    _previousMove = Math.Abs(first);
                    return first;
                }
            }
        }
        if (!(_initialDifference * difference > 0))
        {
            Disable();
            return ordinary;
        }

        // 后续只用原预测公式。首笔计入前三帧总量，零输入也要移动历史。
        var pending = 0.070 * _previousMove + 0.022 * _earlierMove;
        var limit = Math.Abs(_initialDifference) >= 90 ? 400.0 : 250.0;
        var request = Math.Clamp(8 * (angle - 1.0 - pending), 0, limit);
        if (_frames <= 3)
            request = Math.Min(request, Math.Max(0, 10.0 * Math.Abs(_initialDifference) - _previousMove - _earlierMove));

        var dx = (int)Math.Round(Math.CopySign(request, original) * dpi);
        (_earlierMove, _previousMove) = (_previousMove, Math.Abs((double)dx) / dpi);
        return dx;
    }
}

/// <summary>复用行进循环已有的画面，目标每帧重算。中断后等重新对准才允许下一次大步。</summary>
internal sealed class WalkingRotation(RotationGainSession learning, RunnerContext runner)
{
    private PathRotation _prediction;
    private double? _lastFrame;
    private float _startTarget;
    private int _version = runner.SuspendVersion;

    internal void Interrupt() => _prediction.Disable();

    internal int? Next(float target, float difference, float confidence, double original, double dpi,
        int width, int height, double time, double ageMs, int version, bool validPosition)
    {
        if (!validPosition || !PathRotation.ValidFrame(difference, confidence, ageMs) ||
            runner.IsSuspend || version != runner.SuspendVersion || !learning.IsBound)
        {
            Interrupt();
            return null;
        }

        if (_version != version)
        {
            Interrupt();
            _version = version;
        }
        // 赶路帧间隔可能低至 5 ms。过早的画面也不能用来重新放开首笔。
        if (_lastFrame is { } sent && time - sent < 50) return null;
        if (Math.Abs(difference) < 5)
        {
            _prediction = default;
            _lastFrame = null;
            return null;
        }

        if (_lastFrame is { } last)
        {
            if (time - last > 350 || Math.Abs(CameraRotateTask.GetRotationDifference(target, _startTarget)) >= 20)
                Interrupt();
        }
        else
        {
            _startTarget = target;
        }
        _lastFrame = time + ageMs;
        if (!learning.MatchesViewport(width, height, dpi)) Interrupt();

        // 途中不改变前进键状态，不能使用只允许站定时发送的大角限幅首笔。
        return _prediction.Next(original, difference, dpi, learning.Model.Value, stopped: false);
    }
}
