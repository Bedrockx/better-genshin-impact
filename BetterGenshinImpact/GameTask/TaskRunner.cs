using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Script;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;

using BetterGenshinImpact.View;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Helpers;
using Wpf.Ui.Violeta.Controls;
using static BetterGenshinImpact.GameTask.Common.TaskControl;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Notification;
using BetterGenshinImpact.Service.Notification.Model.Enum;
using BetterGenshinImpact.ViewModel;
using BetterGenshinImpact.Infrastructure.NetworkRecovery;

namespace BetterGenshinImpact.GameTask;

/// <summary>
/// 用于以独立任务的方式执行任意方法
/// </summary>
public class TaskRunner
{
    private readonly ILogger<TaskRunner> _logger = App.GetLogger<TaskRunner>();

    // private readonly DispatcherTimerOperationEnum _timerOperation = DispatcherTimerOperationEnum.None;

    private readonly string _name = string.Empty;

    public TaskRunner()
    {
    }

    // public TaskRunner(DispatcherTimerOperationEnum timerOperation)
    // {
    //     _timerOperation = timerOperation;
    // }
    
    /// <summary>
    /// 加锁并独立运行任务
    /// </summary>
    /// <param name="action"></param>
    /// <returns></returns>
    public async Task<bool> RunCurrentAsync(Func<Task> action, TaskExecutionContext? recoveryContext = null)
    {
        var context = CancellationContext.Instance;
        using var flow = context.TryBeginFlow();
        if (flow is null || !await TaskSemaphore.WaitAsync(0))
        {
            _logger.LogError("任务启动失败：当前存在正在运行中的独立任务，请不要重复执行任务！");
            return false;
        }

        try
        {
            var monitor = App.GetService<INetworkHealthMonitor>();
            var token = context.BeginTask(flow.Token);
            return await ExecuteAsync(action, recoveryContext, context, monitor, token);
        }
        finally
        {
            TaskSemaphore.Release();
        }
    }

    private async Task<bool> ExecuteAsync(Func<Task> action, TaskExecutionContext? recoveryContext,
        CancellationContext context, INetworkHealthMonitor? monitor, CancellationToken token)
    {
        bool initStarted = false;
        bool actionStarted = false;
        IPauseCoordinator? pauseCoordinator = null;
        try
        {
            // 输入循环可能先于首次等待启动，需在网络监测前绑定暂停来源。
            pauseCoordinator = App.GetService<IPauseCoordinator>();
            token.ThrowIfCancellationRequested();
            _logger.LogInformation("→ {Text}", _name + "任务启动！");

            initStarted = true;
            Init();
            RunnerContext.Instance.Clear();

            if (recoveryContext is { } taskContext)
            {
                App.GetService<IRecoverySession>()?.BeginTask(taskContext);
            }

            monitor?.BeginTask(token);
            token.ThrowIfCancellationRequested();
            actionStarted = true;
            await action();
            return !token.IsCancellationRequested;
        }
        catch (NormalEndException e)
        {
            Notify.Event(NotificationEvent.TaskCancel).Success("任务手动取消，或正常结束");
            _logger.LogInformation("任务中断:{Msg}", e.Message);
            if (RunnerContext.Instance.IsContinuousRunGroup)
            {
                // 连续执行时，抛出异常，终止执行
                throw;
            }
            return actionStarted && !token.IsCancellationRequested;
        }
        catch (OperationCanceledException)
        {
            Notify.Event(NotificationEvent.TaskCancel).Success("任务被手动取消");
            _logger.LogInformation("任务中断:{Msg}", "任务被取消");
            if (RunnerContext.Instance.IsContinuousRunGroup)
            {
                // 连续执行时，抛出异常，终止执行
                throw;
            }
            return false;
        }
        catch (Exception e)
        {
            Notify.Event(NotificationEvent.TaskError).Error("任务执行异常", e);
            _logger.LogError(e.Message);
            _logger.LogDebug(e.StackTrace);
            return false;
        }
        finally
        {
            try
            {
                context.Clear();
                if (monitor != null) await monitor.EndTaskAsync(token);
            }
            finally
            {
                try
                {
                    pauseCoordinator?.EndTask();
                    if (recoveryContext is { } completedTaskContext)
                        App.GetService<IRecoverySession>()?.CompleteTask(completedTaskContext.TaskId);
                    RunnerContext.Instance.Clear();
                }
                finally
                {
                    if (initStarted) End();
                    _logger.LogInformation("→ {Text}", _name + "任务结束");
                }
            }
        }
    }

    public void FireAndForget(Func<Task> action)
    {
        Task.Run(() => RunCurrentAsync(action));
    }

    public Task<bool> RunThreadAsync(Func<Task> action, TaskExecutionContext? recoveryContext = null)
    {
        return Task.Run(() => RunCurrentAsync(action, recoveryContext));
    }

    public async Task RunSoloTaskAsync(ISoloTask soloTask)
    {
        using var flow = CancellationContext.Instance.TryBeginFlow();
        if (flow is null)
        {
            _logger.LogWarning("独立任务未启动，当前已有任务在运行");
            return;
        }

        // 没启动的时候先启动
        bool waitForMainUi = soloTask.Name != "自动七圣召唤" && !soloTask.Name.Contains("自动音游") &&
                             !soloTask.Name.Contains("幽境危战");
        try
        {
            if (!await ScriptService.StartGameTask(waitForMainUi, flow.Token)) return;
        }
        catch (OperationCanceledException) when (flow.Token.IsCancellationRequested)
        {
            _logger.LogInformation("独立任务在启动阶段被取消: {Name}", soloTask.Name);
            return;
        }
        
        await RunThreadAsync(() => soloTask.Start(CancellationContext.Instance.Cts.Token));
    }

    public void Init()
    {
        if (!TaskContext.Instance().IsInitialized)
        {
            UIDispatcherHelper.Invoke(() => { Toast.Warning("请先在启动页，启动截图器再使用本功能"); });
            throw new NormalEndException("请先在启动页，启动截图器再使用本功能");
        }

        // 进入任务模式：用户开启的实时触发器在下一帧停用，任务期间只运行任务或脚本通过 AddTrigger 启用的触发器
        TaskTriggerDispatcher.Instance().BeginTask();

        // 地图遮罩触发器停用时也会复位，但要等下一帧；这里同步复位，保证任务第一次点击之前恢复点击穿透
        // 清空绘制内容（上面已确认截图器在运行，当前运行环境一定存在）
        var runtime = TaskContext.Instance().Runtime;
        runtime?.MaskWindowMapState.Reset();
        runtime?.MaskWindowDrawingBoard.ClearAll();

        // 激活原神窗口；遮罩的显示由下一帧上报给 IMaskWindowHost 后自动恢复
        SystemControl.ActivateWindow();

        // 游戏获焦后再释放，避免鼠标抬起事件落到 BGI 界面。
        // [输入状态安全] 任务启动前释放所有残留按键。
        // 助手触发命令时，游戏角色可能正在赶路/鼓舞（W/Shift/空格等长按），按键可能残留按下状态。
        // 若不在新任务开始前释放，残留按键会导致新任务角色持续移动或行为异常。
        // 与 End() 结尾的 ReleaseAllKey() 对称，保证任务以干净的输入状态进入。
        InputHub.ReleaseAll();
    }

    public void End()
    {
        // 退出任务模式，下一帧按用户配置恢复实时触发器。
        // 放在最前面：即使截图器已在任务中停止，也要保证下次启动后不再停留在任务模式
        TaskTriggerDispatcher.InstanceNullable()?.EndTask();

        if (!TaskContext.Instance().IsInitialized)
        {
            return;
        }

        InputHub.ReleaseAll();

        TaskContext.Instance().Runtime?.MaskWindowDrawingBoard.ClearAll();
        HtmlMaskWindow.CloseAll();
    }

}
