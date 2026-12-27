using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>
/// 完成时记录本次传送的初始定位来源和总耗时，分阶段明细遵循宿主 Debug 日志级别。
/// </summary>
internal sealed class TeleportProbeSession
{
    private readonly bool _enabled;
    private readonly ILogger _logger;
    private readonly Stopwatch _totalSw = Stopwatch.StartNew();
    private readonly string _mapName;

    private string? _positionSource;
    private double? _miniMapElapsedMs;
    private string? _initialAreaSummary;
    private long _bigMapReadyTicks;
    private long _locatedTicks;
    private string? _chosenStrategy;
    private double _chosenEstimatedMs;
    private List<string>? _zoomMethods;
    private int _dragCount;
    private bool _hasSwitchArea;
    private long _actionEndTicks;
    private int _targetClicks, _confirmPresses;
    private long _lastClickTicks, _firstPressTicks, _lastPressTicks;

    public TeleportProbeSession(ILogger logger, string mapName, bool debugProbeMode)
    {
        _enabled = debugProbeMode && logger.IsEnabled(LogLevel.Debug);
        _logger = logger;
        _mapName = mapName;
    }

    public void SetInitialAreaInfo(BottomRightAreaResult area)
    {
        if (!_enabled)
        {
            return;
        }

        string msTag = $"{area.ElapsedMs:0}ms";
        _initialAreaSummary = area.Kind switch
        {
            BottomRightAreaKind.MatchedKnownArea => $"{area.AreaName}({area.MatchMode ?? "Ok"},{msTag})",
            BottomRightAreaKind.OtherNonStandardArea => $"Other:{area.AreaName}({area.MatchMode ?? "Ok"},{msTag})",
            _ when area.OcrPath == "SkipCulture" => "SkipCulture",
            _ => $"Unknown[raw={area.RawText ?? ""},{area.OcrPath ?? "?"},{msTag}]",
        };
    }

    public void MarkBigMapReady()
    {
        if (_enabled)
        {
            _bigMapReadyTicks = _totalSw.ElapsedTicks;
        }
    }

    public void MarkLocated()
    {
        if (_enabled)
        {
            _locatedTicks = _totalSw.ElapsedTicks;
        }
    }

    public void SetPositionInfo(string source, double? miniMapElapsedMs = null)
    {
        _positionSource = source;
        _miniMapElapsedMs = miniMapElapsedMs;
    }

    public void SetPlanningInfo(PlannedRoute route)
    {
        if (!_enabled)
        {
            return;
        }

        _chosenStrategy = route.Chosen.Strategy.ToString();
        _chosenEstimatedMs = Math.Round(route.Chosen.EstimatedMs, 1);
    }

    public void RecordZoom(string method)
    {
        if (!_enabled)
        {
            return;
        }

        _zoomMethods ??= [];
        _zoomMethods.Add(method);
    }

    public void RecordDrag()
    {
        if (_enabled)
        {
            _dragCount++;
        }
    }

    public void RecordSwitchArea()
    {
        if (_enabled)
        {
            _hasSwitchArea = true;
        }
    }

    // 每次重新点目标都开始新的确认观察。实际按键限频仍在 ConfirmAttempt 内跨点击共享。
    internal void MarkTargetClicked()
    {
        if (!_enabled) return;
        _targetClicks++;
        _lastClickTicks = _totalSw.ElapsedTicks;
        _confirmPresses = 0;
    }

    internal void MarkConfirmPressed()
    {
        if (!_enabled || _targetClicks == 0 || _actionEndTicks != 0) return;
        _lastPressTicks = _totalSw.ElapsedTicks;
        if (++_confirmPresses == 1) _firstPressTicks = _lastPressTicks;
    }

    public void MarkActionCompleted()
    {
        if (_enabled)
        {
            _actionEndTicks = _totalSw.ElapsedTicks;
        }
    }

    internal void RecordCompletion(bool? crossMap, int polls, int fastPolls, double negativeMs, double positiveMs,
        double captureMs, double checkMs, bool intervened)
    {
        if (!_enabled) return;
        _logger.LogDebug(
            "[GeminiCompletion] map={Map} cross={Cross} polls={Polls} fast={Fast} negative={Negative:0.0}ms positive={Positive:0.0}ms capture={Capture:0.0}ms checks={Checks:0.0}ms intervened={Intervened}",
            _mapName, crossMap, polls, fastPolls, negativeMs, positiveMs, captureMs, checkMs, intervened);
    }

    internal void RecordSamples(TeleportCostCalibration calibration)
    {
        if (!_enabled) return;
        string? samples = calibration.SampleSummary();
        string? wheels = calibration.WheelSummary();
        if (samples is not null || wheels is not null)
            _logger.LogDebug("[GeminiCosts] map={Map} normalizedMs={Samples} wheelRecoveryMs={Wheels}",
                _mapName, samples ?? "-", wheels ?? "-");
    }

    public void CompleteAndLog(bool success)
    {
        double totalMs = _totalSw.Elapsed.TotalMilliseconds;
        if (success)
        {
            _logger.LogInformation("传送完成，返回主界面（哈基米传送，地图 {Map}，初始定位 {Source}，耗时 {Ms:0}ms）",
                _mapName, _positionSource ?? "Unknown", totalMs);
        }

        if (!_enabled)
        {
            return;
        }

        double openMs = _bigMapReadyTicks > 0
            ? _bigMapReadyTicks * 1000.0 / Stopwatch.Frequency
            : 0;
        double locateMs = _locatedTicks > 0 && _locatedTicks >= _bigMapReadyTicks
            ? (_locatedTicks - _bigMapReadyTicks) * 1000.0 / Stopwatch.Frequency
            : 0;
        double actionMs = _actionEndTicks > 0
            ? _actionEndTicks * 1000.0 / Stopwatch.Frequency
            : totalMs;

        string zoomInfo = _zoomMethods is not { Count: > 0 }
            ? "0"
            : $"{_zoomMethods.Count}({string.Join("+", _zoomMethods)})";

        // 只描述最后一次点击到过渡的时序。按键返回不等于游戏已接受输入，补按也不等于首次失败。
        if (_confirmPresses > 0 && _actionEndTicks >= _lastPressTicks && _actionEndTicks > 0)
        {
            double ms = 1000.0 / Stopwatch.Frequency;
            _logger.LogDebug(
                "[GeminiConfirmTiming] clicks={Clicks} presses={Presses} first={First:0.0}ms span={Span:0.0}ms transition={Transition:0.0}ms",
                _targetClicks, _confirmPresses, (_firstPressTicks - _lastClickTicks) * ms,
                (_lastPressTicks - _firstPressTicks) * ms, (_actionEndTicks - _lastPressTicks) * ms);
        }

        string miniMs = _miniMapElapsedMs is double mm ? $"{mm:0}ms" : "-";
        _logger.LogDebug(
            "[GeminiProbe] map={Map} area={Area} open={Open:0}ms locate={Locate:0}ms pos={Pos}({MiniMs}) plan={Plan}(est={Est:0}ms) zoom={Zoom} drag={Drag} switch={Switch} action={Action:0}ms total={Total:0}ms ok={Ok}",
            _mapName,
            _initialAreaSummary ?? "-",
            Math.Round(openMs, 1),
            Math.Round(locateMs, 1),
            _positionSource ?? "Unknown",
            miniMs,
            _chosenStrategy ?? "None",
            _chosenEstimatedMs,
            zoomInfo,
            _dragCount,
            _hasSwitchArea ? 1 : 0,
            Math.Round(actionMs, 2),
            Math.Round(totalMs, 2),
            success);
    }
}
