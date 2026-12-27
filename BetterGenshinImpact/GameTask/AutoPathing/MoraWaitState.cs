using System;
using System.Linq;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 跟踪单个段尾战斗的获取提示。只保留经验 E、摩拉 M 的上下顺序，时间均为单调毫秒。
/// </summary>
internal sealed class MoraWaitState
{
    private const int ExperienceWindowMs = 5000;
    private const int MaxExtraWaitMs = 2000;
    private const int MaxFrameGapMs = 330;
    private const int ClearDelayMs = 250;

    private string? _confirmed;
    private string? _candidate;
    private long _candidateSince;
    private long _lastFrame;
    private long? _lastExperience;

    public void Observe(string icons, long now, bool duplicate = false)
    {
        if (duplicate) return;
        if (now - _lastFrame > MaxFrameGapMs) _candidate = null;
        _lastFrame = now;

        // 开始观察时已经在栏中的提示不属于本次新增。
        if (_confirmed == null)
        {
            _confirmed = icons;
            return;
        }

        if (icons == _confirmed)
        {
            _candidate = null;
            return;
        }

        if (_candidate != icons)
        {
            _candidate = icons;
            _candidateSince = now;
            return;
        }

        // 两张不同的画面才确认。短暂遮挡、闪白时避免把整栏清空后重新计入。
        if (icons.Length == 0 && now - _candidateSince < ClearDelayMs) return;

        // 只有明确从顶部移除的旧行才可丢弃。首尾同型时，残留提示可能来自任一端。
        if (MayBeOccluded(_confirmed, icons)) return;

        // 旧行从上方移出，新行从下方追加。普通材料、整栏平移和紫色插顶不改变目标顺序。
        var kept = Math.Min(_confirmed.Length, icons.Length);
        while (kept > 0 && !_confirmed.AsSpan(_confirmed.Length - kept).SequenceEqual(icons.AsSpan(0, kept)))
            kept--;

        var lastExp = icons.LastIndexOf('E');
        var lastMora = icons.LastIndexOf('M');
        if (lastExp >= kept)
            _lastExperience = _candidateSince;

        // 旧摩拉在经验上方。若经验消失而旧摩拉仍可能留在栏内，不能拿它放行。
        if (lastMora >= kept && lastMora > lastExp &&
            (lastExp >= 0 || lastMora >= _confirmed.Count(c => c == 'M')))
            _lastExperience = null;

        _confirmed = icons;
        _candidate = null;
    }

    private static bool MayBeOccluded(string previous, string current)
    {
        if (current.Length == 0 || current.Length >= previous.Length) return false;

        // 按原顺序找最早能解释当前画面的旧行。若能不依赖最后一行，或中间缺行，
        // 保留完整顺序，避免 EME → E → EM 把恢复的旧摩拉当成新摩拉。
        var next = 0;
        foreach (var icon in current)
        {
            var index = previous.IndexOf(icon, next);
            if (index < 0) return false;
            next = index + 1;
        }

        return next < previous.Length || !previous.EndsWith(current, StringComparison.Ordinal);
    }

    public int RemainingMs(long now, long waitStarted)
    {
        if (_lastExperience is not { } experience) return 0;
        var remaining = Math.Min(experience + ExperienceWindowMs, waitStarted + MaxExtraWaitMs) - now;
        return (int)Math.Max(0, remaining);
    }
}
