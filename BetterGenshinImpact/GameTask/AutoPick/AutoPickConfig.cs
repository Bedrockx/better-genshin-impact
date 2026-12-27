using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.Text.Json.Serialization;
using System.Threading;

namespace BetterGenshinImpact.GameTask.AutoPick
{
    public enum AutoPickMode
    {
        Blacklist,
        Whitelist
    }

    /// <summary>
    /// 非16:9分辨率下可能无法正常工作
    /// </summary>
    [Serializable]
    public partial class AutoPickConfig : ObservableObject
    {
        /// <summary>
        /// 触发器是否启用
        /// </summary>
        [ObservableProperty] private bool _enabled = true;

        /// <summary>
        /// 1080p下拾取文字左边的起始偏移
        /// </summary>
        [ObservableProperty] private int _itemIconLeftOffset = 60;

        /// <summary>
        /// 1080p下拾取文字的起始偏移
        /// </summary>
        [ObservableProperty] private int _itemTextLeftOffset = 115;

        /// <summary>
        /// 1080p下拾取文字的终止偏移
        /// </summary>
        [ObservableProperty] private int _itemTextRightOffset = 400;

        /// <summary>
        /// 文字识别引擎
        /// - Paddle
        /// - Yap
        /// </summary>
        [ObservableProperty]
        private string _ocrEngine = PickOcrEngineEnum.Paddle.ToString();

        /// <summary>
        /// 急速模式
        /// 无视文字识别结果，直接拾取
        /// </summary>

        [ObservableProperty] private bool _fastModeEnabled = false;

        /// <summary>
        /// 自定义按键拾取
        /// </summary>
        [ObservableProperty] private string _pickKey = "F";

        /// <summary>
        /// 使用莫版匹配代替OCR进行识别
        /// </summary>
        [ObservableProperty] private bool _mojangMatchEnabled = true;

        /// <summary>
        /// 测试自动拾取：勾选后不执行按F，仅输出本次识别各环节耗时
        /// </summary>
        [ObservableProperty] private bool _testModeEnabled = false;

        /// <summary>
        /// 自动截图稳定次数：连续 N 次识别为未知且最近 N 次截图互相匹配度达标时，
        /// 对识别区域 OCR 并保存截图（按颜色分目录、去重）。0 表示关闭自动截图。
        /// </summary>
        [ObservableProperty] private int _autoScreenshotStreak = 0;

        /// <summary>
        /// 莫版匹配阈值（匹配度低于该值视为未识别到）
        /// </summary>
        [ObservableProperty] private double _mojangMatchThreshold = 0.85;

        /// <summary>
        /// 莫版拾取日志级别：0=精简（仅交互时输出） 1=常规（黑名单/无结果节流输出） 2=调试（完整耗时位置匹配度，不节流）
        /// </summary>
        [ObservableProperty] private int _pickLogLevel = 1;

        /// <summary>
        /// 交互后延迟（毫秒）
        /// </summary>
        [ObservableProperty] private int _interactionDelay = 96;

        /// <summary>
        /// 连点F间隔（毫秒，0 表示不应用连点）
        /// 非0时，当前物品需要交互时向下扫描，从当前行开始连续 n 个都未需要交互则间隔该值连点 n 次 F
        /// </summary>
        [ObservableProperty] private int _repeatFInterval = 16;

        /// <summary>
        /// 二次识别间隔（毫秒，0 表示不启用二次识别）
        /// 非0时按 F 前重新截图确认，两次识别结果一致才交互
        /// </summary>
        [ObservableProperty] private int _confirmInterval = 0;

        private int _scrollDistance = 120;

        /// <summary>单次滚动距离（滚轮 delta 单位）。读取旧配置或手动设置时统一限制最小值。</summary>
        public int ScrollDistance
        {
            get => _scrollDistance;
            set => SetProperty(ref _scrollDistance, Math.Max(20, value));
        }

        /// <summary>
        /// 滚动间隔（毫秒，0 表示每轮最多滚动一次）
        /// </summary>
        [ObservableProperty] private int _scrollInterval = 16;

        /// <summary>
        /// 滚轮后间隔（滚轮后额外等待毫秒）
        /// </summary>
        [ObservableProperty] private int _scrollAfterInterval = 160;

        /// <summary>0 保持手动配置，1 至 5 只改变学习速度。</summary>
        [ObservableProperty] private int _mojangLearningLevel;

        private MojangLearningState _mojangLearning = new();

        // 每次替换整个不可变快照。清除后不能再用旧一帧的结果回写。
        [JsonInclude]
        public MojangLearningState MojangLearning
        {
            get => Volatile.Read(ref _mojangLearning);
            private set => _mojangLearning = value ?? new();
        }

        internal bool PublishLearning(MojangLearningState original, MojangLearningState next)
        {
            if (!ReferenceEquals(Interlocked.CompareExchange(ref _mojangLearning, next, original), original))
            {
                return false;
            }

            OnPropertyChanged(nameof(MojangLearning));
            return true;
        }

        public void ClearMojangLearning()
        {
            Interlocked.Exchange(ref _mojangLearning, new());
            OnPropertyChanged(nameof(MojangLearning));
        }

        /// <summary>
        /// 自动拾取名单模式
        /// </summary>
        [ObservableProperty]
        [property: JsonConverter(typeof(JsonStringEnumConverter<AutoPickMode>))]
        private AutoPickMode _mode = AutoPickMode.Whitelist;

        // 黑名单模式的拾取规则启用状态
        [ObservableProperty]
        private bool _blacklistModePickEnabled = false;

        // 白名单模式的不拾取规则启用状态
        [ObservableProperty]
        private bool _whitelistModeDoNotPickEnabled = true;

        /// <summary>
        /// 兼容旧版白名单开关，读取后迁移到黑名单模式的拾取规则。
        /// </summary>
        [JsonPropertyName("whiteListEnabled")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? LegacyWhiteListEnabled { get; set; }

        /// <summary>
        /// 记录莫版拾取默认参数是否已迁移，随配置保存。
        /// </summary>
        [JsonInclude]
        public bool MojangPickDefaultsMigrated { get; private set; }

        internal bool MigrateMojangPickDefaults()
        {
            if (MojangPickDefaultsMigrated)
            {
                return false;
            }

            // 缺失字段已有初始化值。保留合法的间隔、关闭项和阈值，负数不能作为等待时长。
            var defaults = new AutoPickConfig();
            if (InteractionDelay < 0) InteractionDelay = defaults.InteractionDelay;
            if (RepeatFInterval < 0) RepeatFInterval = defaults.RepeatFInterval;
            if (ConfirmInterval < 0) ConfirmInterval = defaults.ConfirmInterval;
            if (ScrollInterval < 0) ScrollInterval = defaults.ScrollInterval;
            if (ScrollAfterInterval < 0) ScrollAfterInterval = defaults.ScrollAfterInterval;
            MojangPickDefaultsMigrated = true;
            return true;
        }

        public void MigrateLegacyConfig()
        {
            if (LegacyWhiteListEnabled is null)
            {
                return;
            }

            Mode = AutoPickMode.Blacklist;
            BlacklistModePickEnabled = LegacyWhiteListEnabled.Value;
            LegacyWhiteListEnabled = null;
        }
    }
}
