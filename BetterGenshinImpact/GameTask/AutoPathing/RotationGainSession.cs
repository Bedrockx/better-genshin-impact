using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.Runtime.Win32;
using BetterGenshinImpact.Genshin.Settings;
using BetterGenshinImpact.Genshin.Settings2;
using Fischless.GameCapture;
using Fischless.GameCapture.Graphics;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using System;
using System.IO;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>只在一条路线的起止读写本地状态。丢失、损坏或不可写均不阻塞原有转向。</summary>
internal sealed class RotationGainSession : IDisposable
{
    private readonly ILogger _logger;
    private readonly string _path;
    private readonly string? _original;
    private readonly Func<bool> _bound;
    private readonly Func<bool> _sameSettings;
    private readonly int _width, _height;
    private readonly double _dpi;
    private int _accepted, _updates, _rejected;
    private IGameWindow? _window;
    private volatile bool _viewportChanged;

    internal RotationGain Model { get; }
    private sealed record Saved(string Profile, RotationGain Model);

    internal RotationGainSession(string directory, string profile, int width, int height, double dpi,
        Func<bool> bound, Func<bool> sameSettings, ILogger logger)
    {
        _logger = logger;
        _width = width;
        _height = height;
        _dpi = dpi;
        _bound = bound;
        _sameSettings = sameSettings;
        _path = Path.Combine(directory, profile + ".json");
        _original = Read();
        Model = Decode(_original, profile) ?? new RotationGain();
        logger.LogDebug("[转向学习] 开始 环境={Profile} 已读取={Loaded} 比例={Gain:F8} 左={Left} 右={Right}",
            profile, _original != null, Model.Value, Model.Left.Count, Model.Right.Count);
    }

    // 游戏内灵敏度只用来隔离环境，不从设置推断转角，也不保存账户、游戏路径或硬件标识。
    internal static GenshinRegistryType? RegistryFor(string process) => process switch
    {
        "YuanShen" => GenshinRegistryType.Chinese,
        "GenshinImpact" => GenshinRegistryType.Global,
        _ => null
    };

    internal static string CaptureKey(IGameCapture capture) => capture is GraphicsCapture g
        ? WgcKey(g.HdrRequested, g.IsHdrEnabled)
        : capture.GetType().Name;

    internal static string WgcKey(bool requested, bool enabled)
        => !requested ? nameof(GraphicsCapture) : enabled ? "WgcHdr" : "WgcHdrFallback";

    private static int? Sensitivity(GenshinRegistryType type)
    {
        var raw = GenshinGameSettings.GetStrFromRegistry(type);
        if (raw == null) return null;
        var settings = JsonConvert.DeserializeAnonymousType(raw, new { inputData = "", miniMapConfig = -1 });
        if (settings?.miniMapConfig != 1 || string.IsNullOrEmpty(settings.inputData)) return null;
        return JsonConvert.DeserializeAnonymousType(settings.inputData, new { mouseSenseIndex = (int?)null })?.mouseSenseIndex;
    }

    internal static RotationGainSession? Open(ILogger logger)
    {
        try
        {
            var runtime = TaskContext.Instance().Runtime;
            if (runtime?.Window is not Win32GameWindow window || runtime.Input.Kind != InputBackendKind.Win32 ||
                RegistryFor(window.ProcessName) is not { } server) return null;
            var viewport = window.Viewport;
            var dpi = viewport.DpiScale;
            var sensitivity = Sensitivity(server);
            var mode = CaptureKey(runtime.Capture);
            if (sensitivity is not (>= 0 and < 100) || viewport.Width <= 0 || viewport.Height <= 0 ||
                !float.IsFinite(dpi) || dpi <= 0 || dpi != TaskContext.Instance().DpiScale) return null;
            var profile = FormattableString.Invariant(
                $"v1-{window.ProcessName}-Win32-{mode}-{viewport.Width}x{viewport.Height}-{dpi:R}-{sensitivity}");
            bool Bound() => ReferenceEquals(runtime, TaskContext.Instance().Runtime) &&
                ReferenceEquals(runtime.Input, InputHub.Backend) && window.IsAlive &&
                window.IsForeground && !window.IsMinimized && runtime.Capture.IsCapturing;
            bool Unchanged()
            {
                var current = window.Viewport;
                return current.DpiScale == dpi && current.Width == viewport.Width && current.Height == viewport.Height &&
                       mode == CaptureKey(runtime.Capture) && sensitivity == Sensitivity(server);
            }
            var session = new RotationGainSession(Global.Absolute("User/RotationGain"), profile, viewport.Width,
                viewport.Height, dpi, Bound, Unchanged, logger);
            // 绑定时的 DPI 可能跟不上移窗。收到原有视口变化通知即停用本路线学习，不逐帧查询系统。
            session._window = window;
            window.ViewportChanged += session.InvalidateViewport;
            return session;
        }
        catch (Exception e)
        {
            logger.LogDebug("[转向学习] 本路线跳过，环境或进度不可读 {Error}", e.GetType().Name);
            return null;
        }
    }

    internal void InvalidateViewport(object? sender, EventArgs args) => _viewportChanged = true;

    internal bool Matches(int width, int height, double dpi)
        => !_viewportChanged && _width == width && _height == height && _dpi == dpi && _bound();

    internal void Finish(int point, RotationObservation sample, bool valid, double applied, int changed)
    {
        if (!valid || _viewportChanged || !_bound()) sample.Reject("交接失效");
        var before = Model.Value;
        var result = sample.Status;
        if (sample.Result is { } value)
        {
            _accepted++;
            result = Model.Observe(value);
            if (Model.Value != before) _updates++;
        }
        else _rejected++;
        _logger.LogDebug("[转向学习] 点={Point} 结果={Result} 归一输入={Input:F3} 净角={Angle:F3} 样本={Sample} " +
            "使用比例={Applied:F8} 改变量次数={Changed} 更新后={After:F8} 左={Left} 右={Right}",
            point, result, sample.Input, sample.Net, sample.Result, applied, changed, Model.Value, Model.Left.Count, Model.Right.Count);
    }

    private string? Read()
    {
        var file = new FileInfo(_path);
        if (!file.Exists) return null;
        if (file.Length > 4096) throw new InvalidDataException();
        return File.ReadAllText(_path);
    }

    internal static RotationGain? Decode(string? raw, string profile)
    {
        if (raw == null) return null;
        var saved = JsonConvert.DeserializeObject<Saved>(raw);
        if (saved?.Profile != profile || saved.Model is not { IsValid: true }) throw new InvalidDataException();
        return saved.Model;
    }

    public void Dispose()
    {
        var saved = false;
        try
        {
            if (_accepted == 0 || _viewportChanged || !_sameSettings()) return;
            var directory = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(directory);
            // 不抢写并行运行的另一份进度，旧文件完整保留到原子替换时。
            using var guard = new FileStream(_path + ".lock", FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose);
            if (_viewportChanged || Read() != _original) return;
            var temporary = Path.Combine(directory, Path.GetRandomFileName());
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
                writer.Write(JsonConvert.SerializeObject(new Saved(Path.GetFileNameWithoutExtension(_path), Model)));
            File.Move(temporary, _path, true);
            saved = true;
        }
        catch (Exception e)
        {
            _logger.LogDebug("[转向学习] 保存失败 {Error}", e.GetType().Name);
        }
        finally
        {
            if (_window != null) _window.ViewportChanged -= InvalidateViewport;
            _logger.LogDebug("[转向学习] 结束 采纳={Accepted} 拒绝={Rejected} 更新={Updates} 比例={Gain:F8} 保存={Saved}",
                _accepted, _rejected, _updates, Model.Value, saved);
        }
    }
}
