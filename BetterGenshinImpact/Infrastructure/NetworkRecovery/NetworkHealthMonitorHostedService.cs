using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace BetterGenshinImpact.Infrastructure.NetworkRecovery;

/// <summary>
/// 在任务运行期间驱动网络探测，避免依赖任务自身的检查点。
/// </summary>
public sealed class NetworkHealthMonitorHostedService(INetworkHealthMonitor networkHealthMonitor) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                if (networkHealthMonitor.ActiveTaskToken is { } taskToken)
                {
                    networkHealthMonitor.RequestCheck(taskToken);
                }
            }
        }
        finally
        {
            if (networkHealthMonitor.ActiveTaskToken is { } taskToken)
            {
                await networkHealthMonitor.EndTaskAsync(taskToken);
            }
        }
    }
}
