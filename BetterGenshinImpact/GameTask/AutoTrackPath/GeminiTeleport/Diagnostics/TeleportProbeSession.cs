using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using Rect = OpenCvSharp.Rect;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>
/// 正式版只保留完成提示和按设置输出的耗时摘要，逐帧与学习明细限调试构建。
/// </summary>
internal sealed class TeleportProbeSession
{
    private readonly bool _enabled;
    private readonly bool _details;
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
    private bool _plannedSecondary;
    private (string? Id, int Reselects, bool FastFirstScan, double ReadyMs)? _option;
    private List<string>? _zoomMethods;
    private int _dragCount;
    private bool _hasSwitchArea;
    private long _actionEndTicks;
    private int _targetClicks, _confirmPresses;
    private long _lastClickTicks, _firstPressTicks, _lastPressTicks;

    // 正式版也会将 Debug 写入文件。构建时关闭明细，调用处用空条件访问跳过参数求值。
    internal static ILogger? DetailLogger(ILogger logger)
    {
#if DEBUG
        return logger.IsEnabled(LogLevel.Debug) ? logger : null;
#else
        return null;
#endif
    }

    public TeleportProbeSession(ILogger logger, string mapName, bool debugProbeMode, bool includeDetails)
    {
        _enabled = debugProbeMode && logger.IsEnabled(LogLevel.Debug);
        _details = _enabled && includeDetails;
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

        _plannedSecondary = route.Chosen.UseSecondarySelect;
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

    // 只记录原有检查结果，不为诊断多取一帧，也不把无效帧或识别异常记作白色按钮仍然可见。
    internal DrawerCheck? BeginDrawerCheck() => _details ? new DrawerCheck(_logger) : null;

    internal sealed class DrawerCheck(ILogger logger)
    {
        private readonly long _start = Stopwatch.GetTimestamp();
        private long _down, _released;
        private int _polls, _valid, _white, _empty, _errors;
        private double? _lastWhiteScore;
        private string _last = "none";

        internal void MarkReleased(long down)
        {
            _down = down;
            _released = Stopwatch.GetTimestamp();
        }

        // 一轮检查可能先取得有效帧，随后读地区时抛错。异常数与帧数允许交叠，单独统计轮次。
        internal void BeginPoll() => _polls++;

        internal void RecordFrame(bool valid, bool white, double? score)
        {
            if (!valid)
            {
                _empty++;
                _last = "empty";
                return;
            }

            _valid++;
            _last = white ? "white" : "absent";
            if (white)
            {
                _white++;
                _lastWhiteScore = score;
            }
        }

        internal void RecordError()
        {
            _errors++;
            _last = "error";
        }

        internal void LogTimeout(string areaName, Rect hit, int width, int height, double? score)
        {
            logger.LogDebug(
                "[GeminiDrawer] timeout area={Area} size={Width}x{Height} hit=({X},{Y},{W},{H}) source={Source} score={Score:0.000} " +
                "pre={Pre:0.0}ms hold={Hold:0.0}ms after={After:0.0}ms polls={Polls} valid={Valid} white={White} " +
                "empty={Empty} errors={Errors} last={Last} lastWhiteScore={WhiteScore:0.000}",
                areaName, width, height, hit.X, hit.Y, hit.Width, hit.Height, score.HasValue ? "template" : "ocr", score,
                Stopwatch.GetElapsedTime(_start, _down).TotalMilliseconds, Stopwatch.GetElapsedTime(_down, _released).TotalMilliseconds,
                Stopwatch.GetElapsedTime(_released).TotalMilliseconds, _polls, _valid, _white, _empty, _errors, _last, _lastWhiteScore);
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
        if (!_details) return;
        _targetClicks++;
        _option = null;
        _lastClickTicks = _totalSw.ElapsedTicks;
        _confirmPresses = 0;
    }

    // 从本次目标点选结束计到列表选中后首次读到传送按钮。重选耗时只作观察，不进入常规计价。
    internal void MarkOptionReady(string? id, int reselects, bool fastFirstScan)
    {
        if (!_details || _targetClicks == 0) return;
        _option = (id, reselects, fastFirstScan, (_totalSw.ElapsedTicks - _lastClickTicks) * 1000.0 / Stopwatch.Frequency);
    }

    internal void MarkConfirmPressed()
    {
        if (!_details || _targetClicks == 0 || _actionEndTicks != 0) return;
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
        if (!_details) return;
        _logger.LogDebug(
            "[GeminiCompletion] map={Map} cross={Cross} polls={Polls} fast={Fast} negative={Negative:0.0}ms positive={Positive:0.0}ms capture={Capture:0.0}ms checks={Checks:0.0}ms intervened={Intervened}",
            _mapName, crossMap, polls, fastPolls, negativeMs, positiveMs, captureMs, checkMs, intervened);
    }

    internal void RecordSamples(TeleportCostCalibration calibration)
    {
        if (!_details) return;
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
            _logger.LogInformation("传送完成");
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

        if (_option is { } option)
        {
            _logger.LogDebug(
                "[GeminiOption] map={Map} id={Id} planned={Planned} fastFirstScan={FastFirstScan} reselects={Reselects} ready={Ready:0.0}ms ok={Ok}",
                _mapName, option.Id, _plannedSecondary, option.FastFirstScan, option.Reselects, option.ReadyMs, success);
        }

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
