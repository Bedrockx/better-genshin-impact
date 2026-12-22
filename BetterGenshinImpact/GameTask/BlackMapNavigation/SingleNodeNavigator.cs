using BetterGenshinImpact.Core.Recognition.OpenCv.TemplateMatch;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using System;
using System.Collections.Generic;
using System.Linq;
using static BetterGenshinImpact.GameTask.BlackMapNavigation.MapTargetDetector;

namespace BetterGenshinImpact.GameTask.BlackMapNavigation;

internal sealed record NodeCommand(string State, string? Kind, double? Distance, double? Bearing,
    double? AngleError = null, bool HoldW = false, int MouseDx = 0, bool Finished = false,
    char? TapKey = null, double? TapDistance = null)
{
    // 上轮实测 150 毫秒平均靠近 0.84 像素。150 + 0.7 × x × 150 / 0.84 = 150 + 125 × x。
    public int TapMs => TapDistance is double x ? (int)Math.Round(150 + 125 * x, MidpointRounding.AwayFromZero) : 0;
    public char? AlignKey { get; init; }
    public double? AlignError { get; init; }
    public bool Arrived { get; init; }
    public bool HoldSprint { get; init; }
    public bool Dash { get; init; }
    public bool Jump { get; init; }
}

// 每段路线只跟踪一个目标。方向以屏幕向右为 0°，顺时针为正，距离按 1080P 小地图像素计算。
internal sealed class SingleNodeNavigator(long started, string expectedKind, BlackMapLeg leg)
{
    private const double AdjustDistance = 8;
    private const double OcclusionDistance = 25;
    private const int NodeTimeoutSeconds = 240;
    private long _nextDash;
    private long _nextJump;
    private bool _scaleChecked;
    public int LayerScale { get; private set; } = 1;
    private long? _mainSince;
    private long? _hiddenSince;
    private long _activeBeforePause;
    private long? _lostSince;
    private long? _badCameraSince;
    private long _confirmedAt;
    private MapTarget? _last;
    private bool _walking;
    private long? _adjustSince;
    private long? _lastWaveAt;
    private bool _tapped;
    private char? _alignKey;

    // 小地图像素先转换为世界坐标差，再按当前场景的图块尺寸换算到地图追踪的图像坐标。
    private const double WorldPerPixel = (double)MiniMapMatchConfig.ExactSize * MiniMapMatchConfig.ExactZoom /
                                         MiniMapMatchConfig.OriginalSize;
    // SceneBaseMap 的图块比例为图块宽度 / 1024。六张独立地图均使用 1024 图块。
    private readonly double _imageScale = leg.Map == MapTypes.Teyvat ? TeyvatMap.TeyvatMapImageBlockWidth / 1024d : 1d;
    public double ToMapDistance(double pixels) => pixels * WorldPerPixel / LayerScale * _imageScale;

    private void CheckStartScale(MapTarget target)
    {
        // 黑图不能依赖背景返回的图层。只在起步前用本段长度检验一次，贴边、近身或不确定时沿用地表倍率。
        if (_scaleChecked) return;
        _scaleChecked = true;
        if (target.Kind == StandaloneRipple || target.Edge || target.Distance is not double pixels ||
            pixels <= OcclusionDistance || leg.WorldLength <= 0) return;
        double ratio = pixels * WorldPerPixel / leg.WorldLength;
        int scale = (int)Math.Round(ratio);
        if (scale is 2 or 3 && Math.Abs(ratio / scale - 1) <= .1) LayerScale = scale;
    }

    public NodeCommand Stop(string reason) => new(reason, _last?.Kind, _last?.Distance, _last?.Angle, Finished: true);

    public NodeCommand Step(long now, string scene, IReadOnlyList<MapTarget> targets, float? camera, float? confidence, double dpi,
        bool tapInProgress = false, bool flying = false)
    {
        if (scene != "主界面")
        {
            _hiddenSince ??= _mainSince == null ? started : now;
            if (now - _hiddenSince >= 30000) return Stop("等待主界面恢复超时");
            _walking = false;
            return new(_mainSince == null ? "等待关图" : "等待主界面恢复", null, null, null);
        }
        if (_hiddenSince != null)
        {
            // 任务剧情可能改变角色位置。恢复后只接受新检测，旧的目标和微调计时均失效。
            if (_mainSince is long since) _activeBeforePause += _hiddenSince.Value - since;
            _mainSince = null;
            _hiddenSince = _lostSince = _adjustSince = _lastWaveAt = _badCameraSince = null;
            _last = null;
            _alignKey = null;
            _tapped = false;
        }
        _mainSince ??= now;
        if (_activeBeforePause + now - _mainSince >= NodeTimeoutSeconds * 1000L)
            return Stop($"单节点执行超时（{NodeTimeoutSeconds} 秒）");

        // 关图动画的首帧可能已经显示派蒙，但图标和朝向仍在跳动。先等小地图稳定再锁定。
        if (now - _mainSince < 250) return new("等待小地图稳定", null, null, null);

        if (tapInProgress)
        {
            // 按键期间继续采样绘制，等松键后再用新画面定位，避免跨波纹叠按。
            _adjustSince = now;
            return new("微调按键中", _last?.Kind, _last?.Distance, _last?.Angle);
        }

        if (targets.Any(t => t.Tracking && t.Kind is Star or Statue && t.Kind != expectedKind))
            return Stop("追踪目标类型不符");

        var pulse = targets.FirstOrDefault(t => t.Tracking && t.Wave != null);
        if (_adjustSince != null) return Adjust(now, pulse, camera, confidence, dpi);

        var active = targets.FirstOrDefault(t => t.Tracking && t.Kind is Star or Statue);
        if (active != null)
        {
            if (_last != null && !Nearby(active)) return Stop("追踪目标变化");
            _confirmedAt = now;
        }
        else if (_last != null && now - _confirmedAt <= 2500)
        {
            // 仅在两次波纹之间延续邻近的同类图标，不能切到上一个路标。
            active = targets.Where(t => t.Kind is Star or Statue && Nearby(t)).MinBy(t => Offset(t, _last));
        }

        // 箭头挡住图标时，只有确认过且位置连续的近处波纹能更新距离。远处独立波纹不能启动导航。
        if (active == null && pulse?.Wave is { Distance: <= OcclusionDistance } wave &&
            (_last == null || Offset(pulse, _last) <= 20))
        {
            active = (_last ?? pulse) with
            {
                X = wave.X, Y = wave.Y, Distance = wave.Distance, Angle = wave.Angle, Wave = wave
            };
            _confirmedAt = now;
        }
        if (active != null) CheckStartScale(active);
        if (active?.Distance <= AdjustDistance)
        {
            _last = active;
            _adjustSince = now;
            _badCameraSince = null;
            return Adjust(now, pulse, camera, confidence, dpi);
        }

        // 两圈波纹之间最多沿最近的近距离方位前进一圈。沿用的读数不能触发微调或到达。
        bool continuing = active == null && pulse == null && _last?.Distance <= OcclusionDistance &&
                          now - _confirmedAt <= 2300;
        if (continuing) active = _last;
        if (active == null)
        {
            _walking = false;
            if (_last == null)
                return now - _mainSince >= 5000 ? Stop("未识别到追踪目标") : new("等待追踪波纹", null, null, null);

            _lostSince ??= now;
            if (now - _lostSince >= 2500) return Stop("追踪目标丢失");
            return new("停车等待目标恢复", _last.Kind, _last.Distance, _last.Angle);
        }

        _last = active;
        _lostSince = null;
        if (camera is not float heading || !float.IsFinite(heading) || !(confidence >= .2f) || active.Angle is not double bearing)
        {
            _walking = false;
            _badCameraSince ??= now;
            return now - _badCameraSince >= 2500
                ? Stop("无法确认摄像机方向")
                : new("停车等待方向恢复", active.Kind, active.Distance, active.Angle);
        }
        _badCameraSince = null;

        double error = AngleError(bearing, heading);
        double magnitude = Math.Abs(error);
        // 先对准再前进，移动中允许小角度修正。沿用 CameraRotateTask 的转向比例。
        _walking = magnitude <= (_walking ? 30 : 12);
        double gain = magnitude > 90 ? 4 : magnitude > 30 ? 3 : 2;
        int dx = magnitude <= 5 ? 0 : (int)Math.Round(error * gain * dpi);
        var command = new NodeCommand(!_walking ? "转向" : continuing ? "沿最近方向接近" : "前进",
            active.Kind, active.Distance, bearing, error, _walking, dx);
        if (!_walking || active.Distance is not double distance) return command;

        // 沿用 PathExecutor 的疾跑距离和按键间隔。遮挡期间不靠旧读数重新触发冲刺或起跳。
        if (continuing) return command;
        var mode = leg.MoveMode;
        // swim 与 walk 均持续前进，入水后游戏自动切换为游泳。
        if (mode == MoveModeEnum.Swim.Code || mode == MoveModeEnum.Walk.Code) return command;
        if (mode == MoveModeEnum.Run.Code)
            return command with { HoldSprint = ToMapDistance(distance) > 20 };
        if (mode == MoveModeEnum.Dash.Code && ToMapDistance(distance) > 20 && now >= _nextDash)
        {
            _nextDash = now + 1000;
            return command with { Dash = true };
        }
        if (now >= _nextJump && (mode == MoveModeEnum.Jump.Code || mode == MoveModeEnum.Fly.Code && !flying))
        {
            _nextJump = now + (mode == MoveModeEnum.Fly.Code ? 300 : 200);
            return command with { Jump = true };
        }
        return command;
    }

    private NodeCommand Adjust(long now, MapTarget? pulse, float? camera, float? confidence, double dpi)
    {
        if (now - _adjustSince >= 5000) return Stop("微调波纹定位超时");
        if (_lastWaveAt == null || now - _lastWaveAt >= 900)
        {
            _tapped = false;
            _alignKey = null;
        }

        if (pulse?.Wave is { Distance: double measured } wave && measured <= OcclusionDistance + 5)
        {
            if (_last is { Kind: Star or Statue } && pulse.Kind is Star or Statue && _last.Kind != pulse.Kind)
                return Stop("追踪目标变化");
            _lastWaveAt = now;
            if (_tapped) return new("微调等待下一圈", _last?.Kind, measured, wave.Angle);

            // 只有本圈确认的圆心能判定到达。对齐期间若圆心更新，采用更新后的距离和方位。
            _last = pulse with
            {
                Kind = pulse.Kind == StandaloneRipple ? _last?.Kind ?? pulse.Kind : pulse.Kind,
                X = wave.X, Y = wave.Y, Distance = measured, Angle = wave.Angle
            };
            if (ToMapDistance(measured) < leg.ArrivalDistance)
                return Stop("已到达（波纹居中）") with { Arrived = true };
        }
        else if (_alignKey == null || pulse != null)
        {
            return new("微调等待波纹", _last?.Kind, _last?.Distance, _last?.Angle);
        }

        // 波纹持续时间很短。松键转向期间可短暂保留本圈圆心，每帧仍须使用新识别的镜头朝向。
        if (camera is not float heading || !float.IsFinite(heading) || !(confidence >= .2f) ||
            _last?.Angle is not double bearing || _last.Distance is not double distance)
        {
            _badCameraSince ??= now;
            return now - _badCameraSince >= 2500
                ? Stop("无法确认摄像机方向")
                : new("微调等待方向恢复", _last?.Kind, _last?.Distance, _last?.Angle);
        }

        _badCameraSince = null;
        double error = AngleError(bearing, heading);
        // 同一圈固定最近的方向键，避免在 45° 分界附近来回换键。S 的两侧需处理 ±180° 环绕。
        char key = _alignKey ?? (Math.Abs(error) <= 45 ? 'W' : Math.Abs(error) >= 135 ? 'S' : error > 0 ? 'D' : 'A');
        double residual = key switch
        {
            'D' => error - 90,
            'A' => error + 90,
            'S' => error - Math.CopySign(180, error),
            _ => error
        };
        if (Math.Abs(residual) > 3)
        {
            _alignKey = key;
            int dx = (int)Math.Round(Math.Clamp(residual * 2, -60, 60) * dpi);
            return new NodeCommand("微调对齐视角", _last.Kind, distance, bearing, error, MouseDx: dx)
                { AlignKey = key, AlignError = residual };
        }

        _alignKey = null;
        _adjustSince = now;
        _tapped = true;
        double axisDistance = Math.Round(distance * Math.Cos(residual * Math.PI / 180), 1);
        return new NodeCommand("波纹微调", _last.Kind, distance, bearing, error, TapKey: key, TapDistance: axisDistance)
            { AlignKey = key, AlignError = residual };
    }

    private static double AngleError(double bearing, float heading) => Math.Round((bearing - heading + 540) % 360 - 180, 1);

    private bool Nearby(MapTarget t) => _last != null && (_last.Kind == StandaloneRipple || t.Kind == _last.Kind) &&
                                        Offset(t, _last) <= 20;

    private static double Offset(MapTarget a, MapTarget b)
    {
        // 图标宽度随分辨率变化，按图标宽度将相邻帧位移还原到 1080P。
        var icon = b.Width > 0 ? b : a;
        var scale = icon.Width > 0 ? icon.Width / (icon.Kind == Star ? 20d : 22d) : 1d;
        return Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y)) / scale;
    }
}
