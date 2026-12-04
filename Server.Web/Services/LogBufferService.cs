using Server.Envir;

namespace Server.Web.Services;

/// <summary>
/// 系统日志 / 聊天日志的内存缓冲（后台「运行日志」页与假人页用）。
/// <para>
/// 2026-12-01 优化（P1 + P2）：原来每次取都是 <c>lock + ToArray()</c> 全量复制，
/// 假人页每 2 秒调一次、还要在页面线程里对 2000 行做 2 次 <c>Contains</c> 粗筛。
/// 日志量从「几行/秒」涨到 **52 行/秒** 之后，这段成了页面卡顿的直接原因
/// （用户 2026-12-01 报「点 AI 假人要反应一会才切换」）。
/// </para>
/// <para>
/// 现在做两件事：
/// <list type="number">
/// <item><b>预筛 BOT 行</b>：Drain 时顺手把含 <c>BOT#</c> / <c>BOT </c> 的行单独存一份，
/// 页面直接拿，不用每次扫 2000 行（Drain 只处理新增的几十行，成本几乎为零）；</item>
/// <item><b>版本号短路</b>：内容没变时 <see cref="TryGetSystemBotLogs"/> 直接返回 false，
/// 连 <c>ToArray</c> 都不做 —— 稳态下 90% 的刷新变成一次整数比较。</item>
/// </list>
/// </para>
/// </summary>
public sealed class LogBufferService : BackgroundService
{
    private readonly object _sync = new();

    private readonly List<string> _system = [];
    private readonly List<string> _chat = [];

    /// <summary>预筛出来的假人日志（<c>BOT#NN</c> / <c>BOT     </c> 两种标签都收）。</summary>
    private readonly List<string> _systemBot = [];

    private const int SystemLimit = 2_000;
    private const int ChatLimit = 5_000;

    /// <summary>预筛表的上限。BOT 行占系统日志的大头，取和系统日志一样的窗口即可。</summary>
    private const int SystemBotLimit = 2_000;

    /// <summary>
    /// 内容版本号：每次 Drain 真的收到新行才 +1。
    /// <para>
    /// <b>不能只比较行数</b> —— 到达上限后行数恒为 2000，内容却在滚动，
    /// 比行数会让页面永远认为「没变化」，日志看起来卡住不动。
    /// </para>
    /// </summary>
    private int _systemVersion;
    private int _chatVersion;
    private int _systemBotVersion;

    public IReadOnlyList<string> GetSystemLogs() => Snapshot(_system);
    public IReadOnlyList<string> GetChatLogs() => Snapshot(_chat);

    /// <summary>系统日志的当前版本号（给需要自己缓存的页面用）。</summary>
    public int SystemVersion
    {
        get { lock (_sync) return _systemVersion; }
    }

    /// <summary>
    /// 取假人日志 + 版本号。<paramref name="knownVersion"/> 与当前版本相同时
    /// <b>不复制数组</b>、返回 false，调用方应继续用自己缓存的列表。
    /// </summary>
    /// <param name="knownVersion">调用方上次拿到的版本号；命中新内容时会被就地更新。</param>
    /// <param name="lines">新内容（未变化时是空数组，不要用）。</param>
    /// <returns>true = 有新内容，<paramref name="lines"/> 可用。</returns>
    public bool TryGetSystemBotLogs(ref int knownVersion, out IReadOnlyList<string> lines)
    {
        lock (_sync)
        {
            if (_systemBotVersion == knownVersion)
            {
                lines = Array.Empty<string>();

                return false;
            }

            knownVersion = _systemBotVersion;
            lines = _systemBot.ToArray();

            return true;
        }
    }

    public void ClearSystem()
    {
        lock (_sync)
        {
            _system.Clear();
            _systemBot.Clear();

            _systemVersion++;
            _systemBotVersion++;
        }
    }

    public void ClearChat()
    {
        lock (_sync)
        {
            _chat.Clear();

            _chatVersion++;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(250));
        do
        {
            Drain(SEnvir.DisplayLogs, _system, SystemLimit, isSystem: true);
            Drain(SEnvir.DisplayChatLogs, _chat, ChatLimit, isSystem: false);
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private void Drain(
        System.Collections.Concurrent.ConcurrentQueue<string> queue,
        List<string> target,
        int limit,
        bool isSystem)
    {
        lock (_sync)
        {
            bool changed = false;

            while (queue.TryDequeue(out string? line))
            {
                target.Add(line);
                changed = true;

                // P2：顺手预筛假人日志，省掉页面每 2 秒对 2000 行的两次 Contains。
                // 判据与 Bots.razor 原来那段完全一致（`BOT#` 或 `BOT `）。
                if (isSystem && IsBotLine(line)) _systemBot.Add(line);
            }

            if (target.Count > limit) target.RemoveRange(0, target.Count - limit);
            if (_systemBot.Count > SystemBotLimit) _systemBot.RemoveRange(0, _systemBot.Count - SystemBotLimit);

            if (!changed) return;

            if (isSystem)
            {
                _systemVersion++;
                _systemBotVersion++;
            }
            else
            {
                _chatVersion++;
            }
        }
    }

    /// <summary>
    /// 这一行是不是假人日志。
    /// <para>
    /// 两种标签都要认：<c>BOT#07 [DEBUG] ...</c>（单个假人）与 <c>BOT     [WARN ] ...</c>
    /// （调度器级）。原来页面那段用 <c>Contains("BOT#") || Contains("BOT ")</c>，
    /// 这里保持同一口径 —— 改口径会让后台「运行日志」里少掉调度器告警。
    /// </para>
    /// </summary>
    private static bool IsBotLine(string line)
    {
        return line.Contains("BOT#", StringComparison.Ordinal)
               || line.Contains("BOT ", StringComparison.Ordinal);
    }

    private IReadOnlyList<string> Snapshot(List<string> source)
    {
        lock (_sync) return source.ToArray();
    }
}
