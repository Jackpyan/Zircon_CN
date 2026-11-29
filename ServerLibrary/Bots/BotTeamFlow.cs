using Library;
using Library.SystemModels;
using Server.DBModels;
using Server.Envir;
using Server.Models;
using Server.Models.AutoPath;
using System;
using System.Collections.Generic;
using System.Drawing;

namespace Server.Bots
{
    /// <summary>
    /// 组队专用流程（2026-11-27 用户定案）。
    /// <para>
    /// <b>为什么单独一个文件</b>：组队的「集合 → 卖货 → 补给 → 等待 → 出发」和单刷是**两套流程**，
    /// 混在 <see cref="BotBrain"/> 的通用状态机里改一处就会影响单刷（历史上已踩过多次）。
    /// 这里只放组队自己的状态机；底层原子动作（一键回收 / 买药 / 寻路）仍调用现成能力，
    /// 但**流程控制不再经过** <c>ProcessIdle</c> / <c>ProcessSurvival</c> 的补给分支。
    /// </para>
    /// <para>
    /// <b>集合流程（用户定案）</b>：
    /// ① 队长只能在「有六合石 + 有安全区」的图发起组队；
    /// ② 6 人进队后**立即烧回城卷回城**；已在队长图且距安全区 &lt; 60 格时改为跑路；
    /// ③ 到安全区后：**先一键回收 → 再按职业补给**；
    /// ④ 补给完成在安全区等待，并向队长上报「补给完成 + 安全区等待」；
    /// ⑤ 队长收到**全部 5 名队员**的反馈后带队出发（六合石 4 跳，路线同步给队员）。
    /// </para>
    /// </summary>
    public sealed partial class BotBrain
    {
        /// <summary>组队集合的独立步骤（与单刷状态机无关）。</summary>
        /// <summary>
        /// 集合流程是否正忙（卖货 / 修理 / 补给）。
        /// <para>
        /// 2026-11-27 实测：这几个步骤需要状态机执行 `ProcessTrade` / `ProcessRestock`，
        /// 所以 `ProcessTeamAssemble` 只能返回 false；但返回 false 之后**集合跨图跟随会插进来**，
        /// 队员就往队长图跑，下一帧又被拉回 Trade → 死循环。
        /// 现场 BOT#06（夜影刺）1 小时：`Idle → Trade：集合：回城修理装备` **793 次**、
        /// `没有任何地图收 无，放弃这趟卖货` **1588 次**、`集合：A* 可直达` **515 次**。
        /// 上层用这个属性判断「集合流程占用中，别做跟随」。
        /// </para>
        /// </summary>
        private bool TeamAssembleBusy =>
            _teamStep == TeamAssembleStep.Selling
            || _teamStep == TeamAssembleStep.Repairing
            || _teamStep == TeamAssembleStep.Restocking;

        private enum TeamAssembleStep
        {
            /// <summary>还没开始（进队瞬间）。</summary>
            None = 0,
            /// <summary>正在回城（烧卷 / 跑路）。</summary>
            ToCity = 1,
            /// <summary>已在队长图，正走向安全区。</summary>
            ToSafeZone = 2,
            /// <summary>安全区内：一键回收中。</summary>
            Selling = 3,
            /// <summary>安全区内：修理装备中（一键回收之后、补给之前）。</summary>
            Repairing = 6,
            /// <summary>安全区内：补给中。</summary>
            Restocking = 4,
            /// <summary>补给完成，在安全区等待队长出发。</summary>
            Waiting = 5,
        }

        private TeamAssembleStep _teamStep;

        private DateTime _nextTeamSell;
        private DateTime _nextTeamScroll;
        private DateTime _teamRestockAt;
        private DateTime _teamRepairAt;

        /// <summary>是否已「补给完成 + 在安全区等待」（组队集合的上报状态）。</summary>
        public bool TeamReady => _teamStep == TeamAssembleStep.Waiting;

        /// <summary>一键回收连续没清干净的次数（防「卖不掉的物品」把流程卡死）。</summary>
        private int _teamSellAttempts;

        /// <summary>
        /// 集合修理已经走过的「修理铺轮次」（2026-11-27）。
        /// <para>
        /// 修理铺分三家（武器 / 首饰 / 服装），一轮 Trade 只修一类；
        /// 而且**修完的耐久不一定回到 100%**（引擎按百分比恢复），
        /// 所以「耐久未满」这个判据永远不成立 → 永远修不完 → 每次集合都卡满 3 分钟超时。
        /// 现在按轮次收口：最多 3 轮，或者耐久真的全满，就进补给。
        /// </para>
        /// </summary>
        private int _teamRepairAttempts;

        /// <summary>
        /// 本次集合已经试过的修理类型（P26，2026-11-28）。
        /// <para>
        /// 现场：`NextRepairType()` 按槽位顺序返回，武器（槽 0）只要没修好就**每轮都返回武器**；
        /// 而全服 4 个修理页的 Types 里没标 Weapon → 三轮全在「没有任何地图收 武器」空跑，
        /// 首饰/鞋子 0% 永远排不上队。改成每轮换一个没试过的类型。
        /// </para>
        /// </summary>
        private readonly HashSet<ItemType> _teamRepairTried = new HashSet<ItemType>();

        /// <summary>
        /// 「跑向安全区」A\* 启动失败后的重试节流（P13，2026-11-28）。
        /// <para>
        /// 现场 BOT#33：`Idle → Travel：集合：跑向安全区` **8803 次 / 42 分钟（3.5 次/秒）**。
        /// 根因：`TryStart` 失败（安全点不可达）→ AutoPath 保持 null → 照样 `EnterState(Travel)`
        /// → `ProcessTravel` 立刻「没有跨图目标」→ Idle → 再进 Travel → 抖动。
        /// </para>
        /// </summary>
        private DateTime _nextTeamSafeZoneTry;

        /// <summary>
        /// 集合「跑向安全区」是**同图导航**（不是跨图）。
        /// <para>
        /// `ProcessTravel` 的到达判定是 `CurrentMap.Info == _travelMap → Cancel + GoHunt`，
        /// 同图导航会立刻命中 → 路径被取消 → 又跑出去打怪。用这个标记跳过到达判定。
        /// </para>
        /// </summary>
        private bool _travelSameMapNav;

        /// <summary>
        /// 重新进队时重置集合流程（2026-11-27）。
        /// <para>不重置的话，上一支队伍留下的 `Waiting` 会被新队伍当成「已就绪」，队长会立刻出发。</para>
        /// </summary>
        internal void ResetTeamAssemble()
        {
            _teamStep = TeamAssembleStep.None;
            _teamRestockAt = default;
            _nextTeamSell = default;
            _nextTeamScroll = default;
            _teamSellAttempts = 0;
            _teamRepairAt = default;
            _teamRepairAttempts = 0;
            _repairAllEquipment = false;
            _travelSameMapNav = false;
        }

        /// <summary>距安全区超过这个格数就不跑路、直接烧卷。</summary>
        private const int TeamWalkToSafeMax = 60;

        /// <summary>
        /// 组队集合（队长与队员共用）。
        /// <para>返回 true = 本帧已处理（调用方直接 return）。</para>
        /// </summary>
        private bool ProcessTeamAssemble(BotTeam team)
        {
            if (team == null || team.Assembled) return false;

            PlayerObject leader = team.Leader?.Player;
            MapInfo leaderMap = leader?.CurrentMap?.Info;

            if (leaderMap == null) return true;

            // ---- ① 不在队长图：回城 ----
            if (_player.CurrentMap?.Info != leaderMap)
            {
                _teamStep = TeamAssembleStep.ToCity;

                // 有卷 → 烧（60 秒冷却，避免每帧烧一张）；无卷 → 走（交给跨图跟随）。
                if (SEnvir.Now >= _nextTeamScroll
                    && BotActions.CountTownScroll(_player) > 0
                    && BotActions.CanUseTownScrollHere(_player)
                    && BotActions.ItemUseCooldownReady(_player)
                    && BotActions.TryUseTownScroll(_player))
                {
                    _nextTeamScroll = SEnvir.Now.AddSeconds(60);

                    TownScrollUseCount++;
                    _player.Character.BotTownScrollUses++;

                    BotLog.Info(Profile.Seq, "集合：回城卷回城（集合统一流程）");

                    return true;
                }

                // 没卷：走回队长图（这一段复用跨图跟随的既有能力，不算单刷逻辑）。
                return false;
            }

            // ---- ② 在队长图但不在安全区 ----
            if (!BotPerception.InSafeZone(_player))
            {
                // P20（2026-11-28 实测）：**已就绪（Waiting）时走出安全区不降级**。
                // 现场 T7 队长 荡寇人：`10:55:08 Restock → Travel：集合：跑向安全区` →
                // `_teamStep` 从 Waiting 被打回 ToSafeZone → `TeamReady` 变 false →
                // 队长永远等不到 6/6 就绪 → 阶段卡在 Forming **24 分钟** →
                // 因为 Assembled=false，P9「队长不自主修理」也不生效 → 队长跑去单刷/回城修理。
                //
                // 补给（Restock）本身会走动，走出安全区一格就触发这里，所以这个降级是必然发生的。
                // P22（2026-11-28 实测）：**保护范围扩到「已进入卖货/修理/补给/等待」全部阶段**。
                // P20 只保护了 `Waiting`，但补给（Restock）本身会走动 —— 在 Restocking 阶段
                // 走出安全区就被降级回 ToSafeZone，到安全区又重走 Selling → Repairing → Restocking
                // → 再走出 → 死循环。现场 54 分钟 `集合：卖货完成` 274 次、`集合：修理完成` 274 次，
                // 而 `集合完成` 是 **0** 次（五支队伍一次都没出发）。
                bool keepReady = _teamStep == TeamAssembleStep.Waiting || TeamAssembleBusy;

                if (!keepReady)
                    _teamStep = TeamAssembleStep.ToSafeZone;

                Point safe = TownPoint(leaderMap);

                int distance = BotNavigator.Distance(_player.CurrentLocation, safe);

                // 距安全区 ≥60 格 → 烧卷（跑路太慢）；<60 格 → 跑路过去。
                if (distance >= TeamWalkToSafeMax
                    && SEnvir.Now >= _nextTeamScroll
                    && BotActions.CountTownScroll(_player) > 0
                    && BotActions.CanUseTownScrollHere(_player)
                    && BotActions.ItemUseCooldownReady(_player)
                    && BotActions.TryUseTownScroll(_player))
                {
                    _nextTeamScroll = SEnvir.Now.AddSeconds(60);

                    TownScrollUseCount++;
                    _player.Character.BotTownScrollUses++;

                    BotLog.Info(Profile.Seq, string.Format("集合：距安全区 {0} 格，烧卷回城", distance));

                    return true;
                }

                // P13（2026-11-28 实测）：**启动失败必须退避，不能无脑进 Travel**。
                // 现场 BOT#33：8803 次 / 42 分钟（3.5 次/秒）的 `Idle → Travel：集合：跑向安全区`。
                // 链条：`TryStart` 失败 → AutoPath 仍为 null → 照样 EnterState(Travel)
                //       → ProcessTravel 下一帧「没有跨图目标」→ Idle → 再进 Travel → 抖动。
                if (_player.AutoPath == null)
                {
                    if (SEnvir.Now < _nextTeamSafeZoneTry) return true;

                    // ⚠ `TryStart` 返回 true 也可能拿到**空路径**（落点不可达，同 P4-1 火墙术那个坑），
                    // 所以必须校验 Path.Count：空路径 = 这次没走成，同样要退避。
                    bool started = AutoPathService.Instance.TryStart(_player, leaderMap, safe)
                                   && (_player.AutoPath?.Path?.Count ?? 0) > 0;

                    if (!started)
                    {
                        // 退避 2 秒 + 作废安全点缓存（下次重算会换一个点，复用 P2 的换点机制）。
                        _nextTeamSafeZoneTry = SEnvir.Now.AddSeconds(2);
                        _townPointAt = default;

                        // 把这个点拉黑，下次重算会换一个（否则算出来的还是同一个不可达点）。
                        _townPointBlocked = safe;

                        BotLog.Debug(Profile.Seq, string.Format(
                            "集合：安全点 {0},{1} 走不到（A* 启动失败），2 秒后换点重试", safe.X, safe.Y));

                        return true;
                    }
                }

                // P18（2026-11-28 实测）：**这里绝对不能进 `Travel` 状态**。
                // 现场 T7 队长 荡寇人：每 2.5 秒 `Idle → Travel：集合：跑向安全区` →
                // 立刻 `Travel → Idle：没有跨图目标` → 队伍永远停在 Forming，整队不动。
                //
                // 原因：`ProcessTravel` 第一行就是 `if (_travelMap == null) → Idle「没有跨图目标」`，
                // 而「同图走向安全区」根本不需要 `_travelMap`（AutoPath 已经在跑）。
                // 又不能给它设 `_travelMap = leaderMap` —— 那样 `ProcessTravel` 会判定
                // 「已到达目标地图」→ Cancel 路径 + GoHunt → 又跑出去打怪了。
                //
                // 正确做法：进 `Travel` 但打上 **「同图导航」** 标记，让 `ProcessTravel` 跳过「到达判定」。
                // （不能 `return true` —— AutoPath 的推进要靠 switch 里的状态机跑，这是 D-11 的教训。）
                _travelSameMapNav = true;
                _travelMap = leaderMap;
                _travelPoint = safe;

                if (State != BotState.Travel)
                    EnterState(BotState.Travel, "集合：跑向安全区", TimeSpan.FromSeconds(5));

                // 走位必须交回状态机（否则 AutoPath 不推进 —— D-11 的教训）。
                return false;
            }

            // ---- ③ 已在安全区：卖货 → 补给 → 等待 ----
            switch (_teamStep)
            {
                case TeamAssembleStep.None:
                case TeamAssembleStep.ToCity:
                case TeamAssembleStep.ToSafeZone:
                    _travelSameMapNav = false;
                    _teamStep = TeamAssembleStep.Selling;
                    goto case TeamAssembleStep.Selling;

                case TeamAssembleStep.Selling:
                {
                    if (SEnvir.Now < _nextTeamSell) return true;

                    _nextTeamSell = SEnvir.Now.AddSeconds(5);

                    // 一键回收：按数据库价格直接卖，不依赖收购商（安全区内即可）。
                    // 方案 B（2026-11-29）：**一键回收前先换装**（回收后背包就空了，没得换）。
                    TryEquipBetter();

                    _player.OneKeySell(storeToWarehouse: false, potionLevel: Options.RestockPotionLevel, botMode: true);

                    if (HasSellableItems())
                    {
                        _teamSellAttempts++;

                        BotLog.Info(Profile.Seq, string.Format(
                            "集合：一键回收（还有可卖物品，第 {0} 次）", _teamSellAttempts));

                        // 卖不掉的物品（绑定/任务/不可交易）会让这里永远为 true → 三次之后强行进入补给。
                        if (_teamSellAttempts < 3) return true;
                    }

                    _teamSellAttempts = 0;
                    _teamStep = TeamAssembleStep.Repairing;
                    _teamRepairAt = SEnvir.Now;

                    // 2026-11-27 用户定案：**集合阶段的修理要覆盖所有装备**（不只是只剩 15% 的）。
                    _repairAllEquipment = true;
                    _teamRepairAttempts = 0;
                    _teamRepairTried.Clear();

                    BotLog.Info(Profile.Seq, "集合：卖货完成，开始修理");

                    return true;
                }

                case TeamAssembleStep.Repairing:
                {
                    // 2026-11-27 修复：**每帧强制 `_tradeIsRepair = true`**。
                    // 只在 `EnterState` 那一刻设一次不够 —— 实测 `ProcessTrade` 拿到的还是 false，
                    // 于是走成「找收购商卖货」→ 日志 `Trade → Idle：没有任何地图收 无，放弃这趟卖货`
                    // → 装备一件没修 → 3 分钟超时。
                    _tradeIsRepair = true;

                    // ⚠ 计数方式（2026-11-27 第二次修正）：
                    // **不能靠观察 `State == Trade`** —— `ProcessTrade` 可能在**同一帧内**就跑完
                    // （`EnterState(Trade)` → switch → FinishTrade → Idle），我们下一帧看到的永远是 Idle，
                    // 于是轮次永远是 0 → 一直修到 5 分钟超时。
                    // 现场 BOT#06：1 小时 `Idle → Trade：集合：回城修理装备` **793 次**。
                    // 改成「每次真正进 Trade 就 +1」，在下面的 `if (State != Trade)` 里累加。

                    // 2026-11-27 用户定案：**一键回收之后、补给之前，先回城修理**。
                    // 装备耐久归零会被引擎整件跳过（攻击力变 0），队伍带一身红装备出去等于送死。
                    //
                    // 完成判据：**耐久全满 或 已走满 3 轮修理铺**。
                    // 只看「耐久未满」会永远不成立（引擎修理不一定回满），每次集合都卡 3 分钟超时。
                    if (!HasBrokenEquipment() || _teamRepairAttempts >= 3)
                    {
                        _repairAllEquipment = false;
                        _tradeIsRepair = false;

                        _teamStep = TeamAssembleStep.Restocking;
                        _teamRestockAt = SEnvir.Now;

                        BotLog.Info(Profile.Seq, string.Format(
                            "集合：修理完成（{0} 轮，耐久全满={1}），开始补给",
                            _teamRepairAttempts, !HasBrokenEquipment()));

                        return true;
                    }

                    // 修理上限 5 分钟（2026-11-27 实测调整）：
                    // 修理铺分三家（武器/首饰/服装），每轮要「走到铺子 → 修 → 回安全区」，
                    // 3 轮实际要 3.5~4.5 分钟，3 分钟会在一半就超时 → 每次都看不到「修理完成」。
                    if (_teamRepairAt != default
                        && SEnvir.Now - _teamRepairAt > TimeSpan.FromMinutes(5))
                    {
                        _repairAllEquipment = false;
                        _tradeIsRepair = false;

                        _teamStep = TeamAssembleStep.Restocking;
                        _teamRestockAt = SEnvir.Now;

                        BotLog.Info(Profile.Seq, "集合：修理超时（5 分钟），按已修理继续补给");

                        return true;
                    }

                    if (State != BotState.Trade)
                    {
                        // 2026-11-27 修复：**必须置 `_tradeIsRepair = true`**。
                        // `ProcessTrade` 靠这个标记决定「去修理铺」还是「找收购商卖货」
                        //（见 `ResolveRepairDestination` / `RepairEquipment`）。
                        // 不置位 → 集合修理走成卖货 → 找不到收购商 → 卡满 3 分钟超时
                        //（现场 17:43 一次 5 个假人同时「修理超时」）。
                        _tradeIsRepair = true;

                        // 2026-11-28 修复（关键）：**必须设置 `_tradeItemType`**。
                        // 单刷走 `TryStartTrade` 时由它赋值（`_tradeItemType = type`），
                        // 但集合修理不经过 `TryStartTrade` → 这个字段一直是默认 `Nothing` →
                        // `ResolveDestination(Nothing)` 返回 null → 日志 `没有任何地图收 无，放弃这趟卖货`
                        // → 一件没修 → 轮次 +1 → 三次后「修理完成（3 轮，耐久全满=False）」。
                        // 现场 BOT#51 一晚上 2477 次「修理完成」，全是空转。
                        _tradeItemType = NextRepairType(_teamRepairTried);

                        if (_tradeItemType != ItemType.Nothing)
                            _teamRepairTried.Add(_tradeItemType);

                        if (_tradeItemType == ItemType.Nothing)
                        {
                            // 真没有要修的 → 直接完成，别再进 Trade 空转。
                            _repairAllEquipment = false;
                            _tradeIsRepair = false;

                            _teamStep = TeamAssembleStep.Restocking;
                            _teamRestockAt = SEnvir.Now;

                            BotLog.Info(Profile.Seq, "集合：没有需要修理的装备，直接开始补给");

                            return true;
                        }

                        _teamRepairAttempts++;

                        EnterState(BotState.Trade, "集合：回城修理装备", TimeSpan.FromMinutes(5));
                    }

                    // 2026-11-27 修复：**这里必须 `return false`**。
                    // `return true` 会把 `switch (State)` 整个挡住 → `ProcessTrade` 永不执行 →
                    // Trade 状态挂 3 分钟、一件装备都没修（D-11 那个「return true 挡住状态机」的老坑翻版）。
                    return false;
                }

                case TeamAssembleStep.Restocking:
                {
                    // 补给仍走既有买药流程（走 NPC、买红蓝药与回城卷），但**由组队流程决定何时启动**。
                    if (!NeedTeamRestock())
                    {
                        _teamStep = TeamAssembleStep.Waiting;

                        BotLog.Info(Profile.Seq, "集合：补给完成，安全区等待");

                        return true;
                    }

                    // 补给有 3 分钟上限（补给状态机本身可能卡住）；超时就不再等，直接上报等待。
                    if (_teamRestockAt != default
                        && SEnvir.Now - _teamRestockAt > TimeSpan.FromMinutes(3))
                    {
                        _teamStep = TeamAssembleStep.Waiting;

                        BotLog.Info(Profile.Seq, "集合：补给超时（3 分钟），按已补给上报等待");

                        return true;
                    }

                    if (State != BotState.Restock)
                        EnterState(BotState.Restock, "集合：安全区补给", TimeSpan.FromMinutes(5));

                    // 同上：`return false` 让 `switch (State)` 执行 `ProcessRestock`，
                    // 否则补给状态挂住但永不执行（药刚好够时看不出来，缺药时会卡满 3 分钟）。
                    return false;
                }

                default:
                    // Waiting：站在安全区不动，等队长出发。
                    return true;
            }
        }
    }
}
