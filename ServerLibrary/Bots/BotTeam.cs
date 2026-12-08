using Library;
using Library.SystemModels;
using Server.DBModels;
using Server.Envir;
using Server.Models;
using System;
using System.Collections.Generic;

namespace Server.Bots
{
    /// <summary>队内角色（组队协同，2026-11-25）。</summary>
    public enum BotTeamRole
    {
        /// <summary>队长：唯一允许自主决定去向（跨图 / 回城 / 卖货）的人。</summary>
        Leader = 0,
        /// <summary>道士：治疗与辅助（P4 才会真正用上，P0 只占位）。</summary>
        Healer = 1,
        /// <summary>输出：法师 / 道士 / 无护卫位的刺客。</summary>
        Dps = 2,
        /// <summary>刺客护卫（P3）：只解围，不拉怪、不追远。</summary>
        Guard = 3,
    }

    /// <summary>队伍阶段（组队协同 v2 状态机，2026-11-25）。</summary>
    public enum BotTeamPhase
    {
        /// <summary>招人中（队长已定，正在邀请队员）。</summary>
        Forming = 0,
        /// <summary>集合中：等队员回城补给后靠近队长（≤ 集合半径）。</summary>
        Assembling = 1,
        /// <summary>带队出发：前往目标图，途中点名等待。</summary>
        Traveling = 2,
        /// <summary>目标图战斗：拉怪 / 集火 / 治疗 / 护卫。</summary>
        Fighting = 3,
        /// <summary>全队补给中（队长触发）。</summary>
        Restocking = 4,
    }

    /// <summary>
    /// 一个假人队伍（组队协同 P0，2026-11-25）。
    /// <para>
    /// <b>为什么不用 Dictionary 按队长索引</b>：全服假人 100 上下、队伍不到 20 支，
    /// 每帧最多查一次「我在哪个队」——直接在 <see cref="BotBrain"/> 上挂引用是 O(1)，
    /// 而维护字典要在队长换人/掉线时同步，反而是多一处会不同步的状态。
    /// </para>
    /// <para>
    /// <b>生命周期</b>：编队器创建 → <see cref="BotSocial"/> 每 45 秒 <see cref="Sweep"/> 一次，
    /// 队长掉线/死亡/离队即解散。队伍解散只清引用，**不动组队协议**（引擎那边由 GroupLeave 自然处理）。
    /// </para>
    /// </summary>
    public sealed class BotTeam
    {
        /// <summary>当前所有队伍（Sweep 会清失效项，数量很小，直接 List）。</summary>
        public static readonly List<BotTeam> All = new List<BotTeam>();

        /// <summary>队长（唯一决策者）。</summary>
        public BotBrain Leader { get; private set; }

        /// <summary>全部成员，<b>含队长</b>。</summary>
        public readonly List<BotBrain> Members = new List<BotBrain>();

        /// <summary>
        /// 集合图（P117，2026-12-02 用户定案）：全队回城后**离 <see cref="DestinationMap"/> 最近**的那张图。
        /// <para>
        /// 现场：原来集合点是「队长当前图」，队长在哪全队就往哪集合 ——
        /// 队长可能在离刷怪目的地最远的角落，全队白跑一趟。
        /// </para>
        /// <para>算法规格见 <see cref="ResolveAssembleMap"/>。</para>
        /// </summary>
        public MapInfo AssembleMap { get; set; }

        /// <summary>集合图算好的时刻（5 分钟内不重算，避免每次集合都跑一遍 BFS）。</summary>
        public DateTime AssembleMapAt { get; set; }

        /// <summary>
        /// 组队选点诊断钩子的下次打印时刻（P121，2026-12-02 用户要求）。
        /// <para>
        /// 每队 60 秒一条，打印「目标图刷怪区数量 + 每个区的包围盒 + 本次选中的点 + 该点 8 格怪数」，
        /// 用来确认「刷怪区是否分散在全图」。**验证完就删掉这个钩子**。
        /// </para>
        /// </summary>
        public DateTime NextAdvanceProbeAt { get; set; }

        /// <summary>
        /// 集合流程「去集合图」的起始时刻（P132-①，2026-12-03 用户定案）：
        /// 5 分钟没到 → 队员退队自己单刷。
        /// </summary>
        public DateTime AssembleTravelSince { get; set; }

        /// <summary>下次允许补人的时刻（P132-②，30 秒节流）。</summary>
        public DateTime NextRecruitAt { get; set; }

        /// <summary>「队伍补给快照」的下次打印时刻（P148 诊断，60 秒节流，验证完删）。</summary>
        public DateTime NextMemberSupplyProbeAt { get; set; }


        public DateTime CreatedAt { get; private set; }

        /// <summary>
        /// 队伍编号（2026-11-25）：后台列表用它区分「哪几个假人是一队的」。
        /// <para>
        /// 全局递增、解散不回收 —— 回收会让「T3」在不同时间指不同队伍，排查日志时反而更乱。
        /// 进程重启后从 1 重新开始。
        /// </para>
        /// </summary>
        public int Number { get; private set; }

        private static int _nextNumber;

        /// <summary>
        /// 是否已完成「集合」（2026-11-25 用户方案：安全区组队 → 队员回城集合 → 队长再带队出发）。
        /// <para>
        /// 未集合时队长只在安全区等待，不带队 —— 否则队长一出发，队员还在别的图/城里，
        /// 就会出现「队员掉队、各自在其他地图刷怪」的现场问题。
        /// </para>
        /// </summary>
        public bool Assembled { get; private set; }

        /// <summary>当前阶段（v2 状态机，2026-11-25）。</summary>
        public BotTeamPhase Phase { get; private set; } = BotTeamPhase.Forming;

        /// <summary>切阶段（同时打一条 Debug，便于事后按阶段复盘）。</summary>
        public void SetPhase(BotTeamPhase phase)
        {
            if (Phase == phase) return;

            Phase = phase;
        }

        /// <summary>集合截止时间：到点还没齐就带着已到的人出发（不能无限等）。</summary>
        public DateTime AssembleDeadline { get; set; }

        /// <summary>
        /// 中途补给的冷却时刻（P149，2026-12-05 用户定案 10 分钟）。
        /// <para>
        /// 触发时设一次、补给完成（<see cref="MarkAssembled"/>）再设一次 —— 双保险，
        /// 防止「补给完刚出发就再次触发 → 回城 → 补给」的循环。
        /// </para>
        /// </summary>
        public DateTime NextMidRestockAt { get; set; }

        /// <summary>中途补给的检测节流（30 秒，避免每帧遍历成员）。</summary>
        public DateTime NextMidRestockCheckAt { get; set; }

        /// <summary>队伍最小等级缓存（P158，2026-12-08 性能优化）。</summary>
        private int _cachedMinLevel;

        /// <summary>缓存的下次刷新时刻（30 秒）。</summary>
        private DateTime _cachedMinLevelAt;

        /// <summary>
        /// 队伍最小等级（**30 秒缓存**，P158 性能优化）。
        /// <para>
        /// 原来 `BotPerception.GetTeamMinLevel` 每次都遍历全队，而它在
        /// `FindNearestLoot` 的**每个物品**上都会被调（102 假人 × 30 物品 × 6 人
        /// ≈ 110 万次/秒）→ 168 个假人就 87% CPU。等级变化以分钟计，30 秒缓存足够。
        /// </para>
        /// </summary>
        public int GetMinLevel()
        {
            if (SEnvir.Now < _cachedMinLevelAt) return _cachedMinLevel;

            _cachedMinLevelAt = SEnvir.Now.AddSeconds(30);

            int min = int.MaxValue;

            for (int i = 0; i < Members.Count; i++)
            {
                PlayerObject p = Members[i]?.Player;

                if (p?.Character == null) continue;

                if (p.Level < min) min = p.Level;
            }

            _cachedMinLevel = min == int.MaxValue ? 0 : min;

            return _cachedMinLevel;
        }

        /// <summary>
        /// 「本次集合是中途补给引起的」标记（P151，2026-12-05）。
        /// <para>
        /// 为 true 时 <see cref="MarkAssembled"/> 跳过 `RepickDestinationForLevels` ——
        /// 补给完继续打**原来的目的地**，不要随机换一张图让全队白跑。
        /// </para>
        /// </summary>
        public bool MidRestockPending { get; set; }

        /// <summary>
        /// 撤销「已集合」（P149 中途补给用）。
        /// <para>
        /// 清 `Assembled` + 全队 `TeamReady`，让 `ProcessTeamAssemble` 重新跑一遍
        /// （回收 → 修理 → 补给 → 等待）。
        /// </para>
        /// <para>
        /// <b>不清 `AssembleMap`</b>：全队刚烧卷回城，保留上次的集合图能让所有人回同一个城；
        /// 清掉会触发 `ResolveAssembleMap` 按 BindPoint 重算，成员绑定城分散时会跨城。
        /// </para>
        /// </summary>
        public void MarkUnassembled()
        {
            Assembled = false;
            SetPhase(BotTeamPhase.Assembling);

            // P150（2026-12-05 生产实测，**关键修复**）：**必须重置集合截止时间**。
            //
            // 现场（BOT#28，12:35:28）：
            //   队伍中途补给：触发（计荷 卷0），全队回城
            //   组队选图：Lv45~49 → 随机选中 祖玛神殿4层[36]（原 祖玛神殿2层）
            //   [TEAM-ASSEMBLE] 集合超时（300 秒），就绪 0/6 人（自己未就绪），先出发   ← ★ 立即又出发
            //   带队前往 祖玛神殿4层[36]
            //
            // 根因：`AssembleDeadline` 还是**上一个集合周期留下的过期时间** →
            // `ProcessTeamLead` 的 `if (Now >= AssembleDeadline)` 立即命中 → `MarkAssembled()` →
            // `Assembled` 又变 true → 全队**根本没回城**（10 分钟后又触发同一条）。
            //
            // 现在：重置为「现在 + 5 分钟」，给全队足够时间回城 + 卖货 + 修理 + 补给。
            AssembleDeadline = SEnvir.Now.AddMinutes(5);

            // P151：标记「本次集合是中途补给引起的」→ MarkAssembled 跳过重选目的地
            MidRestockPending = true;

            for (int i = 0; i < Members.Count; i++)
            {
                BotBrain m = Members[i];

                if (m == null) continue;

                m.ResetTeamAssemble();
            }

            AssembleMapAt = SEnvir.Now;      // 只重置计时，保留 AssembleMap
        }

        /// <summary>标记集合完成（人齐 / 超时强制）。</summary>
        public void MarkAssembled(bool repickDestination = true)
        {
            Assembled = true;
            SetPhase(BotTeamPhase.Traveling);

            // P149：补给完成 → 从「现在」起算 10 分钟再允许中途补给（用户定案「补给后重置冷却」）
            NextMidRestockAt = SEnvir.Now.AddMinutes(10);

            // P151：中途补给引起的集合，不重选目的地（继续打原来那张图）
            if (MidRestockPending)
                repickDestination = false;

            MidRestockPending = false;

            NoteAssembled();

            // 2026-11-28 用户定案：**集合完成时按「建议刷怪等级」随机挑目标图**。
            // 构造时只有队长、拿不到全员等级，所以放到这里（全员已就绪）再挑一次。
            if (repickDestination)
                RepickDestinationForLevels();
        }

        /// <summary>
        /// 按「建议刷怪等级」从 <see cref="Config.BotTeamMaps"/> 里**随机**挑一张合适的图。
        /// <para>
        /// 判据（与 <c>BotHuntMapPlanner</c> 同口径，2026-11-28 用户定案）：
        /// <list type="bullet">
        /// <item>跳过 <see cref="Config.BotAvoidMaps"/> 黑名单图；</item>
        /// <item>图的等级取「非 BOSS 怪的最高等级」M；</item>
        /// <item>**全队每个成员**的等级都要落在建议区间 <c>[M-k, M+8]</c> 内
        ///（k = 4/2/1，按等级分档），并且 ≥ 图的 <c>MinimumLevel</c>；</item>
        /// <item>满足条件的图里**随机**挑一张，队伍重组后会重新随机。</item>
        /// </list>
        /// </para>
        /// <para>没有任何图满足 → 保持原目标图不变（不让队伍因此停摆）。</para>
        /// </summary>
        private void RepickDestinationForLevels()
        {
            HashSet<int> indexes = BotOptions.ParseIndexes(Config.BotTeamMaps);

            if (indexes.Count == 0) return;

            int minLevel = int.MaxValue;
            int maxLevel = 0;

            foreach (BotBrain member in Members)
            {
                PlayerObject player = member?.Player;

                if (player?.Character == null) continue;

                if (player.Level < minLevel) minLevel = player.Level;
                if (player.Level > maxLevel) maxLevel = player.Level;
            }

            if (maxLevel <= 0) return;

            List<MapInfo> candidates = new List<MapInfo>();

            foreach (int index in indexes)
            {
                if (BotMapBlacklist.Contains(index)) continue;

                MapInfo map = FindMapInfo(index);

                if (map == null) continue;

                int monsterLevel = MaxNonBossMonsterLevel(map);

                if (monsterLevel <= 0) continue;

                if (minLevel < map.MinimumLevel) continue;

                SuggestedLevelRange(monsterLevel, out int low, out int high);

                // 全队都要打得动：最低等级不低于下界，最高等级不高于上界。
                if (minLevel < low || maxLevel > high) continue;

                candidates.Add(map);
            }

            if (candidates.Count == 0)
            {
                BotLog.Debug(Leader.Profile.Seq, string.Format(
                    "组队选图：{0} 里没有适配 Lv{1}~{2} 的图，保持 {3}",
                    Config.BotTeamMaps, minLevel, maxLevel, DestinationMap?.Description ?? "（无）"));

                return;
            }

            MapInfo picked = candidates[SEnvir.Random.Next(candidates.Count)];

            if (picked == DestinationMap) return;

            MapInfo previous = DestinationMap;

            DestinationMap = picked;
            FallbackApplied = false;

            BotLog.Info(Leader.Profile.Seq, string.Format(
                "组队选图：Lv{0}~{1} → 随机选中 {2}[{3}]（候选 {4} 张，原 {5}）",
                minLevel, maxLevel, picked.Description, picked.Index, candidates.Count,
                previous?.Description ?? "（无）"));
        }

        /// <summary>按地图 Index 找 <see cref="MapInfo"/>。</summary>
        private static MapInfo FindMapInfo(int index)
        {
            if (SEnvir.MapInfoList?.Binding == null) return null;

            foreach (MapInfo map in SEnvir.MapInfoList.Binding)
                if (map != null && map.Index == index) return map;

            return null;
        }

        /// <summary>这张图「非 BOSS 怪」的最高等级；没有刷怪区返回 0。</summary>
        private static int MaxNonBossMonsterLevel(MapInfo map)
        {
            if (SEnvir.RespawnInfoList?.Binding == null) return 0;

            int max = 0;

            foreach (RespawnInfo respawn in SEnvir.RespawnInfoList.Binding)
            {
                if (respawn?.Monster == null || respawn.Monster.IsBoss) continue;
                if (respawn.Region?.Map != map) continue;

                if (respawn.Monster.Level > max) max = respawn.Monster.Level;
            }

            return max;
        }

        /// <summary>
        /// 怪等级 M 对应的「建议假人等级」区间（与 BotHuntMapPlanner 同口径，上界组队放宽）。
        /// <para>
        /// 下界与单刷一致（怪等级 ≥ 自身 − 8 才算「打得动」）；
        /// **上界从 +8 放宽到 +12**（2026-11-28 用户定案）——
        /// 现场 30~39 级的队伍因为「39 级超出 30 级怪的上界 38」而没有候选图，
        /// 只能退回 18 级怪的比奇洞穴（对 39 级几乎零经验）。
        /// 组队场景下高等级队员打稍低级的怪只是经验少一点，不会死，放宽更实用。
        /// </para>
        /// </summary>
        private static void SuggestedLevelRange(int monsterLevel, out int low, out int high)
        {
            high = Math.Min(Globals.MaxExperienceLevel, monsterLevel + 12);

            low = 1;

            for (int level = 1; level <= Globals.MaxExperienceLevel; level++)
            {
                int above = level <= 10 ? 4 : level <= 20 ? 2 : 1;

                if (monsterLevel <= level + above && monsterLevel >= level - 8)
                {
                    low = level;
                    return;
                }
            }
        }

        /// <summary>
        /// 重新进入集合（2026-11-25 v2）：队长到达目标图后要等队员到齐才开打，
        /// 或者补给完回城后重新集合。
        /// <para>
        /// P124（2026-12-02 钩子实测）：**必须设超时**。
        /// 原来设 `MaxValue`（用户定案「不设时间超时」），靠 <see cref="TrackProgress"/> 摘卡死队员 ——
        /// 但 `TrackProgress` **只检查跨图成员**（`if (player.CurrentMap != leader.CurrentMap)`），
        /// 同图卡住的摘不掉 → 现场 10 队 43 分钟一次都没出发（补给完成 54 次、集合完成 0 次）。
        /// </para>
        /// </summary>
        public void MarkAssembling()
        {
            Assembled = false;

            // 和 Create() 同口径：至少 3 分钟，默认取配置的 BotTeamAssembleTimeoutSeconds（300 秒）
            AssembleDeadline = SEnvir.Now.AddSeconds(Math.Max(180, Config.BotTeamAssembleTimeoutSeconds));

            SetPhase(BotTeamPhase.Assembling);
        }

        #region 统计钩子（2026-11-25，供日志汇总算指标）

        /// <summary>队伍创建时的击杀/死亡基线（汇总时算增量）。</summary>
        private int _baseKills;
        private int _baseDeaths;

        /// <summary>集合耗时（秒，从组队成功到 MarkAssembled；0 = 还没集合完）。</summary>
        public int StatAssembleSeconds { get; private set; }

        /// <summary>队长点名等待次数（>行进半径）。</summary>
        public int StatMarchWaits { get; set; }

        /// <summary>点名等待累计秒数。</summary>
        public int StatMarchWaitSeconds { get; set; }

        /// <summary>远程「等战士出手」的次数。</summary>
        public int StatEngageWaits { get; set; }

        /// <summary>3 秒兜底自动开火次数（战士一直没出手）。</summary>
        public int StatEngageFallbacks { get; set; }

        /// <summary>远程对集火目标的攻击次数。</summary>
        public int StatFocusHits { get; set; }

        /// <summary>道士成功治疗次数。</summary>
        public int StatHeals { get; set; }

        /// <summary>刺客接单次数。</summary>
        public int StatGuards { get; set; }

        /// <summary>队员被摘出（死亡/掉队/掉线）次数。</summary>
        public int StatDetaches { get; set; }

        /// <summary>上一次打周期汇总的时间。</summary>
        private DateTime _nextReport;

        /// <summary>记录集合耗时（队长调）。</summary>
        public void NoteAssembled()
        {
            if (StatAssembleSeconds > 0) return;

            StatAssembleSeconds = Math.Max(0, (int)(SEnvir.Now - CreatedAt).TotalSeconds);
        }

        /// <summary>队伍当前击杀/死亡（各成员累计值求和，再减创建时基线）。</summary>
        public void SumKillsDeaths(out int kills, out int deaths)
        {
            int totalKills = 0;
            int totalDeaths = 0;

            for (int i = 0; i < Members.Count; i++)
            {
                BotBrain member = Members[i];

                if (member == null) continue;

                totalKills += member.Kills;
                totalDeaths += member.Deaths;
            }

            kills = Math.Max(0, totalKills - _baseKills);
            deaths = Math.Max(0, totalDeaths - _baseDeaths);
        }

        /// <summary>
        /// 周期汇总（每 10 分钟一行，2026-11-25 用户要求「日志能直接算指标」）。
        /// <para>
        /// 一行包含队伍全部可量化指标：阶段 / 人数 / 集合耗时 / 点名等待 / 集火 / 开火等待 /
        /// 治疗 / 护卫 / 击杀 / 死亡 / 减员。运维和自动化都只 grep <c>[TEAM]</c> 即可。
        /// </para>
        /// </summary>
        public void ReportIfDue()
        {
            if (SEnvir.Now < _nextReport) return;

            _nextReport = SEnvir.Now.AddMinutes(10);

            PlayerObject leader = Leader?.Player;

            if (leader == null) return;

            SumKillsDeaths(out int kills, out int deaths);

            int maxDistance = MaxMemberDistance();

            BotLog.Info(Leader.Profile.Seq, string.Format(
                "[TEAM] T{0} 阶段={1} 人数={2}/{3} 队长={4}({5}) 图={6} 集合={7}s 点名={8}次/{9}s " +
                "集火={10} 开火等待={11} 兜底={12} 治疗={13} 护卫={14} 击杀={15} 死亡={16} 减员={17} 最远={18}",
                Number, Phase, Members.Count, Math.Max(2, Config.BotTeamSize),
                leader.Name, leader.Level,
                leader.CurrentMap?.Info?.Description ?? "-",
                StatAssembleSeconds,
                StatMarchWaits, StatMarchWaitSeconds,
                StatFocusHits, StatEngageWaits, StatEngageFallbacks,
                StatHeals, StatGuards, kills, deaths, StatDetaches,
                maxDistance == int.MaxValue ? -1 : maxDistance));
        }

        #endregion

        #region 战斗协同信号（2026-11-25 v2）

        /// <summary>
        /// 战士是否已经出手（远程只有在这个为 true 时才开火）。
        /// <para>用户定案：战士先动手、远程才远程攻击；战士 3 秒不出手则远程自动开火兜底。</para>
        /// </summary>
        public bool Engaged { get; private set; }

        /// <summary>战士锁定的集火目标（全队只打这一只）。</summary>
        public MonsterObject FocusTarget { get; private set; }

        /// <summary>当前集火目标的锁定时间（3 秒兜底判据）。</summary>
        public DateTime FocusSince { get; private set; }

        /// <summary>换集火目标（战士调用）。目标死了要立刻换，不要等下一轮。</summary>
        public void SetFocus(MonsterObject target)
        {
            if (ReferenceEquals(FocusTarget, target)) return;

            FocusTarget = target;
            FocusSince = SEnvir.Now;
            Engaged = false;   // 换了目标要重新等战士出手
        }

        /// <summary>战士出手了（远程可以开火）。</summary>
        public void MarkEngaged()
        {
            if (Engaged) return;

            Engaged = true;
        }

        /// <summary>清空战斗信号（脱战 / 换图 / 全队回城时调用）。</summary>
        public void ResetCombat()
        {
            Engaged = false;
            FocusTarget = null;
            FocusSince = default;
        }

        #endregion

        /// <summary>队长带队的失败次数（2026-11-25 P0-3：连续失败 3 次退化为备选图）。</summary>
        public int StatLeadFailures { get; set; }

        /// <summary>
        /// 本次 Travel 的启动时间（2026-11-26 P0-9）：超过 3 分钟还没到目标图 → 记一次失败。
        /// <para>
        /// 原来统计的是「TryTravelToHuntMap 返回 false」（启动失败），但实际是
        /// **启动成功、走到一半卡住**（副本图 A* 进去后路径失效）→ 计数永远清零 → 永不退化。
        /// </para>
        /// </summary>
        public DateTime TravelStartedAt { get; set; }

        /// <summary>
        /// 首次尝试去目标图的时间（2026-11-26 P0-9 修正）。
        /// <para>
        /// 原来用 <see cref="TravelStartedAt"/>（每次启动重置）：队长每次启动后立刻被点名打断、
        /// State 变 Idle，Travel 分支根本不执行 → 永不超时 → 永不退化 155（连续两轮实测）。
        /// 改成「首次尝试至今多久」，只要 5 分钟没到就记一次失败，与状态无关。
        /// </para>
        /// </summary>
        public DateTime DestinationAttemptSince { get; set; }

        /// <summary>
        /// 队长上次所在的图（2026-11-26 用户定案「每次过图后都要等齐」）。
        /// <para>队长换图 → 置 <see cref="WaitingAfterMapChange"/>，等全员同图且 ≤集合半径 才解除。</para>
        /// </summary>
        public MapInfo LastLeaderMap { get; set; }

        /// <summary>是否正在「过图后等待队友到齐」。</summary>
        public bool WaitingAfterMapChange { get; set; }

        /// <summary>过图等待的起始时间（M2：超过 <see cref="Config.BotTeamRegroupWaitTimeoutSeconds"/> 强制解除）。</summary>
        public DateTime WaitingSince { get; set; }

        /// <summary>到达目标图后「等全员进 18 格」的起始时间（D-4：同样带超时出口）。</summary>
        public DateTime ArriveWaitSince { get; set; }

        /// <summary>点名等待的开始时间（2026-11-26 P0-10：算真实等待时长，不按帧数）。</summary>
        public DateTime MarchWaitStartedAt { get; set; }

        /// <summary>是否已退化到备选目标图。</summary>
        public bool FallbackApplied { get; private set; }

        /// <summary>
        /// 退化到备选目标图（2026-11-25 P0-3）。
        /// <para>
        /// 生产实测：石刻墓穴 2 层（156）是**副本图**，六合石无直达、A* 进去后路径失效
        /// （`停在 石刻墓穴1层 [D701]，距终点 295 格`），队长反复重试一小时到不了 → 击杀 0。
        /// 连续失败 3 次后退化为 1 层（155）—— 先保证队伍能到能打，2 层的问题单独攻。
        /// </para>
        /// </summary>
        public bool ApplyFallback()
        {
            if (FallbackApplied || DestinationMap == null) return false;

            MapInfo fallback = ResolveFallbackMap(DestinationMap);

            if (fallback == null || fallback == DestinationMap) return false;

            FallbackApplied = true;

            MapInfo previous = DestinationMap;

            DestinationMap = fallback;

            BotLog.Info(Leader?.Profile.Seq ?? 0, string.Format(
                "T{0} 带队去 {1} 连续失败 3 次，退化为 {2}（先保证队伍能到能打）",
                Number, previous.Description, fallback.Description));

            return true;
        }

        /// <summary>
        /// 备选目标图：取 <see cref="Config.BotTeamMaps"/> 的**第二个**索引；
        /// 只配了一个就退到「第一个索引 − 1」（156 → 155，即同系列上一层）。
        /// </summary>
        public static MapInfo ResolveFallbackMap(MapInfo primary)
        {
            if (primary == null) return null;

            string raw = Config.BotTeamMaps ?? string.Empty;

            string[] parts = raw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);

            int fallbackIndex = -1;

            if (parts.Length >= 2 && int.TryParse(parts[1], out int second))
            {
                fallbackIndex = second;
            }
            else if (parts.Length >= 1 && int.TryParse(parts[0], out int first))
            {
                fallbackIndex = first - 1;
            }

            if (fallbackIndex <= 0) return null;

            foreach (MapInfo map in SEnvir.MapInfoList.Binding)
            {
                if (map.Index == fallbackIndex) return map;
            }

            return null;
        }

        /// <summary>
        /// 队长最近一次规划的传送路线（2026-11-26 用户要求「队员跟队长同路径」）。
        /// <para>
        /// 现场：队员各自用 `DestinationMap` 独立规划 → 6 个人从比奇城各跑各的 A\*。
        /// 现在队长规划成功后把路线写进队伍，**起点相同的队员直接复用**，不再自己算。
        /// </para>
        /// </summary>
        public List<int> LeaderHops { get; } = new List<int>();

        /// <summary>队长规划这条路线时所在的图（队员必须同起点才能复用）。</summary>
        public MapInfo LeaderRouteFrom { get; set; }

        /// <summary>这条路线要去的最终图（门户城或目标图）。</summary>
        public MapInfo LeaderDestination { get; set; }

        /// <summary>路线生成时间（超过 5 分钟视为过期）。</summary>
        public DateTime LeaderRouteAt { get; set; }

        /// <summary>队长规划成功后同步路线给全队（2026-11-26）。</summary>
        public void SetLeaderRoute(MapInfo from, MapInfo destination, List<int> hops)
        {
            LeaderRouteFrom = from;
            LeaderDestination = destination;
            LeaderRouteAt = SEnvir.Now;

            LeaderHops.Clear();

            if (hops != null) LeaderHops.AddRange(hops);
        }

        /// <summary>取一条可复用的队长路线（起点匹配 + 未过期），没有返回 false。</summary>
        /// <para>
        /// <paramref name="hops"/> 可以为空（2026-11-26 A 项）：队长走 **A\* 跨图**时没有中转城，
        /// 只同步 destination —— 队员拿到它就能自己 A\* 跟上。
        /// </para>
        public bool TryGetLeaderRoute(MapInfo from, out MapInfo destination, out List<int> hops)
        {
            destination = null;
            hops = null;

            if (LeaderDestination == null || LeaderRouteFrom == null) return false;

            if (from == null || LeaderRouteFrom != from) return false;

            if (SEnvir.Now - LeaderRouteAt > TimeSpan.FromMinutes(5)) return false;

            destination = LeaderDestination;
            hops = new List<int>(LeaderHops);

            return true;
        }

        /// <summary>
        /// 最远队员的描述（诊断用，2026-11-26）：名字 + 同图距离 或 跨图目标。
        /// <para>
        /// 用于区分两种「掉队」：**跨图路上**（正常，队长停下也帮不上）vs **同图卡住**（要查卡在哪）。
        /// 之前只有「等掉队队员（>35 格）」一句，无法判断是哪种。
        /// </para>
        /// </summary>
        public string DescribeFarthestMember()
        {
            PlayerObject leader = Leader?.Player;

            if (leader?.CurrentMap == null) return "-";

            string result = "-";
            int max = -1;

            for (int i = 0; i < Members.Count; i++)
            {
                PlayerObject member = Members[i]?.Player;

                if (member == null || member.Node == null) continue;

                bool sameMap = member.CurrentMap == leader.CurrentMap;

                int distance = sameMap
                    ? BotNavigator.Distance(member.CurrentLocation, leader.CurrentLocation)
                    : int.MaxValue;

                if (distance <= max) continue;

                max = distance;

                result = sameMap
                    ? string.Format("{0}(同图 {1} 格)", member.Name, distance)
                    : string.Format("{0}(跨图→{1})", member.Name,
                        member.CurrentMap?.Info?.Description ?? "?");
            }

            return result;
        }

        /// <summary>最远队员与队长的距离（格）；有成员不在同图时返回 <see cref="int.MaxValue"/>。</summary>
        public int MaxMemberDistance()
        {
            PlayerObject leader = Leader?.Player;

            if (leader == null || leader.CurrentMap == null) return 0;

            int max = 0;

            for (int i = 0; i < Members.Count; i++)
            {
                PlayerObject member = Members[i]?.Player;

                if (member == null || member.Node == null) continue;
                if (member.CurrentMap != leader.CurrentMap) return int.MaxValue;

                int distance = BotNavigator.Distance(member.CurrentLocation, leader.CurrentLocation);

                if (distance > max) max = distance;
            }

            return max;
        }

        /// <summary>
        /// 所有成员是否都在队长周围 <paramref name="radius"/> 格内（且同图）。
        /// <para>
        /// <paramref name="requireSafeZone"/>=true 时还要求全员在**安全区**内（2026-11-26 用户定案 A）：
        /// 集合必须在安全区完成，否则队员站在城墙外（25 格内但会刷怪），出发第一步就被各个击破。
        /// 过图后等待不传这个参数（洞穴图没有安全区）。
        /// </para>
        /// </summary>
        /// <summary>
        /// 诊断用（P42①，2026-11-29）：列出「为什么还没到齐」——每个不合格的队员一行。
        /// <para>
        /// `AllMembersNear` 只返回 true/false，队长干等时日志里什么都看不到，
        /// 现场 T1 因此卡了 14 分钟还查不出是谁、在哪张图、差多少格。
        /// </para>
        /// </summary>
        public string DescribeMembersNotNear(int radius, MapInfo acceptMap = null)
        {
            PlayerObject leader = Leader?.Player;

            if (leader?.CurrentMap == null) return "队长当前地图为空";

            List<string> parts = new List<string>();

            foreach (BotBrain memberBrain in Members)
            {
                PlayerObject member = memberBrain?.Player;

                if (ReferenceEquals(memberBrain, Leader)) continue;

                if (member == null || member.Node == null)
                {
                    parts.Add(string.Format("#{0}=离线/Node空", memberBrain?.Profile?.Seq ?? -1));
                    continue;
                }

                if (member.CurrentMap == null)
                {
                    parts.Add(string.Format("{0}=地图空", member.Name));
                    continue;
                }

                bool sameMap = member.CurrentMap == leader.CurrentMap
                               || (acceptMap != null && member.CurrentMap.Info == acceptMap);

                if (!sameMap)
                {
                    parts.Add(string.Format("{0} 在 {1}（不同图）",
                        member.Name, member.CurrentMap.Info?.Description ?? "?"));
                    continue;
                }

                int distance = BotNavigator.Distance(member.CurrentLocation, leader.CurrentLocation);

                if (distance > radius)
                    parts.Add(string.Format("{0} 在 {1}（距离 {2} 格 > {3}）",
                        member.Name, member.CurrentMap.Info?.Description ?? "?", distance, radius));
            }

            return parts.Count == 0 ? "（都合格，判定异常）" : string.Join("；", parts);
        }

        public bool AllMembersNear(int radius, bool requireSafeZone = false, bool ignoreDistance = false,
            bool requireNotRestocking = false, MapInfo acceptMap = null)
        {
            PlayerObject leader = Leader?.Player;

            if (leader == null || leader.CurrentMap == null) return false;

            if (requireSafeZone && !BotPerception.InSafeZone(leader)) return false;

            if (requireNotRestocking && IsRestocking(Leader)) return false;

            for (int i = 0; i < Members.Count; i++)
            {
                BotBrain memberBrain = Members[i];
                PlayerObject member = memberBrain?.Player;

                if (member == null || member.Node == null) return false;

                // M2（2026-11-26）：**acceptMap** —— 队员已经在终点图也算「到齐」。
                // 队长走 A\* 逐图推进、在中间图等「全员同图」，队员却走传送直达 DestinationMap →
                // 只认队长图时永远等不到，且 TrackProgress 对跨图成员清记录 → 永不摘人 → 死锁。
                bool sameMap = member.CurrentMap == leader.CurrentMap
                               || (acceptMap != null && member.CurrentMap?.Info == acceptMap);

                if (!sameMap) return false;

                // 不同图（但已到 acceptMap）的成员不参与距离/安全区判定 —— 坐标不在同一张图上。
                if (member.CurrentMap != leader.CurrentMap) continue;

                // ignoreDistance（2026-11-26 用户定案 B′）：集合超时后只要求同图，
                // 不再要求走拢 —— 有人被怪挡死 / 挤不进安全区时，至少让队伍能出发。
                if (!ignoreDistance
                    && BotNavigator.Distance(member.CurrentLocation, leader.CurrentLocation) > radius)
                    return false;

                if (requireSafeZone && !BotPerception.InSafeZone(member)) return false;

                // B（2026-11-26 用户要求）：**集合期间等全员补给完成**。
                // 没补给的队员被拉进队 → 半路药尽 → 单独返回 → 一个人走不到 2 层。
                if (requireNotRestocking && IsRestocking(memberBrain)) return false;
            }

            return true;
        }

        /// <summary>
        /// 全部成员是否都已「补给完成并在安全区等待」（2026-11-27 用户定案）。
        /// <para>
        /// 集合完成的判据从「距离 ≤40 格」改成「**6 个人都上报就绪**」：
        /// 没补给的队员带出去也是半路药尽、单独返回，一个人走不到 2 层。
        /// </para>
        /// </summary>
        public bool AllMembersReady()
        {
            for (int i = 0; i < Members.Count; i++)
            {
                BotBrain m = Members[i];

                if (m == null || !m.TeamReady) return false;
            }

            return Members.Count > 0;
        }

        /// <summary>已就绪人数（日志用）。</summary>
        public int ReadyCount
        {
            get
            {
                int count = 0;

                for (int i = 0; i < Members.Count; i++)
                {
                    if (Members[i]?.TeamReady == true) count++;
                }

                return count;
            }
        }

        /// <summary>该假人是否正在补给 / 卖货（2026-11-26 B 项）。</summary>
        private static bool IsRestocking(BotBrain brain)
        {
            if (brain == null) return false;

            return brain.State == BotState.Restock || brain.State == BotState.Trade;
        }

        /// <summary>
        /// 队里是否有「能复活这名队员」的道士（M7，2026-11-26）。
        /// <para>
        /// 四个条件：存活道士 + 已学 `Resurrection` + 护身符 ≥1（Shape=1）+ 与尸体同图且 ≤ 施法距离。
        /// 引擎的 `Resurrection.MagicCast` 只校验「同队 + 已死 + 护身符」，**不校验是否学过**，
        /// 所以假人必须自己判，否则道士会对着尸体空放。
        /// </para>
        /// </summary>
        public bool CanWaitForRevive(BotBrain member)
        {
            PlayerObject corpse = member?.Player;

            if (corpse == null || corpse.CurrentMap == null) return false;

            for (int i = 0; i < Members.Count; i++)
            {
                BotBrain mate = Members[i];

                if (mate == null || ReferenceEquals(mate, member)) continue;
                if (mate.TeamRole != BotTeamRole.Healer) continue;

                PlayerObject healer = mate.Player;

                if (healer == null || healer.Node == null || healer.Dead) continue;
                if (healer.CurrentMap != corpse.CurrentMap) continue;

                if (BotNavigator.Distance(healer.CurrentLocation, corpse.CurrentLocation) > Globals.MagicRange)
                    continue;

                if (!healer.GetMagic(MagicType.Resurrection, out MagicObject _)) continue;

                UserItem amulet = healer.Equipment[(int)EquipmentSlot.Amulet];

                if (amulet == null || amulet.Info.ItemType != ItemType.Amulet
                    || amulet.Count < 1 || amulet.Info.Shape != 1) continue;

                return true;
            }

            return false;
        }

        /// <summary>队里是否有人在等复活（M7：队长据此停下来等，不推进、不换图）。</summary>
        public bool HasPendingRevive()
        {
            for (int i = 0; i < Members.Count; i++)
            {
                BotBrain m = Members[i];

                if (m != null && m.PendingRevive) return true;
            }

            return false;
        }

        /// <summary>组队时的地图索引（换图后仍保留，仅用于日志/统计）。</summary>
        public int MapIndex { get; private set; }

        /// <summary>
        /// 队伍目标图（2026-11-25 用户要求：安全区组队 → 跟随队长过图 → 到 1 层边清怪边往 2 层推）。
        /// <para>
        /// 取 <see cref="Config.BotTeamMaps"/> 的第一个索引；<b>null = 不指定</b>（队长自己按等级选图）。
        /// 队长不在目标图时会被 <c>ProcessTeamLead</c> 持续拉过去，路上被怪打就边打边走
        /// （复用 Travel → Fight → 接续 Travel 的既有机制），不会半路停下来练级。
        /// </para>
        /// </summary>
        public MapInfo DestinationMap { get; private set; }

        /// <summary>把配置里的第一个地图索引解析成 <see cref="MapInfo"/>（没有配置返回 null）。</summary>
        /// <summary>
        /// 算集合图（P117，2026-12-02 用户定案）。
        /// <para>
        /// **算法**：把全队按「回城图」（<c>BindPoint.BindRegion.Map</c>）分组统计人数，
        /// 对每张图算「到 <see cref="DestinationMap"/> 的六合石跳数」，选**跳数最小**的；
        /// 跳数相同 → 选**队员人数多**的那张（用户确认）。
        /// </para>
        /// <para>
        /// 六合石用 <see cref="BotTeleportGraph.FindRoute"/> 的默认 <c>maxHops=4</c> ——
        /// 保证所有安全区地图都可达（用户确认「没直达就走 4 跳中转」）。
        /// </para>
        /// <para>
        /// 结果缓存 5 分钟（<see cref="AssembleMapAt"/>）：`ProcessTeamAssemble` 每帧都会调，
        /// 不缓存就是每帧一次 BFS × 6 人。
        /// </para>
        /// </summary>
        public void ResolveAssembleMap()
        {
            // P118（2026-12-02 用户要求）：**整个队伍只算一次，结果共享给所有队员**。
            //
            // 现场：日志出现 `可选回城图 3 张` 和 `可选回城图 2 张` 两种结果 —— 说明算了不止一次
            // （不同队员/不同时刻各算一遍，队伍人数变化后结果还不同）。
            //
            // 现在：`AssembleMapAt` 一旦有值就跳过（**不管算出来是不是 null**）——
            // 之前判据是 `AssembleMap != null && ...`，算出 null（没有合法图）时每次都重算。
            if (AssembleMapAt != default && SEnvir.Now - AssembleMapAt < TimeSpan.FromMinutes(5)) return;

            // 按「回城图」（BindPoint）分组统计人数
            Dictionary<MapInfo, int> homes = new Dictionary<MapInfo, int>();

            for (int i = 0; i < Members.Count; i++)
            {
                PlayerObject player = Members[i]?.Player;
                MapInfo home = player?.Character?.BindPoint?.BindRegion?.Map;

                if (home == null) continue;

                homes.TryGetValue(home, out int count);
                homes[home] = count + 1;
            }

            // P117 修订（2026-12-02 用户澄清）：
            // **集合图 = 队员回城卷后所在的城**（不是「离刷怪目的地最近」）。
            //
            // 用户原话：「所谓的集合地图是所有队员使用回城卷后所在的地图
            //（要有安全区、六合石、补给 NPC 和维修装备 NPC 的地图）」。
            //
            // 所以判据是「这张回城图能不能支撑集合流程」，三条硬要求：
            //   ① 有安全区（一键回收 / 补给不被打断）
            //   ② 有六合石（出发时全队能走同一条传送路线）
            //   ③ 有药店（补给）+ 有修理铺（修装备）
            //
            // 满足条件的图里，选**队员人数最多**的（人最多的城，集合成本最低）。
            MapInfo best = null;
            int bestCount = 0;

            foreach (KeyValuePair<MapInfo, int> kv in homes)
            {
                MapInfo home = kv.Key;

                if (!IsValidAssembleMap(home)) continue;

                if (kv.Value > bestCount)
                {
                    bestCount = kv.Value;
                    best = home;
                }
            }

            if (best == null)
            {
                // 所有回城图都不满足（缺 NPC / 缺六合石）→ 退回队长当前图（保底，不卡死）
                best = Leader?.Player?.CurrentMap?.Info;
                bestCount = 0;
            }

            AssembleMap = best;
            AssembleMapAt = SEnvir.Now;

            if (AssembleMap != null)
            {
                BotLog.Info(0, string.Format(
                    "集合图：{0}（回城图，本图 {1} 人，可选回城图 {2} 张）",
                    AssembleMap.Description, bestCount, homes.Count));
            }
        }

        /// <summary>
        /// 这张回城图能不能当集合图（P117 修订）：
        /// **有安全区 + 有六合石 + 有药店（补给）+ 有修理铺（修装备）**。
        /// <para>用户 2026-12-02 原话：「要有安全区、六合石、补给 NPC 和维修装备 NPC 的地图」。</para>
        /// </summary>
        private static bool IsValidAssembleMap(MapInfo map)
        {
            if (map == null) return false;

            // ① 安全区
            if (!BotPerception.HasSafeZone(map)) return false;

            // ② 六合石
            if (!BotTeleportGraph.HasNode(map.Index)) return false;

            // 运行时 Map 对象（FindTrader / FindRepairShop 要的是 Map，不是 MapInfo）
            Map runtimeMap = SEnvir.GetMap(map);

            if (runtimeMap == null) return false;

            // ③ 药店（补给）：有收/卖 Consumable 的商人
            if (BotPerception.FindTrader(runtimeMap, ItemType.Consumable) == null) return false;

            // ④ 修理铺：有收 Weapon 的修理页（三家修理铺之一）
            if (BotPerception.FindRepairShop(runtimeMap, ItemType.Weapon) == null) return false;

            return true;
        }

        public static MapInfo ResolveDestinationMap()
        {
            string raw = Config.BotTeamMaps ?? string.Empty;

            string[] parts = raw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);

            for (int i = 0; i < parts.Length; i++)
            {
                if (!int.TryParse(parts[i], out int index)) continue;

                foreach (MapInfo map in SEnvir.MapInfoList.Binding)
                {
                    if (map.Index == index) return map;
                }
            }

            return null;
        }

        public uint LeaderId => Leader?.Player?.ObjectID ?? 0;

        /// <summary>
        /// seq → 队伍键（队长 seq）。用于「队伍级认领」：同队成员互相不算抢怪（2026-11-25）。
        /// <para>
        /// 只存 O(1) 映射，<c>IsClaimedByOther</c> 每次查表即可 ——
        /// 别在那儿遍历队伍列表，认领判断是打怪热路径。
        /// </para>
        /// </summary>
        private static readonly Dictionary<int, int> TeamKeyOfSeq = new Dictionary<int, int>();

        /// <summary>取某个假人的队伍键（无队返回自身 seq）。</summary>
        public static int TeamKeyOf(int seq)
        {
            return TeamKeyOfSeq.TryGetValue(seq, out int key) ? key : seq;
        }

        /// <summary>两个假人是否同一队（都无队时按「各自独立」处理）。</summary>
        public static bool SameTeam(int seqA, int seqB)
        {
            if (seqA <= 0 || seqB <= 0) return false;
            if (seqA == seqB) return true;

            return TeamKeyOfSeq.TryGetValue(seqA, out int a)
                   && TeamKeyOfSeq.TryGetValue(seqB, out int b)
                   && a == b;
        }

        #region 创建与解散

        public static BotTeam Create(BotBrain leader, int mapIndex)
        {
            if (leader == null) return null;

            BotTeam team = new BotTeam
            {
                Leader = leader,
                CreatedAt = SEnvir.Now,
                MapIndex = mapIndex,
                DestinationMap = ResolveDestinationMap(),
                Number = ++_nextNumber,
                AssembleDeadline = SEnvir.Now.AddSeconds(Math.Max(30, Config.BotTeamAssembleTimeoutSeconds)),
            };

            All.Add(team);

            return team;
        }

        /// <summary>把假人挂进队伍并设角色（队长也要调，角色传 Leader）。</summary>
        public void Attach(BotBrain brain, BotTeamRole role)
        {
            if (brain == null) return;

            if (!Members.Contains(brain))
                Members.Add(brain);

            brain.Team = this;
            brain.TeamRole = role;

            // 2026-11-27：进队即重置组队集合流程（否则上一支队伍的「已就绪」会被带进来）。
            brain.ResetTeamAssemble();

            // 统计基线：入队时的击杀/死亡累计值（汇总时算本队增量）。
            _baseKills += brain.Kills;
            _baseDeaths += brain.Deaths;

            // 队伍级认领映射（2026-11-25）：同队不算抢怪。
            if (Leader != null)
                TeamKeyOfSeq[brain.Profile.Seq] = Leader.Profile.Seq;
        }

        /// <summary>队员退出（解散时逐个调用）。</summary>
        public void Detach(BotBrain brain)
        {
            if (brain == null) return;

            Members.Remove(brain);

            // 只清「还指向本队」的引用：避免把已经加入新队的人误清掉。
            if (ReferenceEquals(brain.Team, this))
            {
                // P71（2026-11-30 实测）：**必须同时退出引擎组队**。
                //
                // 原来只清 `brain.Team`，而 `player.GroupMembers` 仍指向旧队伍 →
                // 这批人既不走组队分支（Team==null），也不能被重新招募
                //（`BuildTeams` / `PickTeamMates` 都用 `GroupMembers != null` 挡人）
                // → 永久卡在中间态。
                //
                // 现场：09:50~09:56 组队成功 3 次后，30 分钟 0 次；队伍数 5 → 2 → 4 → 2 → 1 一路掉，
                // 95 个单刷假人"看起来都已在队伍里"，编队器无一人可招。
                //
                // 引擎 `GroupLeave` 对队长/队员都成立：队长离开会把队长转给下一个成员，
                // 只剩 1 人时他自己也退 —— 所以 `Disband` 里逐个 Detach 也能把整队正确拆掉。
                PlayerObject player = brain.Player;

                if (player != null && player.Node != null && player.GroupMembers != null)
                    player.GroupLeave();

                brain.Team = null;
                brain.TeamRole = BotTeamRole.Dps;

                StatDetaches++;

                TeamKeyOfSeq.Remove(brain.Profile.Seq);
                _minDistance.Remove(brain.Profile.Seq);
                _minHops.Remove(brain.Profile.Seq);
                _minHopsAt.Remove(brain.Profile.Seq);
                _minDistanceAt.Remove(brain.Profile.Seq);
            }
        }

        public void Disband(string reason)
        {
            // 解散前让活着的成员烧回城卷（2026-11-25 v2）：整队回城重新编队。
            // 死亡的人不烧（尸体用不了卷，复活后自己走 Restock 流程）。
            for (int i = Members.Count - 1; i >= 0; i--)
            {
                PlayerObject player = Members[i]?.Player;

                if (player == null || player.Dead || player.Node == null) continue;

                BotActions.TryUseTownScroll(player);
            }

            for (int i = Members.Count - 1; i >= 0; i--)
                Detach(Members[i]);

            All.Remove(this);

            if (!string.IsNullOrEmpty(reason) && Leader != null)
                BotLog.Info(Leader.Profile.Seq, "队伍解散：" + reason);
        }

        #endregion

        #region 无进展检测（2026-11-25 v2）

        /// <summary>每个队员「与队长的最小距离」（只在同图时统计）。</summary>
        private readonly Dictionary<int, int> _minDistance = new Dictionary<int, int>();

        /// <summary>
        /// 跨图进度：队员「到目标图的地图跳数」及其计时起点（P23，2026-11-28）。
        /// <para>跳数在减少 = 在往目标推进；10 分钟没减少才判掉队。</para>
        /// </summary>
        private readonly Dictionary<int, int> _minHops = new Dictionary<int, int>();
        private readonly Dictionary<int, DateTime> _minHopsAt = new Dictionary<int, DateTime>();

        /// <summary>最小距离最后一次被刷新的时间。</summary>
        private readonly Dictionary<int, DateTime> _minDistanceAt = new Dictionary<int, DateTime>();

        private DateTime _nextProgressCheck;

        /// <summary>
        /// 无进展检测：某队员与队长的距离在 <see cref="Config.BotTeamNoProgressMinutes"/> 分钟内
        /// **一次都没有缩短** → 判定卡死、摘出队伍。
        /// <para>
        /// <b>为什么不设时间超时</b>（用户 2026-11-25 定案）：超时是「催人」，会把走得慢但确实在走的队员踢掉；
        /// 无进展是「止损」，只有真卡住（隔墙 / 卡地形 / 走不到）才摘。
        /// 不同图时距离无意义，直接清掉该队员的记录（跨图追赶交给 Travel 自己判定）。
        /// </para>
        /// <para>摘出后若人数低于 <see cref="Config.BotTeamMinSize"/>，由 <see cref="Sweep"/> 统一解散。</para>
        /// </summary>
        public void TrackProgress()
        {
            if (SEnvir.Now < _nextProgressCheck) return;

            _nextProgressCheck = SEnvir.Now.AddSeconds(30);

            PlayerObject leader = Leader?.Player;

            if (leader?.CurrentMap == null) return;

            int limitMinutes = Math.Max(1, Config.BotTeamNoProgressMinutes);

            for (int i = Members.Count - 1; i >= 0; i--)
            {
                BotBrain member = Members[i];

                if (member == null || ReferenceEquals(member, Leader)) continue;

                PlayerObject player = member.Player;

                if (player == null || player.Node == null) continue;

                int seq = member.Profile.Seq;

                // 不同图：距离没意义，清掉记录（跨图追赶由 Travel 的超时/放弃逻辑管）。
                //
                // M2（2026-11-26）：但「跑到第三张图」是真掉队 —— 既不在队长图、也不在终点图。
                // 原逻辑对跨图成员一律清记录 → 永不摘人 → 队长那边也永远等不到 → 死锁。
                if (player.CurrentMap != leader.CurrentMap)
                {
                    MapInfo playerMap = player.CurrentMap?.Info;

                    // P23（2026-11-28 用户定案）：**跨图进度改用「到目标图的地图跳数」，彻底去掉层数阈值**。
                    //
                    // 原来用 `|当前图.Index - 目标图.Index| <= N` 当「在路上」判据，N 写死就有漏洞：
                    //   N=1 → 155→157（石刻墓穴 1 层→3 层）被判掉队（现场一次摘 4~5 人、队伍解散）；
                    //   N=2 → 4 层、5 层的图（真天宫 6 层、冰雪地牢 6 层）照样重演。
                    //
                    // 现在只看「跳数有没有减少」：队员每 30 秒查一次，跳数变小就重置计时，
                    // 连续 limitMinutes 分钟没有变小才判掉队。不管洞穴几层都成立。
                    int hops = DestinationMap == null ? 0 : BotMapHops.Hops(playerMap, DestinationMap);

                    if (hops <= 0)
                    {
                        // 已在目标图，或算不出路线（数据缺失）→ 不判掉队。
                        _minHops.Remove(seq);
                        _minHopsAt.Remove(seq);
                        _minDistance.Remove(seq);
                        _minDistanceAt.Remove(seq);

                        continue;
                    }

                    if (!_minHops.TryGetValue(seq, out int previousHops) || hops < previousHops)
                    {
                        // 跳数减少 = 在往目标推进。
                        _minHops[seq] = hops;
                        _minHopsAt[seq] = SEnvir.Now;

                        _minDistance.Remove(seq);
                        _minDistanceAt.Remove(seq);

                        continue;
                    }

                    if (SEnvir.Now - _minHopsAt[seq] < TimeSpan.FromMinutes(limitMinutes))
                    {
                        _minDistance.Remove(seq);
                        _minDistanceAt.Remove(seq);

                        continue;
                    }

                    BotLog.Info(Leader.Profile.Seq, string.Format(
                        "队员 {0} 已 {1} 分钟没靠近目标图（停在 {2}，距目标图 {3} 跳，目标 {4}），摘出队伍",
                        player.Name, limitMinutes, playerMap?.Description ?? "?", hops,
                        DestinationMap.Description));

                    _minHops.Remove(seq);
                    _minHopsAt.Remove(seq);
                    _minDistance.Remove(seq);
                    _minDistanceAt.Remove(seq);

                    Detach(member);

                    continue;
                }

                // 回到队长同图 → 清掉跨图计时，交给下面的距离判定。
                _minHops.Remove(seq);
                _minHopsAt.Remove(seq);

                int distance = BotNavigator.Distance(player.CurrentLocation, leader.CurrentLocation);

                // **已经在集合半径内 → 不算卡死**（2026-11-25 实测修复）。
                // 原来只看「距离有没有继续变小」：队员到位后距离当然不再变小，
                // 10 分钟后就被判「没有靠近」摘掉 —— 生产日志实录「最小距离 2 格」却被摘，
                // 队伍因此反复减员 → 解散 → 重组（一晚上 10 次解散全是这个原因）。
                if (distance <= Math.Max(3, Config.BotTeamAssembleRadius))
                {
                    _minDistance.Remove(seq);
                    _minDistanceAt.Remove(seq);
                    continue;
                }

                // P5-1（2026-11-27 实测）：**`min <= 0` 必须视为「需要重置」**。
                // 跨图分支用 `_minDistance[seq] = 0` 当占位（上面 838 行），队员回到同图后
                // `distance < 0` 永远不成立 → 计时器永不重置 → 10 分钟一到必然被摘。
                // 现场 T1：日志写「最小距离 0 格」（贴脸）却报「10 分钟没有靠近」，一次摘掉 3 人 → 队伍解散。
                if (!_minDistance.TryGetValue(seq, out int min) || min <= 0 || distance < min)
                {
                    _minDistance[seq] = distance;
                    _minDistanceAt[seq] = SEnvir.Now;
                    continue;
                }

                if (SEnvir.Now - _minDistanceAt[seq] < TimeSpan.FromMinutes(limitMinutes)) continue;

                BotLog.Info(Leader.Profile.Seq, string.Format(
                    "队员 {0} 已 {1} 分钟没有靠近（最小距离 {2} 格），摘出队伍", player.Name, limitMinutes, min));

                _minDistance.Remove(seq);
                _minDistanceAt.Remove(seq);

                Detach(member);
            }
        }

        #endregion

        #region 有效性

        /// <summary>队长是否还能带队（在线、未死、还在队里）。</summary>
        public bool IsLeaderValid()
        {
            PlayerObject leader = Leader?.Player;

            if (leader == null) return false;
            if (leader.Node == null) return false;
            if (leader.Dead) return false;

            // 引擎侧的组队关系断了（队长离队 / 被踢）→ 这支队伍名存实亡。
            if (leader.GroupMembers == null) return false;

            return true;
        }

        /// <summary>有效成员数（排除已下线/已死的？——死亡仍算队员，P0 要等复活归队）。</summary>
        public int AliveCount
        {
            get
            {
                int count = 0;

                for (int i = 0; i < Members.Count; i++)
                {
                    PlayerObject player = Members[i]?.Player;

                    if (player != null && player.Node != null && !player.Dead)
                        count++;
                }

                return count;
            }
        }

        /// <summary>
        /// 清理失效队伍与失效成员（编队器每轮调用一次）。
        /// <para>
        /// 成员掉线/离队 → 只把他摘出队伍；队长失效 → 整队解散（P0 不做队长继承）。
        /// </para>
        /// </summary>
        public static void Sweep()
        {
            for (int i = All.Count - 1; i >= 0; i--)
            {
                BotTeam team = All[i];

                if (!team.IsLeaderValid())
                {
                    team.Disband("队长下线 / 死亡 / 离队");
                    continue;
                }

                // 人数不足下限 → **解散重组**（2026-11-25 v2：剩 5 人继续打，剩 ≤4 人才解散）。
                // 队员流失（掉队被摘、掉线、死亡退队）后残队不会自己恢复：
                // 现场出现 T1 只剩队长 1 人、T2 只剩 4 人，硬撑着打效率极低。
                // 解散后成员回到自由池，编队器 45 秒内会重新组一队（含集合流程）。
                int minSize = Math.Max(2, Config.BotTeamMinSize);

                if (team.Members.Count < minSize)
                {
                    team.Disband(string.Format("不足 {0} 人（剩 {1} 人），解散重组", minSize, team.Members.Count));
                    continue;
                }

                for (int j = team.Members.Count - 1; j >= 0; j--)
                {
                    BotBrain member = team.Members[j];

                    if (ReferenceEquals(member, team.Leader)) continue;

                    PlayerObject player = member?.Player;

                    // 掉线或已被踢出组队 → 摘掉
                    if (player == null || player.Node == null || player.GroupMembers == null)
                    {
                        string name = player?.Name ?? "?";

                        team.Detach(member);
                        BotLog.Info(team.Leader.Profile.Seq, string.Format("队员离开：{0}", name));
                    }
                }

                // 周期汇总（2026-11-25）：每 10 分钟一行 [TEAM]，日志能直接算指标。
                team.ReportIfDue();
            }

            ReportSum();
        }

        private static DateTime _nextSumReport;

        /// <summary>
        /// 全局队伍汇总（每 10 分钟一行 <c>[TEAMSUM]</c>）：队伍数 / 平均人数 / 各阶段队数 / 击杀 / 死亡。
        /// <para>用于快速判断「组队整体有没有跑起来」，不用逐队翻日志。</para>
        /// </summary>
        public static void ReportSum()
        {
            if (SEnvir.Now < _nextSumReport) return;

            _nextSumReport = SEnvir.Now.AddMinutes(10);

            int fighting = 0;
            int traveling = 0;
            int assembling = 0;
            int totalMembers = 0;
            int kills = 0;
            int deaths = 0;

            for (int i = 0; i < All.Count; i++)
            {
                BotTeam team = All[i];

                switch (team.Phase)
                {
                    case BotTeamPhase.Fighting: fighting++; break;
                    case BotTeamPhase.Traveling: traveling++; break;
                    case BotTeamPhase.Assembling: assembling++; break;
                }

                totalMembers += team.Members.Count;

                team.SumKillsDeaths(out int teamKills, out int teamDeaths);

                kills += teamKills;
                deaths += teamDeaths;
            }

            BotLog.Info(0, string.Format(
                "[TEAMSUM] 队伍={0} 平均人数={1:0.0} 战斗={2} 赶路={3} 集合={4} 击杀={5} 死亡={6}",
                All.Count,
                All.Count > 0 ? (double)totalMembers / All.Count : 0,
                fighting, traveling, assembling, kills, deaths));
        }

        #endregion
    }
}
