using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.Infrastructure.NetworkRecovery;

public interface INetworkHealthMonitor
{
    NetworkHealthSnapshot? LastSnapshot { get; }
    CancellationToken? ActiveTaskToken { get; }
    void BeginTask(CancellationToken taskToken);
    Task EndTaskAsync(CancellationToken taskToken);
    void RequestCheck(CancellationToken cancellationToken = default);
}
