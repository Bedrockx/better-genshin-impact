namespace BetterGenshinImpact.GameTask.BlackMapNavigation;

// 识别器的内部选项。大地图定位也会单独使用，不写入用户配置。
internal sealed class BlackMapNavigationConfig
{
    public bool MiniStars { get; set; } = true;
    public bool MiniStatues { get; set; } = true;
    public bool MiniRipples { get; set; } = true;
    public bool MapWaypoints { get; set; } = true;
    public bool MapStatues { get; set; } = true;
    public bool MapStars { get; set; } = true;
    public bool MapRipples { get; set; } = true;
}
