using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterGenshinImpact.GameTask.AutoPick;

/// <summary>
/// 自动拾取记录器（仅莫版拾取路径记录，原版拾取不记录）。
/// 记录每次拾取交互的物品名称与时间戳，供 JS 侧通过 <c>dispatcher.getPickRecords()</c> 获取。
///
/// JS 侧用法（注意兼容旧版 C#，使用特性检测/可选链，旧版无此方法时返回空数组不报错）：
/// <code>
/// // 获取自上次调用以来的拾取记录（取走后自动清空）
/// const records = typeof dispatcher.getPickRecords === 'function' ? dispatcher.getPickRecords() : [];
/// // 或更简洁：const records = dispatcher.getPickRecords?.() ?? [];
/// for (const r of records) {
///     log.info(`拾取: ${r.Name} @ ${r.Time}`);
/// }
/// </code>
/// </summary>
public static class AutoPickRecordStore
{
    /// <summary>记录上限，超出后丢弃最旧记录，防止无限增长。</summary>
    private const int MaxRecords = 100;

    /// <summary>线程安全队列：拾取记录（时间戳 + 物品名），拾取循环线程写入、JS 请求线程读出。</summary>
    private static readonly Queue<PickRecord> Records = new(MaxRecords);

    // 满包提示可能迟于脚本读取。两队列在同一把锁下更新，保留相同记录的引用，各自独立清空。
    private static readonly Queue<PickRecord> Recent = new(MaxRecords);
    private static DateTime _lastInteraction;

    /// <summary>单条拾取记录（Name 为背包名/获得物品名，JS 侧 r.Name 显示此值；InteractName 为交互列表显示名）。</summary>
    public sealed record PickRecord(DateTime Time, string Name, string InteractName);

    /// <summary>记录一次拾取交互（仅由莫版拾取路径调用，线程安全）。</summary>
    /// <param name="bagName">背包名（获得物品名，满背包提示显示，JS 侧 r.Name 显示此值）</param>
    /// <param name="interactName">交互名（交互列表显示名，黑名单按此匹配）</param>
    public static void Record(string bagName, string interactName)
    {
        lock (Recent)
        {
            var record = new PickRecord(DateTime.Now, bagName, interactName);
            if (Records.Count == MaxRecords) Records.Dequeue();
            if (Recent.Count == MaxRecords) Recent.Dequeue();
            Records.Enqueue(record);
            Recent.Enqueue(record);
            _lastInteraction = record.Time;
        }
    }

    internal static bool HasRecent(TimeSpan window)
    {
        lock (Recent)
        {
            return Recent.Count > 0 && _lastInteraction >= DateTime.Now - window;
        }
    }

    internal static void ClearRecent()
    {
        lock (Recent) Recent.Clear();
    }

    /// <summary>获取最近 window 内的交互记录，不消费脚本队列。</summary>
    public static PickRecord[] PeekRecent(TimeSpan window) => PeekRecent(window, out _);

    internal static PickRecord[] PeekRecent(TimeSpan window, out int consumed)
    {
        lock (Recent)
        {
            var cutoff = DateTime.Now - window;
            var recent = Recent.Where(r => r.Time >= cutoff).ToArray();
            // 两队列按同一顺序追加，脚本未取的记录总在末尾。切项目只清 Recent，不能影响脚本读取。
            consumed = Math.Max(0, recent.Length - Records.Count);
            return recent;
        }
    }

    /// <summary>取出全部记录并清空（线程安全），JS 侧通过 dispatcher.getPickRecords() 调用。</summary>
    public static PickRecord[] Drain()
    {
        lock (Recent)
        {
            var records = Records.ToArray();
            Records.Clear();
            return records;
        }
    }
}
