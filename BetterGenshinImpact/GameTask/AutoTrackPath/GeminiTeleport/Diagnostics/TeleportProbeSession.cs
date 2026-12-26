using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>
/// Debug 调试日志会话记录器：
/// 当 <c>DebugProbeMode == false</c> 时所有操作直接短路、零分配；
/// 开启时仅在传送结束时输出一行 <c>[GeminiProbe]</c> 日志汇总，不执行任何文件写盘。
/// </summary>
internal sealed class TeleportProbeSession
{
    private readonly bool _enabled;
    private readonly ILogger _logger;
    private readonly Stopwatch? _totalSw;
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

    public bool Enabled => _enabled;

    public TeleportProbeSession(bool enabled, ILogger logger, string mapName)
    {
        _enabled = enabled;
        _logger = logger;
        _mapName = mapName;
        if (enabled)
        {
            _totalSw = Stopwatch.StartNew();
        }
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
        if (_enabled && _totalSw is not null)
        {
            _bigMapReadyTicks = _totalSw.ElapsedTicks;
        }
    }

    public void MarkLocated()
    {
        if (_enabled && _totalSw is not null)
        {
            _locatedTicks = _totalSw.ElapsedTicks;
        }
    }

    public void SetPositionInfo(string source, double? miniMapElapsedMs = null)
    {
        if (!_enabled)
        {
            return;
        }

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

    public void MarkActionCompleted()
    {
        if (_enabled && _totalSw is not null)
        {
            _actionEndTicks = _totalSw.ElapsedTicks;
        }
    }

    public void CompleteAndLog(bool success)
    {
        if (!_enabled || _totalSw is null)
        {
            return;
        }

        double totalMs = _totalSw.Elapsed.TotalMilliseconds;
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

        string miniMs = _miniMapElapsedMs is double mm ? $"{mm:0}ms" : "-";
        _logger.LogInformation(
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
