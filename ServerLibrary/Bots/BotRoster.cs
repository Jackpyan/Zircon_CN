using Library;
using Library.SystemModels;
using Server.DBModels;
using Server.Envir;
using Server.Models;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace Server.Bots
{
    /// <summary>后台展示用的假人快照（跨线程只读拷贝）。</summary>
    public sealed class BotSnapshot
    {
        public int Seq { get; init; }
        public string CharacterName { get; init; } = string.Empty;
        public string ClassName { get; init; } = string.Empty;
        public int Level { get; init; }
        public int ExpPercent { get; init; }
        public string Phase { get; init; } = string.Empty;
        public string State { get; init; } = string.Empty;
        public string Detail { get; init; }

        /// <summary>「最后动作」距今秒数（G3，2026-11-20）。</summary>
        public int DetailAgeSeconds { get; init; }
        public string MapName { get; init; } = string.Empty;
        public int MapIndex { get; init; }
        public int X { get; init; }
        public int Y { get; init; }
        public int HealthPercent { get; init; }
        public int ManaPercent { get; init; }
        public int Kills { get; init; }
        public int Deaths { get; init; }
        public long Gold { get; init; }
        public int MagicCount { get; init; }
        public string OnlineFor { get; init; } = string.Empty;

        /// <summary>
        /// 行会显示文本：`行会名/职位`，没有行会就是「无」（2026-11-22）。
        /// 职位直接取 <c>GuildMemberInfo.Rank</c>（引擎里是字符串，如「会长」「成员」）。
        /// </summary>
        public string GuildText { get; init; } = "无";

        /// <summary>
        /// 组队显示文本（2026-11-25）：`队长 6人` / `护卫 6人` / `队员 6人`，没队伍就是「无」。
        /// <para>
        /// 人数是<b>队伍当前成员数</b>（含队长），不是目标编制 —— 掉线/离队后会实时变小。
        /// 队内角色用简称（队长 / 护卫 / 队员），完整说明见单元格 title。
        /// </para>
        /// </summary>
        public string TeamText { get; init; } = "无";

        /// <summary>组队详细说明（鼠标悬停显示）：队伍人数 + 队长名 + 自己的角色。</summary>
        public string TeamDetail { get; init; } = string.Empty;
        public string LastError { get; init; } = string.Empty;
        public bool Broken { get; init; }

        /// <summary>是否在线（<see cref="Phase"/> 是给人看的文字，判断逻辑一律用这个布尔值）。</summary>
        public bool IsOnline { get; init; }

        /// <summary>
        /// 本次在线期间成功补给的次数（D5 量化「断药能回城买」）。
        /// <para>只在真的买到东西时 +1，与跨重启的累计值分开看。</para>
        /// </summary>
        public int Restocks { get; init; }

        /// <summary>本次在线期间补给失败的次数。</summary>
        public int RestockFails { get; init; }

        /// <summary>本次在线期间的交易（卖货 / 修理）次数。</summary>
        public int Trades { get; init; }

        /// <summary>本次在线期间挖取的次数。</summary>
        public int Harvests { get; init; }

        /// <summary>本次在线期间使用回城卷的次数。</summary>
        public int TownScrollUses { get; init; }

        /// <summary>本次在线期间买到的回城卷张数。</summary>
        public int TownScrollBuys { get; init; }

        /// <summary>背包里的回城卷张数（存量）。</summary>
        public int TownScrollCount { get; init; }

        /// <summary>背包里的红药瓶数（存量）。</summary>
        public int RedPotions { get; init; }

        /// <summary>背包里的蓝药瓶数（存量）。</summary>
        public int BluePotions { get; init; }

        /// <summary>后台单人开关状态（false = 被运营关掉，调度器不再拉起）。</summary>
        public bool Enabled { get; init; } = true;

        #region P5-1 数据补齐（照片里要显示、原来拿不到的字段）

        /// <summary>当前 HP 绝对值（照片里的 <c>619/650</c> 前半段）。</summary>
        public int CurrentHealth { get; init; }

        /// <summary>最大 HP（<c>Stats[Stat.Health]</c>，随装备/等级变化，不是常量）。</summary>
        public int MaxHealth { get; init; }

        /// <summary>当前 MP 绝对值。</summary>
        public int CurrentMana { get; init; }

        /// <summary>最大 MP。</summary>
        public int MaxMana { get; init; }

        /// <summary>已背负重（<c>PlayerObject.BagWeight</c>）。</summary>
        public int BagWeight { get; init; }

        /// <summary>负重上限（<c>Stats[Stat.BagWeight]</c>）。</summary>
        public int MaxBagWeight { get; init; }

        /// <summary>背包已用格数。</summary>
        public int UsedSlots { get; init; }

        /// <summary>背包总格数（<c>Inventory.Length</c>）。</summary>
        public int SlotCount { get; init; }

        /// <summary>负重百分比（0~100+，超重会 &gt;100）。</summary>
        public int BagWeightPercent => MaxBagWeight > 0 ? (int)Math.Min(int.MaxValue, BagWeight * 100L / MaxBagWeight) : 0;

        /// <summary>全身装备里最差的那件还剩多少持久（%）。<c>-1</c> = 身上没装备。</summary>
        public int WorstDurabilityPercent { get; init; } = -1;

        /// <summary>最差持久那件装备的槽位名（如 <c>Helmet</c>），配合上面那个百分比显示。</summary>
        public string WorstDurabilitySlot { get; init; } = string.Empty;

        /// <summary>最近一次成功放出的攻击魔法（战士为空 —— 战士没有攻击魔法，靠平砍）。</summary>
        public string LastMagic { get; init; } = string.Empty;

        #endregion

        #region P4-1 经济观测

        /// <summary>本次在线期间赚到的金币（只累加正向差额，买药/修理不算负产出）。</summary>
        public long GoldEarned { get; init; }

        /// <summary>金币/小时（按本次在线时长折算；在线不足 60 秒时按 60 秒算，避免开头几分钟数字乱跳）。</summary>
        public long GoldPerHour { get; init; }

        #endregion
    }

    /// <summary>
    /// 假人整体总览（P5-1，给后台 6 张 KPI 卡用）。
    /// <para>
    /// 全部从 <see cref="BotSnapshot"/> 数组算出来，**不额外读 <c>PlayerObject</c>** ——
    /// 页面每 2 秒刷新一次，聚合逻辑放在游戏线程的快照重建里做一次，
    /// Blazor 线程只读这份现成的值（跨线程只读，安全）。
    /// </para>
    /// </summary>
    public sealed class BotTotals
    {
        /// <summary>这份数据是什么时候采的（页面右上角「更新 12:00:00」）。</summary>
        public DateTime SnapshotAt { get; init; }

        /// <summary>在线假人数。</summary>
        public int Online { get; init; }

        /// <summary>调度器里的假人总数（含离线）。</summary>
        public int Total { get; init; }

        /// <summary>真人在线数（水位公式的另一半，页面上要能解释「为什么只上了 12 个」）。</summary>
        public int RealPlayers { get; init; }

        /// <summary>平均等级（按**在线**假人算，离线的不参与，否则刚撤下来几个就会拉低均值）。</summary>
        public double AverageLevel { get; init; }

        public int TotalKills { get; init; }

        public int TotalDeaths { get; init; }

        /// <summary>存活率（%）= <c>Kills / (Kills + Deaths)</c>；<c>-1</c> = 还没样本，页面显示 <c>—</c>。</summary>
        public int SurvivalRate { get; init; } = -1;

        /// <summary>负重 ≥100% 的人数（超重，捡不了东西）。</summary>
        public int Overweight { get; init; }

        /// <summary>负重 85%~100% 的人数（临界，快要捡不了）。</summary>
        public int NearOverweight { get; init; }

        /// <summary>全体金币存量。</summary>
        public long TotalGold { get; init; }

        /// <summary>本次在线期间赚到的金币合计（P4-1）。</summary>
        public long GoldEarned { get; init; }

        /// <summary>金币产出速度合计（金币/小时，P4-1 用来判断经济有没有被灌水）。</summary>
        public long GoldPerHour { get; init; }
    }

    /// <summary>技能自检结果（D4 验收用，见 <see cref="BotRoster.SkillCheck"/>）。</summary>
    public sealed record BotSkillCheckResult(
        bool Ok,
        int LevelBefore,
        int LevelAfter,
        int MagicBefore,
        int MagicAfter,
        int KeyMagicFound,
        string Detail);

    /// <summary>
    /// 假人调度器：按"水位"决定上多少个，并推进每个假人的生命周期。
    /// <para>
    /// 水位公式：<c>目标假人数 = Clamp(BotTargetOnline - 真人在线数, BotMinOnline, BotMaxOnline)</c>。
    /// 真人多了就撤假人，真人少了就补 —— 目的是让在线人数看着稳定，而不是固定挂 30 个。
    /// </para>
    /// <para>所有方法都必须在游戏线程内调用（<see cref="Process"/> 由主循环每帧调用）。</para>
    /// </summary>
    public static class BotRoster
    {
        private static readonly List<BotSession> Sessions = new List<BotSession>();

        private static readonly object SnapshotSync = new object();
        private static BotSnapshot[] _snapshot = Array.Empty<BotSnapshot>();
        private static BotTotals _totals = new BotTotals();
        private static DateTime _nextOverviewLogTime = DateTime.MinValue;

        private static DateTime _nextEvaluateTime = DateTime.MinValue;

        /// <summary>冷启动暖机中：本次启动还没铺满过，放人按 <see cref="BotOptions.StartupRampSeconds"/> 间隔。</summary>
        private static bool _warmup;

        /// <summary>上一轮是否在夜间缩水（只在进出夜间的那一轮打一条日志，不是每轮都刷）。</summary>
        private static bool _nightActive;
        private static DateTime _nextSnapshotTime = DateTime.MinValue;
        private static bool _started;

        /// <summary>配置快照（每秒最多重建一次）。见 <see cref="Options"/>。</summary>
        private static BotOptions _options;
        private static DateTime _nextOptionsTime = DateTime.MinValue;

        /// <summary>是否有会话正在推进（上线中 / 在线 / 下线中）。每秒刷新一次，用于空闲短路。</summary>
        private static bool _anySessionBusy;

        public static bool Started => _started;
        public static int SessionCount => Sessions.Count;
        public static int OnlineCount => Sessions.Count(x => x.IsOnline);

        /// <summary>全部 Session 的只读视图（社交 / 后台聚合用；不要在外部改它）。</summary>
        public static IReadOnlyList<BotSession> AllSessions => Sessions;

        /// <summary>
        /// 最近一次快照时刻的真人在线数。后台页面直接读这个值，
        /// 免得每次刷新都要往游戏线程排一次任务（页面首屏也拿不到异步结果）。
        /// </summary>
        public static int RealPlayerCount { get; private set; }

        /// <summary>
        /// 最近一次 <see cref="Evaluate"/> 算出的<b>实际生效目标</b>（已含夜间缩水、可用上限、熔断压制）。
        /// <para>
        /// 后台页面必须读这个值，不能自己再算一遍 —— 2026-11-13 就是因为页面自己算，
        /// 漏了夜间缩水，出现「水位目标 30 / 在线 15」的自相矛盾，被误判成水位调度坏了。
        /// </para>
        /// </summary>
        public static int EffectiveTarget { get; private set; }

        /// <summary>
        /// 现在是否处于「夜间时段」（P2-6 作息）。
        /// <para>
        /// 支持跨零点：<c>Min=22, Max=7</c> 时 23 点与 3 点都算夜间。
        /// 两个值相等视为「不启用夜间」，返回 false。
        /// </para>
        /// </summary>
        public static bool IsNightHour(DateTime now)
        {
            int min = Config.BotNightMinHour;
            int max = Config.BotNightMaxHour;

            if (min == max) return false;

            int hour = now.Hour;

            return min < max ? hour >= min && hour < max : hour >= min || hour < max;
        }

        /// <summary>
        /// 现在是否夜间，<b>按本机时区</b>判断。
        /// <para>
        /// ⚠️ 绝对不能用 <c>SEnvir.Now</c>：它是 <see cref="Library.Time.Now"/>，
        /// 底层是 <c>DateTime.UtcNow + Stopwatch</c>，<b>小时数是 UTC</b>。
        /// 北京时间 10:30 读出来是 2 点 —— 白天被判成夜间，水位凭空砍半（30 → 15），
        /// 而且日志里一条提示都没有（2026-11-13 实测踩到，见 <c>修正未测试.md</c> 第 62 章）。
        /// </para>
        /// <para>
        /// 作息是给「运营者的作息」看的，只能是本机时区。日志（<c>SEnvir.Log</c>）用的也是
        /// <c>Time.LocalNow</c>，两边口径一致，运维看到的日志时间和缩水时段能对上。
        /// 前提：服务器时区要设对（Linux 上 <c>TZ=Asia/Shanghai</c>）。
        /// </para>
        /// </summary>
        public static bool IsNightNow => IsNightHour(Library.Time.LocalNow);

        /// <summary>启动调度。按配置建满序号 1..BotMaxOnline 的 Session，是否上线由水位决定。</summary>
        public static void Start()
        {
            if (_started) return;

            _started = true;

            // 数据目录（Bots/）：没有就建一个，后台能直接看到路径；文件本身缺失会回落内置池。
            BotData.EnsureDirectory();

            Sessions.Clear();

            // 进程内计数与熔断状态跟着调度器一起归零（重启后不该带着上一次的「已熔断」）。
            BotMetrics.Reset();
            BotBreaker.Clear();

            // L1（2026-12-01）：日志去重窗口也要清 —— 否则重启后第一批 Debug 日志
            // 会因为「上一轮 30 秒内打过同样的」被吞掉，看起来像日志丢了。
            BotLog.ResetDedup();

            // B3（2026-12-01）：刷怪点按地图分组的索引也要失效 ——
            // System.db 重载后地图/刷怪区可能变了，不重建会拿旧索引推进到已不存在的位置。
            BotBrain.InvalidateAdvanceGoalCache();

            // 生效目标与夜间标记同理：调度器没跑过之前页面不该显示上一轮的目标。
            EffectiveTarget = 0;
            _nightActive = false;

            BotOptions options = BotOptions.FromConfig();
            // P158（2026-12-08 用户定案）：**档案池按「目标在线数」创建，去掉硬编码 200**。
            //
            // 现场：`BotTargetOnline=300`、`BotMaxOnline=3000`，但 `在线 179/200` ——
            // 这里 `Math.Min(capacity, 200)` 把池子死卡在 200，配 300 也只建 200 个 Session。
            //
            // 现在：`min(TargetOnline, MaxOnline)`（MaxOnline 是安全上限，TargetOnline 是目标）。
            int capacity = Math.Max(0, Math.Min(options.TargetOnline, options.MaxOnline));
            capacity = Math.Max(1, capacity);

            for (int seq = 1; seq <= capacity; seq++)
                Sessions.Add(new BotSession(BotProfile.Create(seq)));

            _nextEvaluateTime = SEnvir.Now;
            _nextSnapshotTime = SEnvir.Now;
            _options = null;
            _warmup = true;

            BotLog.System(string.Format("调度器已启动：容量 {0} 个，BotEnabled={1}，目标在线 {2}，冷启动间隔 {3} 秒",
                capacity, options.Enabled, options.TargetOnline, options.StartupRampSeconds));
        }

        /// <summary>停服前调用：把所有在线假人正常下线（走 StopGame 存档）。</summary>
        public static void Stop()
        {
            if (!_started) return;

            int count = OnlineCount;

            foreach (BotSession session in Sessions)
            {
                session.RequestStop();

                try
                {
                    session.Connection?.Disconnect();
                }
                catch (Exception ex)
                {
                    BotLog.Warn(session.Profile.Seq, string.Format("停服下线异常：{0}", ex.Message));
                }
            }

            Sessions.Clear();
            _started = false;
            _warmup = false;

            EffectiveTarget = 0;
            _nightActive = false;

            // 停服时解除熔断：下次启动不该带着「上次压住了水位」的状态。
            BotBreaker.Clear();

            lock (SnapshotSync)
                _snapshot = Array.Empty<BotSnapshot>();

            BotLog.System(string.Format("调度器已停止，下线 {0} 个假人", count));
        }

        /// <summary>
        /// 配置快照，每秒最多重建一次。
        /// <para>
        /// <b>为什么不能每帧现建</b>：<see cref="Process"/> 是主循环每帧调一次，而主循环是自旋的
        /// （生产实测 7 万帧/秒）。<see cref="BotOptions.FromConfig"/> 每次都要 new 一个 50 多字段的对象、
        /// new 一个 HashSet、再把 <c>BotHuntMaps</c> 字符串 Split 成上百个子串 —— 乘 7 万就是每秒几百 MB 的分配。
        /// 2026-11-13 生产实测：假人一个都没上线（<c>BotEnabled=False</c>、在线 0），
        /// 后台「假人段开销」却报 68.8% / 685 ms/秒 —— 主循环有 2/3 的 CPU 花在「读自己的配置」上。
        /// </para>
        /// <para>后台改配置走 <see cref="InvalidateOptions"/> 立刻生效，不用等这一秒。</para>
        /// </summary>
        private static BotOptions Options
        {
            get
            {
                if (_options == null || SEnvir.Now >= _nextOptionsTime)
                {
                    _options = BotOptions.FromConfig();
                    _nextOptionsTime = SEnvir.Now.AddSeconds(1);
                }

                return _options;
            }
        }

        /// <summary>
        /// 全局配置快照（每秒重建一次），供 <see cref="BotBrain"/> 直接复用。
        /// <para>
        /// <b>B2（2026-12-01 性能优化）</b>：原来每个 BotBrain 每 5 秒各调一次
        /// <see cref="BotOptions.FromConfig"/>，100 个假人 = 每秒 20 次
        /// （每次 new 50 多字段对象 + 拆 188 项 BotHuntMaps）。
        /// 现在只有这一份缓存，假人直接读。
        /// </para>
        /// <para>永远不会返回 null（懒加载）；后台改配置走 <see cref="InvalidateOptions"/> 立刻生效。</para>
        /// </summary>
        public static BotOptions SharedOptions => Options;

        /// <summary>
        /// 后台改过 Bots 配置后调用：下一帧立刻用新值（不调的话最多滞后 1 秒）。
        /// <para>只清缓存，不重建 —— 重建要在游戏线程里做，后台线程只负责把标志打掉。</para>
        /// </summary>
        public static void InvalidateOptions()
        {
            _options = null;
        }

        /// <summary>
        /// 主循环每帧调用。
        /// </summary>
        public static void Process()
        {
            if (!_started) return;

            // 空闲短路：总开关关着、又没有会话在推进（上线中/在线/下线中）时，
            // 每帧该做的其实只有「每秒那一套维护」。
            // 不短路的话，光是「重建配置快照 + 遍历 30 个 Session」就够把主循环吃掉一大截
            // （2026-11-13 生产实测：在线 0 个、假人段开销 68.8% / 685 ms/秒）。
            // 判据直接读 Config.BotEnabled（一个 bool），连快照都不建 —— 顺带还没有 1 秒延迟。
            if (!_anySessionBusy && !Config.BotEnabled)
            {
                if (SEnvir.Now >= _nextSnapshotTime) ProcessSecondTick();

                return;
            }

            BotOptions options = Options;

            foreach (BotSession session in Sessions)
                session.Process(options);

            // 社交（行会 / 组队 / 交易 / PK）：内部有 20 秒节流，每帧调也只是一次时间比较。
            BotSocial.Process();

            // 战斗效率统计（W12）：10 分钟一窗口，内部自带节流。
            BotFightStats.Process(Sessions);

            if (SEnvir.Now >= _nextEvaluateTime)
            {
                int changed = Evaluate(options);

                _nextEvaluateTime = SEnvir.Now.AddSeconds(EvaluateIntervalSeconds(options, changed));

                // 刚拉起/撤下过 → 下一帧就得让 Session 步进，不能等这一秒的快照刷新。
                if (changed != 0) _anySessionBusy = true;
            }

            if (SEnvir.Now >= _nextSnapshotTime) ProcessSecondTick();
        }

        /// <summary>
        /// 下一轮水位评估隔多久。
        /// <para>
        /// <b>冷启动（暖机）：<see cref="BotOptions.StartupRampSeconds"/> 是「整批铺开的总时长」，不是「每个人之间的间隔」。</b>
        /// 原来直接把它当间隔用 —— 配 45 秒、目标 30，就变成「每轮只拉 1 个 + 等满 45 秒」，
        /// 铺满要 **22.5 分钟**。2026-11-14 生产实测日志逐轮都是 45.0 秒一个，
        /// 看着像「按水位拉人坏了」，其实每个假人个体只要 2.5 秒就上线。
        /// </para>
        /// <para>
        /// 现在按剩余人数均摊（30 个 → 1 秒一个），并且<b>不慢于稳态间隔</b>
        /// （剩最后 1~2 个时不会又退回 45 秒）。真正要避免的只是「同一帧 30 个一起登录」，
        /// 1 秒一个足够错开 —— 每个 Session 内部本来还有 300~1200ms 的随机步进延迟。
        /// </para>
        /// </summary>
        private static int EvaluateIntervalSeconds(BotOptions options, int changed)
        {
            if (changed <= 0 || !_warmup) return options.RosterIntervalSeconds;

            int remaining = Math.Max(1, EffectiveTarget - OnlineCount);
            int ramp = Math.Max(1, options.StartupRampSeconds) / remaining;

            // 下限 1 秒（别在同一帧灌一堆），上限 = 稳态间隔（别比铺满之后还慢）。
            return Math.Clamp(ramp, 1, Math.Max(1, options.RosterIntervalSeconds));
        }

        /// <summary>
        /// 每秒那一套维护：认领表回收 + 熔断评估 + 页面快照。
        /// <para>抽出来是因为空闲短路那条路也要跑它 —— 页面上的「假人段开销」不能停在旧值上。</para>
        /// </summary>
        private static void ProcessSecondTick()
        {
            _nextSnapshotTime = SEnvir.Now.AddSeconds(1);

            // 下一次短路判断的依据（顺带就把它算出来了，不用额外遍历一遍）。
            _anySessionBusy = Sessions.Any(x => x.IsBusy);

            // 认领表回收：清掉死了 / 消失了 / 过期的条目。
            // 字典的 key 是怪物对象本身，不清会一直攥着已经 despawn 的对象。
            // 每秒一次就够 —— 里面只是一次字典遍历（几十条）。
            BotClaims.Prune();

            // 选图认领表回收（现象 1）：清掉过期条目，避免下线/异常假人长期占住目标图。
            BotMapClaims.Prune();

            // 跨假人不可达点黑名单回收（D6）：清掉过期标记，避免没人查询的过期条目一直攥在表里。
            BotBadHuntPoints.Prune();

            // 全局熔断（P4-5）：每秒看一次假人段耗时，超阈值就压住水位上限。
            // 放在 RebuildSnapshot 之前 —— 同一秒里快照读到的上限就是压过之后的，
            // 否则页面会先显示「目标 30」再跳到「目标 12」，看着像抖了一下。
            BotBreaker.Evaluate(OnlineCount);

            // P5（2026-12-01）：职业在线数 / 配额也在这里算好，后台直接读字段。
            RefreshClassStats(Options);

            RebuildSnapshot();
        }

        /// <summary>
        /// 按当前配置补齐 Session 池（只在需要扩容时动，缩容不动 —— 腾出来的序号留着复用）。
        /// <para>
        /// 为什么要按配置而不是按在线数：<see cref="Evaluate"/> 用 <c>Sessions.Count</c> 当可用上限，
        /// 池子建小了，配置写 30 也只会到 10。
        /// </para>
        /// </summary>
        private static void EnsureCapacity(BotOptions options)
        {
            // P158（2026-12-08 用户定案）：**档案池按「目标在线数」创建，去掉硬编码 200**。
            //
            // 现场：`BotTargetOnline=300`、`BotMaxOnline=3000`，但 `在线 179/200` ——
            // 这里 `Math.Min(capacity, 200)` 把池子死卡在 200，配 300 也只建 200 个 Session。
            //
            // 现在：`min(TargetOnline, MaxOnline)`（MaxOnline 是安全上限，TargetOnline 是目标）。
            int capacity = Math.Max(0, Math.Min(options.TargetOnline, options.MaxOnline));
            capacity = Math.Max(1, capacity);

            while (Sessions.Count < capacity)
                Sessions.Add(new BotSession(BotProfile.Create(Sessions.Count + 1)));
        }

        /// <summary>按水位决定这一轮拉起几个、撤下几个（每轮最多变 MaxChangePerTick 个）。返回实际变化数量。</summary>
        private static int Evaluate(BotOptions options)
        {
            int realPlayers = SEnvir.Connections.Count(x => !x.IsBot && x.Stage == GameStage.Game);

            // 热扩容：后台把 BotMaxOnline / BotTargetOnline 改大之后，下一轮就把缺的 Session 补出来。
            //
            // 原先只在 Start() 里按当时的 MaxOnline 建一次 —— 改了配置也上不去，
            // 现象是「配置明明写的 30，实际永远只有 10 个在线」，看起来像水位调度坏了。
            // D5 的阶梯压测（10 → 20 → 30）正是靠热改规模来做，每次都要重启游戏服就废了。
            EnsureCapacity(options);

            int target;

            if (!options.Enabled)
            {
                // 总开关关闭 → 目标 0，在线假人逐个优雅下线（不是硬踢），
                // 每轮撤 MaxChangePerTick 个，避免一次性 30 个 StopGame 把主循环顶住。
                target = 0;
            }
            else
            {
                target = Math.Clamp(options.TargetOnline - realPlayers, options.MinOnline, options.MaxOnline);

                // 作息（P2-6）：夜里目标人数按比例缩水，白天恢复。
                // 缩水不是"整点集体消失"—— 下线走 MaxChangePerTick（默认 1 个/轮），
                // 30 人减到 15 人是十五分钟里一个一个走的，跟真人下线一个节奏。
                //
                // ⚠️ 判据必须是 IsNightNow（本机时区），不能是 IsNightHour(SEnvir.Now)：
                // 后者的小时数是 UTC，北京时间白天会被判成夜间（2026-11-13 修）。
                bool night = options.NightEnabled && IsNightNow;

                if (night)
                    target = Math.Max(options.MinOnline, target * options.NightScalePercent / 100);

                // 进出夜间各留一条日志：缩水是「配置生效」而不是故障，
                // 但没日志时运营只会看到「30 个只上 15 个」，第一反应是水位坏了。
                //
                // 走 SystemWarn 而不是 System：后者是 Info 档，生产默认 BotLogLevel=2 会全滤掉，
                // 那就等于没记（P4-5 熔断日志踩过同一个坑）。一天最多两条，不吵。
                if (night != _nightActive)
                {
                    _nightActive = night;

                    BotLog.SystemWarn(string.Format("作息切换：{0}（本机 {1:HH:mm}，夜间 {2}~{3} 点，比例 {4}%），目标 {5}",
                        night ? "进入夜间缩水" : "退出夜间缩水", Library.Time.LocalNow,
                        Config.BotNightMinHour, Config.BotNightMaxHour,
                        night ? options.NightScalePercent : 100, target));
                }

                // 被后台单独关掉的序号不参与水位：可用 20 个就不能把目标定成 30，
                // 否则永远 online < target，冷启动暖机标志永远清不掉，掉线补水要白等 45 秒。
                int available = Sessions.Count(x => x.Enabled);

                if (target > available) target = available;
            }

            int online = OnlineCount;

            // 全局熔断（P4-5）：上限被压住时，目标跟着当前在线数走 —— 只停止新增，不踢在线。
            // ClampTarget 会顺手把上限往下带（ceiling = min(ceiling, online)），
            // 所以 target <= online 恒成立，下面「online > target」的下线分支永远不会被熔断触发。
            if (options.Enabled)
                target = BotBreaker.ClampTarget(target, online);

            // 后台页面读这个值（含夜间缩水 + 熔断压制），不再自己算一遍。
            EffectiveTarget = target;

            if (online < target)
            {
                int spawnCount = Math.Min(options.MaxChangePerTick, target - online);
                int spawned = TrySpawn(spawnCount, options);

                if (spawned > 0)
                    BotLog.System(string.Format("水位上调：真人 {0}，目标 {1}，当前 {2}，本轮拉起 {3}{4}",
                        realPlayers, target, online, spawned, _warmup ? "（冷启动暖机）" : ""));

                return spawned;
            }

            // 已经铺满（或真人上线把人挤下去），暖机结束：之后掉线补水按稳态间隔，不再等 45 秒。
            _warmup = false;

            if (online > target)
            {
                int stopCount = Math.Min(options.MaxChangePerTick, online - target);
                int stopped = TryDespawn(stopCount);

                if (stopped > 0)
                    BotLog.System(string.Format("水位下调：真人 {0}，目标 {1}，当前 {2}，本轮下线 {3}",
                        realPlayers, target, online, stopped));

                return stopped;
            }

            return 0;
        }

        private static int TrySpawn(int count, BotOptions options)
        {
            int spawned = 0;

            // 职业配额（2026-11-30 用户定案）：按「目标 × 比例」限制每个职业的在线数。
            int[] onlineByClass = CountOnlineByClass();
            int[] quota = BuildClassQuota(EffectiveTarget, options.ClassRatio);

            // ---- 第一轮：严格按配额 ----
            foreach (BotSession session in Sessions)
            {
                if (spawned >= count) break;

                // Offline 才拉；Broken 不自动重试（后台手动重置）；被运营关掉的也不拉。
                if (session.Phase != BotPhase.Offline) continue;
                if (!session.Enabled) continue;

                // 老号用缓存下来的真实职业；新号还没登录过 → 用名单里的职业（建号时会按它创建）。
                int cls = (int)session.EffectiveClass;

                // 该职业已满额 → 跳过，让后面别的职业先上。
                if (quota != null && cls >= 0 && cls < quota.Length && onlineByClass[cls] >= quota[cls])
                    continue;

                session.Begin(options);
                onlineByClass[cls]++;
                spawned++;
            }

            // ---- 第二轮：配额把人都挡光了，但总数还没到目标 → 放开配额补位 ----
            //
            // 用户定案（2026-11-30）：配额卡住导致总数上不去时必须补位，否则某职业号不足
            //（被关号 / 建号失败）时会永远到不了目标在线数。
            if (quota != null && spawned < count)
            {
                int totalOnline = 0;

                foreach (int n in onlineByClass) totalOnline += n;

                if (totalOnline < EffectiveTarget)
                {
                    foreach (BotSession session in Sessions)
                    {
                        if (spawned >= count) break;
                        if (session.Phase != BotPhase.Offline) continue;
                        if (!session.Enabled) continue;

                        session.Begin(options);
                        onlineByClass[(int)session.EffectiveClass]++;
                        spawned++;

                        BotLog.SystemWarn(string.Format(
                            "职业配额已满，放开限制补位：{0}（{1}）",
                            session.Profile.Tag, session.Profile.Class));
                    }
                }
            }

            // 拉起成功 → 下一帧就得让 Session 步进。
            // 不置这一位的话，`Process()` 的空闲短路会一直成立到下一秒的维护拍
            // （后台「立即上线 N 个」会看着像没反应）。
            if (spawned > 0) _anySessionBusy = true;

            return spawned;
        }

        /// <summary>
        /// 当前在线假人按职业计数（按 <see cref="MirClass"/> 值索引）。
        /// <para>
        /// **优先用角色真实职业**（<c>Player.Class</c>），拿不到才退回 <c>Profile.Class</c>。
        /// 原因：改 names.txt 不会给已建好的角色改名/改职业（设计如此），
        /// 老号的实际职业和名单里的职业可能对不上 —— 只按 Profile 数会把配额算错。
        /// </para>
        /// </summary>
        private static int[] CountOnlineByClass()
        {
            int[] counts = new int[4];

            foreach (BotSession session in Sessions)
            {
                if (!session.IsOnline) continue;

                // 优先取角色真实职业（Character.Class），并缓存到 LastClass 供后续配额判定用。
                MirClass cls = session.Character?.Class
                               ?? session.Brain?.Player?.Class
                               ?? session.Profile.Class;

                session.NoteRealClass(cls);

                int index = (int)cls;

                if (index >= 0 && index < counts.Length) counts[index]++;
            }

            return counts;
        }

        /// <summary>
        /// 按「目标在线数 × 职业比例」算配额（2026-11-30）。
        /// <para>
        /// 先全部向下取整，再把剩余名额按小数部分从大到小补 1，**保证 <c>quota.Sum() == target</c>**。
        /// 例：target=31、比例 1:1:2:2 → 5/5/10/11（道士余数最大，多拿 1 个）。
        /// </para>
        /// <returns>按 <see cref="MirClass"/> 值索引的配额；<c>null</c> = 不限制。</returns>
        /// </summary>
        private static int[] BuildClassQuota(int target, int[] ratio)
        {
            if (ratio == null || ratio.Length < 4 || target <= 0) return null;

            int sum = 0;

            foreach (int r in ratio) sum += r;

            if (sum <= 0) return null;

            int[] quota = new int[4];
            double[] frac = new double[4];
            int used = 0;

            for (int i = 0; i < 4; i++)
            {
                double exact = (double)target * ratio[i] / sum;

                quota[i] = (int)Math.Floor(exact);
                frac[i] = exact - quota[i];
                used += quota[i];
            }

            for (int k = used; k < target; k++)
            {
                int best = -1;

                for (int i = 0; i < 4; i++)
                {
                    if (frac[i] < 0) continue;
                    if (best < 0 || frac[i] > frac[best]) best = i;
                }

                if (best < 0) break;

                quota[best]++;
                frac[best] = -1;
            }

            return quota;
        }

        // ============================================================
        // P5（2026-12-01 性能优化）：职业在线数 / 配额改为每秒算一次、后台只读字段。
        //
        // 原来有两个属性 `ClassOnline` / `ClassQuota`，是「后台每读一次就算一遍」：
        //   · ClassOnline → 遍历 100 个 Session（还带 NoteRealClass 副作用）
        //   · ClassQuota  → BotOptions.FromConfig()：new 一个 50 多字段对象 +
        //                   ParseClassRatio 拆串 + ParseIndexes 拆 188 项 BotHuntMaps
        // 后台页面每 2 秒刷一次、多开页面就多算几份 —— 与 2026-11-13 那个
        // 「假人段开销 68.8%」是同一类问题（每帧/每次现算配置），只是这次在后台线程上。
        //
        // 现在在 ProcessSecondTick（游戏线程，每秒一次）算好存字段，后台零成本读。
        // **旧的两个现算属性已删除** —— 留着迟早有人再用回去。
        // ============================================================

        private static int[] _classOnline = new int[4];
        private static int[] _classQuota;

        /// <summary>每秒刷新一次的职业在线数（**只读，调用方不要修改**）。</summary>
        public static int[] ClassOnlineCached => _classOnline;

        /// <summary>每秒刷新一次的职业配额（**只读**），<c>null</c> = 未启用配额。</summary>
        public static int[] ClassQuotaCached => _classQuota;

        private static void RefreshClassStats(BotOptions options)
        {
            _classOnline = CountOnlineByClass();

            try
            {
                _classQuota = BuildClassQuota(EffectiveTarget, options?.ClassRatio);
            }
            catch
            {
                // 配额算不出来不该影响主循环 —— 页面显示「未启用配额」即可。
                _classQuota = null;
            }
        }

        private static int TryDespawn(int count)
        {
            int stopped = 0;

            // 优先撤「最晚上线」的，让早期假人活得久一点，看起来更真。
            foreach (BotSession session in Sessions.OrderByDescending(x => x.OnlineSince))
            {
                if (stopped >= count) break;

                if (!session.IsOnline && session.Phase != BotPhase.Entering && session.Phase != BotPhase.Logging) continue;

                session.RequestStop();
                stopped++;
            }

            // 撤下也要继续步进（Stopping → Disconnect → StopGame 是一步步走的），
            // 否则空闲短路会让「撤下」停在半路。
            if (stopped > 0) _anySessionBusy = true;

            return stopped;
        }

        private static void RebuildSnapshot()
        {
            // P69②（2026-11-30）：**整批包一层**。停服 / 掉线时 `PlayerObject` 可能处于半销毁状态，
            // 单个假人抛异常不该让整批快照刷不出来（原来会冒到 `EnvirLoop`，写一条 Errors.txt）。
            try
            {
                RealPlayerCount = SEnvir.Connections.Count(x => !x.IsBot && x.Stage == GameStage.Game);

                BotSnapshot[] items = Sessions.Select(ToSnapshot).ToArray();
                BotTotals totals = BuildTotals(items);

                lock (SnapshotSync)
                {
                    _snapshot = items;
                    _totals = totals;
                }

                LogTotals(totals);
            }
            catch (Exception ex)
            {
                BotLog.Warn(0, "快照刷新失败（本批跳过）：" + ex.Message);
            }
        }

        /// <summary>
        /// 每 5 分钟往 Logs.txt 打一行总览（Info 级，生产档 <c>BotLogLevel=2</c> 看不到，
        /// 调成 0/1 才输出）。用途：后台页面打不开时，靠日志也能判断「经济有没有被灌水」。
        /// </summary>
        private static void LogTotals(BotTotals overview)
        {
            if (Config.BotLogLevel > 1) return;
            if (SEnvir.Now < _nextOverviewLogTime) return;

            _nextOverviewLogTime = SEnvir.Now.AddMinutes(5);

            BotLog.System(string.Format(
                "总览：在线 {0}/{1}（真人 {2}），平均 {3:0.#} 级，击杀 {4} / 复活 {5}，存活 {6}，超重 {7}/{8}，金币 {9:N0}（本次赚 {10:N0}，{11:N0}/小时）",
                overview.Online, overview.Total, overview.RealPlayers, overview.AverageLevel,
                overview.TotalKills, overview.TotalDeaths,
                overview.SurvivalRate >= 0 ? overview.SurvivalRate + "%" : "—",
                overview.Overweight, overview.NearOverweight,
                overview.TotalGold, overview.GoldEarned, overview.GoldPerHour));
        }

        /// <summary>
        /// 从快照数组算总览。纯函数式，不碰 <c>PlayerObject</c> —— 所以可以单独测。
        /// </summary>
        public static BotTotals BuildTotals(IReadOnlyList<BotSnapshot> items)
        {
            if (items == null || items.Count == 0)
            {
                return new BotTotals
                {
                    SnapshotAt = Library.Time.LocalNow,
                    RealPlayers = RealPlayerCount,
                };
            }

            int online = 0, kills = 0, deaths = 0, overweight = 0, nearOverweight = 0;
            long totalGold = 0, goldEarned = 0, goldPerHour = 0;
            double levelSum = 0;

            foreach (BotSnapshot bot in items)
            {
                // 离线的不参与等级/存活率统计：它们的数据是「上次在线时的残影」。
                if (!bot.IsOnline) continue;

                online++;
                kills += bot.Kills;
                deaths += bot.Deaths;
                totalGold += bot.Gold;
                goldEarned += bot.GoldEarned;
                goldPerHour += bot.GoldPerHour;
                levelSum += bot.Level;

                if (bot.MaxBagWeight > 0)
                {
                    if (bot.BagWeightPercent >= 100) overweight++;
                    else if (bot.BagWeightPercent >= 85) nearOverweight++;
                }
            }

            int samples = kills + deaths;

            return new BotTotals
            {
                SnapshotAt = Library.Time.LocalNow,
                Online = online,
                Total = items.Count,
                RealPlayers = RealPlayerCount,
                AverageLevel = online > 0 ? Math.Round(levelSum / online, 1) : 0,
                TotalKills = kills,
                TotalDeaths = deaths,
                SurvivalRate = samples > 0 ? kills * 100 / samples : -1,
                Overweight = overweight,
                NearOverweight = nearOverweight,
                TotalGold = totalGold,
                GoldEarned = goldEarned,
                GoldPerHour = goldPerHour,
            };
        }

        private static BotSnapshot ToSnapshot(BotSession session)
        {
            PlayerObjectHolder holder = PlayerObjectHolder.From(session);

            // P4-1：每轮快照采一次金币（约 2 秒一次），只累加正向差额。
            // **只在真的拿到 PlayerObject 时采** —— 离线/登录中的 session 取不到角色，
            // Gold 会退化成 0；如果照样采，基线就被写成 0，等它上线时整笔余额会被当成「赚到的」
            // （实测 8 个假人 5 分钟「赚」了 306 万，比全服金币存量还多）。
            if (holder.HasPlayer)
                session.SampleGold(holder.Gold);

            long onlineSeconds = session.IsOnline && session.OnlineSince != DateTime.MinValue
                ? (long)Math.Max(0, (SEnvir.Now - session.OnlineSince).TotalSeconds)
                : 0;

            long goldPerHour = onlineSeconds > 0
                ? session.GoldEarned * 3600L / Math.Max(60L, onlineSeconds)
                : 0;

            return new BotSnapshot
            {
                Seq = session.Profile.Seq,
                CharacterName = session.Character?.CharacterName ?? session.Profile.CharacterName,
                ClassName = session.Character?.Class.ToString() ?? string.Empty,
                Level = holder.Level,
                ExpPercent = holder.ExpPercent,
                Phase = PhaseName(session.Phase),
                State = session.Brain?.State.ToString() ?? "-",
                Detail = session.Brain?.LastDetail ?? string.Empty,
                DetailAgeSeconds = session.Brain?.LastDetailAgeSeconds ?? 0,
                MapName = holder.MapName,
                MapIndex = holder.MapIndex,
                X = holder.X,
                Y = holder.Y,
                HealthPercent = holder.HealthPercent,
                ManaPercent = holder.ManaPercent,
                CurrentHealth = holder.CurrentHealth,
                MaxHealth = holder.MaxHealth,
                CurrentMana = holder.CurrentMana,
                MaxMana = holder.MaxMana,
                BagWeight = holder.BagWeight,
                MaxBagWeight = holder.MaxBagWeight,
                UsedSlots = holder.UsedSlots,
                SlotCount = holder.SlotCount,
                WorstDurabilityPercent = holder.WorstDurabilityPercent,
                WorstDurabilitySlot = holder.WorstDurabilitySlot,
                LastMagic = session.Brain?.LastMagic ?? string.Empty,
                GoldEarned = session.GoldEarned,
                GoldPerHour = goldPerHour,
                Kills = session.Brain?.Kills ?? 0,
                Deaths = session.Brain?.Deaths ?? 0,
                Gold = holder.Gold,
                MagicCount = holder.MagicCount,
                Restocks = session.Brain?.RestockCount ?? 0,
                RestockFails = session.Brain?.RestockFailCount ?? 0,
                Trades = session.Brain?.TradeCount ?? 0,
                Harvests = session.Brain?.HarvestCount ?? 0,
                TownScrollUses = session.Brain?.TownScrollUseCount ?? 0,
                TownScrollBuys = session.Brain?.TownScrollBuyCount ?? 0,
                TownScrollCount = holder.TownScrollCount,
                RedPotions = holder.RedPotions,
                BluePotions = holder.BluePotions,
                OnlineFor = session.IsOnline ? FormatDuration(SEnvir.Now - session.OnlineSince) : string.Empty,
                GuildText = BuildGuildText(session.Character),
                TeamText = BuildTeamText(session.Brain, out string teamDetail),
                TeamDetail = teamDetail,
                LastError = session.LastError,
                Broken = session.Phase == BotPhase.Broken,
                IsOnline = session.IsOnline,
                Enabled = session.Enabled,
            };
        }

        /// <summary>后台读取快照（任意线程安全）。</summary>
        public static BotSnapshot[] Snapshot()
        {
            lock (SnapshotSync)
                return _snapshot;
        }

        /// <summary>后台读取总览（任意线程安全，和 <see cref="Snapshot"/> 是同一批数据算出来的）。</summary>
        public static BotTotals Totals()
        {
            lock (SnapshotSync)
                return _totals;
        }

        /// <summary>
        /// 读某个假人的角色详情（P5-3）。
        /// <para>
        /// <b>必须在游戏线程调用</b>：它直接读 <c>PlayerObject.Equipment</c>，
        /// 跨线程读会和主循环抢同一批对象（<c>BotAdminService.GetDetailAsync</c> 已经用
        /// <c>SEnvir.InvokeOnGameThreadAsync</c> 包好了，页面别直接调这个）。
        /// </para>
        /// <para>找不到这个 Seq、或它当前不在线（还没拿到 <c>PlayerObject</c>）时返回 <c>null</c>。</para>
        /// </summary>
        public static BotDetail GetDetail(int seq)
        {
            BotSession session = Sessions.FirstOrDefault(x => x.Profile.Seq == seq);

            if (session == null) return null;

            BotSnapshot row = Snapshot().FirstOrDefault(x => x.Seq == seq);

            return BotDetail.Build(session, row);
        }

        /// <summary>后台「全部重置」：把 Broken / 卡住的都拉回可调度状态。</summary>
        public static void ResetAll()
        {
            foreach (BotSession session in Sessions)
                session.Reset();

            _nextEvaluateTime = SEnvir.Now;
        }

        /// <summary>后台「立即上线 N 个」（不受水位限制，便于测试）。</summary>
        public static int ForceSpawn(int count)
        {
            BotOptions options = BotOptions.FromConfig();

            return TrySpawn(Math.Max(0, count), options);
        }

        /// <summary>后台「立即下线 N 个」。</summary>
        public static int ForceDespawn(int count)
        {
            return TryDespawn(Math.Max(0, count));
        }

        #region 单人操作（后台调用，必须已投递到游戏线程）

        /// <summary>按序号找 Session。找不到返回 null（序号超出容量）。</summary>
        public static BotSession Find(int seq)
        {
            return Sessions.FirstOrDefault(x => x.Profile.Seq == seq);
        }

        /// <summary>单人开关。关掉即刻优雅下线，且之后不再被水位拉起。</summary>
        public static bool SetEnabled(int seq, bool enabled)
        {
            BotSession session = Find(seq);

            if (session == null) return false;

            session.SetEnabled(enabled);

            // 打开时要让调度器下一轮立刻看到，不然等水位周期（最长 45 秒冷却）才补。
            if (enabled) _nextEvaluateTime = SEnvir.Now;

            return true;
        }

        /// <summary>踢下线（不改变开关，调度器后续还会按水位把它拉回来）。</summary>
        public static bool Kick(int seq)
        {
            BotSession session = Find(seq);

            if (session == null || session.Phase == BotPhase.Offline) return false;

            session.RequestStop();

            return true;
        }

        /// <summary>传送到指定地图坐标。假人必须在线。</summary>
        public static bool Teleport(int seq, int mapIndex, int x, int y)
        {
            BotSession session = Find(seq);

            if (session == null) return false;

            return session.Teleport(mapIndex, new System.Drawing.Point(x, y));
        }

        /// <summary>立即补给（清掉 60 秒冷却，下一次决策就回城）。</summary>
        public static bool RequestRestock(int seq)
        {
            BotSession session = Find(seq);

            return session != null && session.RequestRestock();
        }

        /// <summary>把某个序号重置成可调度状态（含 Broken）。</summary>
        public static bool Reset(int seq)
        {
            BotSession session = Find(seq);

            if (session == null) return false;

            session.Reset();

            _nextEvaluateTime = SEnvir.Now;

            return true;
        }

        #endregion

        #region 自检（D4 技能补齐的验收手段）

        /// <summary>
        /// 调试用：把在线假人直接加到<b>指定</b>等级，跑一次 <see cref="BotSkills.Sync"/>，回报前后差异。
        /// <para>
        /// 为什么要作弊加经验：真实练到 7 级（法师火球）/13 级（道士火符）要几十分钟，
        /// 而「升级时是否补到技能、补到的技能能不能放出来」必须当轮验证，不能靠等。
        /// 只对假人生效，且不写库外的任何东西。
        /// </para>
        /// <para>
        /// 目标等级由调用方传入（页面弹窗输入，2026-11-14 改）。**非法值直接拒绝、不夹不猜** ——
        /// 原来「传 0 就默认夹到满级」正是「一点就满级」的根源，现在 0 会明确报错。
        /// </para>
        /// </summary>
        public static BotSkillCheckResult SkillCheck(int seq, int targetLevel)
        {
            BotSession session = Find(seq);
            PlayerObject player = session?.Connection?.Player;

            if (player == null) return new BotSkillCheckResult(false, 0, 0, 0, 0, 0, "假人不在线");

            // 目标等级必须落在 1 ~ Config.MaxLevel（2026-11-13 起 = 100）之间。
            // 不夹值：非法输入直接失败，避免运营误填把假人拉满。
            if (targetLevel < 1 || targetLevel > Config.MaxLevel)
            {
                return new BotSkillCheckResult(false, player.Level, player.Level, 0, 0, 0,
                    string.Format("目标等级 {0} 非法，必须在 1 ~ {1} 之间", targetLevel, Config.MaxLevel));
            }

            int levelBefore = player.Level;
            int magicBefore = BotSkills.KnownCount(player);

            int guard = 0;

            while (player.Level < targetLevel && guard++ < 100)
            {
                decimal need = player.MaxExperience - player.Experience;

                if (need <= 0) need = 1;

                player.GainExperience(need, false, int.MaxValue, rateEffected: false);
            }

            BotSkills.Sync(player);

            int magicAfter = BotSkills.KnownCount(player);

            // 关键技能：法师火球术（7 级）/ 道士灵魂火符（13 级）/
            // 战士刺杀剑术（19 级）/ 刺客出血（20 级）。没有就说明补技能没生效。
            MagicType key = BotSkills.KeyMagicOf(player.Class);

            bool hasKey = player.GetMagic(key, out MagicObject _);

            string detail = string.Format("目标 Lv{0}，等级 {1}→{2}，技能 {3}→{4}，{5} {6}",
                targetLevel, levelBefore, player.Level, magicBefore, magicAfter, key, hasKey ? "已学" : "未学");

            BotLog.Info(seq, "技能自检：" + detail);

            return new BotSkillCheckResult(true, levelBefore, player.Level, magicBefore, magicAfter, hasKey ? 1 : 0, detail);
        }

        #endregion

        private static string PhaseName(BotPhase phase)
        {
            switch (phase)
            {
                case BotPhase.Offline: return "离线";
                case BotPhase.Connecting: return "建连接";
                case BotPhase.WaitJoin: return "等待入列";
                case BotPhase.Logging: return "登录中";
                case BotPhase.Entering: return "进图中";
                case BotPhase.Online: return "在线";
                case BotPhase.Stopping: return "下线中";
                case BotPhase.Broken: return "故障";
                default: return phase.ToString();
            }
        }

        /// <summary>
        /// 行会显示文本（2026-11-22）：`行会名/职位`；没行会返回「无」。
        /// <para>
        /// 假人默认没有行会，只有被真人拉进去或运营手工加过才有 —— 所以「无」是常态，
        /// 不要为了显示好看而编造职位。
        /// </para>
        /// </summary>
        private static string BuildGuildText(CharacterInfo character)
        {
            GuildMemberInfo member = character?.GuildMember;

            string guildName = member?.Guild?.GuildName;

            if (string.IsNullOrWhiteSpace(guildName)) return "无";

            string rank = member.Rank;

            // 会长头衔由 AssignRanks 设置；万一还没轮到（新会刚建），
            // 用权限位兜底显示「会长」，避免显示成「行会名」光秃秃一个。
            if (string.IsNullOrWhiteSpace(rank))
            {
                rank = (member.Permission & GuildPermission.Leader) == GuildPermission.Leader
                    ? "会长"
                    : string.Empty;
            }

            return string.IsNullOrWhiteSpace(rank) ? guildName : guildName + "/" + rank;
        }

        /// <summary>
        /// 组队显示文本（2026-11-25）：`队长 6人` / `护卫 6人` / `队员 6人`；没队伍返回「无」。
        /// <para>
        /// <b>人数是队伍当前成员数</b>（含队长），不是编制目标 —— 队员掉线后会实时变小，
        /// 运营看到「队长 3人」就知道队伍正在散。
        /// </para>
        /// <para>
        /// 这里只读 <see cref="BotBrain.Team"/> / <see cref="BotTeam.Members"/> 的计数，
        /// 不碰引擎对象，跨线程安全（快照本身就在游戏线程重建）。
        /// </para>
        /// </summary>
        private static string BuildTeamText(BotBrain brain, out string detail)
        {
            detail = string.Empty;

            BotTeam team = brain?.Team;

            if (team == null) return "无";

            int count = team.Members.Count;

            string role;
            string roleFull;

            switch (brain.TeamRole)
            {
                case BotTeamRole.Leader:
                    role = "队长";
                    roleFull = "队长（决定全队去向）";
                    break;
                case BotTeamRole.Guard:
                    role = "护卫";
                    roleFull = "刺客护卫（只解围，不拉怪）";
                    break;
                case BotTeamRole.Healer:
                    role = "队员";
                    roleFull = "道士（治疗位）";
                    break;
                default:
                    role = "队员";
                    roleFull = "输出位";
                    break;
            }

            // P69①（2026-11-30）：**不能直接取 `Player.Name`**。
            // `PlayerObject.Name` 的实现是 `get { return Character.CharacterName; }`，
            // 停服时 `Character` 先被清空、主循环还在刷快照 → `Character.CharacterName` 直接 NRE。
            // 现场 2026-11-29 12:37:26（点「停止服务器」那一刻）：
            //   EnvirLoop → BotRoster.RebuildSnapshot → ToSnapshot → BuildTeamText → PlayerObject.get_Name
            // 先判 `Character` 是否还在，再取名字。
            string leaderName = "-";

            PlayerObject leaderPlayer = team.Leader?.Player;

            if (leaderPlayer?.Character != null)
                leaderName = leaderPlayer.Character.CharacterName ?? "-";

            detail = string.Format("队伍 T{0}｜{1} 人｜队长 {2}｜本人：{3}",
                team.Number, count, leaderName, roleFull);

            // 前缀 T{编号}（2026-11-25 用户要求）：列表里一眼看出哪几个假人是一队的 ——
            // 只显示「队员 6人」时，6 个不同队伍的人看起来完全一样。
            return string.Format("T{0}·{1} {2}人", team.Number, role, count);
        }

        private static string FormatDuration(TimeSpan span)
        {
            if (span.TotalSeconds < 0) return "-";

            if (span.TotalHours >= 1) return string.Format("{0:0}h{1:00}m", span.TotalHours, span.Minutes);
            if (span.TotalMinutes >= 1) return string.Format("{0:0}m{1:00}s", span.TotalMinutes, span.Seconds);

            return string.Format("{0:0}s", span.TotalSeconds);
        }

        /// <summary>
        /// 快照要跨线程读 <see cref="PlayerObject"/> 的字段，直接读会有撕裂风险。
        /// 这里在游戏线程内先把要用的值拷出来（快照本身就是游戏线程重建的，所以这层只是可读性包装）。
        /// </summary>
        private readonly struct PlayerObjectHolder
        {
            /// <summary>是否真的拿到了 <see cref="PlayerObject"/>（false = 离线/还在登录，其它字段都是退化值）。</summary>
            public bool HasPlayer { get; init; }

            public int Level { get; init; }
            public int ExpPercent { get; init; }
            public string MapName { get; init; }
            public int MapIndex { get; init; }
            public int X { get; init; }
            public int Y { get; init; }
            public int HealthPercent { get; init; }
            public int ManaPercent { get; init; }
            public int CurrentHealth { get; init; }
            public int MaxHealth { get; init; }
            public int CurrentMana { get; init; }
            public int MaxMana { get; init; }
            public int BagWeight { get; init; }
            public int MaxBagWeight { get; init; }
            public int UsedSlots { get; init; }
            public int SlotCount { get; init; }
            public int WorstDurabilityPercent { get; init; }
            public string WorstDurabilitySlot { get; init; }
            public long Gold { get; init; }
            public int MagicCount { get; init; }
            public int TownScrollCount { get; init; }
            public int RedPotions { get; init; }
            public int BluePotions { get; init; }

            public static PlayerObjectHolder From(BotSession session)
            {
                PlayerObject player = session.Connection?.Player;

                if (player == null)
                {
                    return new PlayerObjectHolder
                    {
                        Level = session.Character?.Level ?? 0,
                        MapName = "-",
                        HealthPercent = 0,
                        WorstDurabilityPercent = -1,
                    };
                }

                decimal maxExp = player.MaxExperience;
                int expPercent = maxExp > 0
                    ? (int)Math.Min(100m, Math.Floor(player.Experience * 100m / maxExp))
                    : 0;

                int maxMana = player.Stats[Stat.Mana];
                int manaPercent = maxMana > 0 ? player.CurrentMP * 100 / maxMana : 0;

                long gold = 0;

                var currency = player.Character?.Gold;

                if (currency != null) gold = currency.Amount;

                return new PlayerObjectHolder
                {
                    HasPlayer = true,
                    Level = player.Level,
                    ExpPercent = expPercent,
                    MapName = player.CurrentMap?.Info?.Description ?? "-",
                    MapIndex = player.CurrentMap?.Info?.Index ?? 0,
                    X = player.CurrentLocation.X,
                    Y = player.CurrentLocation.Y,
                    HealthPercent = BotPerception.HealthPercent(player),
                    ManaPercent = manaPercent,
                    CurrentHealth = player.CurrentHP,
                    MaxHealth = player.Stats[Stat.Health],
                    CurrentMana = player.CurrentMP,
                    MaxMana = maxMana,
                    BagWeight = player.BagWeight,
                    MaxBagWeight = player.Stats[Stat.BagWeight],
                    UsedSlots = BotPerception.UsedInventorySlots(player),
                    SlotCount = player.Inventory?.Length ?? 0,
                    WorstDurabilityPercent = WorstDurability(player, out string worstSlot),
                    WorstDurabilitySlot = worstSlot,
                    Gold = gold,
                    MagicCount = BotSkills.KnownCount(player),
                    TownScrollCount = BotActions.CountTownScroll(player),
                    RedPotions = BotActions.CountPotion(player, Stat.Health),
                    BluePotions = BotActions.CountPotion(player, Stat.Mana),
                };
            }

            /// <summary>
            /// 全身装备里最差的那件还剩百分之多少持久，顺带带出槽位名。
            /// <para>
            /// 只统计**有耐久概念**的装备（<c>Info.Durability &gt; 0</c>）：戒指/项链这类
            /// 本来就不掉持久的，按 100% 算会把「武器快碎了」这种信息淹掉。
            /// 身上一件装备都没有时返回 <c>-1</c>，让页面显示 <c>—</c> 而不是 0%（0% 看起来像全碎了）。
            /// </para>
            /// </summary>
            private static int WorstDurability(PlayerObject player, out string slot)
            {
                slot = string.Empty;

                UserItem[] equipment = player.Equipment;

                if (equipment == null) return -1;

                int worst = -1;

                for (int i = 0; i < equipment.Length; i++)
                {
                    UserItem item = equipment[i];

                    if (item?.Info == null) continue;
                    if (item.Info.Durability <= 0) continue;

                    int max = item.MaxDurability > 0 ? item.MaxDurability : item.Info.Durability;

                    if (max <= 0) continue;

                    int percent = (int)Math.Min(100L, item.CurrentDurability * 100L / max);

                    if (worst >= 0 && percent >= worst) continue;

                    worst = percent;
                    slot = ((EquipmentSlot)i).ToString();
                }

                return worst;
            }
        }
    }
}
