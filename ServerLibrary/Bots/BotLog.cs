using Server.Envir;
using System;

namespace Server.Bots
{
    /// <summary>假人日志级别，与 <see cref="Config.BotLogLevel"/> 比较，低于配置值的不输出。</summary>
    public enum BotLogLevel
    {
        Debug = 0,
        Info = 1,
        Warn = 2,
        Error = 3,
    }

    /// <summary>
    /// 假人专用日志。统一走 <see cref="SEnvir.Log(string)"/> 落到 Logs.txt，
    /// 格式：<c>[HH:mm:ss.fff] BOT#07 [WARN ] 内容</c>，方便 grep 出单个假人的整条流水。
    /// 默认只记 Warn 以上（Config.BotLogLevel = 2），调成 0 可看每帧细节。
    /// </summary>
    public static class BotLog
    {
        public static void Debug(int seq, string message) => Write(BotLogLevel.Debug, seq, message);
        public static void Info(int seq, string message) => Write(BotLogLevel.Info, seq, message);
        public static void Warn(int seq, string message) => Write(BotLogLevel.Warn, seq, message);
        public static void Error(int seq, string message) => Write(BotLogLevel.Error, seq, message);

        // ============================================================
        // L1（2026-12-01）：Debug 级「同质日志」去重。
        //
        // 背景：2026-12-01 生产实测 3.6 小时 675,393 行（≈52 行/秒），其中 DEBUG 471,697 行（70%）。
        // 构成高度重复：
        //   `Fight → Travel：战斗结束，继续` 34,387
        //   `GustBlast 打 栗子树（距离 N，蓝 X/Y，冰·目标冰抗-1 弱点 +10%）` 23,636
        //   `Fight → GoHunt：目标够不到，换刷怪点` 23,240
        // 每一条都要在主线程上拼字符串 + 入队，直接把「假人段开销」顶上去。
        //
        // 做法：**同一个假人、同一个消息前缀，30 秒内只输出第一次**。
        // 只对 Debug 生效 —— Info/Warn/Error 每条都必须留痕（击杀进度、异常、熔断）。
        // ============================================================

        /// <summary>去重窗口：同一条 Debug 日志 30 秒内只打一次。</summary>
        private const int DebugDedupSeconds = 30;

        /// <summary>去重比较的消息前缀长度（只比前缀，后缀的距离/蓝量每次都变）。</summary>
        private const int DebugDedupPrefix = 24;

        /// <summary>
        /// 去重槽位数。用<b>固定大小数组</b>而不是 <see cref="System.Collections.Generic.Dictionary{TKey,TValue}"/>：
        /// 主循环是自旋的，任何「每帧都跑」的路径都不许无界增长（见 TRAPS §62.1 的 68.8% 事故）。
        /// 1024 槽 × (4+8) 字节 = 12 KB，冲突时直接覆盖 —— 宁可漏去重，不可阻塞。
        /// </summary>
        private const int DebugDedupSlots = 1024;

        private static readonly int[] _dedupHash = new int[DebugDedupSlots];
        private static readonly long[] _dedupTicks = new long[DebugDedupSlots];

        /// <summary>每个槽位在窗口内被吞掉的条数 —— 下次真正输出时回填成「重复 N 次」。</summary>
        private static readonly int[] _dedupSkipped = new int[DebugDedupSlots];

        /// <summary>Debug 日志被去重吞掉的条数（后台可看「日志治理省了多少」，仅调试用）。</summary>
        public static long DebugSuppressed { get; private set; }

        /// <summary>
        /// 这条 Debug 日志要不要丢掉；不丢时用 <paramref name="skipped"/> 带回「上一个窗口内被吞了几条」。
        /// <para>
        /// <b>为什么要把条数回填</b>：只做「30 秒打一条」会把频率信息一起丢掉 ——
        /// 事后看不出「这个技能是 1 秒放 1 次还是 30 秒才放 1 次」。
        /// 回填成「（30 秒内重复 28 次）」后，日志量降 97% 但信息是完整的。
        /// </para>
        /// <para>
        /// 哈希用<b>手写 FNV-1a</b>，不用 <c>string.GetHashCode</c> ——
        /// .NET 的字符串哈希默认带随机种子，同一进程内稳定但跨版本/跨平台不保证，
        /// 而且本项目早有约定（见 `MEMORY.md`「阈值用手写 FNV-1a」）。
        /// </para>
        /// </summary>
        private static bool ShouldSuppressDebug(int seq, string message, out int skipped)
        {
            skipped = 0;

            if (string.IsNullOrEmpty(message)) return false;

            // `SEnvir.Now` 只在主循环里被赋值，测试/未启动时是 DateTime.MinValue。
            // 这时候时间差会是负数，去重会误判成「刚刚打过」→ 把日志全吞掉。
            // 宁可不去重，也不能在非游戏线程里把日志吃掉。
            long now = SEnvir.Now.Ticks;

            if (now <= 0) return false;

            int len = message.Length < DebugDedupPrefix ? message.Length : DebugDedupPrefix;

            uint hash = 2166136261u;   // FNV-1a offset basis

            hash = (hash ^ (uint)seq) * 16777619u;

            for (int i = 0; i < len; i++)
                hash = (hash ^ message[i]) * 16777619u;

            int slot = (int)(hash % DebugDedupSlots);
            int key = (int)hash;

            if (_dedupHash[slot] == key)
            {
                long delta = now - _dedupTicks[slot];

                // delta < 0 说明时间被回拨（改系统时间 / 重连），当作没打过。
                if (delta >= 0 && delta < DebugDedupSeconds * TimeSpan.TicksPerSecond)
                {
                    if (_dedupSkipped[slot] < int.MaxValue) _dedupSkipped[slot]++;

                    DebugSuppressed++;

                    return true;
                }
            }

            // 真正要输出了：把上一个窗口内被吞的条数带出去（槽位冲突时可能拿到别人的数，
            // 只是少报/多报一个「重复 N 次」的括号，不影响日志本身）。
            skipped = _dedupSkipped[slot];

            _dedupHash[slot] = key;
            _dedupTicks[slot] = now;
            _dedupSkipped[slot] = 0;

            return false;
        }

        /// <summary>调度器停止时清零（避免重启后还带着上一轮的窗口）。</summary>
        public static void ResetDedup()
        {
            Array.Clear(_dedupHash, 0, _dedupHash.Length);
            Array.Clear(_dedupTicks, 0, _dedupTicks.Length);
            Array.Clear(_dedupSkipped, 0, _dedupSkipped.Length);

            DebugSuppressed = 0;
        }

        /// <summary>不针对单个假人的调度日志（水位变化、开关切换等）。</summary>
        public static void System(string message)
        {
            if (BotLogLevel.Info < (BotLogLevel)Config.BotLogLevel) return;

            SEnvir.Log(string.Format("[{0:HH:mm:ss.fff}] BOT     [INFO ] {1}", DateTime.Now, message));
        }

        /// <summary>
        /// 不针对单个假人、但<b>必须留痕</b>的系统级告警（熔断触发/解除）。
        /// <para>
        /// 生产档 <see cref="Config.BotLogLevel"/> = 2 会把 <see cref="System"/> 的 Info 全部滤掉，
        /// 而「假人把服务器拖到降载」这种事绝不能只存在于后台页面里 —— 事后排查要能 grep 到。
        /// 所以走 Warn 档，默认配置下一定输出。
        /// </para>
        /// </summary>
        public static void SystemWarn(string message)
        {
            if (BotLogLevel.Warn < (BotLogLevel)Config.BotLogLevel) return;

            SEnvir.Log(string.Format("[{0:HH:mm:ss.fff}] BOT     [WARN ] {1}", DateTime.Now, message));
        }

        /// <summary>
        /// 系统级错误（后台读库失败之类）。
        /// <para>
        /// 一律按 Error 档输出，<b>不受 <see cref="Config.BotLogLevel"/> 过滤</b> ——
        /// 后台某个面板拉不到数据，最怕的就是「页面上只是空着，日志里什么都没有」，
        /// 这种「静默降级」排查起来比直接报错贵十倍（2026-11-13 假人档案表空白就是这么来的）。
        /// </para>
        /// </summary>
        public static void SystemError(string message)
        {
            SEnvir.Log(string.Format("[{0:HH:mm:ss.fff}] BOT     [ERROR] {1}", DateTime.Now, message));
        }

        private static void Write(BotLogLevel level, int seq, string message)
        {
            if ((int)level < Config.BotLogLevel) return;

            // L1（2026-12-01）：Debug 级同质日志 30 秒去重。见 ShouldSuppressDebug 的说明。
            if (level == BotLogLevel.Debug)
            {
                if (ShouldSuppressDebug(seq, message, out int skipped)) return;

                // 回填「上一窗口内被吞了几条」—— 日志量降 97%，但频率信息不丢。
                if (skipped > 0)
                    message = string.Format("{0}（{1} 秒内重复 {2} 次）", message, DebugDedupSeconds, skipped);
            }

            string tag;

            switch (level)
            {
                case BotLogLevel.Debug:
                    tag = "DEBUG";
                    break;
                case BotLogLevel.Info:
                    tag = "INFO ";
                    break;
                case BotLogLevel.Warn:
                    tag = "WARN ";
                    break;
                default:
                    tag = "ERROR";
                    break;
            }

            SEnvir.Log(string.Format("[{0:HH:mm:ss.fff}] BOT#{1:00} [{2}] {3}", DateTime.Now, seq, tag, message));
        }
    }
}
