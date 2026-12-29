namespace BetterGenshinImpact.GameTask.AutoTrackPath;

/// <summary>各项输入独立保存学习进度。试短确认前仍保留可靠间隔。</summary>
public sealed record GeminiDragTimingState
{
    // 0 是有效的倍率和等待，缺失值不能被当作零等待。
    public double Multiplier { get; init; } = -1;
    public int Level { get; init; }
    public int IntervalMs { get; init; } = -1;
    public int Clean { get; init; }
    public int Passed { get; init; }
    public int Setbacks { get; init; }
    // 起手刚缩短后，下一次合格长拖先保持其他间隔不动，单独复核这一项。
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Recheck { get; init; }
}
