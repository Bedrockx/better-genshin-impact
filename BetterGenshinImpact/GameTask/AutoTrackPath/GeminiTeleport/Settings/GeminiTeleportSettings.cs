using BetterGenshinImpact.GameTask.AutoTrackPath;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>基米传送使用的操作节奏和实测代价，沿用 v1.2.0 的默认值。</summary>
internal sealed class GeminiTeleportSettings(TpConfig config)
{
    // 旧版拖图参数可能为 2.66 或 2.661。基米的几何直点、规划和拖图统一使用实测比例，
    // 地标定位则直接使用本帧拟合的世界视口。两者都不回写原传送设置。
    public double MapScaleFactor => TeleportClickSafeZone.CalibratedMapScaleFactor;

    public const double MinDelayScale = 0.2d;
    public const double DefaultDelayScale = 1.0d;
    public const double MaxDelayScale = 3.0d;
    public const double DefaultCostSecondarySelectMs = 595d;
    public const double DefaultCostDragMsPer100Px = 10d;
    public const int DefaultCompletionPollIntervalMilliseconds = 200;

    /// <summary>最大缩放等级（1.0~6.0，数值越大地图缩得越小）。</summary>
    public double MaxZoomLevel { get; init; } = 6.0d;

    /// <summary>最小缩放等级（1.0~6.0，相邻传送点附近的最放大下限）。</summary>
    public double MinZoomLevel { get; init; } = 1.0d;

    /// <summary>传送整体操作延时档位，控制键鼠输入节奏。</summary>
    public double OperationDelayScale { get; } = config.TeleportOperationDelayPercentage / 100d;

    /// <summary>传送整体识别延时档位，控制画面识别等待和超时。</summary>
    public double RecognitionDelayScale { get; init; } = 1.0d;

    /// <summary>小幅度缩放优先使用鼠标滚轮。</summary>
    public bool EnableWheelZoom { get; init; } = true;

    /// <summary>滚轮缩放最大差值（0.1~2.5，|Δz| ≤ 该阈值时优先滚轮，否则走滑块）。</summary>
    public double WheelZoomMaxDelta { get; init; } = 1.1d;

    /// <summary>允许拖动地图时鼠标超出游戏窗口（最高到当前显示器安全边界，窗口模式下可拉长单步跑道）。</summary>
    public bool AllowDragOutsideWindow { get; init; } = true;

    /// <summary>使用聊天框、点击小地图和打开地图键的组合动作快速打开大地图，默认关闭。</summary>
    public bool UseFastOpenMap { get; init; } = false;

    /// <summary>Debug 日志模式开关：开启后在每次传送结束时于日志输出 [GeminiProbe] 耗时与路径摘要，不写入本地探测文件。</summary>
    public bool DebugProbeMode { get; init; } = true;

    public double CostSwitchAreaMs { get; init; } = 595d;
    public double CostZoomSliderBaseMs { get; init; } = 280d;
    public double CostZoomWheelBaseMs { get; init; } = 80d;
    public double CostDragFixedMs { get; init; } = 215d;
    public double CostDragMsPer100Px { get; init; } = DefaultCostDragMsPer100Px;
    public double CostLocalLocateMs { get; init; } = 55d;
    public double CostSecondarySelectMs { get; init; } = DefaultCostSecondarySelectMs;

    public static double NormalizeDelayScale(double value)
        => double.IsFinite(value) ? System.Math.Clamp(value, MinDelayScale, MaxDelayScale) : DefaultDelayScale;

    internal GeminiDelayProfile CreateDelayProfile()
        => GeminiDelayProfile.Create(OperationDelayScale, RecognitionDelayScale);
}
