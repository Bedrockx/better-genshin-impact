namespace BetterGenshinImpact.GameTask.AutoTrackPath;

/// <summary>哈基米传送成功后一次性发布的统计快照。时间单位为毫秒，误差按 1080p 折算。</summary>
public sealed record GeminiLearningState
{
    public int CompletionCount { get; init; }
    public double CompletionMs { get; init; }
    public double CompletionDeviationMs { get; init; }
    public int CrossCompletionCount { get; init; }
    public double CrossCompletionMs { get; init; }
    public double CrossCompletionDeviationMs { get; init; }
    public int DragCount { get; init; }
    public double DragErrorPx { get; init; }
    // 正常操作计零、补偿按实计时。平滑标准差和改用滑块的次数单独保存。
    public double ShortWheelDeviationMs { get; init; }
    public double LongWheelDeviationMs { get; init; }
    public int ShortWheelSkipped { get; init; }
    public int LongWheelSkipped { get; init; }
    public double ShortWheelRecoveryMs { get; init; }
    public double LongWheelRecoveryMs { get; init; }
}
