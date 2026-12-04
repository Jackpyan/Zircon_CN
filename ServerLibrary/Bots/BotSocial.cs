using Library;
using Library.Network.ClientPackets;
using C = Library.Network.ClientPackets;
using Library.SystemModels;
using Server.DBModels;
using Server.Envir;
using Server.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Server.Bots
{
    /// <summary>
    /// 假人社交（P3）：行会、组队、交易、红名 PK。
    /// <para>
    /// <b>三条硬禁令</b>（写在这里防止以后被"顺手优化"掉）：
    /// ① 不邀请真人入会/入队；② 不私聊真人；③ 不向真人发起交易。
    /// 所有社交只发生在假人之间，或由真人主动发起后假人被动接受。
    /// </para>
    /// <para>
    /// 全部方法都必须在<b>游戏线程</b>内调用（由 <see cref="BotRoster.Process"/> 每轮驱动）。
    /// </para>
    /// </summary>
    public static class BotSocial
    {
        private static DateTime _nextGuildSweep = DateTime.MinValue;

        /// <summary>
        /// 下一次允许「退会」的时间（2026-11-22）。
        /// <para>
        /// 用户要求：换会**不要一次全执行**，前一人退会后下一人随机间隔 10~60 分钟再退。
        /// 退会会向全会成员广播 <c>GuildKick</c> + <c>GuildChanged</c>，
        /// 100 个假人同时退会会把主循环顶住，也会在客户端刷出一片「XX 离开了行会」。
        /// </para>
        /// </summary>
        private static DateTime _nextGuildLeave = DateTime.MinValue;

        /// <summary>行会职位名（与引擎的 Rank 字符串一致，客户端直接显示）。</summary>
        private const string RankLeader = "会长";

        private const string RankViceLeader = "副会长";

        private const string RankTreasurer = "财政部长";

        private const string RankMember = "成员";
        private static DateTime _nextGroupSweep = DateTime.MinValue;

        /// <summary>每轮社交扫描的入口（由 BotRoster 调用）。</summary>
        public static void Process()
        {
            // 和平攻击模式巡检（2026-11-25）：后台改开关后 10 秒内对**所有在线假人**生效，
            // 不用等它们下次上线。这个也不受社交总开关影响。
            ProcessAttackMode();

            // 组队协同（P0，2026-11-25）**独立于社交总开关**：
            // 它影响的是练级效率与死亡数，不是「城里有队伍」的观感，
            // 所以 BotSocialEnabled=False 时也要跑（由 BotTeamEnabled 自己把关）。
            if (Config.BotTeamEnabled)
                BuildTeams();
            // M12（2026-11-26）：**关掉组队开关时清一次**。
            // Sweep 只在开关开启时跑，关闭后假人身上还挂着 `Team != null` →
            // 既不走组队分支（被开关拦住），也不被旧 ProcessGroups 接收（它要求 Team == null），
            // 变成谁都管不了的悬空态。这里补一次 Sweep 把引用清干净。
            else if (BotTeam.All.Count > 0)
                BotTeam.Sweep();

            if (!Config.BotSocialEnabled) return;

            ProcessGuilds();

            // 编队器接管时不再走旧的「随机两人一组」，否则两队人会被反复拆散重组。
            if (!Config.BotTeamEnabled)
                ProcessGroups();
        }

        private static DateTime _nextAttackModeSweep = DateTime.MinValue;

        /// <summary>
        /// 把在线假人的攻击模式刷成 Peace（<see cref="Config.BotAttackModePeace"/>）。
        /// <para>
        /// 只在开关打开时动作；关掉开关**不主动改回**（可能有人手工设了别的模式，
        /// 硬改回去反而会打架）。开关语义是「保证是和平」，不是「强制切换」。
        /// </para>
        /// </summary>
        private static void ProcessAttackMode()
        {
            if (SEnvir.Now < _nextAttackModeSweep) return;

            _nextAttackModeSweep = SEnvir.Now.AddSeconds(10);

            if (!Config.BotAttackModePeace) return;

            foreach (BotSession session in BotRoster.AllSessions)
            {
                if (!session.IsOnline) continue;

                PlayerObject player = session.Connection?.Player;

                if (player == null) continue;
                if (player.AttackMode == AttackMode.Peace) continue;

                player.AttackMode = AttackMode.Peace;
            }
        }

        #region 组队协同（P0，2026-11-25）

        private static DateTime _nextTeamBuild = DateTime.MinValue;

        /// <summary>「BotTeamMaps 未配置」只提示一次（M17）。</summary>
        private static bool _warnedNoTeamMap;

        /// <summary>
        /// 编队器：按职业配比凑固定队伍（默认 6 人：1 战 + 2 道 + 2 法 + 1 刺）。
        /// <para>
        /// <b>在哪里组队</b>：<b>安全区优先</b>（主城/村落，人都在这补给，最容易凑齐 6 人），
        /// 野外只在周围 8 格没有活怪时兜底。<b>不限制地图</b> —— 队伍组好后由队长带队去目标图。
        /// </para>
        /// <para>
        /// <b>为什么不在目标图组队</b>（2026-11-25 用户现场）：单人从主城走到石刻墓穴 2 层，
        /// 半路必然被 1 层的怪围死；勉强到了人数也不够 5 人。所以改成「安全区组队 → 跟随过图」。
        /// </para>
        /// <para>
        /// <b>降级规则</b>（方案 §3.3）：凑齐 6 人 → 完整编队；缺刺客或 1 个道士 → 5 人队；
        /// 连 5 人都凑不齐 → 不组（3 人队抗伤位不足，比单刷更容易团灭）。
        /// 没有近战（战士/刺客）当队长 → 不组。
        /// </para>
        /// </summary>
        private static void BuildTeams()
        {
            if (SEnvir.Now < _nextTeamBuild) return;

            _nextTeamBuild = SEnvir.Now.AddSeconds(45);

            // M17（2026-11-26 自查）：**没有目标图就不组队**。
            // `BotTeamMaps` 默认是空串 → `DestinationMap == null` →
            // 队长在 `ProcessTeamLead` 的 `destination == null` 直接 return false，
            // 队员在 `ProcessTeamFollow` 拿不到 target 也 return true ——
            // 两边都停在原地、零日志，整队永久卡死且看不出原因。
            if (BotTeam.ResolveDestinationMap() == null)
            {
                if (!_warnedNoTeamMap)
                {
                    _warnedNoTeamMap = true;

                    BotLog.Info(0, "组队不启动：BotTeamMaps 未配置或地图索引不存在（配成 156,155 这样的地图号）");
                }

                return;
            }

            // 先清失效队伍（队长掉线/死亡/离队），再考虑新建。
            BotTeam.Sweep();

            // D-13（2026-11-27 实测）：**全局队伍数量上限**。
            // 逻辑树 §1 一直写着 `BotTeamCount`（默认 3），但代码里从来没实现 →
            // 编队器每 45 秒最多组 2 队、没有总量限制 → 队伍一路累积到 16 支（96 人）全挤在失乐园：
            // 城里互相挡路 → 队员距离 >45 触发点名 → 队长反复 Idle→Travel，谁也走不出去。
            int maxTeams = Math.Max(1, Config.BotTeamCount);

            if (BotTeam.All.Count >= maxTeams) return;

            int built = 0;

            // 两轮（2026-11-25 P1-1 定案 A + 保底）：
            //   轮 0 = 只认**比奇城**的战士当队长（集合最快：队员烧卷即到）
            //   轮 1 = 上一轮一个都没组到 → 退化成「任意安全区」（保底，避免编队彻底停摆）
            for (int pass = 0; pass < 2 && built == 0; pass++)
            {
                foreach (BotSession session in BotRoster.AllSessions)
                {
                    // 一轮最多组 2 队：6 人 × 2 = 12 次邀请 + 入队广播，同一帧里做太多会顶住主循环。
                    // D-13：同时受全局上限约束（每建成一支就复查一次）。
                    //
                    // P116（2026-12-02 用户要求「优先组队」）：**从 2 队提到 3 队**。
                    // 现场：`BotTeamCount=17`，每轮 2 队 → 需 9 轮 × 45 秒 ≈ **7 分钟**；
                    // 而假人等待期 6 分钟就放行单刷 → 大部分人等不到就被放走，
                    // 单刷走远后 `BuildTeams` 的「队长必须在安全区」又不满足 → **永远补不齐**。
                    // 3 队 = 18 次邀请，仍在可接受范围（每 45 秒一次，不是每帧）。
                    if (built >= 3) return;
                    if (BotTeam.All.Count >= maxTeams) return;
                    if (!session.IsOnline) continue;

                    PlayerObject leader = session.Connection?.Player;

                    if (leader?.Character == null) continue;
                    if (leader.Bot == null) continue;

                    // P132：退队冷却中的人不当队长
                    if (leader.Bot.TeamRejoinCooldown > SEnvir.Now) continue;
                    if (leader.Bot.Team != null) continue;
                    if (leader.GroupMembers != null) continue;
                    if (leader.Dead) continue;
                    if (leader.Level < Config.BotGroupMinLevel) continue;

                    // 死亡冷却（2026-11-25 v2）：死后 5 分钟内不参与编队（复活+回城+补给需要时间）。
                    if (InDeathCooldown(leader.Bot)) continue;

                    MapInfo map = leader.CurrentMap?.Info;

                    if (map == null) continue;

                    // 队长必须是**战士**（2026-11-25 v2 定案）：没战士就不组队 ——
                    // 实测刺客当队长抗不住，怪一围就团灭；宁可单刷等战士出现。
                    if (leader.Class != MirClass.Warrior) continue;

                    // 组队地点（2026-11-27 用户定案）：**队长只能在「有六合石 + 有安全区」的图发起组队**。
                    //
                    // 为什么两条都要：
                    //   有安全区 → 全员回城后能进圈卖货/补给，不会被怪打断；
                    //   有六合石 → 出发时全队能走同一条 4 跳传送路线（P2），不用各自跑图。
                    // 不再限定失乐园 —— 任何满足条件的城都可以，减少单城拥挤（实测 96 人挤失乐园）。
                    // P117（2026-12-02 用户定案）：**不再要求队长在安全区**。
                    //
                    // 现场：这是组队率的直接瓶颈 —— 单刷的假人越打越远，永远不在安全区，
                    // 于是永远轮不到当队长。`BotTeamCount=17`（102 人容量）却只组到 3 队（18 人）。
                    //
                    // 现在：任何位置的战士都能当队长，组队后由 `ProcessTeamAssemble` 统一带回城
                    // （回城卷 → 六合石 4 跳 → 集合图安全区）。
                    // 仍保留下面两条 —— 集合点需要「有安全区 + 有六合石」这两个前提。
                    if (!BotPerception.HasSafeZone(map)) continue;

                    if (!BotTeleportGraph.HasNode(map.Index)) continue;

                    List<PlayerObject> mates = PickTeamMates(leader);

                    // 降级规则（2026-11-25 实测修复）：**凑够 5 人就能组**，不要求满编 6 人。
                    // 原写法 `mates.Count + 1 < need(=6)`：PickTeamMates 最多给 5 人（2道2法1刺），
                    // 缺刺客时只有 4 人 + 队长 = 5 < 6 → 直接跳过 → **永远组不起来**
                    // （生产实测 22:20 之后 0 次组队，就是刺客都在队里/冷却）。
                    int minNeed = Math.Max(5, Math.Max(2, Config.BotTeamMinSize));

                    if (mates.Count + 1 < minNeed) continue;

                    BuildOneTeam(leader, mates, map.Index);

                    built++;
                }
            }
        }

        /// <summary>组一支队：逐个邀请 + 入队，成功后建 <see cref="BotTeam"/> 并分配角色。</summary>
        private static void BuildOneTeam(PlayerObject leader, List<PlayerObject> mates, int mapIndex)
        {
            BotTeam team = BotTeam.Create(leader.Bot, mapIndex);

            if (team == null) return;

            team.Attach(leader.Bot, BotTeamRole.Leader);

            StringBuilder names = new StringBuilder();

            foreach (PlayerObject mate in mates)
            {
                leader.GroupInvite(mate.Name);

                // GroupInvite 只挂邀请 + 发包，不会自动入队 —— 假人必须自己再调一次。
                if (mate.GroupInvitation != null)
                    mate.GroupJoin();

                if (mate.GroupMembers == null) continue; // 被引擎拒绝（满员/屏蔽/已在队）

                team.Attach(mate.Bot, RoleForClass(mate.Class));

                if (names.Length > 0) names.Append("、");
                names.Append(mate.Name);
            }

            // 兜底：实际入队不足最小人数（含队长）→ 整队解散，别留半支残队占着假人。
            // M13（2026-11-26）：门槛改读配置，原来硬编码 5 —— 把 BotTeamMinSize 配成 4 也不生效。
            int minSize = Math.Max(2, Config.BotTeamMinSize);

            if (team.Members.Count < minSize)
            {
                if (leader.GroupMembers != null)
                    leader.GroupLeave();

                team.Disband(string.Format("凑不齐 {0} 人（实际 {1} 人）", minSize, team.Members.Count));
                return;
            }

            BotLog.Info(leader.Bot.Profile.Seq, string.Format(
                "组队成功：队长 {0}（{1}）+ {2}，共 {3} 人",
                leader.Name, ClassName(leader.Class), names, team.Members.Count));
        }

        /// <summary>
        /// 挑队员：同图、安全区、未组队、等级差在限内，按 2 道 + 2 法 + 1 刺 的顺序取。
        /// <para>
        /// 返回「除队长外」的成员。凑不齐时按降级规则少取（调用方再判总人数 ≥5）。
        /// </para>
        /// </summary>
        private static List<PlayerObject> PickTeamMates(PlayerObject leader)
        {
            List<PlayerObject> taoists = new List<PlayerObject>();
            List<PlayerObject> wizards = new List<PlayerObject>();
            List<PlayerObject> assassins = new List<PlayerObject>();

            int gap = Math.Max(1, Config.BotTeamMaxLevelGap);

            foreach (BotSession session in BotRoster.AllSessions)
            {
                if (!session.IsOnline) continue;

                PlayerObject mate = session.Connection?.Player;

                if (mate == null || mate == leader) continue;
                if (mate.Character == null) continue;
                if (mate.GroupMembers != null) continue;
                if (mate.GroupInvitation != null) continue;
                if (mate.Dead) continue;
                // 2026-11-25 v2：**招人不限同图** —— 未组队 + 等级满足就能招，
                // 进组后队员自己烧回城卷回城补给、再靠拢队长（用户定案）。
                if (Math.Abs(mate.Level - leader.Level) > gap) continue;

                // 安全阀：只和假人组队，绝不邀请真人。
                if (!mate.Connection.IsBot) continue;

                if (mate.Bot == null || mate.Bot.Team != null) continue;
                if (InDeathCooldown(mate.Bot)) continue;

                // P132（2026-12-03 用户定案）：**退队冷却中的人不再招募**。
                // 现场：队员「集合 5 分钟没到集合图」→ 退队单刷 → 如果立刻又招回来，
                // 大概率再超时 → 反复退队/入队。冷却 10 分钟（期间正常单刷）足够队伍跑完一趟。
                if (mate.Bot.TeamRejoinCooldown > SEnvir.Now) continue;

                switch (mate.Class)
                {
                    case MirClass.Taoist:
                        taoists.Add(mate);
                        break;
                    case MirClass.Wizard:
                        wizards.Add(mate);
                        break;
                    case MirClass.Assassin:
                        assassins.Add(mate);
                        break;
                }
            }

            // 近的优先：从安全区中心跑过去组队，距离越近越不容易半路掉队。
            SortByDistance(taoists, leader);
            SortByDistance(wizards, leader);
            SortByDistance(assassins, leader);

            List<PlayerObject> picked = new List<PlayerObject>(5);

            Take(taoists, 2, picked);
            Take(wizards, 2, picked);
            Take(assassins, 1, picked);

            return picked;
        }

        private static void SortByDistance(List<PlayerObject> list, PlayerObject center)
        {
            if (list.Count < 2) return;

            list.Sort((a, b) =>
                BotNavigator.Distance(center.CurrentLocation, a.CurrentLocation)
                    .CompareTo(BotNavigator.Distance(center.CurrentLocation, b.CurrentLocation)));
        }

        private static void Take(List<PlayerObject> from, int count, List<PlayerObject> into)
        {
            int take = Math.Min(count, from.Count);

            for (int i = 0; i < take; i++)
                into.Add(from[i]);
        }

        private static bool IsMeleeClass(MirClass cls)
        {
            return cls == MirClass.Warrior || cls == MirClass.Assassin;
        }

        /// <summary>是否在「死亡后不进队」冷却内（2026-11-25 v2）。</summary>
        private static bool InDeathCooldown(BotBrain brain)
        {
            if (brain == null || brain.LastDeathTime == default) return false;

            int minutes = Math.Max(1, Config.BotTeamDeathCooldownMinutes);

            return SEnvir.Now - brain.LastDeathTime < TimeSpan.FromMinutes(minutes);
        }

        /// <summary>
        /// 给「已有队伍补人」用的队员筛选（P132-②，2026-12-03）。
        /// <para>
        /// 和建队时的 <see cref="PickTeamMates"/> 同逻辑（在线 / 未入队 / 未死亡 / 等级差 ≤ 8 / 职业配额），
        /// 额外排除「已在任何队伍」和「退队冷却中」的人。
        /// </para>
        /// </summary>
        public static List<PlayerObject> PickTeamMatesForTeam(PlayerObject leader, BotTeam team)
        {
            List<PlayerObject> result = new List<PlayerObject>();

            if (leader == null || team == null) return result;

            foreach (PlayerObject mate in PickTeamMates(leader))
            {
                if (mate?.Bot == null) continue;
                if (mate.Bot.Team != null) continue;                        // 已在别的队
                if (mate.Bot.TeamRejoinCooldown > SEnvir.Now) continue;      // 退队冷却中

                result.Add(mate);
            }

            return result;
        }

        /// <summary>职业 → 队伍角色（P132：改 public，补人时 `BotTeamFlow` 也要用）。</summary>
        public static BotTeamRole RoleForClass(MirClass cls)
        {
            switch (cls)
            {
                case MirClass.Taoist:
                    return BotTeamRole.Healer;
                case MirClass.Assassin:
                    return BotTeamRole.Guard;
                default:
                    return BotTeamRole.Dps;
            }
        }

        private static string ClassName(MirClass cls)
        {
            switch (cls)
            {
                case MirClass.Warrior:
                    return "战士";
                case MirClass.Wizard:
                    return "法师";
                case MirClass.Taoist:
                    return "道士";
                case MirClass.Assassin:
                    return "刺客";
                default:
                    return cls.ToString();
            }
        }

        #endregion

        #region 组队（P3-2）

        /// <summary>
        /// 假人互组：同图、等级接近、都没队。
        /// <para>
        /// 纯观感功能 —— 组队不会让假人改变练级路线（各自还是去自己的刷怪点），
        /// 走散了队伍自然解散，跟真人一样。真要有"团队感"得另外做跟随逻辑，不在本期范围。
        /// </para>
        /// </summary>
        private static void ProcessGroups()
        {
            if (!Config.BotGroupEnabled) return;
            if (SEnvir.Now < _nextGroupSweep) return;

            _nextGroupSweep = SEnvir.Now.AddSeconds(45);

            foreach (BotSession session in BotRoster.AllSessions)
            {
                if (!session.IsOnline) continue;

                PlayerObject leader = session.Connection?.Player;

                if (leader?.Character == null) continue;
                if (leader.GroupMembers != null) continue;
                if (leader.Level < Config.BotGroupMinLevel) continue;

                // 上一轮发过邀请没接受，先接受（否则会一直挂着 GroupInvitation 被拒）。
                if (leader.GroupInvitation != null)
                {
                    leader.GroupJoin();
                    return;
                }

                PlayerObject mate = FindGroupMate(leader);

                if (mate == null) continue;

                leader.GroupInvite(mate.Name);

                // GroupInvite 只挂邀请 + 发包，不会自动入队 —— 假人必须自己再调一次。
                if (mate.GroupInvitation != null)
                    mate.GroupJoin();

                BotLog.Debug(session.Profile.Seq, string.Format("与 {0} 组队", mate.Name));

                // 一次只组一队，别在同一帧里连着组十几队。
                return;
            }
        }

        private static PlayerObject FindGroupMate(PlayerObject leader)
        {
            foreach (BotSession session in BotRoster.AllSessions)
            {
                if (!session.IsOnline) continue;

                PlayerObject mate = session.Connection?.Player;

                if (mate == null || mate == leader) continue;
                if (mate.Character == null) continue;
                if (mate.GroupMembers != null) continue;
                if (mate.GroupInvitation != null) continue;
                if (mate.CurrentMap != leader.CurrentMap) continue;
                if (Math.Abs(mate.Level - leader.Level) > Config.BotGroupLevelGap) continue;

                // 安全阀：只和假人组队，绝不邀请真人。
                if (!mate.Connection.IsBot) continue;

                return mate;
            }

            return null;
        }

        #endregion

        #region 行会（P3-1）

        /// <summary>配置里的行会名列表（逗号分隔）。</summary>
        /// <summary>
        /// 假人行会名清单，**唯一来源是 <c>Bots/guilds.txt</c>**（2026-11-22 二次调整）。
        /// <para>
        /// 文件不存在 → 返回空列表并打一条告警，调用方全部提前返回：
        /// 建会 / 入会 / 换会 / 退会**全部暂停**。
        /// 这是安全阀 —— 否则误删文件会被当成「清单为空」，所有假人所在会都算「不在清单」，
        /// 一次误删就把行会系统清空。
        /// </para>
        /// <para>
        /// 文件存在时按内容走，最多取前 5 个（见 <see cref="EffectiveGuildNames"/>）。
        /// </para>
        /// </summary>
        private static List<string> GuildNames()
        {
            List<string> names = BotData.Guilds();

            if (names.Count == 0)
            {
                BotData.WarnGuildsMissing();
                return names;
            }

            return names;
        }

        /// <summary>
        /// 实际要建的行会清单（2026-11-22）：**最多 5 个**，超出只取前 5 个。
        /// <para>
        /// 名单里只有 3 个就建 3 个；有 8 个也只建前 5 个 —— 避免运维往里塞一堆名字
        /// 把 <c>BotGuildCount</c> 的语义搞乱。
        /// </para>
        /// </summary>
        private static List<string> EffectiveGuildNames()
        {
            const int MaxGuilds = 5;

            List<string> names = GuildNames();

            if (names.Count <= MaxGuilds) return names;

            return names.GetRange(0, MaxGuilds);
        }

        /// <summary>
        /// 建会 + 入会。
        /// <para>
        /// 建会成本很高（<c>Globals.GuildCreationCost</c> 750 万 + 每格成员 100 万），
        /// 假人靠打怪攒到是不现实的，所以建会前一步按「建会成本 + 500 万缓冲」自动补差额（P105）。
        /// 注资是<b>显式的</b>：配置为 0 就不注资，假人只会用自己攒的钱建会（大概率永远建不起来）。
        /// </para>
        /// </summary>
        private static void ProcessGuilds()
        {
            if (!Config.BotGuildEnabled) return;
            if (SEnvir.Now < _nextGuildSweep) return;

            _nextGuildSweep = SEnvir.Now.AddSeconds(20);

            EnsureGuilds();
            JoinGuilds();

            // 2026-11-22 追加三步（顺序有讲究）：
            //   ① 先给在会的人排职位（新入会的人才有 Rank）
            //   ② 再把「会名不在清单里」的假人逐个退会（10~60 分钟节流）
            //   ③ 最后清理空掉的旧会，避免新假人又被塞进废弃行会
            AssignRanks();
            MigrateGuilds();
            CleanupStaleGuilds();
        }

        /// <summary>行会数量不够就建一个（每轮最多建一个，避免同一帧连着建）。</summary>
        private static void EnsureGuilds()
        {
            List<string> names = EffectiveGuildNames();

            if (names.Count == 0) return;

            // 名单有 3 个就建 3 个；名单有 8 个也只建前 5 个（EffectiveGuildNames 已截断）。
            int want = Math.Clamp(Config.BotGuildCount, 0, names.Count);

            for (int i = 0; i < want; i++)
            {
                string name = names[i];

                GuildInfo existing = FindGuild(name);

                if (existing != null)
                {
                    // P103（2026-12-02 生产实测）：**0 成员的行会要删掉**。
                    //
                    // 现场数据库 6 个行会全是 0 成员（明月楼/旧时光/铁血同盟/听雨轩/长安城），
                    // 造成三处死锁：
                    //   · 这里 `FindGuild != null` → 不建会
                    //   · `JoinGuilds` 找不到「在线且有 AddMember 权限」的成员 → 加不进去
                    //   · `CleanupStaleGuilds` 因为「名字在清单里」→ 不清理
                    // → 假人永远没有行会。
                    //
                    // 这里**只删不建**：删完直接 return，交给下一轮（20 秒后）自然走建会分支。
                    // 这样每轮最多处理一个空会，不会同一帧连续删/建多个。
                    //
                    // 判定条件与 `CleanupStaleGuilds` 一致；`StarterGuild`（系统起始行会，
                    // 上限 0、成员 0）**不做任何操作**，保留现状。
                    if (existing.Members.Count == 0
                        && !existing.StarterGuild
                        && existing.Conquest == null
                        && existing.Items.Count == 0)
                    {
                        BotLog.Info(0, string.Format(
                            "行会「{0}」是空会（0 成员），已删除（下一轮会重建）", name));

                        existing.Delete();

                        return;
                    }

                    continue;
                }

                BotSession founder = PickFounder();

                if (founder == null) return;

                CreateGuild(founder, name);

                return;
            }
        }

        private static GuildInfo FindGuild(string name)
        {
            return SEnvir.GuildInfoList.Binding.FirstOrDefault(
                x => string.Compare(x.GuildName, name, StringComparison.OrdinalIgnoreCase) == 0);
        }

        /// <summary>找建会的人：在线、没行会、等级够。</summary>
        private static BotSession PickFounder()
        {
            foreach (BotSession session in BotRoster.AllSessions)
            {
                if (!session.IsOnline) continue;

                PlayerObject player = session.Connection?.Player;

                if (player?.Character == null) continue;
                if (player.Character.GuildMember != null) continue;
                if (player.Level < Config.BotGuildMinLevel) continue;

                return session;
            }

            return null;
        }

        private static void CreateGuild(BotSession session, string name)
        {
            PlayerObject player = session.Connection?.Player;

            if (player?.Character == null) return;

            int members = Math.Max(0, Config.BotGuildMembers);

            long cost = members * Globals.GuildMemberCost + Globals.GuildCreationCost;

            // P105（2026-12-02 用户定案）：**建会前一步按差额自动补金币，不再用固定注资额**。
            //
            // 原来靠 `Config.BotGuildGrantGold`（固定 2750 万）兜底，问题是：
            //   · 改了 `BotGuildMembers`（买更多成员格）后固定额就不够了，要手工重算配置
            //   · 配置成 0 就完全不注资，假人靠打怪攒 2750 万不现实 → 永远建不起来
            //
            // 现在按「建会成本 + 500 万缓冲」算目标值，只补差额：
            //   · 建会成本随 `BotGuildMembers` 自动变化，不用手工同步配置
            //   · 500 万缓冲保证建会完还能买药/修装备，不会刚建会就裸奔
            //   · 已经攒够的假人一分钱都不动（`grant <= 0` 时跳过）
            const long GuildGrantBuffer = 5_000_000;

            long target = cost + GuildGrantBuffer;

            if (player.Gold.Amount < target)
            {
                long grant = target - player.Gold.Amount;

                player.Gold.Amount = target;
                player.GoldChanged();

                BotLog.Info(session.Profile.Seq, string.Format(
                    "行会注资：{0} 金币（建会需要 {1} + 缓冲 {2}，原持有 {3}），用于创建「{4}」",
                    grant, cost, GuildGrantBuffer, target - grant, name));
            }

            int before = SEnvir.GuildInfoList.Binding.Count;

            player.GuildCreate(new C.GuildCreate
            {
                Name = name,
                UseGold = true,
                Members = members,
                Storage = 0,
            });

            if (SEnvir.GuildInfoList.Binding.Count > before)
                BotLog.Info(session.Profile.Seq, string.Format("行会已创建：{0}（成员上限 {1}）", name, 10 + members));
            else
                BotLog.Warn(session.Profile.Seq, string.Format("行会创建失败：{0}（名字重复或金币不足）", name));
        }

        /// <summary>
        /// 没有行会的假人，逐个塞进假人行会（邀请 → 自己接受）。
        /// <para>
        /// P104（2026-12-02 用户要求）：**随机挑人，不按列表顺序**。
        /// </para>
        /// <para>
        /// 原来直接 <c>foreach (BotRoster.AllSessions)</c> + 末尾 <c>return</c>，等于
        /// 「每 20 秒按列表顺序塞一个」—— 于是 BOT#00~#19 全进明月楼、#20~#39 全进旧时光，
        /// **列表挨着的人都在同一个会里**。现在先收集全部候选，再随机挑一个。
        /// </para>
        /// <para>
        /// 「一次只处理一个」的约束保留：同一帧连续 30 次入会会让公会包广播把主循环顶住。
        /// </para>
        /// </summary>
        private static void JoinGuilds()
        {
            List<BotSession> candidates = new List<BotSession>();

            foreach (BotSession session in BotRoster.AllSessions)
            {
                if (!session.IsOnline) continue;

                PlayerObject player = session.Connection?.Player;

                if (player?.Character == null) continue;
                if (player.Character.GuildMember != null) continue;

                // 2026-11-22：**退会冷却内不要邀请**。
                // 引擎规定退会后 GuildTime = 现在 + 1 天，冷却内 GuildJoin 一定失败；
                // 不跳过的话，换会的假人会在这一整天里每 20 秒刷一条「入会失败」，
                // 而且邀请对象会一直挂在 GuildInvitation 上。
                if (player.Character.GuildTime > SEnvir.Now) continue;

                candidates.Add(session);
            }

            if (candidates.Count == 0) return;

            BotSession picked = candidates[SEnvir.Random.Next(candidates.Count)];

            PlayerObject bot = picked.Connection?.Player;

            if (bot == null) return;

            // 上一轮发过邀请但没接受（比如中间被打断），先把它接受掉。
            if (bot.GuildInvitation != null)
            {
                bot.GuildJoin();
                return;
            }

            GuildInfo guild = PickJoinableGuild();

            if (guild == null) return;

            PlayerObject leader = guild.Members
                .Where(x => x.OnlinePlayer != null)
                .Select(x => x.OnlinePlayer)
                .FirstOrDefault(x => (x.Character.GuildMember?.Permission & GuildPermission.AddMember) == GuildPermission.AddMember);

            if (leader == null) return;

            leader.GuildInviteMember(new C.GuildInviteMember { Name = bot.Name });

            // GuildInviteMember 只挂 GuildInvitation 并发包，不会自动入会 —— 必须自己再调一次。
            if (bot.GuildInvitation != null)
                bot.GuildJoin();

            if (bot.Character.GuildMember != null)
                BotLog.Info(picked.Profile.Seq, string.Format("已加入行会：{0}", bot.Character.GuildMember.Guild.GuildName));
            else
                BotLog.Warn(picked.Profile.Seq, string.Format("入会失败：{0}（邀请未生效或被拒）", bot.Name));
        }

        /// <summary>
        /// 给假人行会排职位（2026-11-22）：会长 1 / 副会长 1 / 财政部长 1 / 其余成员。
        /// <para>
        /// <b>每轮只处理一个行会</b>：每次 <c>GuildEditMember</c> 都会向全会广播一次
        /// <c>GuildUpdate</c>，20 人的会改一遍就是 20 次广播；5 个会一起改会把主循环顶住。
        /// </para>
        /// <para>
        /// 引擎的两个细节：① 只有会长能调 <c>GuildEditMember</c>；
        /// ② 改自己时引擎会跳过 Permission、但 <c>Rank</c> 照样生效 —— 所以会长自己的
        /// 「会长」头衔也设得上。
        /// </para>
        /// </summary>
        private static void AssignRanks()
        {
            List<string> names = GuildNames();

            if (names.Count == 0) return;

            foreach (string name in names)
            {
                GuildInfo guild = FindGuild(name);

                if (guild == null) continue;

                GuildMemberInfo leader = guild.Members.FirstOrDefault(
                    x => (x.Permission & GuildPermission.Leader) == GuildPermission.Leader);

                PlayerObject leaderPlayer = leader?.OnlinePlayer;

                // 会长不在线就改不了（引擎要求由会长本人发指令），下轮再说。
                if (leaderPlayer == null) continue;

                // 稳定排序：按成员索引排，保证「副会长 / 财政部长」不会每轮换人。
                List<GuildMemberInfo> ordered = guild.Members
                    .Where(x => x.Character != null)
                    .OrderBy(x => x.Index)
                    .ToList();

                if (ordered.Count == 0) continue;

                bool changed = false;

                for (int i = 0; i < ordered.Count; i++)
                {
                    GuildMemberInfo member = ordered[i];

                    string rank = i == 0 ? RankLeader
                        : i == 1 ? RankViceLeader
                        : i == 2 ? RankTreasurer
                        : RankMember;

                    GuildPermission permission = i == 0 ? GuildPermission.Leader
                        : i == 1 ? GuildPermission.AddMember | GuildPermission.RemoveMember
                                   | GuildPermission.EditNotice | GuildPermission.StartWar
                        : i == 2 ? GuildPermission.Storage | GuildPermission.FundsRepair
                                   | GuildPermission.FundsMerchant | GuildPermission.FundsMarket
                        : GuildPermission.None;

                    if (string.Equals(member.Rank, rank, StringComparison.Ordinal)) continue;

                    leaderPlayer.GuildEditMember(new C.GuildEditMember
                    {
                        Index = member.Index,
                        Rank = rank,
                        Permission = permission,
                    });

                    changed = true;
                }

                // 一轮只动一个会，改完就返回，剩下的下一轮（20 秒后）继续。
                if (changed) return;
            }
        }

        /// <summary>
        /// 换会（2026-11-22）：假人所在行会名**不在清单里** → 退会，之后由
        /// <see cref="JoinGuilds"/> 按「加入未满的会」或「新建清单里的会」重新安置。
        /// <para>
        /// <b>节流</b>：全局一次只退一个，前一人退会后随机等 10~60 分钟再退下一个
        /// （<c>BotGuildLeaveMinMinutes</c> / <c>BotGuildLeaveMaxMinutes</c>）。
        /// </para>
        /// <para>
        /// <b>会长最后退</b>：引擎 <c>GuildLeave</c> 只在「会内 >1 人 且 没有其他会长」时拒绝，
        /// 所以先退普通成员，等会里只剩会长一人时他就能退了（空会交给
        /// <see cref="CleanupStaleGuilds"/> 删掉）。
        /// </para>
        /// <para>
        /// ⚠ 引擎规定退会后 <c>Character.GuildTime = 现在 + 1 天</c>，这一天内加入不了新会
        /// （<c>GuildJoin</c> 会拒绝）。用户已确认接受这个冷却，所以这里**不清**它。
        /// </para>
        /// </summary>
        private static void MigrateGuilds()
        {
            if (SEnvir.Now < _nextGuildLeave) return;

            List<string> names = GuildNames();

            if (names.Count == 0) return;

            foreach (BotSession session in BotRoster.AllSessions)
            {
                if (!session.IsOnline) continue;

                PlayerObject player = session.Connection?.Player;

                GuildMemberInfo member = player?.Character?.GuildMember;

                if (member?.Guild == null) continue;

                // 会名还在清单里 → 不用动。
                if (names.Exists(x => string.Compare(x, member.Guild.GuildName, StringComparison.OrdinalIgnoreCase) == 0))
                    continue;

                bool isLeader = (member.Permission & GuildPermission.Leader) == GuildPermission.Leader;

                // 会长必须最后走：会里还有别人时先退成员。
                if (isLeader && member.Guild.Members.Count > 1) continue;

                string guildName = member.Guild.GuildName;
                int left = member.Guild.Members.Count - 1;

                player.GuildLeave();

                if (player.Character.GuildMember != null)
                {
                    BotLog.Warn(session.Profile.Seq, string.Format("退会失败：{0}", guildName));
                    continue;
                }

                int minMinutes = Math.Max(1, Config.BotGuildLeaveMinMinutes);
                int maxMinutes = Math.Max(minMinutes, Config.BotGuildLeaveMaxMinutes);

                _nextGuildLeave = SEnvir.Now.AddMinutes(SEnvir.Random.Next(minMinutes, maxMinutes + 1));

                BotLog.Info(session.Profile.Seq, string.Format(
                    "已退出行会「{0}」（会内还剩 {1} 人，{2} 分钟后才允许下一个人退会）",
                    guildName, left, (int)(_nextGuildLeave - SEnvir.Now).TotalMinutes));

                return;
            }
        }

        /// <summary>
        /// 清理废弃行会（2026-11-22）：**空会 且 名字不在清单里** → 删除。
        /// <para>
        /// 不删的话，空会会一直挂在 <c>GuildInfoList</c> 里占着名字，
        /// 而 <see cref="JoinGuilds"/> 只看「有没有空位」，会把新假人又塞进这个废弃行会。
        /// </para>
        /// <para>
        /// 三道保险：① 有成员的会不删；② 清单里的会不删（等着被重新填满）；
        /// ③ 有城堡/有仓库物品的会不删（删除会破坏关联数据）。
        /// </para>
        /// </summary>
        private static void CleanupStaleGuilds()
        {
            List<string> names = GuildNames();

            if (names.Count == 0) return;

            List<GuildInfo> stale = null;

            foreach (GuildInfo guild in SEnvir.GuildInfoList.Binding)
            {
                if (guild == null || guild.StarterGuild) continue;
                if (guild.Members.Count > 0) continue;
                if (guild.Conquest != null) continue;
                if (guild.Items.Count > 0) continue;

                if (names.Exists(x => string.Compare(x, guild.GuildName, StringComparison.OrdinalIgnoreCase) == 0))
                    continue;

                (stale ??= new List<GuildInfo>()).Add(guild);
            }

            if (stale == null) return;

            foreach (GuildInfo guild in stale)
            {
                BotLog.Info(0, string.Format("清理废弃行会：{0}（空会且不在清单里）", guild.GuildName));
                guild.Delete();
            }
        }

        private static GuildInfo PickJoinableGuild()
        {
            List<string> names = GuildNames();

            if (names.Count == 0) return null;

            HashSet<string> botNames = BotNameSet();

            // P104（2026-12-02 用户要求）：**从未满的会里随机挑**。
            //
            // 原来按清单顺序返回「第一个未满的」—— 配合 `JoinGuilds` 的列表顺序，
            // 结果是「明月楼塞满 20 人 → 才开始塞旧时光」，每个会里都是列表相邻的一批人。
            // 现在先收集全部可入的会，再随机选。
            List<GuildInfo> candidates = new List<GuildInfo>();

            foreach (string name in names)
            {
                GuildInfo guild = FindGuild(name);

                if (guild == null) continue;
                if (guild.Members.Count >= guild.MemberLimit) continue;

                // 2026-11-22：**每会只放 BotGuildBotLimit 个假人**，剩下的位置留给真人。
                // 引擎的 MemberLimit 是「10 + 成员格」= 30，但假人不能把 30 个位置占满，
                // 否则真人玩家永远进不了会。
                if (CountBotsInGuild(guild, botNames) >= Config.BotGuildBotLimit) continue;

                candidates.Add(guild);
            }

            if (candidates.Count == 0) return null;

            return candidates[SEnvir.Random.Next(candidates.Count)];
        }

        /// <summary>当前所有假人的角色名集合（用于区分「会里哪些成员是假人」）。</summary>
        private static HashSet<string> BotNameSet()
        {
            HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (BotSession session in BotRoster.AllSessions)
            {
                string name = session.Character?.CharacterName ?? session.Profile?.CharacterName;

                if (!string.IsNullOrEmpty(name)) names.Add(name);
            }

            return names;
        }

        /// <summary>
        /// 会里的假人数量（离线成员也算 —— 它们仍然是行会成员，占着位置）。
        /// </summary>
        private static int CountBotsInGuild(GuildInfo guild, HashSet<string> botNames)
        {
            int count = 0;

            foreach (GuildMemberInfo member in guild.Members)
            {
                string name = member.Character?.CharacterName;

                if (name != null && botNames.Contains(name)) count++;
            }

            return count;
        }

        #endregion
    }
}
