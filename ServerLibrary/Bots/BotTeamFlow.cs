using Library;
using Library.SystemModels;
using Server.DBModels;
using Server.Envir;
using Server.Models;
using Server.Models.AutoPath;
using Server.Models.Monsters;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using C = Library.Network.ClientPackets;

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

        /// <summary>
        /// 「跑向安全区」的起始时刻（P120，2026-12-02）：60 秒走不到就放弃精确集合。
        /// <para>
        /// 现场 BOT#49 在潘夜村 (158,147) `Travel` 562 秒不动 —— AutoPath 被其他假人挡住。
        /// 注意 P114 修的是 `TryWalkToSafeZone`（`TryStartTrade` 那条路），
        /// **`ProcessTeamAssemble` 的 `ToSafeZone` 是另一个入口，没有超时**。
        /// </para>
        /// </summary>
        private DateTime _teamSafeZoneSince;

        /// <summary>
        /// 集合流程「走 Travel 去集合图」的重试冷却（P122，2026-12-02）。
        /// <para>
        /// 现场：`集合：传送去集合图` **1472 次 / 6 分钟**（每秒 4 次）。
        /// 根因：集合流程设 `_travelMap` + `EnterState(Travel)` 后，
        /// `ProcessTravel` 因「血 25~35% 被围」放弃 → `_travelMap = null` + `EnterState(Idle)`，
        /// 下一帧集合流程又看到「不在集合图」→ 又设 → 又被围 → 又放弃，**每帧一次**。
        /// </para>
        /// </summary>
        private DateTime _nextTeamTravelTry;

        /// <summary>
        /// 组队选点结果缓存（P125，2026-12-02 用户方案）。
        /// <para>
        /// `ProcessTeamAdvance` 每帧调 `FindAdvanceGoal`，而选点现在要做「负载分 + 随机 + 验怪」，
        /// 比原来的「取最近」贵得多。缓存 3 秒，既保证不会每帧重算，也不影响「换点」的响应速度。
        /// </para>
        /// </summary>
        private Point _teamAdvanceGoalCache;

        private DateTime _teamAdvanceGoalCacheAt;

        private int _teamAdvanceGoalMapIndex = -1;

        /// <summary>「本片清完换点」的时间采样节流（P135：每 5 秒一次，不是每帧）。</summary>
        private DateTime _advanceEmptyCheckAt;

        /// <summary>「补给诊断」的下次打印时刻（P152，验证完删）。</summary>
        private DateTime _restockProbeAt;





        /// <summary>
        /// 「已放弃精确集合」标记（P120，2026-12-02）：60 秒走不到安全区后置位，
        /// 之后不再走 `ToSafeZone`，直接进卖货/补给流程。进圈时复位。
        /// </summary>
        private bool _teamSafeZoneGiveUp;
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

            // P117（2026-12-02 用户定案）：**集合点从「队长图」改成「离刷怪目的地最近的队员图」**。
            //
            // 现场：队长在哪全队就往哪集合，队长可能在离目的地最远的角落 → 全队白跑一趟。
            // 现在 `team.ResolveAssembleMap()` 按「回城图 → 目的地六合石跳数 → 队员人数」选出集合图，
            // 5 分钟内只算一次（内部缓存）。
            // P118（2026-12-02 用户要求）：**只由队长算一次，全队共享** —— 队员不各自计算。
            // `ResolveAssembleMap` 内部还有 `AssembleMapAt` 缓存兜底（5 分钟内不重算），
            // 所以即使队长暂时不在（掉线），队员也能拿到上次算好的结果。
            if (TeamRole == BotTeamRole.Leader)
                team.ResolveAssembleMap();

            MapInfo assembleMap = team.AssembleMap ?? leader?.CurrentMap?.Info;

            if (assembleMap == null) return true;

            // ---- ① 不在集合图：回城 / 六合石传送 ----
            if (_player.CurrentMap?.Info != assembleMap)
            {
                // P132-①（2026-12-03 用户定案）：**集合 5 分钟没到集合图 → 退队自己单刷**。
                //
                // 现场：集合图在几百格外，`ProcessTeleport` 反复超时 → `FinishTravel` 切走 →
                // 集合流程又拉回 → 每 3 分钟一轮，永远集合不完（`集合完成` 23 → 4 次）。
                //
                // 退队后走单刷（`ProcessSurvival` → `ProcessRestock` 自己回城补给），
                // 卖货/修理/补给都正常；冷却 10 分钟（期间正常单刷，不是站着等）。
                if (team.AssembleTravelSince == default)
                    team.AssembleTravelSince = SEnvir.Now;

                if (SEnvir.Now - team.AssembleTravelSince > TimeSpan.FromMinutes(5))
                {
                    team.AssembleTravelSince = default;

                    BotLog.Warn(Profile.Seq, string.Format(
                        "集合：5 分钟没到集合图 {0}，退出队伍自己单刷（10 分钟内不再入队）",
                        assembleMap.Description));

                    TeamRejoinCooldown = SEnvir.Now.AddMinutes(10);

                    team.Detach(this);

                    EnterState(BotState.Idle, "集合超时，自己单刷", TimeSpan.FromSeconds(3));

                    return true;
                }

                _teamStep = TeamAssembleStep.ToCity;

                // P154-C（2026-12-06 用户定案）：**距安全区 < 30 格走回去，不烧卷**。
                //
                // 背景（7 小时数据）：集合烧卷 **439 次/7 小时（3.7 次/队/小时）** ——
                // 卷 30 张 8 小时耗尽，中途补给又制造集合 → 卷循环（28 次触发，67% 是「卷不足」）。
                // 近距离（<30 格）走回去只要 20 秒，烧一张卷不值。
                //
                // 保留原行为：≥30 格仍然烧卷（洞穴深处 100+ 格走回去 60 秒+，还被打断）。
                bool nearSafeZone = false;

                if (_player.CurrentMap?.Info != null)
                {
                    Point safeCenter = TownPoint(_player.CurrentMap.Info);

                    nearSafeZone = BotNavigator.Distance(_player.CurrentLocation, safeCenter) <= 30;
                }

                if (!nearSafeZone
                    && SEnvir.Now >= _nextTeamScroll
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

                // P117（阶段 3）：**没卷 / 已在城里 → 走 Travel，ProcessTravel 自动用六合石 4 跳**。
                //
                // 原来这里是 `return false`，交给「跨图跟随」用 AutoPath 跑图（1~3 分钟）。
                // 现在设好 `_travelMap` 后进 `Travel`，`ProcessTravel` 里已有
                // 「六合石 4 跳优先」（BotBrain.cs:4455），一行传送就能到集合图。
                // P130：**`Teleport` 也算「已经在走」**（下面用的是 Teleport 状态）
                if (State != BotState.Travel && State != BotState.Teleport)
                {
                    // P122（2026-12-02 生产实测）：**3 秒重试冷却**。
                    //
                    // 现场 `集合：传送去集合图` 1472 次 / 6 分钟（每秒 4 次）：
                    // `ProcessTravel` 因血低被围放弃 → `_travelMap = null` + `Idle`，
                    // 本分支下一帧又重设 → 又被围 → 又放弃。
                    if (SEnvir.Now < _nextTeamTravelTry) return false;

                    _nextTeamTravelTry = SEnvir.Now.AddSeconds(3);

                    _travelSameMapNav = false;
                    _travelMap = assembleMap;
                    _travelPoint = default;

                    // P117：**设好六合石多跳路线**（`FindRoute` 默认 maxHops=4）。
                    // `ProcessTravel` 会消费 `_travelHops`（BotBrain.cs:5262）逐个传送；
                    // 返回 null（无路）时队列为空，`ProcessTravel` 会退回 AutoPath 跑图兜底。
                    BotTeleportGraph.EnsureBuilt();

                    List<int> route = BotTeleportGraph.FindRoute(
                        _player.CurrentMap?.Info?.Index ?? -1, assembleMap.Index, 4);

                    _travelHops.Clear();

                    if (route != null && route.Count > 0)
                        _travelHops.AddRange(route);

                    BotLog.Info(Profile.Seq, string.Format(
                        "集合：传送去集合图 {0}（{1} 跳）",
                        assembleMap.Description, _travelHops.Count));

                    // P130（2026-12-03 生产实测）：**必须是 `Teleport` 状态，不是 `Travel`**。
                    //
                    // 现场：`BOT#59 状态=Teleport 潘夜村(32,191) 持续 480 秒
                    //       LastDetail=集合：1 跳传送到 沙巴克城堡`、`BOT#65 卡 557 秒`。
                    //
                    // 根因：`_travelHops`（多跳队列）**只在 `ProcessTeleport` 里消费**
                    //（`BotBrain.cs:5233`），而这里 P117 写的是 `EnterState(Travel)` →
                    // `ProcessTravel` 根本不看 `_travelHops` → **队列永远不消费** →
                    // 假人走 AutoPath 硬跑（几百格），跑不到就卡几百秒。
                    //
                    // 单刷侧的对应代码（`BotBrain.cs:4450`）就是 `EnterState(Teleport)`，这里照抄。
                    EnterState(BotState.Teleport, "集合：传送去集合图", TimeSpan.FromMinutes(3));
                }

                return false;      // 交回状态机（Travel 的推进靠它，D-11 的教训）
            }

            // 到了集合图 → 清掉「去集合图」计时（下次重新算）
            team.AssembleTravelSince = default;

            // ---- ② 在集合图但不在安全区（**已放弃精确集合的不再进**）----
            if (BotPerception.InSafeZone(_player))
            {
                // 进圈了 → 清掉超时计时与放弃标记（下一轮集合重新计）
                _teamSafeZoneSince = default;
                _teamSafeZoneGiveUp = false;
            }
            else if (!_teamSafeZoneGiveUp)
            {
                // P120（2026-12-02 生产实测）：**60 秒走不到安全区就放弃精确集合**。
                // 现场 BOT#49 在潘夜村 (158,147) `Travel` 562 秒不动（AutoPath 被其他假人挡住）。
                if (_teamSafeZoneSince == default)
                    _teamSafeZoneSince = SEnvir.Now;

                if (SEnvir.Now - _teamSafeZoneSince > TimeSpan.FromSeconds(60))
                {
                    BotLog.Info(Profile.Seq, string.Format(
                        "集合：60 秒没走到安全区（{0},{1}），放弃精确集合，直接进卖货流程",
                        _player.CurrentLocation.X, _player.CurrentLocation.Y));

                    _teamSafeZoneSince = default;
                    _teamSafeZoneGiveUp = true;
                    _teamStep = TeamAssembleStep.Selling;

                    return false;      // 下一帧 ② 被 `_teamSafeZoneGiveUp` 跳过 → 走 ③ Selling
                }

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

                Point safe = TownPoint(assembleMap);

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
                    bool started = AutoPathService.Instance.TryStart(_player, assembleMap, safe)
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
                // 又不能给它设 `_travelMap = assembleMap` —— 那样 `ProcessTravel` 会判定
                // 「已到达目标地图」→ Cancel 路径 + GoHunt → 又跑出去打怪了。
                //
                // 正确做法：进 `Travel` 但打上 **「同图导航」** 标记，让 `ProcessTravel` 跳过「到达判定」。
                // （不能 `return true` —— AutoPath 的推进要靠 switch 里的状态机跑，这是 D-11 的教训。）
                _travelSameMapNav = true;
                _travelMap = assembleMap;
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

                    _player.OneKeySell(storeToWarehouse: false, potionLevel: 0, botMode: true);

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
                        // P64（2026-11-29 实测）：**先算「是否全满」再置 `_repairAllEquipment = false`**。
                        // 原来先置 false（阈值 100% → 15%）再求值，装备 25%~86% 全不算「破损」，
                        // 于是永远打印「耐久全满=True」，把「一件没修上」的事实盖住了。
                        //
                        // P64 收紧（2026-11-29 23:46）：**用 15% 判「是否还有见底的」**。
                        // 用 100% 时战斗中装备一直在磨损，任何微小损耗都算「未满」→ 30/30 全是
                        // 「修理未完成」的假告警。真正的告警只该针对「快修不了」的那几件。
                        bool allFull = !HasBrokenEquipment(RepairDurabilityPercent);

                        _repairAllEquipment = false;
                        _tradeIsRepair = false;

                        _teamStep = TeamAssembleStep.Restocking;
                        _teamRestockAt = SEnvir.Now;

                        // 走满轮次还没修满 = 明确告警（Warn），别用 Info 混过去。
                        if (!allFull)
                        {
                            BotLog.Warn(Profile.Seq, string.Format(
                                "集合：修理未完成（{0} 轮用完，仍有装备未满），按现状继续补给",
                                _teamRepairAttempts));
                        }
                        else
                        {
                            BotLog.Info(Profile.Seq, string.Format(
                                "集合：修理完成（{0} 轮，耐久全满=True），开始补给",
                                _teamRepairAttempts));
                        }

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

                        // P63（2026-11-29 实测）：**必须自己设 `_tradeDest`**。
                        //
                        // 单刷修理走 `TryStartTrade` → `SetTradeTarget` → 设了 `_tradeDest`；
                        // 集合修理只设了 `_tradeItemType`，`ProcessTrade` 拿到 `_tradeDest == null`
                        // 直接 `FinishTrade("没有任何地图收 X，放弃这趟卖货")` —— **一件都没修**。
                        //
                        // 现场 冰棱锥（BOT#04，35 级法师）：23:06 集合修理 3 轮全部
                        //   `Idle → Trade：集合：回城修理装备` → 立即 `没有任何地图收 武器/护甲/头盔`
                        //   → 3 轮后报「修理完成（3 轮，耐久全满=True）」，
                        //   而 DB 里全身 25%~86%（头盔 51%、戒指 25%），8 小时没修上。
                        MapInfo repairHome = _player.Character?.BindPoint?.BindRegion?.Map;

                        _tradeDest = ResolveRepairDestination(_tradeItemType, _player.CurrentMap, repairHome);

                        if (_tradeDest == null)
                        {
                            // 这一类真的没地方修 → 标记已试、换下一类，不要进 Trade 空转。
                            BotLog.Warn(Profile.Seq, string.Format(
                                "集合修理：找不到 {0} 的修理铺，跳过这一类", BotText.Item(_tradeItemType)));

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
                    //
                    // P152 诊断（2026-12-06 用户要求，**验证完删除**）：
                    // 现场矛盾 —— 02:12:32 `集合完成（6/6 人）` 时，祝黑娆（法师）蓝药 **0**，
                    // 但 `NeedTeamRestock` 对「法师蓝 < 20」应返回 true（不完成）。
                    // 这里每 30 秒打印一次判定所需的全部输入，确认是哪一项与钩子读数不一致。
                    bool needRestock = NeedTeamRestock();

                    if (SEnvir.Now >= _restockProbeAt)
                    {
                        _restockProbeAt = SEnvir.Now.AddSeconds(30);

                        BotLog.Info(Profile.Seq, string.Format(
                            "[补给诊断] 职业={0} Lv{1} 红={2} 蓝={3} 卷={4} 空格={5} Need={6} State={7} 同图队长={8}",
                            _player.Class, _player.Level,
                            BotActions.CountPotion(_player, Stat.Health),
                            BotActions.CountPotion(_player, Stat.Mana),
                            BotActions.CountTownScroll(_player),
                            BotPerception.FreeInventorySlots(_player),
                            needRestock, State,
                            team.Leader?.Player?.CurrentMap == _player.CurrentMap));
                    }

                    if (!needRestock)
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

        // ============================================================
        // 组队流程（2026-12-01 从 BotBrain.cs 整体搬迁，逻辑零改动）
        // ============================================================


        /// <summary>
        /// 组队战斗分支入口。
        /// <para>
        /// <b>为什么要单独一套</b>（用户 2026-11-25 要求）：组队和单刷的过图、攻击、补给、辅助、保护
        /// 全都不一样 —— 单刷目标是「自己活下来」，组队目标是「队伍活下来 + 远程有输出环境」。
        /// 在单刷状态机上打补丁只会越补越乱，所以队伍成员直接走这里。
        /// </para>
        /// <para>
        /// 只接管「战斗区」的四个状态（Fight / GoHunt / Idle / Loot）；
        /// Travel / Restock / Trade / Dead 流程复杂且通用，仍交给原状态机。
        /// </para>
        /// </summary>
        private bool ProcessTeamCombat()
        {
            BotTeam team = Team;

            if (team == null) return false;

            if (State != BotState.Fight && State != BotState.GoHunt
                && State != BotState.Idle && State != BotState.Loot) return false;

            // M9（2026-11-26）：**拾取也归组队分支管**，但带归队闸门。
            // 原来 Loot 不在接管范围 → 队员跑去捡东西，队长已经走远，捡完就掉队。
            // 引擎的掉落搜索半径是 `LootRadius=8`，天然在经验线内；真正的风险是「离队长太远还去捡」。
            if (State == BotState.Loot)
            {
                PlayerObject leaderPlayer = team.Leader?.Player;

                if (leaderPlayer != null && leaderPlayer.CurrentMap == _player.CurrentMap
                    && BotNavigator.Distance(_player.CurrentLocation, leaderPlayer.CurrentLocation)
                       > Math.Max(5, Config.BotTeamFightRadius))
                {
                    EnterState(BotState.Idle, "离队长太远，先归队再捡", TimeSpan.FromSeconds(2));

                    return true;
                }

                ProcessLoot();

                return true;
            }

            switch (TeamRole)
            {
                case BotTeamRole.Leader:
                    return ProcessTeamLeaderCombat(team);
                case BotTeamRole.Healer:
                    return ProcessTeamHealerCombat(team);
                case BotTeamRole.Guard:
                    return ProcessGuard();
                default:
                    return ProcessTeamDpsCombat(team);
            }
        }


        /// <summary>
        /// 队长（战士 / 无战士时的刺客）：拉怪 + 抗伤 + 不把远程甩下。
        /// <para>
        /// 拉怪节奏：走向最近的怪，一次拉 3~5 只；周围怪 &gt;8 只先退；血 &lt;30% 回队伍中间等道士奶。
        /// </para>
        /// </summary>
        private bool ProcessTeamLeaderCombat(BotTeam team)
        {
            // C（2026-11-26 用户定案）：**队伍还没到目标图 → 不在这里选怪**。
            // 双保险：即使有别的路径漏到组队战斗分支，也不会让队长跑去刷怪点（现场 T1 石心胆）。
            //
            // D-15（2026-11-27 实测）：**但途中被怪打必须还手，脱战后必须交回状态机**。
            // 现场 T1：队长 山中樵夫 在失乐园被 食人花 打进 `Fight` → 本分支直接 `return true` →
            // 既不还击、也不走位、也不切状态 → `State` 永远停在 Fight，
            // 5 名队员在等「战士接敌」→ **整队 6 人静默 3 分钟零日志**。
            //
            // 2026-11-27：洞穴区（目标图及相邻层）**允许主动拉怪**（边清怪边走）；
            // 只有洞穴区之外才退化成「只还击当前目标」。
            MapInfo combatMap = _player.CurrentMap?.Info;

            bool inCaveArea = team.DestinationMap != null && combatMap != null
                              && (combatMap == team.DestinationMap
                                  || Math.Abs(combatMap.Index - team.DestinationMap.Index) <= 1);

            if (!inCaveArea)
            {
                MonsterObject threat = _target;

                if (threat != null && !threat.Dead && threat.Node != null && threat.Visible)
                {
                    // 只还击「已经打到自己身上的那一只」，不另选目标、不去刷怪点。
                    int threatDistance = BotNavigator.Distance(_player.CurrentLocation, threat.CurrentLocation);

                    if (threatDistance > 1)
                        BotNavigator.TryStepTowards(_player, threat.CurrentLocation);
                    else if (BotSkills.TryCastAttack(_player, threat))
                        LastMagic = BotText.Magic(BotSkills.PickAttack(_player, threat));
                    else
                        BotActions.TryAttack(_player, threat);

                    return true;
                }

                // 没有目标 → 脱战：交回 `switch`，由 `ProcessFight` 收尾并把 Travel 接续回来。
                return false;
            }

            // P56（2026-11-29）：**队长在中间层（目标图 ±1 但不是目标图）不主动拉新怪**。
            //
            // 现场 T1 队长 山中樵夫：10 分钟停在石刻墓穴1层，在 46,107 / 98,62 / 119,49
            // 三个点之间反复「去刷怪点 → 超时 → 再选」，从来不带队上 2 层。
            // 原因：`inCaveArea` 把「目标图 ±1」都算洞穴区 → 队长在这里一直 `PickTeamTarget` 拉怪 →
            // 打完又选新怪 → 永远不带队。中间层只需要**边打边走**，不需要专门拉怪。
            bool atDestination = combatMap == team.DestinationMap;

            if (!atDestination)
            {
                MonsterObject middleThreat = _target;

                if (middleThreat != null && !middleThreat.Dead && middleThreat.Node != null && middleThreat.Visible
                    && BotNavigator.Distance(_player.CurrentLocation, middleThreat.CurrentLocation) <= 2)
                {
                    if (!BotSkills.TryCastAttack(_player, middleThreat))
                        BotActions.TryAttack(_player, middleThreat);

                    return true;
                }

                // 没贴身怪 → 交给中间层分段推进（走 12 格 → 停 3 秒清一轮）。
                return ProcessTeamAdvance(team);
            }

            // M4（2026-11-26 P4）：**经验线守卫** —— 队员超出 18 格，队长不换新目标、不推进。
            // 18 = Config.MaxViewRange，是组队经验/掉落的共享上限；19 格外的队员跟着走也拿不到经验，
            // 还会被怪逐个截住。已经在打的目标不中断（下面照常出手），只是不再拉新怪。
            int fightLine = Math.Max(5, Config.BotTeamFightRadius);

            int farthest = team.MaxMemberDistance();

            if (farthest != int.MaxValue && farthest > fightLine
                && (_target == null || BotNavigator.Distance(_player.CurrentLocation, _target.CurrentLocation) > 1))
            {
                if (State != BotState.Idle)
                    EnterState(BotState.Idle, string.Format("队员在经验线外（>{0} 格），等其进线", fightLine),
                        TimeSpan.FromSeconds(2));

                return true;
            }

            // 血线告急：退回队伍保护圈（不烧卷，等道士治疗）。
            if (BotPerception.HealthPercent(_player) < 30)
            {
                if (TryTeamRetreat(team, 2)) return true;
            }

            // 怪太多（>8 只）：不硬扛，先退。
            if (BotPerception.CountMonstersAround(_player, 3) > 8)
            {
                if (TryTeamRetreat(team, 3)) return true;
            }

            MonsterObject target = PickTeamTarget(team, HuntRadius);

            if (target == null)
            {
                // 脱战：清掉集火信号（远程下一场要重新等战士出手）。
                team.ResetCombat();

                // M6.2（2026-11-26 P4）：**分段清怪推进** —— 锚点周围清空才前进一小段。
                return ProcessTeamAdvance(team);
            }

            // 有目标：刷新「最后一次看到目标」的时间。
            _lastTeamTargetTime = SEnvir.Now;

            int distance = BotNavigator.Distance(_player.CurrentLocation, target.CurrentLocation);

            // 队伍集火用：队长把当前目标挂到 _target，队员优先打同一只。
            // 走 SetTarget 而不是直接赋值 —— 它负责认领（BotClaims）与旧目标释放。
            if (!ReferenceEquals(_target, target)) SetTarget(target);

            // 集火信号（2026-11-25 v2）：全队只打战士锁定的这一只。
            team.SetFocus(target);

            // P54（2026-11-29 实测）：**先判距离，再决定状态**。
            //
            // 现场 刀锋雪（BOT#07，T1 队长）：目标在 11~12 格（`PickTeamTarget` 搜索半径 12）时
            //   `GoHunt → Fight：队伍接敌` 与 `Fight → GoHunt：目标太远，走过去` **每 0.25 秒成对出现**，
            //   走位指令互相覆盖 → 位置从 35,29 跑到 78,44，离刷怪点越来越远（用户「原地反复往返跑」）。
            // 原因：原来这里**无条件**先切 Fight，紧接着 `distance > 10` 又切 GoHunt —— 每帧两次 EnterState。
            // 现在把 Fight 切换挪到追怪分支之后，距离决定状态，只切一次。

            // 追怪上限 10 格：超过就回队伍，不能把远程甩在身后。
            //
            // M15（2026-11-26 自查）：原来这里只 `EnterState(GoHunt)` + `return true`，**不走也不打**。
            // `PickTeamTarget` 的搜索半径是 12，目标落在 11~12 格时：
            // 下一帧又选中同一只 → 又切 GoHunt → 队长永远停在 11~12 格（现场「站着不动」）。
            // 现在改成「朝目标走一步」，走不动 3 次才放弃目标。
            if (distance > 10)
            {
                if (!ReferenceEquals(_teamChaseTarget, target))
                {
                    _teamChaseTarget = target;
                    _teamChaseBlocked = 0;
                }

                BotMoveResult chase = BotNavigator.TryStepTowards(_player, target.CurrentLocation);

                if (chase == BotMoveResult.Moved || chase == BotMoveResult.Busy)
                {
                    if (State != BotState.GoHunt)
                        EnterState(BotState.GoHunt, "目标太远，走过去", TimeSpan.FromSeconds(10));

                    return true;
                }

                _teamChaseBlocked++;

                if (_teamChaseBlocked < 3) return true;

                // 连续 3 次走不动：放弃这只（交给 §5.3 分段推进 / 下一个目标）。
                BotLog.Debug(Profile.Seq, "队长追怪走不动 3 次，放弃目标：" + target.Name);

                _teamChaseTarget = null;
                _teamChaseBlocked = 0;

                SetTarget(null);

                team.ResetCombat();

                if (State != BotState.GoHunt)
                    EnterState(BotState.GoHunt, "目标走不到，换点", TimeSpan.FromSeconds(10));

                return true;
            }

            // 距离回到 10 格内（P54：到这里才切 Fight，不会再和 GoHunt 互相覆盖）。
            if (State != BotState.Fight)
                EnterState(BotState.Fight, "队伍接敌", TimeSpan.FromSeconds(30));

            // 清掉追怪计数（下次再远时重新计）。
            _teamChaseTarget = null;
            _teamChaseBlocked = 0;

            if (distance > 1)
            {
                BotNavigator.TryStepTowards(_player, target.CurrentLocation);
                return true;
            }

            // 贴身：技能优先，其次平砍。
            if (BotSkills.TryCastAttack(_player, target))
            {
                LastMagic = BotText.Magic(BotSkills.PickAttack(_player, target));

                // 战士出手 → 远程可以开火（2026-11-25 v2）。
                team.MarkEngaged();

                return true;
            }

            if (BotActions.TryAttack(_player, target))
                team.MarkEngaged();

            return true;
        }


        /// <summary>
        /// 分段清怪推进（M6.2 / P4，2026-11-26）。
        /// <para>
        /// 目标图里 12 格内没有可打目标时走这里：<b>锚点周围清空 → 前进一小段 → 再清</b>，
        /// 不许一路直冲图深处（直冲会把身后的怪连成一串，最后一个人进图就被围死）。
        /// </para>
        /// <para>
        /// 与 §5.3 一致：① 队员超出经验线 → 原地等；② 连续 3 个锚点无怪 → 图内换点；
        /// ③ 否则朝最近的未清空刷怪区前进 ≤ `BotTeamAdvanceStep` 格。
        /// </para>
        /// </summary>
        private bool ProcessTeamAdvance(BotTeam team)
        {
            MapInfo destination = team.DestinationMap;
            MapInfo here = _player.CurrentMap?.Info;

            if (destination == null)
            {
                // 阶段 E（2026-12-01 用户确认实施）：**不再借用单刷状态机**。
                //
                // 原来这里是 `if (State == GoHunt) ProcessGoHunt(); else ProcessIdle();`，
                // 属于组队与单刷之间唯一的流程级耦合 —— 改单刷的 `ProcessGoHunt` 会直接影响组队。
                // 现在改成组队专用实现 `ProcessTeamIdleStep`：只做「在本图重选一个推进锚点」，
                // 不碰单刷的选点表 / 拉黑表 / 跨图决策。
                return ProcessTeamIdleStep(team, "目标图为空");
            }

            // 2026-11-27：**中间层（如 1 层）不在这里推进** —— 推进由 `ProcessTeamLead` 的
            // 「中间层分段推进」负责（走 12 格 → 停 → 清怪 → 再走），这里只管最终目标图。
            // 也不能走 GoHunt：那会去「本图刷怪点」，把人钉在 1 层不上 2 层。
            if (here != destination)
            {
                if (here != null && Math.Abs(here.Index - destination.Index) <= 1)
                    return true;

                // P143-B 撤回（2026-12-04）：这里改不了「带队去目标图」。
                //
                // 原因：城里（`!inCaveArea`）时 `ProcessTeamLeaderCombat` 会 `return false`，
                // **根本走不到 `ProcessTeamAdvance`** —— 本方法只在「中间层/目标图」执行。
                // 「带队去目标图」的正路在 `ProcessTeamLead` 的 `TryTravelToHuntMap(destination)`（约 2707 行）。
                return ProcessTeamIdleStep(team, "不在目标图");
            }

            int line = Math.Max(5, Config.BotTeamFightRadius);

            // ① 队员在经验线外：原地等（与 §5.2 ② 同一判据）。
            //
            // P137（2026-12-03 用户否决 30 秒上限）：**必须无限期等**。
            //
            // 用户原话：「等队员加 30 秒上限这个不能要，如果掉队一个人只能被怪围死。」
            // 确实如此 —— 队长走了，掉队的队员一个人在怪堆里，没有队友分担伤害/治疗，
            // 必然被围死。宁可整队慢一点，也不能把队员丢下。
            //
            // 所以恢复原逻辑：只要有人在 18 格外，队长就原地等（Idle）。
            // 队员卡住的问题由 `ProcessTeamFollow` 的归队逻辑解决，不是靠队长放弃他们。
            int farthest = team.MaxMemberDistance();

            if (farthest != int.MaxValue && farthest > line)
            {
                if (State != BotState.Idle)
                    EnterState(BotState.Idle, string.Format("推进等队员（>{0} 格）", line), TimeSpan.FromSeconds(2));

                return true;
            }

            int clearRadius = Math.Max(2, Config.BotTeamAdvanceClearRadius);

            // P136（2026-12-03 生产实测）：**删掉「本片清完换点」的 ② 分支**。
            //
            // 演进过程：
            //   P133：③ 的锚点从「当前位置」改成「选中的点」→ 还是走不到
            //   P134：② 的锚点重置改 `default` → 还是走不到
            //   P135：② 的采样从「每帧」改成「5 秒」→ 本段移动 >50 格占 73%（**确实在走**），
            //         但到达率仍只有 **2.8%**（5 True / 174 False）。
            //
            // 根因：**15 秒就换点（3 × 5 秒）→ 目标一直变**。
            // 队长 3 分钟能走 50~90 格，但目标每 15 秒换一次（常在 150+ 格外）→ **永远追不上**。
            //
            // 现在：**删掉 ②** —— 只靠 ③ 的「到达锚点（≤3 格）→ 清锚点 → 重选」。
            // 这样锚点会稳定到「队长真的走到」为止；锚点周围有怪时由 `ProcessTeamCombat` 接管，
            // 打完继续走向同一个锚点。
            //
            // `_advanceEmptyAnchors` / `_advanceEmptyCheckAt` 保留字段（其他地方可能引用），
            // 但不再在这里使用。

            // ③ **走向锚点**（P133，2026-12-03 生产实测：原来这里写反了）。
            //
            // 原实现：
            //   `if (Distance(现在, _advanceAnchor) >= step) { _advanceAnchor = 现在; return true; }`
            // 而 `_advanceAnchor` 初始是 `_player.CurrentLocation`（当前位置，不是选中的点）→
            // 队长一动就 ≥12 格 → 锚点重置 → **`FindAdvanceGoal` 几乎不被调用**；
            // 即使调用了，选中的 50+ 格外的点也永远走不过去（下一步又「离锚点 ≥12 → 重置」）。
            //
            // 现场（用户）：`队长到练级图后还是在一个区域转圈，往下跑 20 格就有一片怪但不去`。
            // 钩子数据：选点覆盖 X 11~282（全图）、距离 >60 占 70% —— **选点是对的，但从来没被走**。
            //
            // 现在：**锚点 = 选中的点**，走到锚点（≤3 格）才清掉重选。
            if (_advanceAnchor == default)
            {
                Point picked = FindAdvanceGoal(destination, clearRadius);

                // P121 诊断钩子（每队 3 分钟一条）：打印选中的点 + 是否走到。**验证完删除**。
                //
                // P133：**间隔从 60 秒改 3 分钟** —— 选中的点常在 100+ 格外，
                // 60 秒 × 0.6 秒/格 = 36 格，永远「到达=False」，分不清「真没走」还是「来不及」。
                if (SEnvir.Now >= team.NextAdvanceProbeAt)
                {
                    team.NextAdvanceProbeAt = SEnvir.Now.AddMinutes(3);

                    ProbeAdvanceSelection(team, destination, picked);
                }

                if (picked == default)
                {
                    // 本图真的没有可用点 → 交给 ② 的换点逻辑（或上层换图）
                    _advanceEmptyAnchors = 0;

                    return ProcessTeamIdleStep(team, "本图无可达点");
                }

                _advanceAnchor = picked;
            }

            // 到达锚点 → 清掉，下次重新选
            if (BotNavigator.Distance(_player.CurrentLocation, _advanceAnchor) <= 3)
            {
                _advanceAnchor = default;
                _advanceEmptyAnchors = 0;

                return true;
            }

            // 走向锚点
            if (State != BotState.GoHunt)
                EnterState(BotState.GoHunt,
                    string.Format("组队推进：走向 ({0},{1})", _advanceAnchor.X, _advanceAnchor.Y),
                    TimeSpan.FromSeconds(10));

            BotMoveResult move = BotNavigator.TryStepTowards(_player, _advanceAnchor);

            if (move == BotMoveResult.Moved || move == BotMoveResult.Busy)
            {
                _advanceBlocked = 0;
                return true;
            }

            // 走不动 3 次 → 清锚点换一个（P133：保留原来的「走不动换点」兜底）
            _advanceBlocked++;

            if (_advanceBlocked >= 3)
            {
                _advanceBlocked = 0;
                _advanceAnchor = default;

                BotLog.Debug(Profile.Seq, "推进走不动 3 次，图内换点");

                return ProcessTeamIdleStep(team, "推进走不动");
            }

            return true;
        }

        /// <summary>
        /// 组队专用的「换点」实现（阶段 E，2026-12-01 用户确认实施）。
        /// <para>
        /// <b>替代原来 5 处 `if (State == GoHunt) ProcessGoHunt(); else ProcessIdle();`</b>。
        /// 那 5 处是组队与单刷之间唯一的流程级耦合：改单刷的 `ProcessGoHunt` / `ProcessIdle`
        /// 会直接影响组队推进。这里给出组队自己的版本，**完全不碰单刷的选点表、拉黑表、跨图决策**。
        /// </para>
        /// <para>
        /// <b>行为约定</b>（比借用单刷更保守，这是刻意的）：
        /// <list type="bullet">
        /// <item>把锚点挪到当前位置，让下一帧 `ProcessTeamAdvance` 重新 `FindAdvanceGoal`；</item>
        /// <item>状态切 `Idle` 并给 2 秒喘息 —— 组队推进是「分段清怪」，停一下不会掉队，
        /// 反而能让 `ProcessTeamCombat` 把这一片的怪清掉；</item>
        /// <item><b>不跨图、不拉黑刷怪点、不改 `_huntPoint`</b> —— 换图由 `ProcessTeamLead` 统一管，
        /// 组队里任何一个人自己跑去跨图都会把队伍拆散（M2 / P44 的历史教训）。</item>
        /// </list>
        /// </para>
        /// </summary>
        /// <param name="team">当前队伍。</param>
        /// <param name="reason">触发原因（进日志与 `LastDetail`，方便后台定位）。</param>
        private bool ProcessTeamIdleStep(BotTeam team, string reason)
        {
            // 锚点必须挪走，否则下一帧 `CountMonstersAround(老锚点)` 还是 0，
            // 立刻又触发同一条分支 —— 那就从「借用单刷」变成「组队内死循环」了。
            _advanceEmptyAnchors = 0;
            _advanceBlocked = 0;

            // P120（2026-12-02 生产实测）：**真的换点，不是只切 Idle**。
            //
            // 现场：`ProcessTeamAdvance` 的 ②「连续 3 个锚点没怪」每 3 帧触发一次，
            // 而本方法原来只做 `EnterState(Idle, 2 秒)` —— 锚点 = 当前位置、计数清零，
            // 下一帧又判定「没怪」→ 又触发 → **死循环**。
            // 表现：后台 `LastDetail` 永远停在「组队推进：本片清完换点」，一步没走。
            //
            // 现在：真去 `FindAdvanceGoal` 找一个新点并走过去；找不到点才退化成 Idle。
            MapInfo destination = team.DestinationMap;

            Point goal = destination != null
                ? FindAdvanceGoal(destination, Math.Max(2, Config.BotTeamAdvanceClearRadius))
                : default;

            if (goal == default)
            {
                _advanceAnchor = _player.CurrentLocation;

                LastDetail = string.Format("组队推进：{0}（本图无可达点）", reason);

                if (State != BotState.Idle)
                    EnterState(BotState.Idle, LastDetail, TimeSpan.FromSeconds(2));

                return true;
            }

            _advanceAnchor = goal;

            LastDetail = string.Format("组队推进：{0}（去 {1},{2}）", reason, goal.X, goal.Y);

            BotNavigator.TryStepTowards(_player, goal);

            return true;
        }


        /// <summary>
        /// 补人（P132-②，2026-12-03 用户定案）：从「没组队的、等级差 ≤ 8、职业配额内」的假人里招。
        /// <para>
        /// 复用 <see cref="BotSocial.PickTeamMatesForTeam"/>（已处理在线 / 未入队 / 死亡 / 等级差 / 职业配额 / 退队冷却）。
        /// 邀请流程照抄 <c>BuildOneTeam</c>：`GroupInvite` → `GroupJoin` → `Attach`。
        /// </para>
        /// </summary>
        /// <returns>实际补进的人数。</returns>
        private int TryRecruitMembers(BotTeam team)
        {
            PlayerObject leader = team.Leader?.Player;

            if (leader == null || leader.Node == null) return 0;

            List<PlayerObject> mates = BotSocial.PickTeamMatesForTeam(leader, team);

            if (mates == null || mates.Count == 0) return 0;

            int need = Math.Max(2, Config.BotTeamSize) - team.Members.Count;
            int recruited = 0;

            foreach (PlayerObject mate in mates)
            {
                if (recruited >= need) break;

                leader.GroupInvite(mate.Name);

                if (mate.GroupInvitation != null)
                    mate.GroupJoin();

                if (mate.GroupMembers == null) continue;

                team.Attach(mate.Bot, BotSocial.RoleForClass(mate.Class));

                recruited++;
            }

            return recruited;
        }

        /// <summary>
        /// 组队选点诊断钩子（P121，2026-12-02 用户要求，**验证完删除**）。
        /// <para>
        /// 打印：目标图、刷怪区数量、总点数、每个区的包围盒（名字/等级/点数/X 范围/Y 范围）、
        /// 本次选中的点、距离、该点 8 格内的活怪数。
        /// </para>
        /// <para>
        /// 用途：确认「刷怪区是否分散在全图」—— 如果所有区都挤在一小片，
        /// 那是**地图配置问题**（`RespawnInfo` 配少了），改代码没用。
        /// </para>
        /// </summary>
        private void ProbeAdvanceSelection(BotTeam team, MapInfo destination, Point goal)
        {
            if (destination == null) return;

            Map map = SEnvir.GetMap(destination);

            if (map == null) return;

            System.Text.StringBuilder sb = new System.Text.StringBuilder();

            int regionCount = 0;
            int totalPoints = 0;

            foreach (RespawnInfo respawn in SEnvir.RespawnInfoList.Binding)
            {
                if (respawn?.Region?.Map != destination) continue;

                List<Point> pts = respawn.Region.PointList;

                if (pts == null || pts.Count == 0) continue;

                int x0 = int.MaxValue, x1 = int.MinValue;
                int y0 = int.MaxValue, y1 = int.MinValue;

                foreach (Point p in pts)
                {
                    if (p.X < x0) x0 = p.X;
                    if (p.X > x1) x1 = p.X;
                    if (p.Y < y0) y0 = p.Y;
                    if (p.Y > y1) y1 = p.Y;
                }

                totalPoints += pts.Count;

                sb.Append(string.Format("｜{0}[{1}] Lv{2} 点{3} X{4}~{5} Y{6}~{7}",
                    regionCount++, respawn.Monster?.MonsterName ?? "?", respawn.Monster?.Level ?? 0,
                    pts.Count, x0, x1, y0, y1));
            }

            int monstersAtGoal = goal == default ? -1 : BotPerception.CountMonstersAround(goal, 8, map);

            // P133（2026-12-03 用户要求）：**加上「上次选点有没有走到」+ 队伍号**。
            //
            // 现场：用户观察「队长到练级图后还是在一个区域转圈，往下跑 20 格就有一片怪但不去」。
            // 现有钩子只打印「选中的点」，**不打印「是否走到」** —— 选点对了但没走过去也看不出来。
            // 而且 `BotLog.Info(0, ...)` 没有队伍号，无法按队统计。
            string lastInfo = string.Empty;

            if (_probeLastGoal != default && _probeLastGoalAt != default)
            {
                int distToLast = BotNavigator.Distance(_player.CurrentLocation, _probeLastGoal);
                bool arrived = distToLast <= 3;
                double elapsed = (SEnvir.Now - _probeLastGoalAt).TotalSeconds;

                // P135：**「本段移动」比「接近度」可靠** —— 锚点每轮都可能换新点，
                // 「距上次点」变小不代表在接近（可能绕路），但「本段移动」直接反映有没有在走。
                int moved = _probeLastPos == default
                    ? -1
                    : BotNavigator.Distance(_probeLastPos, _player.CurrentLocation);

                lastInfo = string.Format("｜上次点=({0},{1}) 到达={2} 距上次点={3} 本段移动={4} 用时={5:N0}s",
                    _probeLastGoal.X, _probeLastGoal.Y, arrived, distToLast, moved, elapsed);
            }

            _probeLastPos = _player.CurrentLocation;

            if (goal != default)
            {
                _probeLastGoal = goal;
                _probeLastGoalAt = SEnvir.Now;
            }

            BotLog.Info(0, string.Format(
                "[组队选点] T{0} 图={1} 刷怪区={2} 总点={3} 选中={4} 距离={5} 该点8格怪={6} 队长=({7},{8}){9}{10}",
                team.Number, destination.Description, regionCount, totalPoints,
                goal == default ? "无" : string.Format("({0},{1})", goal.X, goal.Y),
                goal == default ? -1 : BotNavigator.Distance(_player.CurrentLocation, goal),
                monstersAtGoal,
                _player.CurrentLocation.X, _player.CurrentLocation.Y,
                lastInfo, sb.ToString()));
        }

        /// <summary>
        /// 推进目标点（P125，2026-12-02 用户方案重写）。
        /// <para>
        /// **原实现只选「离自己最近的未清点」** → 永远在同一片 7 格范围内打转。
        /// 钩子实测（`[组队选点]`）：
        /// <code>
        /// 潘夜石窟1层 刷怪区=3 总点=33297 选中=(128,161) 距离=7 该点8格怪=0
        /// </code>
        /// 而刷怪区包围盒是 `X2~193 Y12~190`（几乎全图）—— **有货的地方很多，只是没被选中**。
        /// </para>
        /// <para>
        /// **新逻辑**（与单刷 `TryPickHuntPoint` 同口径 + 验怪）：
        /// <list type="number">
        /// <item>排除「已在清空半径内」和「脚边 8 格」；</item>
        /// <item>用**队友位置**算负载分（`HuntLoadWeight`）；</item>
        /// <item>排序：距离 `Take(40)` → 负载轻 → **随机打散**；</item>
        /// <item>在候选里验证「该点 8 格内有活怪」（最多验 5 个，避免每帧扫全图）。</item>
        /// </list>
        /// </para>
        /// <para>
        /// **结果缓存 3 秒**（`_advanceGoalCache`）：本方法每帧被调，选点比原来贵得多。
        /// </para>
        /// </summary>
        private Point FindAdvanceGoal(MapInfo destination, int clearRadius)
        {
            if (destination == null) return default;

            // 3 秒缓存（同图才复用）
            if (_teamAdvanceGoalCache != default
                && _teamAdvanceGoalMapIndex == destination.Index
                && SEnvir.Now - _teamAdvanceGoalCacheAt < TimeSpan.FromSeconds(3))
            {
                return _teamAdvanceGoalCache;
            }

            List<Point> points = RespawnPointsOf(destination);

            if (points.Count == 0) return default;

            Point origin = _player.CurrentLocation;

            // ① 过滤：清空半径内 + 脚边 8 格
            List<Point> pool = new List<Point>();

            for (int i = 0; i < points.Count; i++)
            {
                Point p = points[i];

                int distance = BotNavigator.Distance(origin, p);

                if (distance <= clearRadius) continue;
                if (distance < 8) continue;          // P125：和单刷同口径，避免原地打转

                pool.Add(p);
            }

            if (pool.Count == 0) return default;

            // ② 队友位置（算负载分用）—— `BotBrain` 没有 Members，走 `Team.Members`
            List<Point> memberLocations = new List<Point>();

            BotTeam currentTeam = Team;

            if (currentTeam != null)
            {
                for (int i = 0; i < currentTeam.Members.Count; i++)
                {
                    PlayerObject m = currentTeam.Members[i]?.Player;

                    if (m?.CurrentMap?.Info != destination) continue;

                    memberLocations.Add(m.CurrentLocation);
                }
            }

            // ③ **全图随机采样 40 个点** → 负载轻 → 随机打散
            //
            // P125 修正（2026-12-02 实测）：原来是 `OrderBy(距离).Take(40)` ——
            // 那是「**最近的 40 个点**」，实测距离全是 8~15 格，**还是只在一片区域**。
            // 现场钩子：`距离=7` 25 条、`距离=8` 4 条（总点数 9 万+，覆盖 X7~378）。
            //
            // 改成「从全图点里随机抽 40 个」—— 这样近的远的都有机会，
            // 配合负载分（队友位置）和二次随机，才能真正覆盖整张地图。
            // 用户方案原话：「在覆盖整个目标地图范围里随机选点」。
            List<Point> sample = new List<Point>();

            int sampleCount = Math.Min(40, pool.Count);

            for (int i = 0; i < sampleCount; i++)
            {
                sample.Add(pool[SEnvir.Random.Next(pool.Count)]);
            }

            List<Point> nearest = sample
                .Select(p => (Point: p,
                    Load: BotPerception.HuntLoadWeight(p, memberLocations, LoadPointRadius, null)))
                .OrderBy(x => x.Load)
                .ThenBy(x => SEnvir.Random.Next())
                .Select(x => x.Point)
                .ToList();

            if (nearest.Count == 0) return default;

            // ④ 验怪：候选里最多验 5 个「该点 8 格内有活怪」
            Map map = SEnvir.GetMap(destination);

            Point chosen = nearest[0];

            if (map != null)
            {
                int checkedCount = 0;

                for (int i = 0; i < nearest.Count && checkedCount < 5; i++)
                {
                    checkedCount++;      // P125：**每次都要计数**（否则找不到怪时会验完 40 个）

                    if (BotPerception.CountMonstersAround(nearest[i], 8, map) <= 0) continue;

                    chosen = nearest[i];

                    break;
                }
            }

            // 缓存
            _teamAdvanceGoalCache = chosen;
            _teamAdvanceGoalCacheAt = SEnvir.Now;
            _teamAdvanceGoalMapIndex = destination.Index;

            return chosen;
        }

        /// <summary>
        /// 某张图上全部刷怪区点的扁平列表（B3，2026-12-01）。
        /// <para>
        /// 首次调用时按 <c>Map.Index</c> 建一次索引，之后全是字典查表 + 数组遍历。
        /// <b>地图数据是静态的</b>（来自 System.db，只在启动/重载时变），
        /// 所以由 <see cref="BotRoster.Start"/> 负责调 <see cref="InvalidateAdvanceGoalCache"/> 失效。
        /// </para>
        /// <para>
        /// 缓存的是**不可变快照**（<c>List&lt;Point&gt;</c> 建好后只读），
        /// 多线程同时读同一个字典是安全的；重建时整体替换引用，不原地改。
        /// </para>
        /// </summary>
        private static List<Point> RespawnPointsOf(MapInfo map)
        {
            if (map == null) return EmptyPoints;

            Dictionary<int, List<Point>> cache = _advanceGoalCache;

            if (cache == null)
            {
                cache = BuildAdvanceGoalCache();
                _advanceGoalCache = cache;
            }

            return cache.TryGetValue(map.Index, out List<Point> list) ? list : EmptyPoints;
        }

        private static readonly List<Point> EmptyPoints = new List<Point>();

        private static Dictionary<int, List<Point>> _advanceGoalCache;

        /// <summary>地图数据变了（启动 / 重载 System.db）时调一次，下次访问会重建索引。</summary>
        public static void InvalidateAdvanceGoalCache()
        {
            _advanceGoalCache = null;
        }
        private static Dictionary<int, List<Point>> BuildAdvanceGoalCache()
        {
            Dictionary<int, List<Point>> cache = new Dictionary<int, List<Point>>();

            try
            {
                foreach (RespawnInfo respawn in SEnvir.RespawnInfoList.Binding)
                {
                    if (respawn?.Region?.Map == null || respawn.Monster == null) continue;

                    List<Point> regionPoints = respawn.Region.PointList;

                    if (regionPoints == null || regionPoints.Count == 0) continue;

                    int index = respawn.Region.Map.Index;

                    if (!cache.TryGetValue(index, out List<Point> list))
                    {
                        list = new List<Point>();
                        cache[index] = list;
                    }

                    list.AddRange(regionPoints);
                }
            }
            catch
            {
                // 地图还没加载完 / 数据不完整：返回空索引，本次推进找不到目标就换点，
                // 由 ProcessTeamIdleStep 兜底。不能因为这里抛异常把整队打死。
                return new Dictionary<int, List<Point>>();
            }

            return cache;
        }


        /// <summary>
        /// 远程输出位（法师 / 无治疗职责时的道士）：魔法盾 + 保持 7~8 格 + 群攻判定。
        /// </summary>
        private bool ProcessTeamDpsCombat(BotTeam team)
        {
            // 法师魔法盾常驻：这是保命核心，2 秒检查一次。
            if (_player.Class == MirClass.Wizard)
                EnsureMagicShield();

            // 被近身（脚下 3 格内 ≥2 只怪）：先脱离，不站着挨打。
            if (BotPerception.CountMonstersAround(_player, 3) >= 2)
            {
                if (TryTeamRetreat(team, 4)) return true;
            }

            int mpPercent = ManaPercent();

            // 蓝见底：停手等回蓝（不放空技能）。
            //
            // P111（2026-12-02 生产实测）：**必须区分「有蓝药」和「真没药」**。
            //
            // 现场：6 个假人（BOT#01 吴娇 / #05 成笑美 / #13 穆军剑 / #20 狄军 /
            // #22 窦百千 / #39 廉豪风，38~40 级）在 `潘夜石窟` 卡了 **467~481 秒**：
            //   `[位置不动] 状态=Fight 目标=无 LastDetail=喝红药`
            //
            // 根因：`ManaPercent()` 在 `Stats[Stat.Mana] <= 0` 时**返回 0** →
            // `0 < 15` 恒成立 → 每帧 `return true` 什么都不做 → 卡死。
            // 而「喝蓝」由 `ProcessSurvival` 负责（`CurrentMP <= 30%` 就喝），
            // 这里**不该因为「暂时蓝低」就停手** —— 有药就让它喝、继续打。
            //
            // 真正没药的情况 `ProcessSurvival` 的「药见底」分支会先触发补给，轮不到这里。
            if (mpPercent < 15)
            {
                int bluePotions = BotActions.CountPotion(_player, Stat.Mana);

                if (bluePotions <= 0)
                {
                    // 真没蓝药：停手等补给（ProcessSurvival 的「药见底」会接管）
                    LastDetail = string.Format("蓝见底且无蓝药（{0}%），等补给", mpPercent);

                    return true;
                }

                // 还有蓝药 → 不停手，交给下层喝药/打怪
                LastDetail = string.Format("蓝 {0}%（还有 {1} 瓶），继续", mpPercent, bluePotions);
            }

            // P140（2026-12-03 生产实测）：**「跟队长」必须放在「找目标」之前**。
            //
            // 现场：P139 放在 `target == null` 分支里，但队员先 `FindHuntTarget(自己, 8 格)`，
            // **只要附近有怪就会去打**（不管队长在哪）→ 队员越走越散，`跟队长推进` **0 条**。
            // 而散开后找不到怪时又落到 `等战士接敌`（335 条）。
            //
            // 现在：**先判断「离队长 >10 格」→ 跟队长**（不管有没有目标），
            // 保证队形不散；距离 ≤10 格才去找目标打。
            BotBrain moveLeader = team.Leader;
            PlayerObject leaderPlayer = moveLeader?.Player;

            if (moveLeader != null
                && (moveLeader.State == BotState.GoHunt || moveLeader.State == BotState.Fight)
                && leaderPlayer?.CurrentMap == _player.CurrentMap)
            {
                int distToLeader = BotNavigator.Distance(_player.CurrentLocation, leaderPlayer.CurrentLocation);

                if (distToLeader > 10)
                {
                    LastDetail = string.Format("跟队长推进（距 {0} 格）", distToLeader);

                    BotNavigator.TryStepTowards(_player, leaderPlayer.CurrentLocation);

                    if (State != BotState.GoHunt)
                        EnterState(BotState.GoHunt, LastDetail, TimeSpan.FromSeconds(10));

                    return true;
                }
            }

            MonsterObject target = PickFocusTarget(team, Globals.MagicRange);

            if (target == null)
            {
                // M10（2026-11-26）：**集火空窗兜底**。
                // 队长 `ResetCombat()` 后 `FocusTarget == null`、`FocusSince == default` →
                // `mayFire` 永远 false → 远程站着不动（队长在打、远程干看）。
                // 队长已经在 Fight 且空窗超过 3 秒 → 自己找怪打；队长不在 Fight 时仍「等战士接敌」。
                BotBrain leaderBrain = team.Leader;

                bool leaderFighting = leaderBrain != null && leaderBrain.State == BotState.Fight;

                if (leaderFighting
                    && SEnvir.Now - _lastTeamTargetTime > TimeSpan.FromSeconds(3))
                {
                    MonsterObject self = BotPerception.FindHuntTarget(_player, Globals.MagicRange);

                    if (self != null)
                    {
                        target = self;
                    }
                }

                if (target == null)
                {
                    // P138（2026-12-03 生产实测）：**队长在推进时，队员要跟着走，不能站着等**。
                    //
                    // 现场：`等战士接敌` 650 条（占位置不动 63%），典型：
                    //   `BOT#70 潘夜石窟3层(145,31) 持续 1,816 秒 等战士接敌`
                    //   `BOT#52 潘夜石窟3层(145,32) 持续 2,327 秒 等战士接敌`
                    //
                    // 根因：队长在 `GoHunt`（推进锚点），不在 `Fight` →
                    // `leaderFighting = false` → 队员不自己找怪，只能「等战士接敌」；
                    // 而 `ProcessTeamFollow` 在 15 格内返回 false（不用归队）→ 队员**站着不动**。
                    //
                    // 现在：队长在 `GoHunt` 且距离 >10 格 → **跟着队长走**（保持队形），
                    // 不是站着等。这样队长推进时全队一起移动。
                    // P156-P0（2026-12-07 用户定案）：**等接敌时先捡身边的东西**。
                    //
                    // 现场（12 小时数据）：`等战士接敌` 5046 条（占位置不动 64%），
                    // 这段时间队员**完全白站** —— 而地上可能就有自己能捡的掉落。
                    //
                    // 现在：5 格内（比 LootRadius 8 格小，避免为捡东西跑远掉队）有掉落
                    // → 进 `Loot` 状态（15 秒上限），捡完回 `GoHunt` 继续等接敌。
                    if (Team != null && _player.CurrentMap != null)
                    {
                        ItemObject nearLoot = BotPerception.FindNearestLoot(_player, 5);

                        if (nearLoot != null)
                        {
                            LastDetail = "等接敌间隙捡东西";

                            EnterState(BotState.Loot, "等接敌间隙捡东西", TimeSpan.FromSeconds(15));

                            return true;
                        }
                    }

                    // 战士还没锁定目标 → 远程不主动开怪（用户定案：战士先动手）。
                    if (State != BotState.GoHunt)
                        EnterState(BotState.GoHunt, "等战士接敌", TimeSpan.FromSeconds(10));

                    // P112（2026-12-02 生产实测）：**等超时就去刷怪点，别无限等**。
                    //
                    // 现场：52 个假人卡在 `Idle`/`GoHunt`，`[位置不动]` 持续 **903 秒**，
                    // 全部 `目标=无`、`LastDetail=刚上线，先站一会儿`。
                    //
                    // 死锁链：
                    //   ① `ProcessTeamCombat` 接管 `Idle`/`GoHunt`（`BotBrain.cs:1706`）
                    //   ② 这里 `target == null` → `EnterState(GoHunt)` + `return true`
                    //   ③ 下一帧 `State == GoHunt` → `if (State != GoHunt)` 不成立 → **不切状态**
                    //   ④ 又是 `return true` → **`ProcessGoHunt` 永远不执行**（被组队分支拦住）
                    //   → 队员既不打怪、也不去刷怪点 → **卡死**
                    //
                    // 队长侧没事：`ProcessTeamLeaderCombat` 在 `!inCaveArea` 时 `return false`
                    // 把状态交回状态机，所以队长能推进；只有队员卡。
                    //
                    // 修复：`_stateDeadline`（`EnterState` 设的 10 秒）过期后，自己走刷怪点。
                    if (SEnvir.Now >= _stateDeadline)
                        ProcessGoHunt();

                    return true;
                }
            }

            int distance = BotNavigator.Distance(_player.CurrentLocation, target.CurrentLocation);

            // 开火门（2026-11-25 v2）：战士先出手 → 远程才开火；
            // 战士锁定后 N 秒还没出手 → 自动开火兜底（防战士被围、全队干看）。
            int engageTimeout = Math.Max(1, Config.BotTeamEngageTimeoutSeconds);

            bool mayFire = team.Engaged
                           || (team.FocusSince != default
                               && SEnvir.Now - team.FocusSince >= TimeSpan.FromSeconds(engageTimeout));

            if (!mayFire)
            {
                // 统计：远程等战士出手的次数（每 10 秒最多记一次，避免每帧 +1 虚高）。
                if (SEnvir.Now >= _nextEngageWaitLog)
                {
                    _nextEngageWaitLog = SEnvir.Now.AddSeconds(10);
                    team.StatEngageWaits++;
                }

                // 战士还没动手：只做站位（太远靠近、太近后退），不放技能、不主动开怪。
                if (distance > KiteKeepMax)
                    BotNavigator.TryStepTowards(_player, target.CurrentLocation);
                else if (distance < 4)
                    TryTeamRetreat(team, 5);

                return true;
            }

            // 统计：3 秒兜底触发（战士一直没出手，远程自己开火）。
            if (!team.Engaged)
            {
                if (SEnvir.Now >= _nextEngageFallbackLog)
                {
                    _nextEngageFallbackLog = SEnvir.Now.AddSeconds(10);
                    team.StatEngageFallbacks++;
                }
            }

            if (!ReferenceEquals(_target, target)) SetTarget(target);

            if (State != BotState.Fight)
                EnterState(BotState.Fight, "队伍接敌", TimeSpan.FromSeconds(30));

            // 太远：靠近到射程内。
            if (distance > KiteKeepMax)
            {
                BotNavigator.TryStepTowards(_player, target.CurrentLocation);
                return true;
            }

            // 太近（<4 格）：后退一步，远程不贴脸。
            if (distance < 4)
            {
                if (TryTeamRetreat(team, 5)) return true;
            }

            // 群攻判定（2026-11-25 v2）：看**战士周围** ≥N 只怪（怪都围着战士），不是看目标周围。
            bool preferGroup = mpPercent >= 30 && CountMonstersAroundLeader(team) >= Math.Max(2, Config.BotTeamGroupAttackCount);

            // 道士补毒（2026-11-25 用户规格）：组队分支原来不补毒，导致道士「只放火符不放毒」。
            // TryApplyPoison 内部按需切换绿/红粉，两种都齐了会返回 false 继续往下打火符。
            if (_player.Class == MirClass.Taoist && BotSkills.TryApplyPoison(_player, target, TakePoisonAlternation()))
            {
                // P88（2026-12-01）：施放成功才轮到另一种毒。
                // ⚠ 与单刷路径必须同步 —— 漏了这行组队道士会永远只补绿毒（P59 老问题复发）。
                AdvancePoisonAlternation();

                LastMagic = BotText.Magic(MagicType.PoisonDust);
                return true;
            }

            if (BotSkills.TryCastAttack(_player, target, preferGroup))
            {
                LastMagic = BotText.Magic(BotSkills.PickAttack(_player, target, preferGroup));

                // 统计：对集火目标的攻击次数（日志汇总里和「开火等待」对照看协同是否生效）。
                team.StatFocusHits++;

                return true;
            }

            // 技能都在冷却 / 没蓝：站着等，不靠近（靠近等于送死）。
            return true;
        }


        /// <summary>
        /// 道士：治疗优先（队友 &lt;70%，&lt;40% 且会群疗就群疗），其次补召唤，最后才输出。
        /// </summary>
        private bool ProcessTeamHealerCombat(BotTeam team)
        {
            // 0. 复活（M7，2026-11-26）：优先级高于治疗 —— 少一个人比少一管血严重得多。
            PlayerObject reviveTarget = PickReviveTarget(team);

            if (reviveTarget != null
                && BotSkills.TryResurrect(_player, reviveTarget, out string reviveNote))
            {
                LastDetail = string.Format("{0} → {1}", reviveNote, reviveTarget.Name);

                BotLog.Info(Profile.Seq, string.Format("[TEAM-REVIVE] 目标={0} 施法=成功", reviveTarget.Name));

                return true;
            }

            // 1. 治疗（最高优先级：队伍血线是道士的责任）。
            PlayerObject healTarget = PickHealTarget(team, out bool needMass);

            if (healTarget != null)
            {
                if (BotSkills.TryHeal(_player, healTarget, needMass, out string healNote))
                {
                    LastDetail = string.Format("{0} → {1}", healNote, healTarget.Name);

                    team.StatHeals++;

                    return true;
                }
            }

            // 2. 召唤物缺失：补一只（道士的输出/抗伤一半在宝宝身上）。
            if (TryEnsureSummon()) return true;

            // 3. 站位与输出（和法师同一套：7~8 格、被近身脱离、单体为主）。
            return ProcessTeamDpsCombat(team);
        }


        /// <summary>挑复活目标：队里正在等复活、且在自己施法范围内的尸体（M7）。</summary>
        private PlayerObject PickReviveTarget(BotTeam team)
        {
            for (int i = 0; i < team.Members.Count; i++)
            {
                BotBrain mate = team.Members[i];

                if (mate == null || ReferenceEquals(mate, this)) continue;
                if (!mate.PendingRevive) continue;

                PlayerObject corpse = mate.Player;

                if (corpse == null || corpse.Node == null || !corpse.Dead) continue;
                if (corpse.CurrentMap != _player.CurrentMap) continue;

                if (BotNavigator.Distance(_player.CurrentLocation, corpse.CurrentLocation) > Globals.MagicRange)
                    continue;

                return corpse;
            }

            return null;
        }


        /// <summary>
        /// 挑治疗目标：血线最低者，同血线优先队长；低于 40% 且会群疗时用群疗。
        /// </summary>
        private PlayerObject PickHealTarget(BotTeam team, out bool needMass)
        {
            needMass = false;

            PlayerObject best = null;
            int bestPercent = 85;

            for (int i = 0; i < team.Members.Count; i++)
            {
                BotBrain mate = team.Members[i];

                if (mate == null) continue;

                PlayerObject player = mate.Player;

                if (player == null || player.Node == null || player.Dead) continue;

                int percent = BotPerception.HealthPercent(player);

                if (percent >= bestPercent) continue;

                best = player;
                bestPercent = percent;
            }

            if (best == null) return null;

            if (bestPercent < 40 && _player.GetMagic(MagicType.MassHeal, out MagicObject _))
                needMass = true;

            return best;
        }


        /// <summary>
        /// 远程的集火目标（2026-11-25 v2）：**只认战士锁定的那一只**。
        /// <para>
        /// 战士没锁定 / 目标已死 / 超出射程 → 返回 null（远程待命，不主动开怪）。
        /// 这样全队打同一只，清怪速度比各打各的快得多。
        /// </para>
        /// </summary>
        private MonsterObject PickFocusTarget(BotTeam team, int radius)
        {
            MonsterObject focus = team.FocusTarget;

            if (focus == null || focus.Dead || focus.Node == null || !focus.Visible) return null;

            if (BotNavigator.Distance(_player.CurrentLocation, focus.CurrentLocation) > radius) return null;

            return focus;
        }


        /// <summary>战士周围 3 格内的怪数（群攻判据，2026-11-25 v2：怪都围着战士）。</summary>
        private int CountMonstersAroundLeader(BotTeam team)
        {
            PlayerObject leader = team.Leader?.Player;

            if (leader?.CurrentMap == null) return 0;

            return BotPerception.CountMonstersAround(leader.CurrentLocation, 3, leader.CurrentMap);
        }


        /// <summary>队伍集火目标：优先队长正在打的那只，否则找最近的怪。</summary>
        private MonsterObject PickTeamTarget(BotTeam team, int radius)
        {
            MonsterObject focus = team.Leader?._target;

            if (focus != null && !focus.Dead && focus.Node != null && focus.Visible
                && BotNavigator.Distance(_player.CurrentLocation, focus.CurrentLocation) <= radius)
            {
                return focus;
            }

            return BotPerception.FindHuntTarget(_player, radius);
        }


        /// <summary>
        /// 退向队长（回队伍保护圈），<paramref name="keepDistance"/> 是「离队长还有多远就别再退」。
        /// <para>返回 true = 本帧已经在退，调用方不要再输出。</para>
        /// </summary>
        private bool TryTeamRetreat(BotTeam team, int keepDistance)
        {
            PlayerObject leader = team.Leader?.Player;

            if (leader == null || leader.Node == null) return false;
            if (_player.CurrentMap == null || _player.CurrentMap != leader.CurrentMap) return false;

            int distance = BotNavigator.Distance(_player.CurrentLocation, leader.CurrentLocation);

            if (distance <= Math.Max(1, keepDistance)) return false;

            // M8（2026-11-26）：**队长自己被围时，不要全员往包围圈里挤**。
            // 原逻辑一律「朝队长走」——队长血量低 / 周围 8 只怪时，队员的撤退方向就是送死方向。
            bool leaderInDanger = BotPerception.HealthPercent(leader) < 50
                                  || BotPerception.CountMonstersAround(leader.CurrentLocation, 3, _player.CurrentMap) > 8;

            if (!leaderInDanger)
                return BotNavigator.TryStepTowards(_player, leader.CurrentLocation) == BotMoveResult.Moved;

            // 朝「怪最少方向」退：8 方向 × 6 格取候选，怪最少优先，同怪数取离队长最近。
            Point best = default;
            int bestMonsters = int.MaxValue;
            int bestToLeader = int.MaxValue;

            for (int dir = 0; dir < 8; dir++)
            {
                double rad = dir * Math.PI / 4.0;

                int x = _player.CurrentLocation.X + (int)Math.Round(Math.Cos(rad) * 6);
                int y = _player.CurrentLocation.Y + (int)Math.Round(Math.Sin(rad) * 6);

                Point candidate = new Point(x, y);

                if (_player.CurrentMap.GetCell(candidate) == null) continue;

                int monsters = BotPerception.CountMonstersAround(candidate, 3, _player.CurrentMap);
                int toLeader = BotNavigator.Distance(candidate, leader.CurrentLocation);

                if (monsters > bestMonsters) continue;
                if (monsters == bestMonsters && toLeader >= bestToLeader) continue;

                best = candidate;
                bestMonsters = monsters;
                bestToLeader = toLeader;
            }

            if (best == default) return false;

            return BotNavigator.TryStepTowards(_player, best) == BotMoveResult.Moved;
        }


        /// <summary>
        /// 队员是否需要跟着回城补给（2026-11-25）。
        /// <para>
        /// 判据刻意宽松：红药 &lt;20、法/道蓝药 &lt;20、背包空格 &lt;3 任意一条成立就跟。
        /// 宁可多跑一趟，也别让队长买完药回来发现队员还在野外单挑。
        /// </para>
        /// </summary>
        private bool NeedTeamRestock()
        {
            if (BotActions.CountPotion(_player, Stat.Health) < 20) return true;

            if ((_player.Class == MirClass.Wizard || _player.Class == MirClass.Taoist)
                && BotActions.CountPotion(_player, Stat.Mana) < 20) return true;

            // M11（2026-11-26）：回城卷也是跨图的关键资源，少于 3 张就跟队长回城补。
            // 原来看不到卷 → 队长补完出发，队员卷不够 → 跨图掉队。
            if (BotActions.CountTownScroll(_player) < 3) return true;

            return BotPerception.FreeInventorySlots(_player) < 3;
        }


        /// <summary>
        /// 队伍中途补给检测（P149，2026-12-05 用户定案）。
        /// <para>只统计**本队成员**，任一条件满足返回原因字符串（null = 不需要补给）。</para>
        /// <para>
        /// 条件（用户定案，阈值固定）：
        /// <list type="bullet">
        /// <item>任一战士 红药 &lt; 20</item>
        /// <item>2 个道士 蓝药同时 &lt; 20</item>
        /// <item>2 个道士 毒/符同时 &lt; 500</item>
        /// <item>2 个法师 蓝药同时 &lt; 20</item>
        /// <item>任一成员 回城卷 &lt; 2</item>
        /// </list>
        /// </para>
        /// </summary>
        private string CheckMidRestock(BotTeam team)
        {
            int warriorLowHp = 0;
            int taoistLowMp = 0;
            int taoistLowAmmo = 0;
            int wizardLowMp = 0;
            string lowScroll = null;

            for (int i = 0; i < team.Members.Count; i++)
            {
                BotBrain m = team.Members[i];
                PlayerObject p = m?.Player;

                if (p == null || p.Dead) continue;

                int hp = BotActions.CountPotion(p, Stat.Health);
                int mp = BotActions.CountPotion(p, Stat.Mana);
                int scroll = BotActions.CountTownScroll(p);

                // P154-A（2026-12-06 用户定案）：阈值 2 → 5（提前一点补给，避免「卷 0 还在打」）
                if (scroll < 5 && lowScroll == null)
                    lowScroll = string.Format("{0} 卷{1}", p.Name, scroll);

                switch (p.Class)
                {
                    case MirClass.Warrior:
                        if (hp < 20) warriorLowHp++;
                        break;

                    case MirClass.Taoist:
                        if (mp < 20) taoistLowMp++;

                        if (BotSkills.CountAmmoStock(p, EquipmentSlot.Poison) < 500
                            || BotSkills.CountAmmoStock(p, EquipmentSlot.Amulet) < 500)
                        {
                            taoistLowAmmo++;
                        }
                        break;

                    case MirClass.Wizard:
                        if (mp < 20) wizardLowMp++;
                        break;
                }
            }

            if (warriorLowHp >= 1) return string.Format("战士红药低 {0} 人", warriorLowHp);
            if (taoistLowMp >= 2) return string.Format("道士蓝药低 {0} 人", taoistLowMp);
            if (taoistLowAmmo >= 2) return string.Format("道士毒/符低 {0} 人", taoistLowAmmo);
            if (wizardLowMp >= 2) return string.Format("法师蓝药低 {0} 人", wizardLowMp);
            if (lowScroll != null) return string.Format("回城卷不足：{0}", lowScroll);

            return null;
        }

        /// <summary>法师魔法盾：没有盾就补，2 秒检查一次（盾是法师唯一保命手段）。</summary>
        private bool EnsureMagicShield()
        {
            if (SEnvir.Now < _nextShieldCheck) return false;

            _nextShieldCheck = SEnvir.Now.AddSeconds(2);

            if (_player.Buffs.Any(x => x.Type == BuffType.MagicShield || x.Type == BuffType.SuperiorMagicShield))
                return false;

            MagicType type;

            if (_player.GetMagic(MagicType.SuperiorMagicShield, out MagicObject _))
                type = MagicType.SuperiorMagicShield;
            else if (_player.GetMagic(MagicType.MagicShield, out MagicObject _))
                type = MagicType.MagicShield;
            else
                return false;

            if (!_player.GetMagic(type, out MagicObject magic)) return false;
            if (!magic.CanUseMagic() || !magic.CheckCost()) return false;
            if (SEnvir.Now < magic.Magic.Cooldown) return false;
            if (!_player.CanCast) return false;

            _player.Magic(new C.Magic
            {
                Type = type,
                Target = _player.ObjectID,
                Location = _player.CurrentLocation,
                Direction = _player.Direction,
            });

            return true;
        }


        private bool TryEnsureSummon()
        {
            if (_player.Class != MirClass.Taoist) return false;

            if (SEnvir.Now < _summonBlockUntil) return false;
            if (SEnvir.Now < _nextSummonCheckTime) return false;

            // 2026-11-27 用户定案（修正）：**战斗中宝宝被杀就要补招**，补招完继续火符/攻击魔法。
            // 召唤本身不是攻击技能（不进 `AttackSkillsOf`），所以不会被当成伤害技能选出来；
            // 这里只负责「宠物位空了就补一只」，补完立刻回到攻击流程。

            int pets = _player.Pets?.Count ?? 0;

            // 上一轮召过、这一轮宠物数没涨 → 那次召唤失败。
            if (_summonPetsAtLastTry >= 0 && pets <= _summonPetsAtLastTry)
            {
                _summonFailCount++;

                if (_summonFailCount >= 3)
                {
                    _summonBlockUntil = SEnvir.Now.AddMinutes(5);
                    _summonFailCount = 0;
                    _summonPetsAtLastTry = -1;

                    BotLog.Info(Profile.Seq, "召唤连续失败 3 次，暂停 5 分钟（宠物位可能被占/位置不允许）");

                    return false;
                }
            }
            else
            {
                _summonFailCount = 0;
            }

            _nextSummonCheckTime = SEnvir.Now.AddSeconds(10);

            MagicType summoned = BotSkills.TrySummonPet(_player);

            // 只有**真的发出召唤**才记宠物数：没技能（低级道士）/没符/宠物满时返回 None，
            // 那不是「召了没成功」，不能算进失败计数（否则低级道士会被误判停召 5 分钟）。
            _summonPetsAtLastTry = summoned != MagicType.None ? pets : -1;

            return summoned != MagicType.None;
        }


        /// <summary>蓝量百分比（0~100）。</summary>
        private int ManaPercent()
        {
            int max = _player.Stats[Stat.Mana];

            if (max <= 0) return 0;

            return (int)Math.Min(100, Math.Max(0, _player.CurrentMP * 100L / max));
        }


        /// <summary>
        /// 队长带队（2026-11-25 用户要求）。
        /// <para>
        /// <b>背景</b>：原来只在目标图（石刻墓穴 2 层）组队 —— 但单人从主城走到 2 层，
        /// 半路必然被 1 层的怪围死，于是永远到不了，或者到了人数不够又组不起来。
        /// 现在改成：<b>安全区组队 → 队长带队过去 → 1 层边清怪边往 2 层推</b>。
        /// </para>
        /// <para>
        /// 队长只要不在 <see cref="BotTeam.DestinationMap"/> 就一直往那走（15 秒重试一次）；
        /// 途中被怪打会切 Fight，打完由 <c>EnterState</c> 的「战斗结束接续 Travel」拉回来 ——
        /// 所以表现就是「边打边推进」，而不是停在 1 层练级。
        /// </para>
        /// </summary>
        private bool ProcessTeamLead()
        {
            if (!Config.BotTeamEnabled) return false;

            BotTeam team = Team;

            if (team == null || TeamRole != BotTeamRole.Leader) return false;

            // 无进展检测（2026-11-25 v2）：某队员 N 分钟没靠近就摘掉（内部 30 秒节流）。
            // 替代时间超时 —— 不催人，只止损。
            team.TrackProgress();


            // 集合阶段（2026-11-25 用户方案）：安全区组好队后**先等人到齐**，人齐（或超时）才带队出发。
            // 不这样的话队长一出发，队员还在别的图/城里，就会出现「队员掉队、各自在其他地图刷怪」。
            // 集合阶段：**队长必须原地等**，取消任何已启动的自主跨图。
            // 生产实测（2026-11-26 09:47）：队长在组队成功前 7 秒启动了单刷跨图去「蚂蚁洞穴北部」，
            // 组队成功后这个跨图没被取消、照跑 170 秒 → 队长人在蚂蚁洞穴，5 名队员还分散在各图。
            // 组队专用集合流程（2026-11-27 用户定案，实现在 BotTeamFlow.cs）。
            // **与单刷流程完全分离**：这里不再经过 ProcessIdle / ProcessSurvival 的补给分支，
            // 避免「改组队集合」把单刷的卖货/补给逻辑一起改坏。
            if (!team.Assembled)
            {
                // P124（2026-12-02 钩子实测）：**超时判断必须提到最前面**。
                //
                // 现场 T9（`[集合进度]` 钩子）：
                //   `16 凤绣达 step=未开始 ready=False 状态=Fight 动作=被 稻草人 攻击，还击`
                // 队长自己就没就绪（`_teamStep` 停在 `None`，因为一直在打怪）→
                // 原来的 `if (!TeamReady) { ProcessTeamAssemble(); return false; }` **永远 return**
                // → 下面的超时判断**根本执行不到** → 43 分钟 10 队 0 队出发。
                //
                // 现在：不管自己有没有就绪，**到点就强制出发**（没就绪的由 ProcessTeamFollow 追）。
                if (SEnvir.Now >= team.AssembleDeadline)
                {
                    team.MarkAssembled();

                    BotLog.Info(Profile.Seq, string.Format(
                        "[TEAM-ASSEMBLE] 集合超时（{0} 秒），就绪 {1}/{2} 人（自己{3}），先出发",
                        Config.BotTeamAssembleTimeoutSeconds, team.ReadyCount, team.Members.Count,
                        TeamReady ? "已就绪" : "未就绪"));
                }
                // P132-②（2026-12-03 用户定案）：**等待期间有队员退队 → 补人**。
                //
                // 只补 1 次机会：补到人后给 5 分钟重新集合（用户定案），
                // 30 秒节流避免每帧招；退队冷却 10 分钟保证「超时的人」不会被立刻招回来。
                int teamSize = Math.Max(2, Config.BotTeamSize);

                if (team.Members.Count < teamSize && SEnvir.Now >= team.NextRecruitAt)
                {
                    team.NextRecruitAt = SEnvir.Now.AddSeconds(30);

                    int recruited = TryRecruitMembers(team);

                    if (recruited > 0)
                    {
                        team.AssembleDeadline = SEnvir.Now.AddMinutes(5);

                        BotLog.Info(Profile.Seq, string.Format(
                            "集合：补进 {0} 人（现 {1}/{2} 人），重新给 5 分钟集合",
                            recruited, team.Members.Count, teamSize));
                    }
                }

                if (!TeamReady)
                {
                    // ① 自己还没就绪：回城 → 一键回收 → 补给 → 安全区等待
                    if (ProcessTeamAssemble(team)) return true;

                    // 没卷、需要走回队长图：交给跨图跟随（队长自己不会走到这里）。
                    return false;
                }
                else if (team.AllMembersReady())
                {
                    // ② 自己已就绪 + 全员就绪
                    team.MarkAssembled();

                    BotLog.Info(Profile.Seq, string.Format(
                        "集合完成（{0}/{1} 人补给完成并在安全区等待），带队出发",
                        team.ReadyCount, team.Members.Count));
                }
                else
                {
                    // ③ 自己已就绪，等其余队员
                    return true;
                }
            }

            MapInfo destination = team.DestinationMap;

            if (destination == null) return false;

            // P149（2026-12-05 用户定案）：**队伍出发后中途补给**。
            //
            // 背景：`tryRestock`（ProcessSurvival）对「队长带队中 / 队员」一律 false →
            // 出发后谁都不会回城补给 → 打 3~4 小时后药/符耗尽、卷见底，只能硬扛到死。
            //
            // 现在：在**目的地图刷怪时**按用户定案的条件检测（战士红<20 / 2道士蓝<20 /
            // 2道士毒符<500 / 2法师蓝<20 / 任一卷<2）→ 触发后 `MarkUnassembled`，
            // 全队走 `ProcessTeamAssemble` 的 ①（有卷烧卷回城）→ 回收 → 修理 → 补给 → 补人 → 再出发。
            //
            // 冷却：触发时设 10 分钟、补给完成（`MarkAssembled`）再设 10 分钟 —— 双保险防循环。
            if (team.Assembled
                && SEnvir.Now >= team.NextMidRestockCheckAt
                && SEnvir.Now >= team.NextMidRestockAt)
            {
                team.NextMidRestockCheckAt = SEnvir.Now.AddSeconds(30);

                string midRestockReason = CheckMidRestock(team);

                if (midRestockReason != null)
                {
                    team.NextMidRestockAt = SEnvir.Now.AddMinutes(10);

                    BotLog.Info(Profile.Seq, string.Format(
                        "队伍中途补给：触发（{0}），全队回城（10 分钟内不再触发）", midRestockReason));

                    team.MarkUnassembled();

                    return true;
                }
            }

            // P148 诊断（2026-12-05 用户要求，**验证完删除**）：
            // 记录**本队全部成员**的红/蓝/毒/符/回城卷/背包空格。
            // 只在「任一队员低于补给阈值」时打印（60 秒节流），正常时不产生日志。
            //
            // 阈值与补给触发一致：红 <20、蓝 <20（法师/道士）、毒/符 <1000（AmmoRestockLow）。
            if (SEnvir.Now >= team.NextMemberSupplyProbeAt)
            {
                team.NextMemberSupplyProbeAt = SEnvir.Now.AddSeconds(60);

                bool anyLow = false;
                System.Text.StringBuilder sb = new System.Text.StringBuilder();

                foreach (BotBrain m in team.Members)
                {
                    PlayerObject p = m?.Player;

                    if (p == null) continue;

                    int hp = BotActions.CountPotion(p, Stat.Health);
                    int mp = BotActions.CountPotion(p, Stat.Mana);
                    int poison = BotSkills.CountAmmoStock(p, EquipmentSlot.Poison);
                    int amulet = BotSkills.CountAmmoStock(p, EquipmentSlot.Amulet);
                    int scroll = BotActions.CountTownScroll(p);
                    int slots = BotPerception.FreeInventorySlots(p);

                    bool ranged = p.Class == MirClass.Wizard || p.Class == MirClass.Taoist;

                    // P148 修正（2026-12-05 数据实测）：**毒/符只对道士有意义**。
                    // 首轮 35 条数据里，法师/战士/刺客 全是「毒0 符0」→ 被误判为低 →
                    // 每队每分钟都打一条（其实他们根本不用护身符）。
                    // `AmmoCost` 表里消耗护身符/毒药的技能**全是道士的**（见 BotSkills.cs:68）。
                    bool usesAmmo = p.Class == MirClass.Taoist;

                    if (hp < 20
                        || (ranged && mp < 20)
                        || (usesAmmo && (poison < 1000 || amulet < 1000)))
                    {
                        anyLow = true;
                    }

                    string cls = p.Class switch
                    {
                        MirClass.Warrior => "战士",
                        MirClass.Wizard => "法师",
                        MirClass.Taoist => "道士",
                        MirClass.Assassin => "刺客",
                        _ => p.Class.ToString(),
                    };

                    sb.Append(string.Format("{0}({1} Lv{2}) 红{3} 蓝{4} 毒{5} 符{6} 卷{7} 空格{8}｜",
                        p.Name, cls, p.Level, hp, mp, poison, amulet, scroll, slots));
                }

                if (anyLow)
                    BotLog.Info(Profile.Seq, string.Format("[队伍补给] T{0} {1}", team.Number, sb));
            }

            // 2026-11-27 用户定案：**进入洞穴区（目标图及其相邻层）就必须等齐**。
            // 不管 1 层还是 2 层，只要一进这种图，必须「全员同图 + 距队长 ≤18 格」才继续（边打边走）。
            // 队员不许盲目往前冲 —— 队长没等齐之前，谁都不推进。
            MapInfo currentMapInfo = _player.CurrentMap?.Info;

            bool inDestinationArea = currentMapInfo != null && destination != null
                && (currentMapInfo == destination
                    || Math.Abs(currentMapInfo.Index - destination.Index) <= 1);


            if (inDestinationArea)
            {
                // 到达目标区：清掉「去目标图」的尝试计时与失败计数。
                team.DestinationAttemptSince = default;
                team.StatLeadFailures = 0;

                // 过图等待由本段统一处理，避免下面 §4.1 ⑤ 再用 15 格判一次（两套半径打架）。
                team.WaitingAfterMapChange = false;

                bool atFinalMap = currentMapInfo == destination;

                // M6.1：**只在最终目标图「进图即停」**；中间层（1 层）不清路径，等齐后还要继续走。
                if (atFinalMap)
                {
                    if (_player.AutoPath != null)
                        AutoPathService.Instance.Cancel(_player);

                    _travelMap = null;
                    _travelPoint = default;
                }

                int arriveRadius = Math.Max(5, Config.BotTeamFightRadius);

                // P5-2（2026-11-27 实测）：**超时后 120 秒内不再等**。
                // 现场 T1：16:29:13 等齐超时放行 → 0.3 秒后又被 `Travel → Idle（等队员同图进 18 格）` 拦回，
                // 因为超时把 `ArriveWaitSince` 清零，下一帧重新开始计时又等 180 秒 → 队长永远走不出 1 层。
                bool arriveWaitAllowed = SEnvir.Now >= _nextArriveWaitAllowed;

                if (arriveWaitAllowed && !team.AllMembersNear(arriveRadius, acceptMap: destination))
                {
                    // P42①（2026-11-29 实测）：**把「为什么没到齐」打出来**。
                    // 现场 T1：队长在石刻墓穴1层干等 14 分钟，`AllMembersNear` 只返回 false、
                    // 不留任何线索，日志里看不出是哪个队员、在哪张图、差多少格。
                    if (SEnvir.Now >= _nextArriveWaitLog)
                    {
                        _nextArriveWaitLog = SEnvir.Now.AddSeconds(30);

                        BotLog.Info(Profile.Seq, string.Format(
                            "等队员未到齐（半径 {0}，终点 {1}）：{2}",
                            arriveRadius, destination.Description,
                            team.DescribeMembersNotNear(arriveRadius, destination)));
                    }

                    // P3（2026-11-27 实测）：**等待时必须先停住**。
                    // 现场 T1：队长 刀锋雪 进 1 层后一路走到最深处 (151,32)（2 层入口），
                    // 原因是这里的「被怪打 → return false」让 `State` 保持在 `Travel`，
                    // 状态机继续跑 `ProcessTravel` → **路径照推**，而 1 层怪极密、`_target` 几乎恒非空
                    // → 等待分支每帧都 return false → 队长实际上从没停过。
                    // 现在：进等待先取消路径 + 清目标，然后只做「站桩还击」，一律 return true。
                    if (_player.AutoPath != null)
                        AutoPathService.Instance.Cancel(_player);

                    _travelMap = null;
                    _travelPoint = default;

                    if (State != BotState.Idle)
                        EnterState(BotState.Idle, string.Format("等队员同图进 {0} 格", arriveRadius),
                            TimeSpan.FromSeconds(2));

                    // 站桩还击：只打贴身的怪（≤2 格），不追、不换目标。
                    if (_target != null && !_target.Dead && _target.Node != null
                        && BotNavigator.Distance(_player.CurrentLocation, _target.CurrentLocation) <= 2)
                    {
                        if (!BotSkills.TryCastAttack(_player, _target))
                            BotActions.TryAttack(_player, _target);
                    }

                    if (team.ArriveWaitSince == default)
                        team.ArriveWaitSince = SEnvir.Now;

                    if (SEnvir.Now - team.ArriveWaitSince
                        > TimeSpan.FromSeconds(Math.Max(30, Config.BotTeamRegroupWaitTimeoutSeconds)))
                    {
                        team.ArriveWaitSince = default;

                        // 宽限 120 秒：这段时间内不再拦（否则下一帧又开始等 180 秒）。
                        _nextArriveWaitAllowed = SEnvir.Now.AddSeconds(
                            Math.Max(30, Config.BotTeamRegroupWaitTimeoutSeconds));

                        team.StatLeadFailures++;

                        BotLog.Info(Profile.Seq, string.Format(
                            "[TEAM-ARRIVE] {0} 等齐超时（{1} 秒），继续推进：{2}",
                            currentMapInfo.Description, Config.BotTeamRegroupWaitTimeoutSeconds,
                            team.DescribeFarthestMember()));

                        // 超时 → 放行（继续往下走推进逻辑）。
                    }
                    else
                    {
                        team.SetPhase(BotTeamPhase.Assembling);

                        return true;
                    }
                }
                else
                {
                    team.ArriveWaitSince = default;
                    _nextArriveWaitAllowed = default;
                }

                if (atFinalMap)
                {
                    if (team.Phase != BotTeamPhase.Fighting)
                    {
                        // M6（P4）：进入目标图先落锚点，后面按「清空一段 → 走一段」推进。
                        _advanceAnchor = _player.CurrentLocation;
                        _advanceEmptyAnchors = 0;
                        _advanceBlocked = 0;

                        team.SetPhase(BotTeamPhase.Fighting);

                        BotLog.Info(Profile.Seq, "全队到达目标图，进入组队战斗（边打边走）");
                    }

                    return false;
                }

                // 中间层（如 1 层）：等齐了也进入战斗态 —— **边清怪边走**（2026-11-27 用户定案）。
                // 不再是「闷头跑过去」：Phase=Fighting 后由下面的「中间层分段推进」按
                // 「走 ≤12 格 → 停一下清怪 → 再走」推进，且每段都要求全队仍在 18 格内。
                //
                // 注意：这里**不能 return**，要继续往下走到 ⑨ 重新规划跨图（否则停在 1 层不再出发）。
                if (team.Phase != BotTeamPhase.Fighting)
                {
                    _advanceAnchor = _player.CurrentLocation;
                    _advanceEmptyAnchors = 0;
                    _advanceBlocked = 0;

                    team.SetPhase(BotTeamPhase.Fighting);

                    BotLog.Info(Profile.Seq, string.Format(
                        "全队到达 {0}，边清怪边往 {1} 推进", currentMapInfo.Description, destination.Description));
                }
            }

            // P45（2026-11-29 实测）：**中间层「进展看门狗」**。
            //
            // 现场 T1 队长 铁马冰河（BOT#42）：推进 12 格 → 停 3 秒清怪 → 被红野猪吸引进 GoHunt
            // → **在 1 层打怪 6 分钟** → 才回到 Travel 再推一段。20 分钟没走出 1 层，
            // 队员全程停在「等战士接敌」，观感就是「全队停住」。
            //
            // 根因：下面那段推进逻辑被 `State == BotState.Travel` 挡住 ——
            // 队长一旦进 GoHunt/Fight，推进就再也不执行，没有任何东西把他拉回来。
            // 这里加一个与状态无关的看门狗：60 秒没推进满一段，强制重新走。
            if (team.Phase == BotTeamPhase.Fighting
                && currentMapInfo != null && destination != null
                && currentMapInfo != destination
                && Math.Abs(currentMapInfo.Index - destination.Index) <= 1)
            {
                int watchdogStep = Math.Max(2, Config.BotTeamAdvanceStep);

                if (_advanceAnchorTime == default)
                {
                    _advanceAnchorTime = SEnvir.Now;

                    if (_advanceAnchor == default) _advanceAnchor = _player.CurrentLocation;
                }

                // 走满一段 = 有进展 → 重置计时
                if (_advanceAnchor != default
                    && BotNavigator.Distance(_player.CurrentLocation, _advanceAnchor) >= watchdogStep)
                {
                    _advanceAnchor = _player.CurrentLocation;
                    _advanceAnchorTime = SEnvir.Now;
                }
                else if (SEnvir.Now - _advanceAnchorTime > TimeSpan.FromSeconds(60))
                {
                    _advanceAnchorTime = SEnvir.Now;
                    _nextMidAdvance = default;

                    if (_player.AutoPath != null)
                        AutoPathService.Instance.Cancel(_player);

                    _nextLeadTravelTime = default;

                    BotLog.Info(Profile.Seq, string.Format(
                        "中间层：60 秒没推进（停在 {0}），强制继续走",
                        currentMapInfo.Description));

                    if (State != BotState.Travel)
                        EnterState(BotState.Travel, "中间层：60 秒没推进，强制继续走",
                            TimeSpan.FromSeconds(5));

                    return false;
                }
            }

            // 中间层分段推进（2026-11-27）：洞穴区里还没到最终目标图时，
            // 走一小段（≤12 格）就停下清一轮，且每段都要求全队仍在 18 格内。
            if (team.Phase == BotTeamPhase.Fighting
                && currentMapInfo != null && destination != null
                && currentMapInfo != destination
                && Math.Abs(currentMapInfo.Index - destination.Index) <= 1
                && State == BotState.Travel)
            {
                // 队员掉出经验线 → 停下等（与最终层同一判据）。
                int midLine = Math.Max(5, Config.BotTeamFightRadius);
                int midFarthest = team.MaxMemberDistance();

                if (midFarthest != int.MaxValue && midFarthest > midLine)
                {
                    if (_player.AutoPath != null)
                        AutoPathService.Instance.Cancel(_player);

                    if (State != BotState.Idle)
                        EnterState(BotState.Idle, string.Format("中间层等队员（>{0} 格）", midLine),
                            TimeSpan.FromSeconds(2));

                    return true;
                }

                int midStep = Math.Max(2, Config.BotTeamAdvanceStep);

                if (_advanceAnchor == default)
                    _advanceAnchor = _player.CurrentLocation;

                // 清怪窗口：停下这 3 秒交给组队战斗分支去拉怪（这里 return false，不挡住 switch）。
                if (SEnvir.Now < _nextMidAdvance)
                    return false;

                // 已经走了这一步的距离 → 停一下，把这一段的怪清掉。
                if (BotNavigator.Distance(_player.CurrentLocation, _advanceAnchor) >= midStep)
                {
                    _advanceAnchor = _player.CurrentLocation;
                    _nextMidAdvance = SEnvir.Now.AddSeconds(3);

                    if (_player.AutoPath != null)
                        AutoPathService.Instance.Cancel(_player);

                    _nextLeadTravelTime = default;   // 清完立刻能重新规划，不等 15 秒节流

                    EnterState(BotState.Idle, "中间层：清完这段再走", TimeSpan.FromSeconds(3));

                    return false;
                }
            }

            // 死亡 / 补给 / 卖货：不打断（补给完自然回到这里）。
            if (State == BotState.Dead || State == BotState.Restock
                || State == BotState.Trade) return false;

            // P56（2026-11-29 实测）：**队长在中间层被打进 Fight 也要继续带队**。
            //
            // 现场 T1 队长 山中樵夫（BOT#19）：10 分钟一直停在石刻墓穴1层，
            //   `[TEAM] 阶段=Fighting 图=石刻墓穴1层` 不变，只在自己附近一小块区域
            //   在 `46,107 / 98,62 / 119,49` 三个点之间反复「去刷怪点 → 超时 → 再选」。
            // 根因：原来 Fight 状态直接 return false → 落到 ProcessTeamCombat 拉怪 →
            //   打完又选新怪 → 永远不带队。队长把「带队」忘在了打怪里。
            // 现在：中间层（目标图 ±1 层但不是目标图）→ 强制回 Travel，让中间层推进接管。
            // P56 修正（2026-11-29 18:05 实测）：**不能在这里硬切 Travel** ——
            // 切完下一帧被怪打进 Fight，又切回 Travel，变成每 0.25 秒一条
            // `Fight → Travel：中间层：打完继续带队`（5 分钟 109 次）。
            // 改由 `ProcessTeamLeaderCombat` 在中间层「只还手、不拉新怪」+ `ProcessTeamAdvance` 推进，
            // 再由 P45 的 60 秒看门狗兜底。
            if (State == BotState.Fight) return false;

            // M7（2026-11-26）：**队里有队员在等道士复活 → 队长停手等**，不推进、不换图。
            // 挂在「不打断战斗」之后：队长被怪打时仍要还手，否则为了等复活把自己也搭进去。
            if (team.HasPendingRevive())
            {
                if (State != BotState.Idle)
                    EnterState(BotState.Idle, "等道士复活队友", TimeSpan.FromSeconds(2));

                return true;
            }

            // P0-9 修正（2026-11-26）：**首次尝试去目标图至今 20 分钟还没到** → 记一次失败。
            // 与 State 无关，所以队长被点名反复打断也照样计时；3 次（1 小时）→ 退化 155。
            // 阈值 20 分钟的理由：用户定案「每过一张图都等齐」，正常队伍从失乐园到 156
            // 要过 2~3 张图、每张图等 3~5 分钟，合计 10~15 分钟是正常的 —— 阈值太短会误判。
            if (team.DestinationAttemptSince == default)
            {
                team.DestinationAttemptSince = SEnvir.Now;
            }
            else if (SEnvir.Now - team.DestinationAttemptSince > TimeSpan.FromMinutes(20))
            {
                team.DestinationAttemptSince = default;
                team.StatLeadFailures++;

                BotLog.Info(Profile.Seq, string.Format(
                    "带队去 {0} 已 20 分钟未到达（第 {1} 次失败，3 次后退化到备选图）",
                    destination.Description, team.StatLeadFailures));

                if (team.StatLeadFailures >= 3)
                    team.ApplyFallback();
            }

            // 过图后等齐（2026-11-26 用户定案「每次过图后都要等齐再继续」）。
            // 队长换了一张图 → 全队必须同图且都在集合半径内，才允许继续走/开打。
            // 生产实测：不这样做，队长一路往前冲，队员还在上一张图 → 进刷怪图后掉队必被围死，
            // 而假人不会像人脑那样跑回去救。
            MapInfo leaderMapNow = _player.CurrentMap?.Info;

            // M3（2026-11-26）：**首次只登记，不置等待**。
            // `LastLeaderMap` 初始为 null → 第一次进入必然「换图」→ 集合刚通过（40 格）就按 15 格
            // 再等一轮，日志出现「过图后集合完成」但根本没换图。
            if (leaderMapNow != null && team.LastLeaderMap == null)
            {
                team.LastLeaderMap = leaderMapNow;
            }
            else if (leaderMapNow != null && !ReferenceEquals(team.LastLeaderMap, leaderMapNow))
            {
                team.LastLeaderMap = leaderMapNow;

                // 2026-11-27：**洞穴区（目标图及其相邻层）的等齐由上面的专用段处理**（18 格），
                // 这里不再置 15 格的过图等待 —— 否则 18 格刚放行又被 15 格拦一次，两套半径打架。
                bool areaMap = destination != null
                               && (leaderMapNow == destination
                                   || Math.Abs(leaderMapNow.Index - destination.Index) <= 1);

                if (!areaMap)
                {
                    // 集合阶段（还没出发）不算「过图」，那时队长本来就在原地等。
                    // A（2026-11-26 用户定案）：**不再依赖 `Assembled`** ——
                    // 原来 `WaitingAfterMapChange = team.Assembled`，而主集合卡在「最远 31 > 30」时
                    // `Assembled` 永远 false → 过图后等待开关永远关着 → 队长到新图直接走，队员还在上一层。
                    team.WaitingAfterMapChange = true;
                    team.WaitingSince = SEnvir.Now;
                }
            }

            if (team.WaitingAfterMapChange)
            {
                // A（2026-11-26 用户定案）：**过图后等待用独立半径 15 格**，不复用集合半径 40。
                // 40 时队员只要跟到入口 40 格内就算齐 → 队长继续走 → 一个人进 2 层被 18 只怪围死。
                int waitRadius = Math.Max(3, Config.BotTeamRegroupRadius);

                // M2（2026-11-26）：**acceptMap** —— 队员已经跑到终点图也算到齐。
                // 队长走 A\* 逐图推进、在中间图等「全员同图」，队员却走传送直达 DestinationMap →
                // 只认队长图时永远等不到，且 TrackProgress 对跨图成员清记录 → 永不摘人 → 死锁。
                if (team.AllMembersNear(waitRadius, acceptMap: team.DestinationMap))
                {
                    team.WaitingAfterMapChange = false;

                    BotLog.Info(Profile.Seq, string.Format(
                        "过图后集合完成（{0} 人都在 {1} 格内），继续出发", team.Members.Count, waitRadius));
                }
                // M2：等待超时出口（否则一个永远到不了的队员把队长钉在中间图）。
                else if (team.WaitingSince != default
                         && SEnvir.Now - team.WaitingSince
                            > TimeSpan.FromSeconds(Math.Max(30, Config.BotTeamRegroupWaitTimeoutSeconds)))
                {
                    team.WaitingAfterMapChange = false;
                    team.WaitingSince = default;
                    team.StatLeadFailures++;

                    BotLog.Info(Profile.Seq, string.Format(
                        "[TEAM-WAIT] 过图后等待超时（{0} 秒），不再等：{1}",
                        Config.BotTeamRegroupWaitTimeoutSeconds,
                        team.DescribeFarthestMember()));
                }
                else
                {
                    if (State != BotState.Idle)
                        EnterState(BotState.Idle, "过图后等队友到齐", TimeSpan.FromSeconds(2));

                    return true;
                }
            }

            // 行进点名（2026-11-25 v2 / 2026-11-26 P0-7、P0-10）：最远队员超过 MarchRadius 就原地停下等。
            // 安全图（本图怪等级远低于队员平均）例外 —— 低危图掉队不致命，不必拖慢整队。
            //
            // P0-7：半径必须 **大于集合半径**（35 > 25）。原来 20 < 25，集合刚完成就触发点名，
            //       队长取消 AutoPath → 重启 → 再被打断，循环 669 次一步没走出去。
            // P0-10：计数只在「从非等待进入等待」时 +1，等待时长按真实时间累计 ——
            //        原来每帧 +1/+2，指标虚高 250 倍（6259 次 / 12518 秒）。
            // A（2026-11-26 用户定案）：**快到出口时用 15 格判定**（过图前等齐）。
            // 原来「途中」和「快到出口」都用 45 格 → 队员在 45 格内就算能进图 →
            // 队长先进、队员还在上一张图 → 进图后又要等一次。
            bool nearExit = State == BotState.Travel
                            && (_player.AutoPath?.Path?.Count ?? int.MaxValue) <= 10;

            int marchRadius = nearExit
                ? Math.Max(5, Config.BotTeamRegroupRadius)
                : Math.Max(5, Config.BotTeamMarchRadius);

            int maxMemberDistance = team.MaxMemberDistance();

            // **用户定案（2026-11-26）：「途中」指同图。**
            // 过图前（集合阶段 ≤25 格）、过图后（到达判定 ≤25 格）都已经等齐，
            // 所以途中只在**同图**时按距离判定；跨图（int.MaxValue）说明队员在赶来的路上，不算掉队。
            //
            // 之前没排除跨图 → 队长在 223、队员还在失乐园时永远判「掉队」→
            // 每次启动 Travel 0.75 秒就被自己打断，循环 669 次一步没走出去。
            // 点名等待**只在 Travel 状态生效**（2026-11-26 用户定案 A⁗）。
            //
            // 现场（T1 石心胆）：`13:30:40 Idle → Teleport 带队 3 跳传送到 失乐园` →
            // `13:30:47 等掉队队员（>35 格）：小满(同图 36 格）` → `Teleport → Idle` 传送被取消 →
            // 每 15 秒循环一次，永远传不出去。传送是**瞬移**，打断它没有任何意义
            //（队员也追不上传送，等 6 秒纯属浪费）。
            // A（2026-11-26 用户定案）：**取消 `IsTeamSafeMap` 例外**。
            // 原来「本图怪等级远低于队员平均」就不等 —— 失乐园怪 5~15 级、队员 30 级 → 判安全图 →
            // 队长一路走，队员被甩到 90 格（现场 17:37）。用户要求「每次过图都要等齐」，没有例外。
            // D-3（2026-11-26 实测）：**点名等待要有上限**。
            // 现场：队长每 30 秒「带队前往 → 等掉队队员（>45 格）→ Idle → 再出发」，被同一个队员钉住，
            // 一步也走不出去。原来这里只有统计、没有出口。
            //
            // D-3b（2026-11-26 实测补丁）：**计时不能被「一帧回到 45 格内」清零**。
            // 实测：队员在 45/46 格之间来回抖 → 每回到 45 就把计时清掉 → 120 秒超时永远攒不满 →
            // 队长每 15 秒被打断一次（`锋影客(同图 46 格)` 连续刷）。
            // 改成滞回：只有真正靠近（≤ marchRadius − 5）才清零；45~46 这种抖动保持计时。
            int marchClearRadius = Math.Max(5, marchRadius - 5);

            bool outOfRadius = maxMemberDistance != int.MaxValue && maxMemberDistance > marchRadius;
            bool nearEnough = maxMemberDistance != int.MaxValue && maxMemberDistance <= marchClearRadius;

            if (nearEnough)
            {
                // 真正回到队伍里：累计一次真实等待时长并清计时。
                if (team.MarchWaitStartedAt != default)
                {
                    team.StatMarchWaitSeconds += Math.Max(0, (int)(SEnvir.Now - team.MarchWaitStartedAt).TotalSeconds);
                    team.MarchWaitStartedAt = default;
                }
            }
            else if (outOfRadius)
            {
                if (team.MarchWaitStartedAt == default)
                {
                    team.MarchWaitStartedAt = SEnvir.Now;
                    team.StatMarchWaits++;
                }

                bool timedOut = SEnvir.Now - team.MarchWaitStartedAt
                                > TimeSpan.FromSeconds(Math.Max(30, Config.BotTeamMarchWaitTimeoutSeconds));

                if (timedOut)
                {
                    team.StatMarchWaitSeconds += Math.Max(0, (int)(SEnvir.Now - team.MarchWaitStartedAt).TotalSeconds);
                    team.MarchWaitStartedAt = default;
                    team.StatLeadFailures++;

                    // 超时后再宽限同样时长，避免「刚不等 → 下一帧又开始等」的抖动。
                    _nextMarchWaitAllowed = SEnvir.Now.AddSeconds(
                        Math.Max(30, Config.BotTeamMarchWaitTimeoutSeconds));

                    BotLog.Info(Profile.Seq, string.Format(
                        "[TEAM-MARCH] 点名等待超时（{0} 秒），不再等：{1}",
                        Config.BotTeamMarchWaitTimeoutSeconds, team.DescribeFarthestMember()));
                }
                else if (State == BotState.Travel && SEnvir.Now >= _nextMarchWaitAllowed)
                {
                    // 诊断（2026-11-26）：记下最远的是谁、在同图还是跨图 ——
                    // 直接区分「队员在路上」和「队员卡住」两种掉队。用 Debug 避免 INFO 刷屏。
                    BotLog.Debug(Profile.Seq, string.Format("等掉队队员（>{0} 格）：{1}",
                        marchRadius, team.DescribeFarthestMember()));

                    if (_player.AutoPath != null)
                        AutoPathService.Instance.Cancel(_player);

                    EnterState(BotState.Idle, string.Format("等掉队队员（>{0} 格）", marchRadius), TimeSpan.FromSeconds(2));

                    return true;
                }
            }

            // （点名等待的计时与累计已在上面的 D-3 块里处理，这里不再重复。）

            // 已经在去目标图的路上。
            if ((State == BotState.Travel || State == BotState.Teleport) && _travelMap == destination)
            {
                // P0-9（2026-11-26）：Travel **3 分钟还没到达目标图** → 记一次失败。
                // 156 是副本图，A* 进去后路径失效（`停在 [D701]，距终点 295 格`），
                // 队长会一直卡在 Travel 里 —— 原来的「启动失败」判据永远不触发，所以从不退化。
                if (team.TravelStartedAt == default)
                {
                    team.TravelStartedAt = SEnvir.Now;
                }
                else if (SEnvir.Now - team.TravelStartedAt > TimeSpan.FromMinutes(3))
                {
                    team.TravelStartedAt = default;
                    team.StatLeadFailures++;

                    if (_player.AutoPath != null)
                        AutoPathService.Instance.Cancel(_player);

                    EnterState(BotState.Idle, "带队超时，重试或退化", TimeSpan.FromSeconds(2));

                    if (team.StatLeadFailures >= 3)
                        team.ApplyFallback();

                    return true;
                }

                return false;
            }

            if (SEnvir.Now < _nextLeadTravelTime) return false;

            _nextLeadTravelTime = SEnvir.Now.AddSeconds(15);

            team.SetPhase(BotTeamPhase.Traveling);

            bool started = TryTravelToHuntMap(destination);

            // P0-9：每次成功启动 Travel 都重置计时（否则重启后立刻判超时）。
            if (started) team.TravelStartedAt = SEnvir.Now;

            // P0-3（2026-11-25）：连续 3 次出发失败 → 退化到备选图（156 → 155）。
            // 156 是副本图，A* 进去后路径失效（`停在 [D701]，距终点 295 格`），
            // 不退化的话队长会无限重试、队伍永远到不了目标图。
            if (!started)
            {
                team.StatLeadFailures++;

                // B 批（2026-11-26 用户定案）：**A\* 规划失败（图不连通）→ 立即烧卷回城重规划**。
                // 现场：队长石心胆在潘夜岛，A* 到 156「地图图不连通」，重试 128 次一次没走出去。
                // 回城后从绑定城（比奇城/失乐园）重新规划，那边有路。
                if (BotActions.TryUseTownScroll(_player))
                {
                    BotLog.Info(Profile.Seq, string.Format(
                        "带队去 {0} 走不通，烧卷回城重规划", destination.Description));

                    _travelMap = null;
                    _travelVia = null;
                    _travelHops.Clear();

                    EnterState(BotState.Restock, "带队失败，回城重规划", TimeSpan.FromMinutes(5));

                    return true;
                }

                // B（诊断，2026-11-26）：烧卷失败要能看出原因，否则只能猜。
                BotLog.Info(Profile.Seq, string.Format(
                    "带队去 {0} 走不通，且烧卷未生效：卷={1} 本图可用={2} 冷却就绪={3}",
                    destination.Description,
                    BotActions.CountTownScroll(_player),
                    BotActions.CanUseTownScrollHere(_player),
                    BotActions.ItemUseCooldownReady(_player)));

                if (team.StatLeadFailures >= 3)
                    team.ApplyFallback();
            }
            else
            {
                team.StatLeadFailures = 0;
            }

            // A（2026-11-26 用户定案）：**队长无论带队成功还是失败，本帧都到此为止**。
            // 原来 `return started`（失败返回 false）→ 本帧不再拦截 → 落到 ProcessTeamCombat →
            // ProcessTeamLeaderCombat 的 target==null 分支 → 调 ProcessGoHunt/ProcessIdle（单刷选点）
            // → 队长一边「带队失败」一边「去刷怪点」，两个逻辑打架（现场 T1 石心胆）。
            return true;
        }


        /// <summary>
        /// 组队跟随专用：**先试 A\* 能不能直接走到目标图**（2026-11-26 用户定案 B）。
        /// <para>
        /// 只用于 `ProcessTeamFollow` 的跨图分支，**不影响补给回城**（那边继续用回城卷，瞬移最快）。
        /// 场景：队员在 155、队长在 156，只差一个入口 —— A\* 几步就到，
        /// 但烧卷分支排在前面，于是 5 个队员同时烧卷回城再走回来（现场 17:39:09）。
        /// </para>
        /// <para>返回 true = A\* 已启动（调用方直接走 Travel）；false = 没路（调用方继续烧卷）。</para>
        /// </summary>
        private bool TryStartTeamDirectTravel(MapInfo target)
        {
            if (target == null || _player.CurrentMap?.Info == target) return false;

            // P4-1：失败后 5 秒内不再试（每个候选点都是一次 A*，每帧 3 次会顶住主循环）。
            if (SEnvir.Now < _nextTeamDirectTravelTry) return false;

            MapInfo current = _player.CurrentMap?.Info;

            // D-4（2026-11-26 实测）：**相邻层例外**。
            // 155 → 156 是「同系列上下层」（地图索引相邻），实际只有一张图的距离，
            // 但洞穴图内路径很长（常 >60 点）→ 原来被判「跨多图」直接取消 →
            // 队员退回「回绑定城」→ 回失乐园 → 又来 155 → 无限往返（实测每 2~3 秒一轮）。
            bool adjacentLayer = current != null && Math.Abs(target.Index - current.Index) <= 1;

            // D-10（2026-11-27 提速）：**队长走 A\* 时，队员不受 60 点上限约束**。
            // 现场：队长 失乐园 → 156 的 A\* 是 114~132 点，队长走的是 `TryTravelToHuntMap`（无上限），
            // 队员走的却是本方法（≤60 点）→ 永远被判「跨多图」取消 → 落到「烧卷回城」→
            // 回的还是失乐园 → 又从失乐园出发 → **队员永远在失乐园，队长已经在 156 开打**。
            // 队员复用的就是队长那条 A\*（P2），上限必须和队长一致。
            bool leaderWalksAstar = Team != null
                                    && Team.LeaderDestination == target
                                    && Team.LeaderHops.Count == 0
                                    && Team.LeaderRouteAt != default;

            // 落点：**逐个候选刷怪区尝试**，取第一个「能启动且路径可接受」的点。
            // 原来只取第一个刷怪区的随机点：该点若在洞穴深处（穿不过入口），
            // A* 直接失败或路径超长 → 整条分支判死，队员永远进不去目标图。
            List<Point> candidates = new List<Point>();

            foreach (RespawnInfo respawn in SEnvir.RespawnInfoList.Binding)
            {
                if (respawn?.Region?.Map != target) continue;
                if (respawn.Region.PointList == null || respawn.Region.PointList.Count == 0) continue;

                // 每个刷怪区取最多 3 个点，避免候选爆炸（A* 启动是有成本的）。
                List<Point> points = respawn.Region.PointList;

                for (int i = 0; i < points.Count && i < 3; i++)
                {
                    Point p = points[SEnvir.Random.Next(points.Count)];

                    if (!candidates.Contains(p)) candidates.Add(p);
                }
            }

            if (candidates.Count == 0)
            {
                Map map = SEnvir.GetMap(target);

                if (map == null) return false;

                candidates.Add(new Point(map.Width / 2, map.Height / 2));
            }

            for (int i = 0; i < candidates.Count; i++)
            {
                if (!AutoPathService.Instance.TryStart(_player, target, candidates[i])) continue;

                // A（2026-11-26 用户定案）：**只走短路径**（相邻图）。
                // 原来只要 A* 能启动就走 → 潘夜岛→失乐园（250+ 点、跨 3 张图）也被走了 A*，
                // 用户看到的就是「集合时跑路」。60 点是「同图/相邻图」和「跨多图」的分界。
                int pathCount = _player.AutoPath?.Path?.Count ?? 0;

                // P4-1（2026-11-27 实测）：**空路径 = 这个落点不可达**，试下一个候选点。
                // 现场 火墙术：同一毫秒内 `AUTO PATH STARTED/ENDED` 连刷 3 组（正好 3 个候选点），
                // 位置 (173,184) 十几分钟不动 —— `TryStart` 返回 true 但 Path 为空，
                // 旧判据 `pathCount <= 60` 把 0 也当成功 → 空路径被接受 → 引擎立即 ENDED → 每帧重来。
                if (pathCount <= 0)
                {
                    AutoPathService.Instance.Cancel(_player);

                    continue;
                }

                if (pathCount <= 60 || adjacentLayer || leaderWalksAstar) return true;

                AutoPathService.Instance.Cancel(_player);
            }

            _nextTeamDirectTravelTry = SEnvir.Now.AddSeconds(5);

            return false;
        }


        /// <summary>
        /// 队员归队目标点的**稳定偏移**（2026-11-26 用户定案 B）。
        /// <para>
        /// 6 个人追同一个格必然互相挡死（现场：3 个队员坐标都是 159,194）。
        /// 用 seq 算一个固定角度，每人偏移半径 3 格内的不同位置 ——
        /// 用 seq 而不是随机，保证同一个人的偏移每帧一致，不会来回跳。
        /// </para>
        /// </summary>
        private static Point OffsetFollowGoal(Point center, int seq, int radius)
        {
            if (seq <= 0 || radius <= 0) return center;

            int angle = (seq * 37) % 360;
            double rad = angle * Math.PI / 180.0;

            int dx = (int)Math.Round(Math.Cos(rad) * radius);
            int dy = (int)Math.Round(Math.Sin(rad) * radius);

            return new Point(center.X + dx, center.Y + dy);
        }


        /// <summary>
        /// 队员跟随队长（P0，2026-11-25）。
        /// <para>
        /// <b>同图</b>：超过 <c>BotTeamFollowDistance</c>（默认 8）开始靠拢，
        /// 超过 <c>BotTeamRegroupDistance</c>（默认 15）不管在干什么都先归队。
        /// </para>
        /// <para>
        /// <b>不同图</b>：直接出发去队长那张图（2026-11-25 用户要求「跟随队长过图」）。
        /// 这是队员<b>唯一</b>允许自主跨图的通道，靠 <c>_teamFollowTravel</c> 在
        /// <see cref="EnterState"/> 里放行；其余情况队员跨图/传送/卖货一律被拦。
        /// </para>
        /// <para>
        /// 其余情况返回 false 让状态机照常跑 —— P0 不改战斗行为，队员照样自己找怪、自己打。
        /// </para>
        /// </summary>
        private bool ProcessTeamFollow()
        {
            if (!Config.BotTeamEnabled) return false;

            BotTeam team = Team;

            if (team == null || TeamRole == BotTeamRole.Leader) return false;

            PlayerObject leader = team.Leader?.Player;

            if (leader == null || leader.Node == null || leader.Dead) return false;

            // 死亡期间不累计「掉队时间」（2026-11-25）：死了要复活、回城、补给，
            // 这段时间不算「跟不上队长」，否则一死就被判掉队踢出队伍。
            if (_player.Dead)
            {
                _teamAwaySince = DateTime.MinValue;
                return false;
            }

            if (_player.CurrentMap == null) return false;

            // C（2026-11-26 用户定案）：**队员「20 秒没移动」诊断**。
            // 现场（T1 炼丹客）：36 格连续 8 条不变，而 `ProcessTeamFollow` 的
            // 「掉队 N 格，归队中：X」30 秒节流日志一条都没有 → 说明它没走到那个分支。
            // 这里在入口处采样位置，20 秒没变就打出全部关键状态，便于定位卡在哪。
            if (SEnvir.Now >= _followStuckCheckAt)
            {
                _followStuckCheckAt = SEnvir.Now.AddSeconds(20);

                if (_player.CurrentLocation == _followStuckPos)
                {
                    PlayerObject stuckLeader = team.Leader?.Player;

                    int stuckDistance = stuckLeader == null
                        ? -1
                        : BotNavigator.Distance(_player.CurrentLocation, stuckLeader.CurrentLocation);

                    // A（2026-11-26 用户定案）：**只在真掉队时（>45 格）报**。
                    // 原来不设阈值：队员站在队长 3~5 格内（正常站位）也被报「跟随不动」，
                    // 10 分钟刷了 271 条，把真问题淹没了。
                    if (stuckDistance > Math.Max(5, Config.BotTeamMarchRadius))
                    {
                        BotLog.Info(Profile.Seq, string.Format(
                            "队员跟随不动：位置 {0},{1} 状态={2} 距队长={3} 格 AutoPath={4} 同图={5} 目标图={6} 最后分支={7}",
                            _player.CurrentLocation.X, _player.CurrentLocation.Y,
                            State, stuckDistance,
                            _player.AutoPath != null,
                            stuckLeader != null && stuckLeader.CurrentMap == _player.CurrentMap,
                            team.DestinationMap?.Description ?? "-",
                            _followBranchNote));
                    }
                }

                _followStuckPos = _player.CurrentLocation;
            }

            // A′（2026-11-26）：**已经在多跳传送中 → 交回 switch 让 ProcessTeleport 执行**。
            // 放在所有分支之前统一处理：否则「复用队长路线 / 多跳传送 / 直达石头」任一条都会
            // 每帧 `return true` 把 `switch (State)` 挡死 → ProcessTeleport 永不执行 →
            // 状态显示 Teleport 但位置不变（现场 T1：3 个队员卡在 160,148~150 二十分钟）。
            //
            // M5（2026-11-26 P2）：**只放行「路线一致」的传送**。
            // 原来无条件放行 → 队长改了目标 / 退化了，队员还带着旧路线一路传到底，
            // 分支 A ④ 的「不一致 → 取消重取」永远执行不到，全队走岔。
            if (State == BotState.Teleport && _travelMap != null && _travelHops.Count > 0)
            {
                bool sameRoute = _travelHops.Count == Team.LeaderHops.Count;

                for (int i = 0; sameRoute && i < _travelHops.Count; i++)
                {
                    if (_travelHops[i] != Team.LeaderHops[i]) sameRoute = false;
                }

                // 集合阶段队长还没有路线 → 自己的路线就是唯一路线，放行。
                if (sameRoute || Team.LeaderHops.Count == 0) return false;

                // 路线不一致：取消，回到分支 A 重新取队长路线。
                AutoPathService.Instance.Cancel(_player);

                _travelHops.Clear();
                _travelMap = null;
                _followBranchNote = "队长路线已变，重取";
            }

            // D-9（2026-11-27 提速）：**队员进目标图即停**（M6.1 的队员版）。
            // 队长进图第一帧就取消 A\*（M6.1），队员没有对应逻辑 → 继续 A\* 到图内刷怪点（深处），
            // 跑过队长 → 又要归队 → 来回折返，既慢又把队形拉散。
            //
            // 2026-11-27 用户定案扩展：**洞穴区（目标图及其相邻层）一律即停**。
            // 「队员别盲目跑，跟随队长的进度」—— 队长在 1 层等齐时，队员也不许越过他往 2 层冲。
            // P34（2026-11-29 整夜实测）：**同图归队路径不能被这里取消**。
            // 现场 BOT#95：`Idle → Travel：归队（A* 绕墙）` → 0.25 秒后
            // `Travel → Idle：到达目标图，归队`，每 2 秒一轮、位置一动不动；
            // 全服 `归队（A* 绕墙）` **57618 次/9.7h**，TEAM-ARRIVE 305 次（31/h）里
            // 200+ 次都是「同图 19 格」—— 队长等不齐（阈值 18 格）。
            // 根因就是这里把刚启动的归队 A* 当成「队员不自主跨图」取消掉了。
            // P49（2026-11-29 实测）：**集合阶段不能「即停」**。
            // 现场 雷霆（BOT#25，39 级道士）卡在石刻墓穴1层转角：
            //   `集合：A* 可直达 2 层` → EnterState(Travel) → 0.25 秒后
            //   `Travel → Idle：到达目标图，归队`（因为 1 层与 2 层 Index 差 1，被判"已到"）
            //   → 又 GoHunt → 又判断要集合 → 又 Travel，**5 分钟抖动 286 次**。
            // 集合阶段队员本来就该往队长那儿走，这里拦下来只会互相取消。
            if (_player.AutoPath != null
                && !_travelSameMapNav
                && team.Assembled
                && team.DestinationMap != null
                && _player.CurrentMap?.Info != null
                && (_player.CurrentMap.Info == team.DestinationMap
                    || Math.Abs(_player.CurrentMap.Info.Index - team.DestinationMap.Index) <= 1))
            {
                AutoPathService.Instance.Cancel(_player);

                // P10-2（2026-11-27 实测）：**只有队长也在本图时才清 `_travelMap`**。
                // 现场 BOT#27：`队员不自主跨图（队长在 待机）｜_travelMap=null 队长图=石刻墓穴1层`，1 小时 43 次。
                // 根因：D-9 无条件清 `_travelMap` → `EnterState` 的组队守卫判
                // `followMove = (Travel||Teleport) && _travelMap != null` = false → 改成 GoHunt →
                // 队员原地找怪不动 → 卡在 155 → 10 分钟后被当掉队摘出。
                // 队长不在本图（队员落后）时必须**保留** `_travelMap`，跨图跟随才放行。
                if (team.Leader?.Player?.CurrentMap == _player.CurrentMap)
                    _travelMap = null;

                _travelPoint = default;
                _travelVia = null;
                _travelHops.Clear();

                _followBranchNote = "到达目标图即停";

                EnterState(BotState.Idle, "到达目标图，归队", TimeSpan.FromSeconds(2));

                return false;
            }

            // 2026-11-27 用户定案：**法师从组队完毕开始，行军途中也保持魔法盾**。
            // `EnsureMagicShield` 内部已有 2 秒节流 + `Buffs` 判据（盾还在就不放），
            // 所以这里每帧调用也只会「盾消失才补一次」，不会反复放。
            if (_player.Class == MirClass.Wizard)
                EnsureMagicShield();

            // 组队专用集合流程（2026-11-27 用户定案，见 BotTeamFlow.cs）：
            // 回城卷回城 → 安全区 → 一键回收 → 补给 → 安全区等待上报。
            // 返回 false 只表示「需要走回队长图」，交给下面的跨图跟随。
            if (!team.Assembled && ProcessTeamAssemble(team)) return true;

            // 集合流程把我们放进了 Trade（修理）/ Restock（补给）→ 交给状态机执行，别再做跟随动作。
            //
            // 2026-11-27 实测：只判 State 不够 —— `FinishTrade` 之后 State 变回 Idle，
            // 集合跨图跟随就插进来往队长图跑，下一帧 Repairing 又拉回 Trade → 死循环。
            // 现场 BOT#06：1 小时 `Idle → Trade：集合：回城修理装备` 793 次、`放弃这趟卖货` 1588 次。
            // 用 `TeamAssembleBusy`（集合流程占用中）一起判，整个集合子步骤期间都不做跟随。
            if (!team.Assembled && (State == BotState.Trade || State == BotState.Restock || TeamAssembleBusy))
                return false;

            // ---- 队长在别的图：跟过去 ----
            if (_player.CurrentMap != leader.CurrentMap)
            {                // 目标图优先用**队伍目标图**（DestinationMap），而不是队长的当前图。
                // 2026-11-25 生产实测：队长自己在跨图移动，队员追「队长当前图」会永远在路上 ——
                // BOT#12 追了 10 分钟、烧了 4 张回城卷，日志里目标图一直在变
                // （潘夜村 → 沙巴克城堡 → …），距离从 111 格涨到 195 格。
                // 集合阶段还没出发，目标仍是队长所在图（大家先在安全区碰头）。
                MapInfo target = team.Assembled && team.DestinationMap != null
                    ? team.DestinationMap
                    : leader.CurrentMap?.Info;

                if (target == null) return true;   // 目标图解析不出来：挡住本帧，别去跑战斗逻辑

                MapInfo myMap = _player.CurrentMap?.Info;

                // M5（2026-11-26 P2）：**已出发 + 队长有路线 + 自己起点不同 → 先回起点图**。
                // 队员的传送目标只允许是 `LeaderRouteFrom`（起点）或 `LeaderDestination`（终点）；
                // 起点不同时不许自己另开一条直达终点的路线，否则全队走不同中转城。
                //
                // D-12（2026-11-27 实测）：**已经跑到目标图/相邻层的队员不许被送回起点**。
                // 现场：队员在 155（156 的下一层），而队长路线起点是失乐园 → 被判「起点不同」→
                // 目标改成失乐园 → **往回跑** → 又从头来一遍（`暗行者` 08:20 在 155、08:22 回到失乐园）。
                // 起点规则的用意是「别另开路线」，不是「倒退」。
                MapInfo legTarget = target;

                // P141（2026-12-03 生产实测）：**改用地图跳数，不用 Index 差**。
                //
                // 现场：`回路线起点` 占「队员跟随不动」的 **54%（102/190）**，样本：
                //   `BOT#55 位置 37,60 状态=Travel 距队长=240 格 同图=False 目标图=潘夜石窟3层 最后分支=回路线起点`
                //   `BOT#64 位置 36,62 状态=Fight  距队长=241 格 同图=False 目标图=潘夜石窟3层 最后分支=回路线起点`
                //
                // 根因：队员在「潘夜石窟1层」（Index 150），目标是「潘夜石窟3层」（Index 152），
                // 原来 `Math.Abs(150 - 152) = 2 > 1` → 判「不在目标图附近」→ **回起点图（潘夜村）** →
                // 从洞穴往回跑 → 到潘夜村 → 再传送 → 又回 1 层 → **绕圈**。
                //
                // 为什么不用 Index 差（±3）：**Index 相邻 ≠ 同一地图系列** ——
                // `潘夜石窟5层 = 154`、`石刻墓穴1层 = 155`，Index 差 1 但完全是两张图。
                // 用 `BotMapHops.Hops`（按地图连接关系 BFS）才是真跳数：
                //   潘夜石窟1层 → 3层 = 2 跳（同系列）✅
                //   潘夜石窟5层 → 石刻墓穴1层 = -1（不连通）→ 仍然回起点 ✅
                bool alreadyAtOrNearDestination =
                    myMap != null && target != null
                    && (myMap == target || BotMapHops.Hops(myMap, target) is int hops && hops >= 0 && hops <= 3);

                if (!alreadyAtOrNearDestination
                    && team.Assembled && myMap != null
                    && team.LeaderDestination != null && team.LeaderRouteFrom != null
                    && myMap != team.LeaderRouteFrom)
                {
                    legTarget = team.LeaderRouteFrom;

                    _followBranchNote = "回路线起点";
                }

                // 队员（2026-11-26 现场 风起时）：**组队后旧的 AutoPath（单刷图）必须立即取消**。
                // 原来只在「_travelMap == target」时才认为「已在路上」，而队员身上挂的是组队前
                // 启动的单刷跨图（目标图是绝望山谷3层），既不等于 target、又一直占着角色 →
                // 传送/烧卷都排不上，只能等旧路径自己跑完（实测 109 秒）。
                if (_player.AutoPath != null && _travelMap != legTarget)
                {
                    AutoPathService.Instance.Cancel(_player);

                    _travelMap = null;
                    _travelVia = null;
                    _travelHops.Clear();

                    BotLog.Info(Profile.Seq, string.Format("队员：取消组队前的旧跨图，重新规划去 {0}", legTarget.Description));

                    return true;
                }

                // ③ 已经在去 legTarget 的路上。
                if ((State == BotState.Travel || State == BotState.Teleport) && _travelMap == legTarget)
                {
                    // M5（P2）：自己正跑 A\*、而队长已经规划了传送路线 → 改成跟队长同一条。
                    bool shouldFollowLeaderRoute =
                        State == BotState.Travel
                        && legTarget == target
                        && team.LeaderHops.Count > 0
                        && myMap == team.LeaderRouteFrom;

                    if (!shouldFollowLeaderRoute)
                        return false;   // 交给 ProcessTravel / ProcessTeleport 继续跑

                    if (_player.AutoPath != null)
                        AutoPathService.Instance.Cancel(_player);

                    _travelMap = null;
                    _travelHops.Clear();
                }

                // **优先复用队长的路线**（2026-11-26 用户要求「队长传哪里队员就传哪里」）。
                // 现场：队员各自用 DestinationMap 独立规划 → 6 个人从比奇城各跑各的 A*。
                // 起点相同的队员直接复用队长那条路线，保证全队走同一条路。
                if (myMap != null && team.TryGetLeaderRoute(myMap, out MapInfo leaderDest, out List<int> leaderHops))
                {
                    // 队长走 **A\* 跨图**（没有中转城）→ 队员也直接 A\* 到同一个目标图。
                    if (leaderHops.Count == 0)
                    {
                        if (State == BotState.Travel && _travelMap == leaderDest)
                            return false;   // 已在路上，交给 ProcessTravel

                        // P15（2026-11-28 实测）：**空路径退避 3 秒**。
                        // 现场 刺血针：50 分钟内 `AUTO PATH STARTED/ENDED 失乐园 → 石刻墓穴N层` 各 **1325 次**
                        //（每 2.3 秒一对，人一步没动）→ 卡在失乐园 → 队长 TEAM-ARRIVE 15.6 次/小时。
                        // 这条分支是「设 _travelMap + EnterState(Travel)」让 ProcessTravel 去启动 A*，
                        // 绕过了 P8 给 `TryStartTeamDirectTravel` 加的节流，所以空路径时每帧重试。
                        if (SEnvir.Now < _nextFollowPathTry) return true;

                        _nextFollowPathTry = SEnvir.Now.AddSeconds(3);

                        _travelMap = leaderDest;
                        _travelPoint = default;
                        _travelVia = null;
                        _travelHops.Clear();

                        _followBranchNote = "复用队长A*路线";

                        EnterState(BotState.Travel,
                            string.Format("跟随队长 A* 前往 {0}", leaderDest.Description), TimeSpan.FromMinutes(5));

                        return false;
                    }

                    // A（2026-11-26 现场）：**已经在传送这条路线 → 交回 switch 让 ProcessTeleport 真正执行**。
                    // 原来每次都 `return true`，导致 `Process` 永远走不到 `switch` →
                    // `ProcessTeleport` 永不执行 → 状态是 Teleport 但一步没走（位置 20 秒不变）。
                    if (State == BotState.Teleport
                        && _travelMap == leaderDest
                        && _travelHops.Count > 0)
                    {
                        _followBranchNote = "复用队长路线（传送中）";

                        return false;
                    }

                    _travelMap = leaderDest;
                    _travelPoint = default;
                    _travelVia = null;

                    _travelHops.Clear();
                    _travelHops.AddRange(leaderHops);

                    _followBranchNote = "复用队长路线";

                    BotLog.Info(Profile.Seq, string.Format("集合：复用队长路线 {0} → {1}（{2} 跳）",
                        myMap.Description, leaderDest.Description, leaderHops.Count));

                    EnterState(BotState.Teleport,
                        string.Format("集合：跟随队长 {0} 跳传送", leaderHops.Count), TimeSpan.FromMinutes(5));

                    return true;
                }

                // **多跳传送（2026-11-26 用户定案：一跳不直达就 2/3/4 跳）**。
                //
                // 六合石只能连主城，所以先 BFS 找「当前城 → 目标图」的最短跳数路线，
                // 一次把中转城列表塞进 _travelHops，由 ProcessTeleport 逐跳消费。
                // 实测最远 3 跳：潘夜岛[292] → 潘夜村[6] → 比奇城[1] → 失乐园[5]。
                //
                // B‴（2026-11-26）：条件从 `InSafeZone` 改为 **`HasNode(当前图)`** ——
                // 城镇里有六合石就能传，不要求站在安全区内（队员同理）。
                if (BotTeleportGraph.HasNode(_player.CurrentMap?.Info?.Index ?? -1))
                {
                    MapInfo currentInfo = _player.CurrentMap?.Info;

                    if (currentInfo != null && currentInfo.Index != legTarget.Index)
                    {
                        List<int> route = BotTeleportGraph.FindRoute(currentInfo.Index, legTarget.Index, 4);

                        if (route != null && route.Count > 0)
                        {
                            _travelMap = legTarget;
                            _travelPoint = default;
                            _travelVia = null;

                            _travelHops.Clear();
                            _travelHops.AddRange(route);

                            _followBranchNote = "多跳传送";

                            // L5（2026-12-01）：30 秒节流。这条在实测里 3.6 小时打了 21,000 条，
                            // 全是同一批队员被怪打断后反复重新规划 —— 行为本身正常，不需要每次留痕。
                            if (SEnvir.Now >= _nextTeamTravelLog)
                            {
                                _nextTeamTravelLog = SEnvir.Now.AddSeconds(30);

                                BotLog.Info(Profile.Seq, string.Format("集合：多跳传送 {0} → {1}（{2} 跳）",
                                    currentInfo.Description, legTarget.Description, route.Count));
                            }

                            EnterState(BotState.Teleport,
                                string.Format("集合：{0} 跳传送到 {1}", route.Count, legTarget.Description),
                                TimeSpan.FromMinutes(5));

                            return true;
                        }
                    }
                }

                // 兜底：当前图有能直达的石头（BFS 漏算时仍可用）。
                NPCObject stone = BotPerception.FindTeleportStoneFor(
                    _player.CurrentMap, legTarget.Index, _player.Level, GoldAmount());

                if (stone != null)
                {
                    _travelMap = legTarget;
                    _travelPoint = default;
                    _travelVia = null;
                    _travelHops.Clear();

                    _followBranchNote = "直达石头";

                    BotLog.Info(Profile.Seq, string.Format("集合：六合石传送到 {0}（不走路）", legTarget.Description));

                    EnterState(BotState.Teleport,
                        string.Format("集合：传送到 {0}", legTarget.Description), TimeSpan.FromMinutes(5));

                    return true;
                }

                // P65（2026-11-29 实测）：**跨多图时先传送到 legTarget 的入口城，别一路 A\* 走过去**。
                //
                // 现场 冰棱锥（BOT#04，队员）：在失乐园 `集合：A* 可直达 潘夜石窟1层，不烧卷直接走`
                // → 路径 **141 点**（穿好几张图）→ 途中掉队 66 格，30 分钟掉队 8 次。
                // 正确路线：失乐园 → 传送到潘夜村（潘夜石窟1层 唯一的入口城）→ 走 30 点进洞。
                //
                // 这一段与单刷的 P53 同构，只是入口在「队员跟随」这条路上（P53 只覆盖了 `TryTravelToHuntMap`）。
                {
                    bool sameLayerPair = _player.CurrentMap?.Info != null
                                         && Math.Abs(_player.CurrentMap.Info.Index - legTarget.Index) <= 1;

                    if (!sameLayerPair)
                    {
                        MapInfo entranceCity = BotMapHops.FindNearestCity(legTarget);

                        if (entranceCity != null
                            && entranceCity != _player.CurrentMap?.Info
                            && !BotMapBlacklist.Contains(entranceCity.Index)
                            && BotPerception.FindTeleportStoneFor(
                                   _player.CurrentMap, entranceCity.Index, _player.Level, GoldAmount()) != null)
                        {
                            _travelMap = legTarget;
                            _travelPoint = default;
                            _travelVia = null;
                            _travelHops.Clear();
                            _travelHops.Add(entranceCity.Index);

                            _followBranchNote = "入口城中转";

                            BotLog.Info(Profile.Seq, string.Format(
                                "集合：先传入口城 {0}，再走进 {1}（避免 A* 长路径掉队）",
                                entranceCity.Description, legTarget.Description));

                            EnterState(BotState.Teleport,
                                string.Format("集合：传入口城 {0}", entranceCity.Description),
                                TimeSpan.FromMinutes(5));

                            return true;
                        }
                    }
                }

                // B（2026-11-26 用户定案，**仅组队跟随**）：**烧卷之前先试 A\***。
                // 相邻图（155→156）只差一个入口，A* 几步就到；烧卷回城再走回来纯属绕远。
                // 注意：补给回城（ProcessSurvival / TryStartReturnHomeForTeleport）不走这里，仍用回城卷。
                if (TryStartTeamDirectTravel(legTarget))
                {
                    _travelMap = legTarget;
                    _travelPoint = default;
                    _travelVia = null;
                    _travelHops.Clear();

                    _followBranchNote = "A*可走不烧卷";

                    // L5（2026-12-01）：30 秒节流（与「多跳传送」共用）。实测 3.6 小时 17,000 条。
                    if (SEnvir.Now >= _nextTeamTravelLog)
                    {
                        _nextTeamTravelLog = SEnvir.Now.AddSeconds(30);

                        BotLog.Info(Profile.Seq, string.Format("集合：A* 可直达 {0}，不烧卷直接走", legTarget.Description));
                    }

                    EnterState(BotState.Travel,
                        string.Format("集合：直接走去 {0}", legTarget.Description), TimeSpan.FromMinutes(5));

                    return true;
                }

                // 集合阶段：队员在别的图、身上有回城卷 → 先烧卷回城（比 A* 穿怪群快得多）。
                // 回城点是绑定城，不一定是队长所在城，所以后面仍要走跨图跟随。
                // 60 秒冷却：不加冷却会每帧烧一张，12 张卷两分钟就烧光（实测 BOT#12 连续烧）。
                // 2026-11-26 用户要求：**优先回城卷**（不限集合阶段）—— 出发后掉队也用卷回城再传。
                //
                // **允许打断 Travel**（2026-11-26 现场 雷光咒）：原来要求 `State != Travel`，
                // 结果队员带着组队前启动的跨图一直处于 Travel 状态，烧卷分支永远被跳过 →
                // 背包 15 张卷不用，一路跑路（日志：`A* 绝望山谷1层 → 失乐园` 237 秒）。
                // P32（2026-11-28 实测）：**相邻层绝不烧卷**。
                // 现场 BOT#06 夜影刺：22:07:56 刚到 155（队长图），22:07:58 就
                // `集合：烧回城卷回城（再去队长身边）` → 回失乐园 → 再跨图回 155，
                // 每趟白烧一张卷 + 3 分钟往返，队长 TEAM-ARRIVE 21 次/小时。
                // 相邻层（155↔156）走两步就到，A* 失败也只是暂时，不该用卷。
                bool adjacentLayer = legTarget != null
                                     && _player.CurrentMap?.Info != null
                                     && Math.Abs(legTarget.Index - _player.CurrentMap.Info.Index) <= 1;

                if (!adjacentLayer
                    && SEnvir.Now >= _nextTeamScrollTime
                    && BotActions.CountTownScroll(_player) > 0
                    && BotActions.CanUseTownScrollHere(_player)
                    && BotActions.ItemUseCooldownReady(_player))
                {
                    // 正在跨图：先取消旧路径，否则角色被 AutoPath 占着，卷用不出来。
                    if (State == BotState.Travel || State == BotState.Teleport)
                    {
                        if (_player.AutoPath != null)
                            AutoPathService.Instance.Cancel(_player);

                        _travelMap = null;
                        _travelVia = null;
                        _travelHops.Clear();
                    }

                    if (BotActions.TryUseTownScroll(_player))
                    {
                        _nextTeamScrollTime = SEnvir.Now.AddSeconds(60);

                        TownScrollUseCount++;
                        _player.Character.BotTownScrollUses++;

                        _followBranchNote = "烧卷回城";

                        BotLog.Info(Profile.Seq, "集合：烧回城卷回城（再去队长身边）");

                        return true;
                    }
                }

                // **野外没石头、又没卷**（2026-11-26 现场 BOT#35）：先 A* 回绑定城，到了再传送。
                // 用户要求「别跑路去」，但野外（如失乐园[5] 洞穴门口）没有六合石，
                // 这一段「跑回城」是必要的一步；回城后立刻走 ①/② 传送，不会一路跑到目标图。
                //
                // D-4-2（2026-11-26 实测）：**已经是目标图的相邻层 → 不回城**。
                // 现场：队员在 155（156 的下一层），A* 因路径 >60 点被取消 → 判「没石头没卷」→
                // 回失乐园 → 又从失乐园来 155 → 每 2~3 秒往返一次，永远进不了 156。
                // 相邻层就在眼前，回城纯属绕远；这里直接放行给下面的「最后一次 A*」。
                bool atAdjacentLayer = legTarget != null
                                       && _player.CurrentMap?.Info != null
                                       && Math.Abs(legTarget.Index - _player.CurrentMap.Info.Index) <= 1;

                if (!atAdjacentLayer && stone == null && !BotPerception.InSafeZone(_player))
                {
                    MapInfo homeMap = _player.Character?.BindPoint?.BindRegion?.Map;

                    if (homeMap != null && homeMap != _player.CurrentMap?.Info && homeMap != legTarget)
                    {
                        if ((State == BotState.Travel || State == BotState.Teleport) && _travelMap == homeMap)
                            return false;

                        if (SEnvir.Now >= _nextTeamTravelTime)
                        {
                            _nextTeamTravelTime = SEnvir.Now.AddSeconds(20);

                            _travelMap = homeMap;
                            _travelPoint = default;
                            _travelVia = null;

                            BotLog.Info(Profile.Seq, string.Format(
                                "集合：本图没六合石也没卷，先回 {0} 再传送", homeMap.Description));

                            _followBranchNote = "回绑定城";

                            EnterState(BotState.Travel,
                                string.Format("先回 {0} 再传送", homeMap.Description), TimeSpan.FromMinutes(5));

                            return false;
                        }

                        return true;
                    }
                }

                // 5 分钟还没跟上 → 放弃跟随，就地单刷（2026-11-25 用户现场：有队员一直留在别的地图，
                // 因为跨图追赶反复失败又反复重试，队伍名存实亡，还白占一个跟随位）。
                if (_teamAwaySince == DateTime.MinValue)
                {
                    _teamAwaySince = SEnvir.Now;
                }
                else if (SEnvir.Now - _teamAwaySince > TimeSpan.FromMinutes(5))
                {
                    _teamAwaySince = DateTime.MinValue;

                    BotLog.Info(Profile.Seq, "5 分钟没跟上队长，放弃跟随，就地单刷");

                    team.Detach(this);

                    return false;
                }

                // M13（2026-11-26 自查）：这里原来还有一条「已经在去目标图的路上 → return false」，
                // 与分支 A ③ 的条件完全相同、③ 已经 return，属于**不可达死分支**，已删除。

                // P32（2026-11-28 实测）：**目标图 == 当前图时绝不能走跨图分支**。
                // 现场日志 `跟随队长过图：石刻墓穴1层[155] → 石刻墓穴1层[155]` ——
                // 同图也进 Travel → 到达 → 回 Idle → 20 秒后再来一次，白耗节流窗口。
                if (legTarget == _player.CurrentMap?.Info)
                {
                    _followBranchNote = "同图归队";

                    return false;   // 交给同图归队（贪心 / A*）去处理
                }

                // 跨图启动节流（20 秒一次）。
                // **必须返回 true 而不是 false**（2026-11-26 现场修复）：
                // 返回 false 会让 Process 继续走 ProcessTeamCombat，队员就变成「等战士接敌」——
                // 人在比奇城、队长在潘夜岛，却站着等接敌（用户现场 T1）。
                // 只有在 Travel/Teleport 时才返回 false（让 switch 去跑 ProcessTravel）。
                if (SEnvir.Now < _nextTeamTravelTime)
                {
                    _followBranchNote = "节流等待";

                    return State != BotState.Travel && State != BotState.Teleport;
                }

                _nextTeamTravelTime = SEnvir.Now.AddSeconds(20);

                _followBranchNote = "启动跨图";

                _travelMap = legTarget;

                // 落点：目标图就是队长当前图时用队长坐标，否则让 AutoPath 自己挑入口。
                _travelPoint = legTarget == leader.CurrentMap?.Info ? leader.CurrentLocation : default;
                _travelVia = null;

                BotLog.Info(Profile.Seq, string.Format("跟随队长过图：{0}[{1}] → {2}[{3}]",
                    _player.CurrentMap.Info?.Description ?? "?",
                    _player.CurrentMap.Info?.Index ?? -1,
                    legTarget.Description, legTarget.Index));

                EnterState(BotState.Travel, string.Format("跟随队长前往 {0}", target.Description), TimeSpan.FromMinutes(5));

                // 本帧交给 Travel 状态机（下一帧起走 ProcessTravel）。
                return false;
            }

            // 补给同步（2026-11-25 用户要求「补给也不一样」）：队长回城补给 / 卖货时队员跟着回城。
            // 只在「自己也确实需要补给」时跟 —— 否则队员会陪跑，白丢输出时间。
            BotBrain leaderBrain = team.Leader;

            if (leaderBrain != null
                && (leaderBrain.State == BotState.Restock || leaderBrain.State == BotState.Trade)
                && State != BotState.Restock && State != BotState.Trade && State != BotState.Dead
                && NeedTeamRestock())
            {
                EnterState(leaderBrain.State, "跟随队长回城补给", TimeSpan.FromMinutes(5));

                return true;
            }

            // D-2b（2026-11-26 实测）：**集合阶段先走进安全区**。
            // 集合判定要求全员 `InSafeZone`，但队员常常站在圈外 8~15 格（分支 B 只在 >15 格才动），
            // 于是「贴脸却不算集合完成」，队伍一路等到 300 秒超时。
            // 这里优先于归队：队长已在圈内、自己在圈外 → 先走到本图最近的安全点。
            if (!team.Assembled
                && _player.CurrentMap?.Info != null
                && BotPerception.InSafeZone(leader)
                && !BotPerception.InSafeZone(_player))
            {
                Point safe = TownPoint(_player.CurrentMap.Info);

                if (_player.AutoPath == null)
                    AutoPathService.Instance.TryStart(_player, _player.CurrentMap.Info, safe);

                _followBranchNote = "集合：走进安全区";

                // D-11（2026-11-27 实测）：**必须 EnterState(Travel) + return false**。
                // 原来这里直接 `return true` → `switch` 不执行 → `ProcessTravel` 永不跑 →
                // 引擎的 AutoPath 没人推进 → 路径下一帧就 ENDED → 再 STARTED → 死循环，
                // 队员每帧只挪 1 格（实测 `AUTO PATH STARTED/ENDED` 成对刷、位置几乎不动）。
                // 这正是「中间层 return true 挡住状态机」那一类坑，走位必须交回状态机。
                // P27（2026-11-28 实测）：**同图导航必须打标记**，否则 `ProcessTravel` 第一行
                // `if (_travelMap == null) → Idle「没有跨图目标」` 会把它立刻打回，形成
                // `Idle → Travel → Idle` 每帧抖动（霜火伴 BOT#22 实测 4 次/秒）。
                _travelSameMapNav = true;
                _travelMap = _player.CurrentMap.Info;
                _travelPoint = safe;

                if (State != BotState.Travel)
                    EnterState(BotState.Travel, "集合：走进安全区", TimeSpan.FromSeconds(5));

                return false;
            }

            // 组队集合期间「跑向安全区」用的是 AutoPath：这时不要再用贪心归队去覆盖它，
            // 交给 `ProcessTravel` 推进（否则每帧都被 TryStepTowards 打断，路径永远走不完）。
            if (!team.Assembled && State == BotState.Travel && _player.AutoPath != null)
                return false;

            // 同图了：**只取消「跨图」AutoPath**（2026-11-26 现场 寒霜引）。
            //
            // 队员在组队前启动的跨图 AutoPath（比如去蚂蚁洞穴）会一直占着角色：
            // `TryStepTowards` 返回 Busy → 日志「归队中：Busy」永远走不动，
            // 而 A* 目标还是那个旧图 → 看起来就是「有回城卷却还在跑路」。
            //
            // D-1（2026-11-26 实测修复）：**判据必须加 `_travelMap != null`**。
            // 原来无条件取消，把 `ProcessSurvival` 的「城镇脱战走位寻路」也一起取消了：
            //   城镇脱战（不在安全区）启动 A* → 本分支同一帧 Cancel → 下一帧又启动 → 死循环。
            // 实测：全服 `AUTO PATH STARTED` 57 次/秒，单个队员位置 20 分钟不变，
            // 队员永远进不了安全区 → 集合只能靠 300 秒超时 → 出发后仍走不动 → 全队到达 0。
            // 队长侧早就写明「不要取消城镇脱战的走位寻路」，队员侧缺了同一个判断。
            // P44②（2026-11-29 实测）：**同图归队路径不能被这里取消**。
            // 现场 T1 队员 冷刃客（BOT#20）：
            //   `Fight → Travel：归队（A* 绕墙）` → `Travel → Fight：被 红野猪 攻击`
            //   → 再 `Fight → Travel：归队（A* 绕墙）`，**每秒一轮**，归队路径永远走不完，
            //   掉队从 29 格涨到 122 格。
            // 原因：同图归队会把 `_travelMap` 设成当前图（P27 为了骗过 ProcessTravel），
            // 于是这行「取消跨图 AutoPath」把**自己的归队路径**也取消了 → 下一帧重启 A* → 循环。
            if (_player.AutoPath != null && _travelMap != null && !_travelSameMapNav)
                AutoPathService.Instance.Cancel(_player);

            int distance = BotNavigator.Distance(_player.CurrentLocation, leader.CurrentLocation);

            int regroup = Math.Max(2, Config.BotTeamRegroupDistance);
            int follow = Math.Max(2, Config.BotTeamFollowDistance);

            // 掉队：不管当前在干什么，先往队长身边走。
            // 同图了：清掉「掉队计时」。
            _teamAwaySince = DateTime.MinValue;

            if (distance > regroup)
            {
                // A + B（2026-11-26 用户定案）：
                // A：改用**避让活物**的走位 —— 现场多个队员挤在同一格 (159,194) 互相挡死，
                //    `TryStepTowards` 直线撞队友 → 一直 Blocked → 原地不动。
                // B：目标点按队员 seq 做**稳定偏移**（±3 格）—— 6 个人追同一个格必然堵，
                //    散开目标点从源头减少拥堵（用 seq 保证每人偏移固定，不会每帧跳）。
                // 偏移半径 6 格（2026-11-26 用户定案 A）：原来 3 格 → 6 个队员全挤在队长 3 格内 →
                // 队长四面被占 → 避让/直线/侧移全部 Blocked → **只差 2 格也走不出去**
                //（现场 T1 荡寇人：位置 184,183 → 安全点 182,181，20 秒不动）。
                Point goal = OffsetFollowGoal(leader.CurrentLocation, Profile.Seq, 6);

                // D-2（2026-11-26 实测）：**集合阶段必须在安全区内集合**。
                // 集合判定带 `requireSafeZone`，而归队目标只是「队长位置偏移 6 格」——
                // 队长站在安全区边缘时，偏移点落在圈外 → 队员贴脸了却永远不算集合完成
                //（实测：队员贴脸却连续 5 分钟不算集合完成，最后靠 300 秒超时）。
                // 处理：偏移点不在安全区、而队长在安全区 → 直接以队长位置为目标（城里挤一点没关系）。
                Map map = _player.CurrentMap;

                if (!team.Assembled && map != null
                    && map.GetCell(goal)?.SafeZone == null
                    && map.GetCell(leader.CurrentLocation)?.SafeZone != null)
                {
                    goal = leader.CurrentLocation;
                }

                // 2026-11-27 用户定案：**归队时被贴身攻击不要站桩**（先还手再走）。
                if (_target != null && !_target.Dead && _target.Node != null
                    && BotNavigator.Distance(_player.CurrentLocation, _target.CurrentLocation) <= 2)
                {
                    if (!BotSkills.TryCastAttack(_player, _target))
                        BotActions.TryAttack(_player, _target);

                    return true;
                }

                // P8（2026-11-27 实测）：**偏移点必须可走**。
                // 现场 影袭客：`AUTO PATH FAIL 目的地 (52,212) 原因：目标格不存在`，**折叠了 129 次**。
                // `OffsetFollowGoal` 是纯数学（队长位置 ± 6 格），不校验边界和墙体 ——
                // 队长在 (58,212) 时偏移到 (52,212)，那格在 155 里不存在（墙里/越界）→ A* 永远启动不了。
                // 退化策略：不可走就用**队长位置本身**（队长站那儿，一定可走）。
                if (map != null && map.GetCell(goal) == null)
                    goal = leader.CurrentLocation;

                // P7（2026-11-27 用户定案）：**远距离归队走 A\*（绕墙）**。
                // 现场 T1：队员在 155 入口 (33,211)、队长在 (37,178)，差 33 格；
                // 归队用 `TryStepAvoidingLive` / `TryStepTowards`（都是贪心、**不绕墙**）→
                // 日志连续 `归队中：Blocked` → 卡在洞口，队长等 180 秒超时 → 循环。
                // 规则：>20 格用 A\*；<20 格保留贪心（近处平地更快，且 6 人同时算 A\* 会顶主循环）。
                //
                // P8：启动失败后 5 秒内不再试（129 次重试就是没有节流，每帧都在算 A\*）。
                // P28（2026-11-28 实测）：**门槛从 20 降到「归队半径」，并给贪心加 Blocked 升级**。
                // 现场 BOT#59 驱邪人：`掉队 20 格（>15），归队中：Blocked` 连续 6 次（3 分钟），
                // 因为 `distance > 20` 不成立 → 走贪心（不绕墙）→ 永远 Blocked →
                // 直到某次距离变 21 才升级 A*。期间队长 TEAM-ARRIVE 超时（35 次/小时）。
                bool needPathfind = distance > regroup || _followBlockedCount >= 3;

                if (needPathfind && SEnvir.Now >= _nextFollowPathTry)
                {
                    if (_player.AutoPath != null)
                        return false;   // 已在归队路径上，交给 ProcessTravel 推进

                    if (AutoPathService.Instance.TryStart(_player, _player.CurrentMap.Info, goal))
                    {
                        _followBranchNote = "归队A*";

                        // P27（2026-11-28 实测）：**同图归队必须打同图导航标记**。
                        // 现场 霜火伴（BOT#22）：每秒 4 次
                        //   `GoHunt → Travel：归队（A* 绕墙）` → `Travel → Idle：没有跨图目标` → `Idle → GoHunt`
                        // 原因就是这里没设 `_travelMap`，`ProcessTravel` 第一行就把它打回 Idle。
                        // 整队因此卡在石刻墓穴1层不动。
                        _travelSameMapNav = true;
                        _travelMap = _player.CurrentMap.Info;
                        _travelPoint = goal;

                        // P8 的节流补上：成功后也记时间，避免「路径跑完 → 立刻重算」的高频循环。
                        _nextFollowPathTry = SEnvir.Now.AddSeconds(2);
                        _followBlockedCount = 0;

                        if (State != BotState.Travel)
                            EnterState(BotState.Travel, "归队（A* 绕墙）", TimeSpan.FromSeconds(5));

                        return false;
                    }

                    _nextFollowPathTry = SEnvir.Now.AddSeconds(5);
                }

                BotMoveResult result = BotNavigator.TryStepAvoidingLive(_player, goal)
                    ? BotMoveResult.Moved
                    : BotNavigator.TryStepTowards(_player, goal);

                // P28：贪心连续 Blocked 累计到 3 次 → 下一帧强制走 A*（不依赖距离）。
                if (result == BotMoveResult.Blocked)
                    _followBlockedCount++;
                else
                    _followBlockedCount = 0;

                if (SEnvir.Now >= _nextFollowLog)
                {
                    _nextFollowLog = SEnvir.Now.AddSeconds(30);

                    BotLog.Info(Profile.Seq, string.Format("掉队 {0} 格（>{1}），归队中：{2}（贪心连续 Blocked {3} 次）",
                        distance, regroup, result, _followBlockedCount));
                }

                return result == BotMoveResult.Moved || result == BotMoveResult.Busy;
            }

            // 稍微落后：只在「手上没在打架」时靠拢，别把正在打的怪丢下。
            if (distance > follow
                && (State == BotState.Idle || State == BotState.GoHunt
                    || State == BotState.Loot || State == BotState.Harvest))
            {
                return BotNavigator.TryStepTowards(_player, leader.CurrentLocation) == BotMoveResult.Moved;
            }

            return false;
        }


        /// <summary>
        /// 刺客护卫（P3，2026-11-25）：远程队友被怪贴身时由刺客接手，法师不必自己脱离。
        /// <para>
        /// <b>只解围，不拉怪</b>：接单判据三重 —— ① 队友脚下 4 格内有怪且该怪已锁定队友
        /// （<c>FindAttacker</c>）；② 该怪离队长 &gt; 6 格（不是战士正在拉的）；
        /// ③ 怪离刺客 ≤ <c>BotTeamGuardRadius</c>（默认 10）。超出半径不追，刺客离开队伍等于送死。
        /// </para>
        /// <para>
        /// 清怪用单体平砍（<c>TryAttack</c>），<b>禁用群攻</b> —— 群攻会把整堆怪引过来。
        /// 目标清掉 / 消失 / 超时 15 秒 → 回游走位（交还状态机）。
        /// </para>
        /// </summary>
        private bool ProcessGuard()
        {
            if (!Config.BotTeamGuard) return false;

            BotTeam team = Team;

            if (team == null || TeamRole != BotTeamRole.Guard)
            {
                _guardTarget = null;
                return false;
            }

            if (SEnvir.Now < _nextGuardCheck) return false;

            // 500ms 一次：每次判定要全图扫一遍怪（找「正在打远程队友的怪」），
            // 20 支队伍 × 2 次/秒已经是上限，再密会明显拉高主循环耗时。
            _nextGuardCheck = SEnvir.Now.AddMilliseconds(500);

            PlayerObject leader = team.Leader?.Player;

            if (leader == null || leader.Node == null || leader.Dead)
            {
                _guardTarget = null;
                return false;
            }

            // 掉队保护：离队长太远就放弃目标（归队交给 ProcessTeamFollow）。
            if (_player.CurrentMap == leader.CurrentMap
                && BotNavigator.Distance(_player.CurrentLocation, leader.CurrentLocation)
                    > Math.Max(2, Config.BotTeamGuardReturnDistance))
            {
                _guardTarget = null;
                return false;
            }

            // 目标失效 / 超时
            if (_guardTarget != null)
            {
                if (_guardTarget.Dead || _guardTarget.Node == null || !_guardTarget.Visible
                    || SEnvir.Now - _guardSince > TimeSpan.FromSeconds(Math.Max(3, Config.BotTeamGuardTimeoutSeconds)))
                {
                    _guardTarget = null;
                }
            }

            if (_guardTarget == null)
            {
                _guardTarget = FindGuardTarget(leader);
                _guardSince = SEnvir.Now;

                if (_guardTarget == null) return false;

                Team.StatGuards++;

                BotLog.Debug(Profile.Seq, "护卫接单：" + _guardTarget.Name);
            }

            if (BotNavigator.Distance(_player.CurrentLocation, _guardTarget.CurrentLocation) > 1)
            {
                BotNavigator.TryStepTowards(_player, _guardTarget.CurrentLocation);
                return true;
            }

            BotActions.TryAttack(_player, _guardTarget);

            return true;
        }


        /// <summary>
        /// 挑一个「远程队友被贴身」的怪（最近优先）。
        /// <para>
        /// **只遍历一次 <c>Map.Objects</c>**：先看怪的目标 <c>monster.Target</c> 是不是本队的远程，
        /// 再判距离。若按「每个队友调一次 <c>FindAttacker</c>」来写，4 个远程 × 每次全图扫，
        /// 20 支队伍就是每秒几百次全图遍历 —— 主循环扛不住（项目铁律：每帧路径要省）。
        /// </para>
        /// </summary>
        private MonsterObject FindGuardTarget(PlayerObject leader)
        {
            Map map = _player.CurrentMap;

            if (map == null) return null;

            int radius = Math.Max(3, Config.BotTeamGuardRadius);

            // 远程脚下 4 格内有怪就算「被近身」（与方案 §4.3 一致）。
            const int threatenedRange = 4;

            // 该怪离队长 ≤6 格 → 战士正在拉，别抢（抢了等于把仇恨拉到自己身上）。
            const int leaderOwnRange = 6;

            MonsterObject best = null;
            int bestDistance = int.MaxValue;

            foreach (MapObject ob in map.Objects)
            {
                if (!(ob is MonsterObject monster)) continue;
                if (monster.Dead || monster.Node == null || !monster.Visible) continue;

                // 宠物不算（打宠物只会跟主人结仇）。
                if (monster.PetOwner != null) continue;

                if (!(monster.Target is PlayerObject victim)) continue;

                BotBrain mate = victim.Bot;

                if (mate == null || !ReferenceEquals(mate.Team, Team)) continue;
                if (mate.TeamRole != BotTeamRole.Dps && mate.TeamRole != BotTeamRole.Healer) continue;

                if (BotNavigator.Distance(victim.CurrentLocation, monster.CurrentLocation) > threatenedRange) continue;
                if (BotNavigator.Distance(monster.CurrentLocation, leader.CurrentLocation) <= leaderOwnRange) continue;

                int distance = BotNavigator.Distance(_player.CurrentLocation, monster.CurrentLocation);

                if (distance > radius || distance >= bestDistance) continue;

                best = monster;
                bestDistance = distance;
            }

            return best;
        }


        // ============================================================
        // 组队独占字段（2026-12-01 从 BotBrain.cs 迁来）
        // 这些字段只在 BotTeamFlow.cs 的方法里读写，单刷完全不碰。
        // ============================================================


        /// <summary>队长带队的重试节流（15 秒一次，别每帧重算跨图路径）。</summary>
        private DateTime _nextLeadTravelTime;


        /// <summary>队伍最后一次看到目标的时间（队长换点判据）。</summary>
        private DateTime _lastTeamTargetTime = SEnvir.Now;


        /// <summary>队员与队长不同图的起始时间（超过 5 分钟放弃跟随）。</summary>
        private DateTime _teamAwaySince = DateTime.MinValue;


        /// <summary>队长追怪连续走不动次数（M15：3 次就放弃该目标）。</summary>
        private int _teamChaseBlocked;


        /// <summary>队长追怪的目标（换了目标就清零 <see cref="_teamChaseBlocked"/>）。</summary>
        private MonsterObject _teamChaseTarget;


        /// <summary>分段推进锚点（M6.2）：清空这个点周围才继续前进。</summary>
        private Point _advanceAnchor;


        /// <summary>中间层清怪窗口的结束时间（2026-11-27：每走 12 格停 3 秒清怪）。</summary>
        private DateTime _nextMidAdvance;


        /// <summary>队员「A* 直达」失败后的重试节流（P4-1：避免每帧 3 次 A* 空转）。</summary>
        private DateTime _nextTeamDirectTravelTry;


        /// <summary>
        /// 「队员规划跨图」日志节流（L5，2026-12-01）：30 秒一条。
        /// <para>
        /// 生产实测 3.6 小时：「集合：A* 可直达」**17,000 条** + 「集合：多跳传送」**21,000 条**
        /// （合计 38,000 条，占全部 INFO 的 45%）。根因是队员被怪打断 / 掉队后**反复重新规划**，
        /// 每规划一次就打一条，而规划本身是正常行为、不需要每次都留痕。
        /// </para>
        /// <para>两个分支互斥（A* 成功就不走传送），共用一个节流字段即可。</para>
        /// </summary>
        private DateTime _nextTeamTravelLog;


        /// <summary>「等队员未到齐」诊断日志节流（P42①，2026-11-29）：30 秒一条。</summary>
        private DateTime _nextArriveWaitLog;


        /// <summary>中间层推进看门狗：上次「推进满一段」的时间（P45，2026-11-29）。</summary>
        private DateTime _advanceAnchorTime;


        /// <summary>等齐超时后的宽限窗口（P5-2：这段时间内即使不齐也直接放行，避免抖动）。</summary>
        private DateTime _nextArriveWaitAllowed;


        /// <summary>连续「锚点周围无怪」的次数（M6.2：3 次就在图内换点）。</summary>
        private int _advanceEmptyAnchors;


        /// <summary>推进时走不动的次数（M6.2：3 次就换点）。</summary>
        private int _advanceBlocked;


        /// <summary>点名等待超时后的宽限期（D-3）：这段时间内即使掉队也不停，先走。</summary>
        private DateTime _nextMarchWaitAllowed;



        /// <summary>「等战士出手」计数节流（10 秒一次，避免每帧 +1 虚高）。</summary>
        private DateTime _nextEngageWaitLog;


        /// <summary>「3 秒兜底」计数节流。</summary>
        private DateTime _nextEngageFallbackLog;

    }
}
