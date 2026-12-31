using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>每个环境独立保存。左右分别收集新样本，避免一次少转被重复用于更新。</summary>
internal sealed class RotationGain
{
    internal const double Default = 0.096;
    internal const double Minimum = Default * 0.8;
    internal const double Maximum = Default * 1.2;
    private const int Required = 3;

    public double Value { get; set; } = Default;
    public List<double> Left { get; set; } = new();
    public List<double> Right { get; set; } = new();

    internal bool IsValid => Value is >= Minimum and <= Maximum && Valid(Left) && Valid(Right);

    private static bool Valid(List<double>? samples)
        => samples is { Count: <= Required } && samples.TrueForAll(InRange);

    private static bool InRange(double gain) => gain is >= 0.06 and <= 0.14;

    internal string Observe(double signedGain)
    {
        var gain = Math.Abs(signedGain);
        if (!InRange(gain)) return "比例越界";
        var side = signedGain < 0 ? Left : Right;
        if (side.Count == Required) side.RemoveAt(0);
        side.Add(gain);
        if (Left.Count < Required || Right.Count < Required) return "积累";

        var left = Left.Order().ElementAt(1);
        var right = Right.Order().ElementAt(1);
        var estimate = (left + right) / 2;
        // 每个方向至少两次互相接近，且两个方向认可同一个比例。
        if (Math.Abs(left - right) > estimate * 0.06 ||
            Left.Count(x => Math.Abs(x - left) <= left * 0.05) < 2 ||
            Right.Count(x => Math.Abs(x - right) <= right * 0.05) < 2)
            return "分散";

        Left.Clear();
        Right.Clear();
        var delta = estimate - Value;
        if (Math.Abs(delta) < Default * 0.005) return "稳定";
        // 一轮向估计靠近八分之一，最多改变默认比例的 1%。之后需要两侧各三次新观察。
        var next = Math.Clamp(Value + Math.Clamp(delta / 8, -Default * 0.01, Default * 0.01), Minimum, Maximum);
        if (next == Value) return "限幅";
        Value = next;
        return "更新";
    }
}

/// <summary>
/// 一次自然换点只产生一个样本。用截图时刻的镜头角与此前已返回的实际输入，不用动态目标角。
/// 单位为度 / (实际 dx / DPI)，与原初转控制器的输入单位相同。
/// </summary>
internal sealed class RotationObservation
{
    private double _start, _lastFrame, _firstAngle, _lastAngle, _net, _total, _quietSince, _tail;
    private double _stillSince, _stillAngle, _stillDistance;
    private int _direction;
    private int _walkingFrames;
    private bool _still;

    internal static double Now => Stopwatch.GetTimestamp() * (1000d / Stopwatch.Frequency);
    internal string Status { get; private set; } = "未稳定";
    internal bool Pending => Status == "未稳定";
    internal double? Result { get; private set; }
    internal double Net => _net;
    internal double Input => _total;

    internal void Reject(string reason)
    {
        Status = reason;
        Result = null;
    }

    internal void Frame(double time, double camera, double difference, double confidence, bool walking, double distance = double.NaN)
    {
        if (!Pending) return;
        if (!double.IsFinite(camera) || !double.IsFinite(confidence) || confidence < 0.2 ||
            !double.IsFinite(time) || !double.IsFinite(difference))
        {
            Reject("低置信");
            return;
        }
        if (_direction == 0)
        {
            if (walking || Math.Abs(difference) is < 20 or > 60)
            {
                Reject("起角范围");
                return;
            }
            _direction = -Math.Sign(difference);
            _firstAngle = _lastAngle = camera;
            _quietSince = _start = _lastFrame = time;
            return;
        }

        if (time <= _lastFrame || time - _lastFrame > 350 || time - _start > 1350)
        {
            Reject("帧间隔");
            return;
        }
        var step = Arc(camera - _lastAngle);
        if (step * _direction < -2 || Math.Abs(step) > 65)
        {
            Reject("反向或跳变");
            return;
        }
        _net = Arc(camera - _firstAngle);
        _lastFrame = time;
        _lastAngle = camera;
        if (!walking) return;
        if (!double.IsFinite(distance) || distance < 0)
        {
            Reject("无行进定位");
            return;
        }
        _walkingFrames++;
        // 给已发输入自然显现的时间。没有合适的行进帧就放弃，绝不等帧或补发。
        if (time - _quietSince < 120) return;
        if (!_still || Math.Abs(Arc(camera - _stillAngle)) > 1.0)
        {
            _still = true;
            _stillSince = time;
            _stillAngle = camera;
            _stillDistance = distance;
            return;
        }
        if (time - _stillSince < 80 || time - _quietSince < 230 || _walkingFrames < 2) return;
        // 缓存截图可能重复出现，至少要有向目标前进的定位证据。没有就等原行进循环的后续帧。
        if (_stillDistance - distance < 0.25) return;
        if (_net * _direction is < 18 or > 65 || _total * _direction is < 150 or > 850)
        {
            Reject("幅度越界");
            return;
        }
        var ratio = _net / _total;
        if (ratio is < 0.06 or > 0.14)
        {
            Reject("比例越界");
            return;
        }

        Result = _direction * ratio;
        Status = "已稳定";
    }

    internal void Sent(int dx, double dpi, double returned)
    {
        if (!Pending || dx == 0) return;
        if (!double.IsFinite(dpi) || dpi <= 0 || !double.IsFinite(returned) ||
            returned < _lastFrame || returned - _lastFrame > 150)
        {
            Reject("输入间隔");
            return;
        }
        var move = dx / dpi;
        if (move * _direction < -5)
        {
            Reject("反向输入");
            return;
        }
        _total += move;
        _tail += Math.Abs(move);
        // 尾部小修正也计入总输入。累计超过约一度的输入就重启稳定观察。
        if (_tail > 8)
        {
            _tail = 0;
            _quietSince = returned;
            _still = false;
        }
    }

    private static double Arc(double value) => Math.IEEERemainder(value, 360);
}
