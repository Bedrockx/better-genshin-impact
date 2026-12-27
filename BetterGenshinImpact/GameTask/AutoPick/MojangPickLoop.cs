using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Service.Instance;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.GameTask.AutoPick.Assets;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.Core.Mask;
using Fischless.WindowsInput;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.AutoPick;

/// <summary>只在本次脚本执行期间使用组名单。通用 CurrentScriptProject 在任务结束后仍可指向上个项目。</summary>
internal sealed class MojangPickProject : IDisposable
{
    private static MojangPickProject? _current;
    internal static MojangPickProject? Current => Volatile.Read(ref _current);
    internal ScriptGroupProject Project { get; }

    internal MojangPickProject(ScriptGroupProject project)
    {
        Project = project;
        Interlocked.Exchange(ref _current, this);
    }

    public void Dispose() => Interlocked.CompareExchange(ref _current, null, this);
}

/// <summary>记录调度器取图前的输入环境。等待、二次确认、连续按键或滚动期间发生切换就放弃本帧。</summary>
internal readonly record struct MojangPickScope(GameRuntime? Runtime, CancellationTokenSource? Cancellation,
    object? Owner, MojangPickProject? Session, AutoPickGroupConfig? Group, HashSet<string>? White, HashSet<string>? Black,
    int ListVersion, AutoPickConfig Config, bool Test, int Level, string Key, int Confirm, int Repeat,
    int Distance, double Threshold, bool Mojang = true)
{
    internal static MojangPickScope Create(GameRuntime? runtime, AutoPickConfig config, object owner,
        MojangPickProject? session = null, CancellationTokenSource? cancellation = null)
    {
        var group = session?.Project.GroupInfo?.Config.AutoPickConfig;
        return new(runtime, cancellation, owner, session, group, group?.WhiteList, group?.BlackList,
            AutoPickTrigger.ListVersion, config, config.TestModeEnabled, config.MojangLearningLevel, config.PickKey,
            config.ConfirmInterval, config.RepeatFInterval, config.ScrollDistance, config.MojangMatchThreshold, config.MojangMatchEnabled);
    }

    internal static bool CanInput(InputBackendKind kind, bool foreground) =>
        kind == InputBackendKind.Win32 && foreground;

    internal bool Accepts(MojangPickScope current) => Owner != null && this == current
        && Cancellation?.IsCancellationRequested != true;

    internal bool SameRequest => Accepts(TaskTriggerDispatcher.Instance().ReadPickScope(
        TaskContext.Instance().Runtime, TaskContext.Instance().Config.AutoPickConfig));

    // 有任务租约时还需复核宿主的网络暂停源。无任务的全局拾取保持原前台检查。
    internal bool AllowsPickup(bool suspended, Func<bool>? networkPaused = null) =>
        !suspended && (Owner is TaskTriggerDispatcher || networkPaused?.Invoke() != true);

    internal bool Current => Mojang && Runtime is { } runtime && SameRequest
        && ReferenceEquals(runtime.Input, InputHub.Backend)
        && CanInput(runtime.Input.Kind, runtime.Window.IsForeground)
        && AllowsPickup(RunnerContext.Instance.IsSuspend)
        && RunnerContext.Instance.AutoPickTriggerStopCount == 0;
}

/// <summary>所有档位共用上一次滚动的截止时间。切档和重置观测不能提前恢复输入。</summary>
internal struct MojangWheelWait
{
    private long _until;

    internal bool Waiting(long frame) => frame < _until;

    internal void Start(long end, AutoPickConfig config, MojangPickLearning learning) =>
        _until = end + (learning.Active ? learning.Timing.WheelMs : Math.Max(0, config.ScrollAfterInterval));
}

/// <summary>一次扫描得到的连续拾取列表。未知行和拒绝项都截断计划，不跨行发键。</summary>
internal sealed class MojangPickBatch
{
    private readonly List<MojangMatchResult> _rows;
    internal IReadOnlyList<MojangMatchResult> Rows => _rows;
    internal MojangMatchResult? Boundary { get; private set; }
    internal int Y { get; }

    private MojangPickBatch(MojangMatchResult first, int y)
    {
        _rows = [first];
        Y = y;
    }

    internal static MojangPickBatch Plan(MojangMatchResult first, int y, int scanCount,
        Func<int, MojangMatchResult?> read, Func<string, bool> allowed)
    {
        var plan = new MojangPickBatch(first, y);
        for (int k = 1; k <= scanCount; k++)
        {
            if (read(k) is not { } row) break;
            if (!allowed(row.Name))
            {
                plan.Boundary = row;
                break;
            }
            plan._rows.Add(row);
        }
        return plan;
    }

    // 发键阶段没有图片或识别回调。每键沿用输入和名单保护，任何中断都不能当成完整批次。
    internal bool Send(int interval, int afterDelay, Func<MojangMatchResult, (long Start, long End)?> press, Func<int, bool> wait,
        out long lastReturn, out long longestGap)
    {
        lastReturn = longestGap = 0;
        long previousStart = 0;
        if (interval <= 0 && _rows.Count > 1) return false;
        for (int i = 0; i < _rows.Count; i++)
        {
            if (i > 0 && !wait(interval)) return false;
            if (press(_rows[i]) is not { } key) return false;
            if (i > 0) longestGap = Math.Max(longestGap, key.Start - previousStart);
            previousStart = key.Start;
            lastReturn = key.End;
        }
        return wait(afterDelay);
    }
}

/// <summary>
/// 莫版拾取外层循环：截图检测 F 键 -> 内层识别 -> 交互/滚轮。
/// 独立于 AutoPickTrigger 原有 OCR 拾取逻辑，仅在 MojangMatchEnabled 时由 AutoPickTrigger 调用。
/// </summary>
public sealed class MojangPickLoop
{
    /// <summary>每个物品项间隔（1080p）</summary>
    private const int ItemStepY = 72;

    /// <summary>列表顶部 y（1080p），向上扫描的下限</summary>
    private const int ListTopY = 347;

    /// <summary>列表底部 y（1080p）</summary>
    private const int ListBottomY = 733;

    /// <summary>允许检测的区域 y 上边缘上限（733-72）</summary>
    private const int ListBottomMinusItem = ListBottomY - ItemStepY;

    /// <summary>向下最多检测的个数</summary>
    private const int MaxScanCount = 5;

    /// <summary>满背包检查间隔毫秒</summary>
    private const int BagFullCheckIntervalMs = 2500;

    /// <summary>黑名单/无结果日志节流间隔毫秒</summary>
    private const long BlockedLogIntervalMs = 1000;

    /// <summary>满背包提示文字区域（1080p 坐标）</summary>
    private const int BagFullTextX = 560;
    private const int BagFullTextY = 450;
    private const int BagFullTextW = 800;
    private const int BagFullTextH = 170;

    private readonly ILogger _logger = App.GetLogger<MojangPickLoop>();

    /// <summary>二次确认失败标记：存在时下一轮转入滚轮分支并消费。</summary>
    private bool _skipConfirm;

    /// <summary>
    /// 连续 F 可见且识别为未知的次数，达到配置稳定次数（AutoScreenshotStreak）且最近 N 次截图互相匹配度达标时触发自动截图。
    /// </summary>
    private int _unknownStreak;

    private readonly MojangPickFilter _filter = new();
    private readonly MojangPickLearning _learning = new();
    private MojangPickScope _scope;
    private MojangWheelWait _wheelWait;

    internal void ResetObservation()
    {
        _scope = default;
        _learning.Reset();
        _skipConfirm = false;
        _unknownStreak = 0;
    }

    private bool CanContinue() => _scope.Current && (!_learning.Active || _learning.Current);

    private bool WaitWhileCurrent(int ms)
    {
        long end = MojangPickLearning.NowMs + ms;
        while (CanContinue())
        {
            long left = end - MojangPickLearning.NowMs;
            if (left <= 0) return true;
            Thread.Sleep((int)Math.Min(left, 50));
        }
        return false;
    }

    /// <summary>自动截图保存根目录（按颜色分子目录，收集后拷回源码素材目录跑 generate_templates.py）。</summary>
    private static readonly string ScreenshotRootDir = Global.Absolute(@"GameTask\AutoPick\Assets\原图\自动截图");

    /// <summary>颜色展示顺序，与 MojangMatch 中 Refs 一致。</summary>
    private static readonly string[] ColorNames = ["灰", "绿", "蓝", "紫", "白"];

    private long _lastBagFullCheckMs;

    private long _lastBlockedLogMs;

    /// <summary>重新加载黑名单。</summary>
    public void InitFilter()
    {
        ResetObservation();
        _filter.Init();
    }

    /// <summary>
    /// 同步当前配置组的拾取名单到过滤器（每帧调用，组切换时自动切换；
    /// 无配置组上下文时仅使用全局黑名单）。
    /// </summary>
    private void SyncGroupFilter()
    {
        var groupName = _scope.Session?.Project.GroupInfo?.Name;
        var groupConfig = _scope.Group;

        var previousGroupName = _filter.CurrentGroupName;
        _filter.SetCurrentGroup(groupName, groupConfig);

        // 配置组切换时（含进入配置组）输出一次生效的额外名单
        if (groupName is not null && previousGroupName != groupName)
        {
            LogGroupListApplied(groupName, groupConfig);
        }
    }

    /// <summary>配置组拾取名单生效时输出日志（仅在进入/切换配置组时输出一次）。</summary>
    private void LogGroupListApplied(string groupName, AutoPickGroupConfig? groupConfig)
    {
        var white = groupConfig is { WhiteList.Count: > 0 } ? string.Join("、", groupConfig.WhiteList) : "无";
        var black = groupConfig is { BlackList.Count: > 0 } ? string.Join("、", groupConfig.BlackList) : "无";
        _logger.LogInformation(
            "启动自动拾取（配置组：{Group}），额外白名单：{White}，额外黑名单：{Black}", groupName, white, black);
    }

    /// <summary>
    /// 满背包检查（节流）。检测到「背包已满」提示时，OCR 背包名并与最近 5 秒内交互过的物品匹配（取匹配度最高者），
    /// 将该物品对应的全部交互名自动加入黑名单（满背包提示显示背包名，与交互名可能不一致）。
    /// </summary>
    public void CheckBagFull(CaptureContent content)
    {
        if (Environment.TickCount64 - _lastBagFullCheckMs < BagFullCheckIntervalMs)
        {
            return;
        }

        _lastBagFullCheckMs = Environment.TickCount64;

        var region = content.CaptureRectArea;
        var itemFullRo = RecognitionAssets.Get("AutoPick", "ItemFull", region);
        if (region.Find(itemFullRo).IsEmpty())
        {
            return;
        }

        var scale = region.Width / 1920.0;
        var textRect = new Rect((int)(BagFullTextX * scale), (int)(BagFullTextY * scale), (int)(BagFullTextW * scale), (int)(BagFullTextH * scale));

        string ocrText;
        using (var textMat = new Mat(region.SrcMat, textRect))
        {
            ocrText = OcrFactory.Paddle.Ocr(textMat);
        }

        if (string.IsNullOrWhiteSpace(ocrText))
        {
            return;
        }

        var names = MojangMatch.Instance.FindInteractNamesForBagFull(ocrText,
            AutoPickRecordStore.PeekRecent(TimeSpan.FromSeconds(5)));
        if (names.Count == 0)
        {
            return;
        }

        _filter.AddToBlackList(names);
        _logger.LogWarning("检测到背包满，自动加入黑名单：{Names}", string.Join("、", names));
    }

    /// <summary>
    /// 执行一轮外层循环。
    /// </summary>
    internal void Tick(CaptureContent content, Region foundRectArea, AutoPickAssets assets, double scale,
        MojangPickScope scope, long now)
    {
        if (!scope.Current)
        {
            ResetObservation();
            return;
        }

        if (_scope != scope)
        {
            ResetObservation();
            _scope = scope;
        }

        var config = scope.Config;
        var testMode = scope.Test;
        if (content.CaptureRectArea.Width < 1920 || content.CaptureRectArea.Height < 1080
            || MojangPickLearning.NowMs - now > 180)
        {
            ResetObservation();
            return;
        }
        if (scope.Level is >= 1 and <= 5 && !testMode)
        {
            var runtime = scope.Runtime!;
            var source = FormattableString.Invariant($"{runtime.Capture.GetType().Name}/{runtime.Input.GetType().Name}/{content.TimerInterval}/{config.PickKey}/{config.ScrollDistance}/{config.ScrollInterval}/{config.ConfirmInterval}");
            _learning.Begin(config, source, scope.Session, now, InstanceBootstrap.Current.Context.IsRoot);
            // 滚后仍能看见调度器已经定位的 F。消失时只结算一次，禁止把两轮拼起来。
            if (foundRectArea.IsEmpty())
            {
                if (!CanContinue())
                {
                    ResetObservation();
                    return;
                }
                _skipConfirm = false;
                _unknownStreak = 0;
                EndPrompt(now);
            }
        }

        bool early = _wheelWait.Waiting(now);
        if (early && (foundRectArea.IsEmpty() || !_learning.CanCheckBottom(now, foundRectArea.Y))) return;

        // 满背包识别可能耗时较长，不把这段时间计入列表响应，也不沿用等待期间失效的名单。
        CheckBagFull(content);
        if (!CanContinue() || MojangPickLearning.NowMs - now > 180)
        {
            ResetObservation();
            return;
        }

        if (!testMode && !foundRectArea.IsEmpty())
        {
            RemoveTestDraw();
        }

        // 每批仅交给紧邻的下一次正常识别。无 F、未匹配或复检失败都直接放弃反馈。
        var previous = _learning.TakeBatch();
        if (foundRectArea.IsEmpty())
        {
            // 无 F 图标：清除二次确认失败标记，避免残留到后续轮次
            _skipConfirm = false;
            // 无 F 图标：清除连续未知计数
            _unknownStreak = 0;

            if (testMode)
            {
                RemoveTestDraw();
            }

            // 无 F 图标：存在滚轮图标则向下滚动一次，否则不操作
            if (HasScrollIcon(content.CaptureRectArea))
            {
                ScrollTimes(1, noPrompt: true);
            }

            return;
        }

        SyncGroupFilter();
        if (testMode)
        {
            DrawTest(foundRectArea, null);
        }

        // 有 F 图标：内层识别右侧物品（占位：识别到即视为需要交互，后续再细化判定）
        var result = MojangMatch.Instance.Match(content.CaptureRectArea.SrcMat, foundRectArea, scale);

        if (early)
        {
            // 短试仅允许原本就会发生的一次底部下滚。画面或名单不符时守住原截止时间。
            if (CanContinue() && !_skipConfirm && scope.Confirm == 0 && scope.Distance == 120
                && result is { } bottom && HasScrollIcon(content.CaptureRectArea) && !ShouldInteract(bottom.Name)
                && _learning.AcceptBottom(now, foundRectArea.Y, bottom))
            {
                ScrollTimes(1, foundRectArea.Y, bottom, trial: true);
            }
            return;
        }

        if (_learning.Active)
        {
            var before = _learning.Timing;
            if (!CanContinue())
            {
                ResetObservation();
                return;
            }
            bool wait = _learning.Observe(now, foundRectArea.Y, result, HasScrollIcon(content.CaptureRectArea),
                result is { } row && ShouldInteract(row.Name));
            var after = _learning.Timing;
            if (LogLevel >= 2 && !ReferenceEquals(before, after))
            {
                _logger.LogInformation("莫版学习 交互={Delay:F1}ms/{Switches} 连点={Repeat:F1}ms/{Repeats} 滚后={Wheel}ms 及时轮={Timely} 失败轮={Failed}",
                    after.InteractionMs, after.Switches, after.RepeatMs, after.Repeats, after.WheelMs, after.TimelyRounds, after.FailedRounds);
            }
            if (wait) return;
        }

        if (result is null)
        {
            // 未识别到物品：转入滚轮分支
            LogNoResult();

            // 自动截图：稳定次数配置 > 0 时，连续未知达到该次数则取最近 N 次未知识别区域截图，
            // 后台校验互相匹配度（画面稳定）后异步 OCR + 去重 + 保存，不阻塞滚轮；与测试模式相互独立。
            var streak = TaskContext.Instance().Config.AutoPickConfig.AutoScreenshotStreak;
            if (streak > 0)
            {
                if (++_unknownStreak >= streak)
                {
                    _unknownStreak = 0;
                    var rois = MojangMatch.Instance.TakeUnknownRois(streak);
                    if (rois.Count == streak)
                    {
                        Task.Run(() => ProcessStableCapture(rois));
                    }
                    else
                    {
                        foreach (var frame in rois)
                        {
                            frame.Dispose();
                        }
                    }
                }
            }

            HandleScroll(content, foundRectArea, scale);
            return;
        }

        var r = result.Value;
        // 识别成功：清除连续未知计数
        _unknownStreak = 0;

        if (testMode)
        {
            DrawTest(foundRectArea, r.Region);
            LogDetail(r);
        }
        else if (LogLevel >= 2)
        {
            // 调试级别：正常识别也输出完整信息（耗时/位置/匹配度）
            LogDetail(r);
        }

        if (_skipConfirm)
        {
            // 二次确认失败标记存在：消费标记并转入滚轮分支
            _skipConfirm = false;
            HandleScroll(content, foundRectArea, scale);
            return;
        }

        var repeatFInterval = config.RepeatFInterval;
        var confirmInterval = config.ConfirmInterval;

        // 二次识别：由 ConfirmInterval 配置决定，与连点 F 无关
        if (confirmInterval > 0)
        {
            if (!WaitWhileCurrent(confirmInterval)) return;
            // 只使用本轮绑定的截图器，空帧交给下一轮。这里不能进入任务的重试、激活或暂停循环。
            long confirmationAt = MojangPickLearning.NowMs;
            using var confirmation = _scope.Runtime!.Capture.Capture();
            if (confirmation == null || !CanContinue()) return;
            using var confirmedContent = new CaptureContent(confirmation.Frame, 0, 0);
            var newCapture = confirmedContent.CaptureRectArea;
            using var newFound = newCapture.Find(assets.PickRo);
            if (newFound.IsEmpty())
            {
                if (CanContinue() && MojangPickLearning.NowMs - confirmationAt <= 180)
                    EndPrompt(confirmationAt);
                return; // 二次确认时 F 键消失，本轮结束
            }

            if (!CanContinue()) return;
            if (!MojangMatch.Instance.ConfirmMatch(newCapture.SrcMat, newFound, scale, r.Name, r.ColorIndex))
            {
                _skipConfirm = true;
                return;
            }
        }

        if (!CanContinue()) return;
        if (!ShouldInteract(r.Name))
        {
            // 不可交互（黑名单命中或测试模式）：不拾取，转滚轮分支继续找下一个
            if (previous is { } batch)
                _learning.ObserveBatch(batch, now, foundRectArea.Y, null, r);
            LogBlocked(r);
            HandleScroll(content, foundRectArea, scale, r);
            return;
        }

        // 同一帧先扫描到第一条未知或拒绝项。连点为 0 时只按当前行，不向下预扫。
        int scanCount = repeatFInterval > 0
            ? Math.Min(MaxScanCount, (ListBottomMinusItem - foundRectArea.Y) / ItemStepY)
            : 0;
        var plan = MojangPickBatch.Plan(r, foundRectArea.Y, scanCount, ReadRow, ShouldInteract);

        MojangMatchResult? ReadRow(int k)
        {
            using var region = new Region(foundRectArea.X, foundRectArea.Y + ItemStepY * k, foundRectArea.Width, foundRectArea.Height);
            return MojangMatch.Instance.Match(content.CaptureRectArea.SrcMat, region, scale);
        }

        if (!CanContinue()) return;
        if (previous is { } sent)
            _learning.ObserveBatch(sent, now, foundRectArea.Y, plan, null);

        // 本批从首键到末键共用同一间隔。交互后等待只在末键后执行一次。
        var delays = _learning.Active
            ? _learning.SelectDelays(plan, plan.Rows.Count == 1 && HasScrollIcon(content.CaptureRectArea))
            : new MojangPickLearning.KeyDelays(config.InteractionDelay, repeatFInterval);
        repeatFInterval = delays.Repeat;
        int afterDelay = delays.After;
        if (_learning.Active)
        {
            if (LogLevel >= 2)
            {
                _logger.LogInformation("莫版学习批次 档位={Level} 首行={First} 数量={Count} 交互={Delay:F1}ms 连点={Repeat}ms 滚后={Wheel}ms 连点样本={Samples}",
                    config.MojangLearningLevel, r.Name, plan.Rows.Count, afterDelay,
                    repeatFInterval, _learning.Timing.WheelMs, _learning.Timing.Repeats);
            }
        }
        if (plan.Rows.Count >= 2 && LogLevel >= 1)
        {
            _logger.LogInformation("启用连点拾取，连点{N}次，间隔{Interval}毫秒", plan.Rows.Count, repeatFInterval);
        }

        // 单按试交互后等待，两按试唯一的键间等待。只计时，不插入额外等待或截图。
        long trialWait = -1;
        bool Wait(int ms)
        {
            if (delays.Reference == 0 || trialWait >= 0) return WaitWhileCurrent(ms);
            long start = MojangPickLearning.NowMs;
            bool ok = WaitWhileCurrent(ms);
            trialWait = MojangPickLearning.NowMs - start;
            return ok;
        }
        if (!plan.Send(repeatFInterval, afterDelay, row => Interact(row.Name, row.ItemName, assets),
                Wait, out long lastReturn, out long longestGap))
        {
            ResetObservation();
            return;
        }

        if (_learning.Active) _learning.Completed(plan, lastReturn, longestGap, delays, trialWait);
    }

    private void EndPrompt(long now)
    {
        var old = _learning.Timing;
        _learning.EndPrompt(now);
        var state = _learning.Timing;
        if (!ReferenceEquals(old, state) && LogLevel >= 2)
        {
            _logger.LogInformation("莫版回顶 及时轮={Timely} 失败轮={Failed} 滚后={Wheel}ms",
                state.TimelyRounds, state.FailedRounds, state.WheelMs);
        }
    }

    /// <summary>
    /// 滚轮分支：检测滚轮图标并决定滚动策略。
    /// </summary>
    private void HandleScroll(CaptureContent content, Region foundRectArea, double scale, MojangMatchResult? current = null)
    {
        if (!HasScrollIcon(content.CaptureRectArea))
        {
            // 无滚轮图标：向下滚动一次
            ScrollTimes(1);
            return;
        }

        // 有滚轮图标：向下检测 k 个位置，找需要交互的物品
        if (foundRectArea.Y + ItemStepY > ListBottomMinusItem)
        {
            // 超出原滚动扫描范围时仍保持向下滚一次。学习时另核实 Y=595 之下是否还有第五行。
            MojangMatchResult? belowRow = null;
            if (_learning.Active && current.HasValue && MojangPickLearning.AmbiguousBottom(foundRectArea.Y))
            {
                using var below = new Region(foundRectArea.X, foundRectArea.Y + ItemStepY, foundRectArea.Width, foundRectArea.Height);
                belowRow = MojangMatch.Instance.Match(content.CaptureRectArea.SrcMat, below, scale, cacheUnknownRoi: false);
            }
            ScrollTimes(1, MojangPickLearning.BottomAnchor(foundRectArea.Y, belowRow.HasValue), current,
                nextBottom: belowRow, nextY: foundRectArea.Y + ItemStepY);
            return;
        }

        var scanCount = Math.Min(MaxScanCount, (ListBottomMinusItem - foundRectArea.Y) / ItemStepY);
        var hitIndex = -1;
        bool hasRowBelow = false;
        MojangMatchResult? nextBottom = null;
        for (var k = 1; k <= scanCount; k++)
        {
            using var region = new Region(foundRectArea.X, foundRectArea.Y + ItemStepY * k, foundRectArea.Width, foundRectArea.Height);
            // 扫描行不缓存未知识别区域截图，避免覆盖 F 行缓存
            var m = MojangMatch.Instance.Match(content.CaptureRectArea.SrcMat, region, scale, cacheUnknownRoi: false);
            if (m is not { } mr)
            {
                continue;
            }

            hasRowBelow = true;
            if (k == 1 && current.HasValue) nextBottom = mr;
            if (TaskContext.Instance().Config.AutoPickConfig.TestModeEnabled || LogLevel >= 2)
            {
                LogDetail(mr);
            }

            if (ShouldInteract(mr.Name))
            {
                hitIndex = k;
                break;
            }
        }

        if (hitIndex > 0)
        {
            ScrollTimes(hitIndex); // 第 i 个是需要交互的物品：滚 i 次
            return;
        }

        // F 行和向下 k 个都无需交互：尝试向上寻找，存在需要交互的则向上滑动
        var upCount = ScanUpward(content, foundRectArea, scale);
        if (upCount > 0)
        {
            ScrollTimes(upCount, up: true);
            return;
        }

        // 两行列表的末行仍在扫描范围内，只有向下、向上都未发现可拾取项时才尝试回顶。
        ScrollTimes(Math.Max(1, scanCount - 1), MojangPickLearning.BottomAnchor(foundRectArea.Y, hasRowBelow), current,
            nextBottom: nextBottom, nextY: foundRectArea.Y + ItemStepY);
    }

    /// <summary>
    /// 向上扫描：从 F 上一行开始向上（直到 y 上边缘 347），
    /// 找到第一个需要交互的行，返回需要向上滚动的次数；找不到返回 0。
    /// </summary>
    private int ScanUpward(CaptureContent content, Region foundRectArea, double scale)
    {
        var k = 1;
        while (true)
        {
            var y = foundRectArea.Y - ItemStepY * k;
            if (y < ListTopY)
            {
                return 0; // 已到列表顶部，未找到
            }

            using var region = new Region(foundRectArea.X, y, foundRectArea.Width, foundRectArea.Height);
            // 扫描行不缓存未知识别区域截图，避免覆盖 F 行缓存
            var m = MojangMatch.Instance.Match(content.CaptureRectArea.SrcMat, region, scale, cacheUnknownRoi: false);
            if (m is { } mr)
            {
                if (TaskContext.Instance().Config.AutoPickConfig.TestModeEnabled || LogLevel >= 2)
                {
                    LogDetail(mr);
                }

                if (ShouldInteract(mr.Name))
                {
                    return k; // 距当前行 k 行：向上滚动 k 次
                }
            }

            k++;
        }
    }

    /// <summary>
    /// 滚动。滚动间隔为 0 时每轮最多滚动一次；否则连续滚动 times 次并间隔等待。
    /// </summary>
    private void ScrollTimes(int times, int bottomY = 0, MojangMatchResult? bottomRow = null, bool up = false,
        MojangMatchResult? nextBottom = null, int nextY = 0, bool trial = false, bool noPrompt = false)
    {
        var config = _scope.Config;
        int delta = up ? _scope.Distance : -_scope.Distance;
        int actualTimes = config.ScrollInterval > 0 ? times : 1;
        long started = 0, end = 0;
        for (int i = 0; i < actualTimes; i++)
        {
            if (!CanContinue()) return;
            if (i == 0) started = MojangPickLearning.NowMs;
            ScrollOnce(delta);
            // 每格送达后立即登记，格间取消也保留已发送部分的等待。只约束下一轮，不改变本批步间隔。
            end = MojangPickLearning.NowMs;
            _wheelWait.Start(end, config, _learning);
            if (i < actualTimes - 1)
            {
                if (!WaitWhileCurrent(config.ScrollInterval)) return;
            }
        }

        // 手动档和学习档都允许调度器继续为其他功能采图。中断的滚动批次不参与学习。
        if (!_learning.Active || noPrompt) return;
        if (!CanContinue())
        {
            ResetObservation();
            return;
        }
        bool oneDown = !up && actualTimes == 1 && delta == -120;
        _learning.Scrolled(started, end, bottomY, bottomRow, oneDown && bottomY > 0, trial);
        if (oneDown && _scope.Confirm == 0 && nextBottom is { } row && !ShouldInteract(row.Name))
            _learning.ExpectBottom(nextY, row, end);
        if (LogLevel >= 2 && bottomY > 0)
        {
            _logger.LogInformation("莫版底部下滚 当前={Current} Y={Y} 前滚间隔={Gap}ms 滚后={Wheel}ms",
                bottomRow?.Name, bottomY, _learning.LastGapMs, _learning.Timing.WheelMs);
        }
    }

    /// <summary>仅限已核实的本机前台，保留滚轮原始 delta 单位和自定义距离。</summary>
    private static void ScrollOnce(int delta)
    {
        var inputList = new InputBuilder().AddMouseVerticalWheelScroll(delta).ToArray();
        var sent = User32.SendInput((uint)inputList.Length, inputList, Marshal.SizeOf(typeof(User32.INPUT)));
        if (sent != (uint)inputList.Length)
        {
            throw new Exception("模拟滚轮消息发送失败");
        }
    }

    /// <summary>
    /// 交互（按 F）。
    /// </summary>
    private (long Start, long End)? Interact(string name, string itemName, AutoPickAssets assets)
    {
        if (!CanContinue() || !ShouldInteract(name)) return null;
        long started = MojangPickLearning.NowMs;
        _scope.Runtime!.Input.Foreground.Keyboard.KeyPress(assets.PickVk);
        long sentAt = MojangPickLearning.NowMs;
        _logger.LogInformation("交互或拾取：{Name}", name);
        // 记录拾取历史（背包名 + 交互名 + 时间戳），供 JS 侧 dispatcher.getPickRecords() 获取及满背包自动黑名单使用；
        // 背包名与交互名可能不一致（如 交互名"黄金蟹" 对应 背包名"螃蟹"），满背包提示显示的是背包名
        AutoPickRecordStore.Record(string.IsNullOrEmpty(itemName) ? name : itemName, name);
        return (started, sentAt);
    }

    /// <summary>
    /// 是否应交互。测试模式下所有物品均视为不可交互。
    /// </summary>
    private bool ShouldInteract(string name)
    {
        if (TaskContext.Instance().Config.AutoPickConfig.TestModeEnabled)
        {
            return false;
        }

        return _filter.ShouldPick(name);
    }

    /// <summary>
    /// 莫版拾取日志级别（0 精简 / 1 常规 / 2 调试），运行时读取即时生效。
    /// </summary>
    private static int LogLevel => TaskContext.Instance().Config.AutoPickConfig.PickLogLevel;

    /// <summary>
    /// 无有效结果日志：常规级别节流 1s，调试级别每次输出。
    /// </summary>
    private void LogNoResult()
    {
        if (LogLevel < 1)
        {
            return;
        }

        if (LogLevel >= 2 || ThrottleBlockedLog())
        {
            _logger.LogInformation("无有效结果，不交互");
        }
    }

    /// <summary>
    /// 黑名单命中日志：常规级别节流 1s，调试级别每次输出并追加识别详情。
    /// </summary>
    private void LogBlocked(MojangMatchResult r)
    {
        if (LogLevel < 1)
        {
            return;
        }

        if (LogLevel >= 2 || ThrottleBlockedLog())
        {
            _logger.LogInformation("识别到{Name}，不交互", r.Name);
            if (LogLevel >= 2)
            {
                LogDetail(r);
            }
        }
    }

    /// <summary>
    /// 黑名单/无结果日志节流：1 秒内只输出一次。
    /// </summary>
    private bool ThrottleBlockedLog()
    {
        var now = Environment.TickCount64;
        if (now - _lastBlockedLogMs < BlockedLogIntervalMs)
        {
            return false;
        }

        _lastBlockedLogMs = now;
        return true;
    }

    /// <summary>
    /// 输出识别详情（识别结果 + 位置 + 各环节耗时 + 匹配度）。测试模式或调试级别时输出。
    /// </summary>
    private void LogDetail(MojangMatchResult r)
    {
        _logger.LogInformation(
            "莫版识别详情：{Name}({ItemName}) 颜色={Color} 分数={Score:F3} 位置=({X},{Y},{W},{H}) 判定={JudgeMs:F2}ms 灰度={GrayMs:F2}ms NCC={NccMs:F2}ms 模板={TemplateCount}",
            r.Name, r.ItemName, ColorNames[r.ColorIndex], r.Score,
            r.Region.X, r.Region.Y, r.Region.Width, r.Region.Height,
            r.JudgeMs, r.GrayMs, r.NccMs, r.TemplateCount);
    }

    /// <summary>
    /// 测试模式：在遮罩窗口绘制 F 键区域（青色）与识别的物品区域（绿色）。
    /// </summary>
    private static void DrawTest(Region fRegion, OpenCvSharp.Rect? itemRect)
    {
        var draw = fRegion.DrawingBoard;
        draw.Set("MojangTestF", fRegion.SelfToMaskWindowDrawingRect(System.Drawing.Pens.Cyan));
        if (itemRect is { } ir)
        {
            draw.Set("MojangTestItem", fRegion.ToMaskWindowDrawingRect(ir, System.Drawing.Pens.Lime));
        }
    }

    /// <summary>
    /// 清除测试模式绘制的矩形。
    /// </summary>
    private static void RemoveTestDraw()
    {
        var draw = TaskContext.Instance().Runtime?.MaskWindowDrawingBoard;
        draw?.Clear("MojangTestF");
        draw?.Clear("MojangTestItem");
    }

    /// <summary>
    /// 后台处理自动截图：先校验最近 N 次截图两两互相匹配度（NCC ≥ 匹配阈值）确认画面稳定，
    /// 再对最新一张做 OCR，按颜色分目录去重并保存；结束后释放全部截图。
    /// 任一帧互匹配不达标视为画面不稳定，直接丢弃不保存。
    /// OCR 引擎内部有锁，后台调用安全；异常仅记录，不影响拾取循环。
    /// </summary>
    private void ProcessStableCapture(List<Mat> rois)
    {
        try
        {
            var threshold = TaskContext.Instance().Config.AutoPickConfig.MojangMatchThreshold;
            for (var i = 0; i < rois.Count; i++)
            {
                for (var j = i + 1; j < rois.Count; j++)
                {
                    var s = MojangMatch.Instance.GetSimilarity(rois[i], rois[j]);
                    if (s < threshold)
                    {
                        _logger.LogInformation("自动截图：最近{Count}次截图互相匹配度不足（{Score:F3} < {Threshold:F3}），画面不稳定，跳过保存",
                            rois.Count, s, threshold);
                        return;
                    }
                }
            }

            var roi = rois[^1]; // 最新一张做 OCR 与保存
            var ocrText = OcrFactory.Paddle.Ocr(roi);

            var name = SanitizeFileName(ocrText);
            if (string.IsNullOrEmpty(name))
            {
                return; // OCR 无结果或文件名非法，不保存
            }

            var colorIndex = MojangMatch.Instance.GetColorIndex(roi);
            var colorDir = Path.Combine(ScreenshotRootDir, ColorNames[colorIndex]);
            if (MojangMatch.Instance.FindDuplicate(roi, colorDir, TaskContext.Instance().Config.AutoPickConfig.MojangMatchThreshold))
            {
                _logger.LogInformation("自动截图：{Name} 与已有截图重复，跳过保存", name);
                return;
            }

            Directory.CreateDirectory(colorDir);
            var path = UniqueFilePath(colorDir, name);
            if (Cv2.ImEncode(".png", roi, out var bytes))
            {
                File.WriteAllBytes(path, bytes);
                _logger.LogInformation("自动截图已保存：{Path}", path);
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e, "自动截图保存失败");
        }
        finally
        {
            foreach (var r in rois)
            {
                r.Dispose();
            }
        }
    }

    /// <summary>清理 OCR 结果中的文件名非法字符。</summary>
    private static string SanitizeFileName(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var invalid = Path.GetInvalidFileNameChars();
        return new string(text.Trim().Where(c => !invalid.Contains(c)).ToArray());
    }

    /// <summary>文件名唯一化：目录下已存在同名文件时追加 (n)。</summary>
    private static string UniqueFilePath(string dir, string name)
    {
        var path = Path.Combine(dir, name + ".png");
        var n = 1;
        while (File.Exists(path))
        {
            path = Path.Combine(dir, $"{name}({n}).png");
            n++;
        }

        return path;
    }

    /// <summary>
    /// 滚轮图标检测（固定区域颜色判断，与 AutoPickTrigger.HasScrollIcon 一致）。
    /// </summary>
    private static bool HasScrollIcon(ImageRegion captureRectArea)
    {
        var mat = captureRectArea.SrcMat;
        if (mat.Cols <= 1062 || mat.Rows <= 554) return false;
        var color1 = mat.At<Vec3b>(537, 1062);
        var color2 = mat.At<Vec3b>(524, 1062);
        var color3 = mat.At<Vec3b>(554, 1062);
        return color1.Item2 == 255 && color1.Item1 == 233 && color1.Item0 == 44
            && color2.Item2 == 255 && color2.Item1 == 255 && color2.Item0 == 255
            && color3.Item2 == 255 && color3.Item1 == 255 && color3.Item0 == 255;
    }
}
