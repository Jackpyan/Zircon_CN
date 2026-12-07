using Library;
using Library.SystemModels;
using Server.DBModels;
using Server.Envir;
using Server.Models;
using Server.Models.Monsters;
using System;
using System.Collections.Generic;
using System.Drawing;

namespace Server.Bots
{
    /// <summary>
    /// 假人的眼睛。所有方法都要求**在游戏线程内调用**（直接遍历 <c>Map.Objects</c>，不做快照）。
    /// </summary>
    public static class BotPerception
    {
        /// <summary>
        /// 选图/选怪窗口的等级上限：怪等级 ≤ 自身 + 这个值（2026-11-20 从 4 收到 2）。
        /// <para>
        /// 为什么收紧：生产实测 22~24 级假人在「潘夜峡谷南部」（25 级怪）被 6~13 只怪围殴，
        /// 红药 32 瓶、30 秒喝 33 瓶（已到喝药冷却上限）仍掉到 1% 血 ——
        /// 「+4」意味着可以打比自己高 4 级的怪，但实战里高 2 级以上就已经打不动、只能被围死。
        /// 选图、选刷怪点、`HasHuntValue`、白名单生成共用这一个常量，避免口径漂移。
        /// </para>
        /// </summary>
        /// <summary>
        /// 选图/选怪窗口的等级上限（按自身等级分档，2026-11-20 定稿）。
        /// <para>
        /// 演变：4 →（上午）2 →（下午）1 → **按等级分档**。
        /// 统一 +1 后探针实测 **1~3 级没有任何可打图**（低等级地图怪本来就稀，
        /// 1 级号只能打 ≤2 级怪，而最低的刷怪区是 5 级）—— 新号会原地待机。
        /// </para>
        /// <para>
        /// 分档依据（`huntmap` 探针验证 1~100 无空档）：
        /// ① ≤10 级：+4（打 5~14 级怪，新手区只有 比奇城/失乐园/潘夜村/诺玛村落 四张图）
        /// ② 11~20 级：+2（洞穴图起步，怪密度上来，不能再越 4 级）
        /// ③ ≥21 级：+1（生产实测越 2 级就会被 25 级怪围死，红药喝到冷却上限也救不回来）
        /// </para>
        /// </summary>
        public static int HuntLevelAboveFor(int level)
        {
            if (level <= 10) return 4;
            if (level <= 20) return 2;

            // W5（2026-11-22）：+1 → **+2**。
            //
            // 长周期实测：假人升到 27~33 级后，`本图没有等级合适的刷怪区` 涨到 **10.5 次/分钟**，
            // 成为跨图的第一触发源（跨图 16.8 次/分钟、Travel 31%）。
            // 原因就是 +1 的窗口太窄 —— 30 级只能打 ≤31 级怪，能凑出这种怪的图只剩 4~5 张，
            // 100 个假人挤在这几张图里反复跨图。
            //
            // W6（2026-11-22 13:33）：**+2 实测净负，已回退到 +1**。
            //
            // W5 把上限放到 +2 后：`本图没有等级合适的刷怪区` 从 10.5 次/分钟降到 0（目标达成），
            // 但代价是 —— 击杀 2732 → **1821/小时（−33%）**、Travel 31.4% → **38.3%**、
            // 死亡 0.07 → 0.14/分钟。
            // 原因：假人开始打高 1~2 级的怪，怪血更厚、抗性更高，单杀耗时变长；
            // 同时可选地图变远，路上时间反而更多。
            // **结论：等级窗口不是 Idle 跨图的主因，别再动它。**
            return 1;
        }

        /// <summary>按职业取窗口（2026-11-20 各职业统一，保留 cls 参数便于以后差异化）。</summary>
        public static int HuntLevelAboveFor(MirClass cls, int level)
        {
            return HuntLevelAboveFor(level);
        }

        /// <summary>
        /// 找一只值得打的怪：优先残血/低血量，其次看距离。
        /// D1 实测 1 级号 52 点血打不动血厚的怪，按血量排序能显著提高存活率。
        /// <para>
        /// 两条硬过滤（实测踩过）：城里的 <see cref="MonsterAI.Guard"/> 是 1 血的守卫，
        /// 假人一路过就打，砍两分钟也不给经验、等级一直卡在 1 级；
        /// 高于自身等级 3 级以上的怪打不动，只会白白掉血。
        /// </para>
        /// </summary>
        /// <summary>
        /// 找一只该打的怪。
        /// <para>
        /// <paramref name="respectRealPlayerTags"/>：真人已经打过的怪不抢。判据是引擎的
        /// <c>MonsterObject.EXPOwner</c>（「谁先打谁拥有」，怪物第一次被伤害时挂上），
        /// 它不是假人 → 说明真人在打，直接放过。这是真人最容易察觉的一条（一群假人围着你的怪砍）。
        /// </para>
        /// <para>
        /// <paramref name="skipBoss"/>：BOSS 留给真人。假人打 BOSS 会抢掉落，而且大概率被围死。
        /// </para>
        /// </summary>
        public static MonsterObject FindHuntTarget(PlayerObject player, int radius, bool respectRealPlayerTags = true, bool skipBoss = true, int seq = 0)
        {
            Map map = player?.CurrentMap;

            if (map == null) return null;

            // 2026-11-30 回滚说明：**不要过滤安全区**。
            //
            // 本服 Lv1~10 的练级图只有 4 张 —— 比奇城、失乐园、潘夜村、诺玛村落（huntmap 实测），
            // **全是城镇**。城里的鸡/猪/牛/鹿就刷在安全区外沿，是新人唯一的练级对象。
            // 之前加的「城镇图不找怪 / 玩家在安全区不找怪」直接把新人唯一的活路堵死，
            // 假人只能原地绕圈。正确做法是让它们**走出安全区去打**，而不是不找。
            //
            // 唯一的例外：目标**自己站在安全区里**（引擎 `InSafeZone` 判定），那种确实打不了，跳过。

            MonsterObject best = null;
            int bestScore = int.MaxValue;

            // P82-B（2026-11-30 实测）：**只返回能打到的怪，取消「轮 1 放行圈内怪」**。
            //
            // 上一版（§13.63）为「城里没圈外怪时也能动」加了轮 1，把安全区内的怪当路标。
            // 后果是假人锁定了**打不到的怪**：进 Fight → P81「硬直期不弃点」让它永远不换目标
            // → 永远不去刷怪点（现场 `到达刷怪点 = 0`）→ 击杀 9.4 只/假人/小时。
            //
            // 正确路径：城里选不到能打的怪 → 继续 GoHunt → 走向刷怪点 → **走出安全区** →
            // 圈外的怪自然就能打了。不需要「站在圈里盯着圈内的怪」。

            foreach (MapObject ob in map.Objects)
            {
                if (!(ob is MonsterObject monster)) continue;
                if (monster.Dead || monster.Node == null) continue;

                // 目标站在安全区里打不了（引擎 `InSafeZone` 时不能攻击），跳过。
                if (monster.InSafeZone) continue;

                // 食人花等地下怪：未冒出地面时引擎置 Visible=false，此时不可攻击。
                // 不过滤的话假人会把它选为目标、贴脸打却打不中，一直重复（用户 2026-11-14 观察）。
                if (!monster.Visible) continue;

                if (monster.Stats[Stat.Health] <= 0) continue;

                MonsterInfo info = monster.MonsterInfo;

                if (info == null) continue;

                // 守卫（MonsterInfo.AI == -1 生成 Guard）不产经验，假人一路过就打，
                // 实测砍两分钟等级还卡在 1 级 —— 永远不打。
                if (monster is Guard) continue;

                // 宠物（道士骷髅 / 法师宝宝）不打（2026-11-18 用户反馈）：
                // 打宠物没有经验、没有掉落，还会跟宠物主人（假人/真人）结仇，
                // 现场表现是「几个假人围着一只骷髅砍半天」。
                if (monster.PetOwner != null) continue;

                // BOSS 留给真人（P4-2）。
                if (skipBoss && info.IsBoss) continue;

                // 真人优先（P4-3）：这只怪的击杀权在真人手上，别去抢。
                if (respectRealPlayerTags && IsOwnedByRealPlayer(monster)) continue;

                // 等级压制超过 4 级的先放过，0 级号硬扛只会送死。
                // 容差取 4 是有依据的：本服最低的怪就是 Lv5 的鸡，1 级号必须打得动它（D1 实测三只鸡可升 2 级）。
                if (info.Level > player.Level + HuntLevelAboveFor(player.Class, player.Level)) continue;

                // 比自己低 8 级以上的怪经验少得可怜，打了纯浪费时间 —— 这条也是「等级上浮」的推力：
                // 鸡是 Lv5，练到 13 级之后自动嫌弃，转去找 10~14 级的新图。
                if (info.Level < player.Level - 8) continue;

                int distance = BotNavigator.Distance(player.CurrentLocation, monster.CurrentLocation);

                if (distance > radius) continue;

                int score = monster.CurrentHP + distance * 20;

                // 别的假人已经认领了 → 加一个大惩罚（软排除）。
                //
                // 不做硬排除是故意的：附近只剩这一只时，一起打也好过站着不动。
                // 惩罚值远大于正常分区间（HP + 距离×20 < 2000），所以只要还有别的怪，
                // 就一定会先去打别的 —— 这就是「几个人打一个怪」的修法。
                if (seq > 0 && BotClaims.IsClaimedByOther(monster, seq))
                    score += BotClaims.ClaimPenalty;

                if (score >= bestScore) continue;

                best = monster;
                bestScore = score;
            }

            return best;
        }

        /// <summary>
        /// 找一件地上的掉落物（就近）。
        /// <para>
        /// P1：加了 <see cref="IsWorthPickingUp"/> 筛选 —— 原先见什么捡什么，
        /// 会把垃圾塞满 48 格背包导致假人卡死在拾取态。
        /// </para>
        /// </summary>
        public static ItemObject FindNearestLoot(PlayerObject player, int radius)
            => FindNearestLoot(player, player?.CurrentLocation ?? default, radius);

        /// <summary>
        /// 找一件地上的掉落物（就近），排除指定的那件。
        /// <para>
        /// 2026-11-15 生产诊断（DIAG-C）：掉落物 dist=3、周围零怪、值得捡，
        /// 仍因 A* 终点不可达（地形/其它阻挡物）被放弃。原实现只找「最近」一件，
        /// 够不到就放弃，遗留物品。现在够不到时排除这件、换次近的，逐步把够不到的
        /// 目标筛掉，直到找到够得到的或没有可换的。
        /// </para>
        /// </summary>
        public static ItemObject FindNearestLootExcluding(PlayerObject player, int radius, ItemObject exclude)
            => FindNearestLootExcluding(player, player?.CurrentLocation ?? default, radius, exclude);

        /// <summary>以指定中心点找最近的掉落物（半径内），排除指定的那件。</summary>
        public static ItemObject FindNearestLootExcluding(PlayerObject player, Point center, int radius, ItemObject exclude)
        {
            Map map = player?.CurrentMap;

            if (map == null) return null;

            ItemObject best = null;
            int bestDistance = int.MaxValue;

            foreach (MapObject ob in map.Objects)
            {
                if (!(ob is ItemObject item)) continue;
                if (item.Node == null) continue;
                if (item == exclude) continue;

                int distance = BotNavigator.Distance(center, item.CurrentLocation);

                if (distance > radius || distance >= bestDistance) continue;

                // 归属校验（2026-11-18）：别人的掉落引擎会拦，选中它只会「捡不到」，
                // 还会挡住自己更远的掉落物（100 假人同图时满地别人的东西）。
                if (player != null && !item.CanPickUpItem(player)) continue;

                if (!IsWorthPickingUp(item, player)) continue;
                if (IsPotionSurplus(player, item.Item)) continue;

                best = item;
                bestDistance = distance;
            }

            return best;
        }

        /// <summary>以指定中心点找最近的掉落物（半径内）。</summary>
        /// <para>
        /// 击杀后用：掉落物落在怪物死亡位置周围 <see cref="Config.DropDistance"/> 格内，
        /// 以「击杀位置」为中心找，能覆盖远程击杀（法师/道士）时掉落物超出玩家身边
        /// <c>LootRadius</c> 的情况 —— 否则假人因找不到掉落物而不进拾取态，直接去打怪，
        /// 遗留战利品永不回收（用户 2026-11-14 观察）。
        /// </para>
        public static ItemObject FindNearestLoot(PlayerObject player, Point center, int radius)
        {
            Map map = player?.CurrentMap;

            if (map == null) return null;

            ItemObject best = null;
            int bestDistance = int.MaxValue;

            foreach (MapObject ob in map.Objects)
            {
                if (!(ob is ItemObject item)) continue;
                if (item.Node == null) continue;

                int distance = BotNavigator.Distance(center, item.CurrentLocation);

                if (distance > radius || distance >= bestDistance) continue;

                // 归属校验（2026-11-18）：同 FindNearestLootExcluding。
                if (player != null && !item.CanPickUpItem(player)) continue;

                if (!IsWorthPickingUp(item, player)) continue;
                if (IsPotionSurplus(player, item.Item)) continue;

                best = item;
                bestDistance = distance;
            }

            return best;
        }

        /// <summary>范围内所有活着的怪（用于「这里怪多不多，要不要换地方」的判断，D3 用）。</summary>
        public static List<MonsterObject> GetMonstersAround(PlayerObject player, int radius)
        {
            List<MonsterObject> result = new List<MonsterObject>();

            Map map = player?.CurrentMap;

            if (map == null) return result;

            foreach (MapObject ob in map.Objects)
            {
                if (!(ob is MonsterObject monster)) continue;
                if (monster.Dead || monster.Node == null) continue;

                // 宠物不算怪（2026-11-18）。
                if (monster.PetOwner != null) continue;

                if (BotNavigator.Distance(player.CurrentLocation, monster.CurrentLocation) > radius) continue;

                result.Add(monster);
            }

            return result;
        }

        /// <summary>
        /// 找正在攻击该玩家的怪（2026-11-15，威胁检测用）。
        /// <para>
        /// 判据是 <c>monster.Target == player</c>（怪已锁定并正在攻击该玩家），
        /// 比「附近有怪」精确：路过的怪、刚刷出来的怪不会误触发「被攻击切战斗」。
        /// 假人没有「被攻击切战斗」的威胁检测时，在捡取/挖尸/走位途中被偷袭只能挨打，
        /// 清完怪后也不会清剿遗留（用户 2026-11-15 观察）。
        /// </para>
        /// </summary>
        public static MonsterObject FindAttacker(PlayerObject player, int radius)
        {
            Map map = player?.CurrentMap;

            if (map == null) return null;

            foreach (MapObject ob in map.Objects)
            {
                if (!(ob is MonsterObject monster)) continue;
                if (monster.Dead || monster.Node == null || !monster.Visible) continue;

                // 宠物咬自己不算威胁（2026-11-18）：打回去只会跟宠物主人结仇，也没有收益。
                if (monster.PetOwner != null) continue;

                // 怪的目标必须正好是该玩家（正在被打）。
                if (!ReferenceEquals(monster.Target, player)) continue;

                if (BotNavigator.Distance(player.CurrentLocation, monster.CurrentLocation) > radius) continue;

                return monster;
            }

            return null;
        }

        /// <summary>
        /// 统计半径内活着的怪（**不分配 List**）。
        /// 给「该放单体还是群攻」这种每帧都要问一次的高频判断用 ——
        /// 用 <see cref="GetMonstersAround"/> 每帧建一个 List，30 个假人就是每秒上千次分配。
        /// </summary>
        public static int CountMonstersAround(PlayerObject player, int radius)
        {
            if (player?.CurrentMap == null) return 0;

            return CountMonstersAround(player.CurrentMap, player.CurrentLocation, radius);
        }

        /// <summary>
        /// 指定坐标半径内的活怪数（2026-11-20，K2 用）。
        /// <para>
        /// ⚠ 这是 **O(N)**（遍历整图对象），不要每帧调 —— 只在「真的要放 AoE 技能」时算一次
        /// （AoE 施法约 2 秒一次，开销可忽略）。方向型技能走
        /// <c>BotBrain</c> 的 8 方向直方图缓存（300ms 一次 O(N)，查询 O(1)）。
        /// </para>
        /// </summary>
        public static int CountMonstersAround(Point center, int radius, Map map)
        {
            if (map == null) return 0;

            return CountMonstersAround(map, center, radius);
        }

        /// <summary>
        /// 半径内**会主动攻击**的活怪数（P84，2026-11-30）。
        /// <para>
        /// 与 <see cref="CountMonstersAround(PlayerObject,int)"/> 的区别：排除 <c>Passive</c> 的怪。
        /// 鸡 / 鹿这类被动怪站着不动，把它们算进「被围」会让假人在新手城里永远处于「被围」状态 ——
        /// 这正是「一出安全区就被拉回」修不干净的原因。
        /// </para>
        /// </summary>
        public static int CountAggressiveMonstersAround(PlayerObject player, int radius)
        {
            Map map = player?.CurrentMap;

            if (map == null) return 0;

            int count = 0;

            foreach (MapObject ob in map.Objects)
            {
                if (!(ob is MonsterObject monster)) continue;
                if (monster.Dead || monster.Node == null) continue;
                if (monster.PetOwner != null) continue;
                if (monster.Passive) continue;
                if (BotNavigator.Distance(player.CurrentLocation, monster.CurrentLocation) > radius) continue;

                count++;
            }

            return count;
        }

        private static int CountMonstersAround(Map map, Point center, int radius)
        {
            int count = 0;

            foreach (MapObject ob in map.Objects)
            {
                if (!(ob is MonsterObject monster)) continue;
                if (monster.Dead || monster.Node == null) continue;

                // 宠物不算「怪」（2026-11-18）：否则旁边有只骷髅就误判成群攻场景。
                if (monster.PetOwner != null) continue;

                if (BotNavigator.Distance(center, monster.CurrentLocation) > radius) continue;

                count++;
            }

            return count;
        }

        /// <summary>
        /// 一次性收集本图活怪坐标（P2，2026-11-21），最多 <paramref name="limit"/> 个。
        /// <para>
        /// 用途：选刷怪点前判断「这个点 30 格内到底有没有怪」。
        /// **必须一次性收集**：如果对 40 个候选点各调一次 <see cref="CountMonstersAround(Point,int,Map)"/>，
        /// 就是 40 次全图扫描（O(40N)）；收集一次再在内存里比距离，只有 O(N + 40×M)。
        /// </para>
        /// </summary>
        public static List<Point> CollectMonsterPoints(Map map, int limit = 256)
        {
            List<Point> points = new List<Point>(Math.Min(limit, 128));

            if (map == null) return points;

            foreach (MapObject ob in map.Objects)
            {
                if (points.Count >= limit) break;

                if (!(ob is MonsterObject monster)) continue;
                if (monster.Dead || monster.Node == null) continue;
                if (monster.PetOwner != null) continue;

                points.Add(monster.CurrentLocation);
            }

            return points;
        }

        /// <summary>
        /// 十字 5 格（目标点 + 上下左右）内的活怪数（2026-11-20，火墙用）。
        /// <para>
        /// **一次遍历搞定**：不能拆成「中心 + 4 个邻格」各调一次 <see cref="CountMonstersAround(Point,int,Map)"/>，
        /// 那是 5 次全图扫描 —— 火墙是法师高频技能，会直接吃满主循环预算。
        /// </para>
        /// </summary>
        public static int CountMonstersInCross(Map map, Point center)
        {
            if (map == null) return 0;

            int count = 0;

            foreach (MapObject ob in map.Objects)
            {
                if (!(ob is MonsterObject monster)) continue;
                if (monster.Dead || monster.Node == null) continue;
                if (monster.PetOwner != null) continue;

                Point p = monster.CurrentLocation;

                // 曼哈顿距离 ≤1 即十字 5 格
                if (Math.Abs(p.X - center.X) + Math.Abs(p.Y - center.Y) > 1) continue;

                count++;
            }

            return count;
        }

        /// <summary>
        /// 半径内活怪的最高等级（0 = 没有怪）。**不分配**，可每帧调用。
        /// <para>
        /// 用途（2026-11-20）：判断「是不是高等级/强怪场景」—— 怪等级 ≥ 自身时，
        /// 法师/道士没蓝贴身平砍几乎必死，要把紧急回城的血线放宽。
        /// </para>
        /// </summary>
        public static int MaxMonsterLevelAround(PlayerObject player, int radius)
        {
            Map map = player?.CurrentMap;

            if (map == null) return 0;

            int max = 0;

            foreach (MapObject ob in map.Objects)
            {
                if (!(ob is MonsterObject monster)) continue;
                if (monster.Dead || monster.Node == null) continue;
                if (monster.PetOwner != null) continue;

                if (BotNavigator.Distance(player.CurrentLocation, monster.CurrentLocation) > radius) continue;

                if (monster.Level > max) max = monster.Level;
            }

            return max;
        }

        /// <summary>
        /// 半径内**正在锁定本假人**的 BOSS（无则 null）。**不分配**，可每帧调用。
        /// <para>
        /// 与 <see cref="FindBossNear"/> 的区别：那个只看「附近有没有 BOSS」，
        /// 这个只认「BOSS 已经把我当目标」—— 后者必须立刻脱离，换点已经来不及。
        /// </para>
        /// </summary>
        public static MonsterObject FindBossTargeting(PlayerObject player, int radius)
        {
            Map map = player?.CurrentMap;

            if (map == null) return null;

            foreach (MapObject ob in map.Objects)
            {
                if (!(ob is MonsterObject monster)) continue;
                if (monster.Dead || monster.Node == null) continue;
                if (monster.PetOwner != null) continue;
                if (monster.MonsterInfo == null || !monster.MonsterInfo.IsBoss) continue;
                if (monster.Target != player) continue;

                if (BotNavigator.Distance(player.CurrentLocation, monster.CurrentLocation) > radius) continue;

                return monster;
            }

            return null;
        }

        /// <summary>
        /// 两张地图之间的最少「跳数」（走过多少个地图出口），无路可达返回 <see cref="int.MaxValue"/>。
        /// <para>
        /// 用途（2026-11-20 P2）：选跨图目标时按跳数升序，优先近图。
        /// 生产实测跨图超时集中在潘夜峡谷南部（56 次）与沃玛神殿（28 次）——
        /// 单趟要跨 3~4 张图、总路径 250+ 格，5 分钟根本走不完。
        /// </para>
        /// <para>
        /// 只在「需要跨图」时调用（不是每帧），BFS 的临时集合可以接受。
        /// </para>
        /// </summary>
        public static int MapHops(MapInfo from, MapInfo to, int maxHops = 10)
        {
            if (from == null || to == null) return int.MaxValue;
            if (from == to) return 0;

            HashSet<int> visited = new HashSet<int> { from.Index };
            Queue<KeyValuePair<MapInfo, int>> queue = new Queue<KeyValuePair<MapInfo, int>>();

            queue.Enqueue(new KeyValuePair<MapInfo, int>(from, 0));

            while (queue.Count > 0)
            {
                KeyValuePair<MapInfo, int> node = queue.Dequeue();

                if (node.Value >= maxHops) continue;
                if (node.Key?.Regions == null) continue;

                foreach (MapRegion region in node.Key.Regions)
                {
                    if (region.SourceMovements == null) continue;

                    foreach (MovementInfo movement in region.SourceMovements)
                    {
                        MapInfo next = movement.DestinationRegion?.Map;

                        if (next == null || !visited.Add(next.Index)) continue;

                        if (next == to) return node.Value + 1;

                        queue.Enqueue(new KeyValuePair<MapInfo, int>(next, node.Value + 1));
                    }
                }
            }

            return int.MaxValue;
        }

        /// <summary>
        /// 这张图刷怪的最高等级（不含 BOSS；0 = 无刷怪区）。带缓存，可每帧调用。
        /// <para>
        /// 用途（2026-11-20）：假人跨图 A* 会**穿过**高于自身等级的地图 ——
        /// 生产实测 23 级道士穿过 35 级怪的「沙漠」时被 24 只怪围死。
        /// 路径规划要用它判断「这张图对当前等级是不是危险区」。
        /// </para>
        /// </summary>
        public static int MaxRespawnLevel(MapInfo map)
        {
            if (map == null) return 0;

            if (_respawnLevelCache.TryGetValue(map.Index, out int cached)) return cached;

            int max = 0;

            foreach (RespawnInfo respawn in SEnvir.RespawnInfoList.Binding)
            {
                if (respawn?.Region?.Map != map) continue;
                if (respawn.Monster == null) continue;

                // 不含 BOSS：城镇也刷低级怪 + 偶尔一只 BOSS（比奇城有 250B），
                // 把 BOSS 算进去会导致「假人连回城都规划失败」。
                if (respawn.Monster.IsBoss) continue;

                if (respawn.Monster.Level > max) max = respawn.Monster.Level;
            }

            _respawnLevelCache[map.Index] = max;

            return max;
        }

        private static readonly Dictionary<int, int> _respawnLevelCache = new Dictionary<int, int>();

        /// <summary>
        /// 半径内的 BOSS（无则 null）。**不分配**，可每帧调用。
        /// <para>
        /// 用途（2026-11-20）：<c>BotSkipBoss</c> 只让假人「不主动选 BOSS 当目标」，
        /// 但 BOSS 会主动攻击 —— 生产实测 26 级道士在潘夜岛被 250 级 BOSS 打死。
        /// 需要主动远离，而不是等它贴上来。
        /// </para>
        /// </summary>
        public static MonsterObject FindBossNear(PlayerObject player, int radius)
        {
            Map map = player?.CurrentMap;

            if (map == null) return null;

            foreach (MapObject ob in map.Objects)
            {
                if (!(ob is MonsterObject monster)) continue;
                if (monster.Dead || monster.Node == null) continue;
                if (monster.PetOwner != null) continue;
                if (monster.MonsterInfo == null || !monster.MonsterInfo.IsBoss) continue;

                if (BotNavigator.Distance(player.CurrentLocation, monster.CurrentLocation) > radius) continue;

                return monster;
            }

            return null;
        }

        /// <summary>
        /// 统计地图上以**任意点**为中心、半径内的活怪数（**不分配 List**）。
        /// <para>
        /// 与 <see cref="CountMonstersAround"/> 的区别：那个以玩家当前位置为中心，
        /// 这个以任意坐标为中心 —— 放风筝选退方向时，要评估**候选格**周围怪多不多，
        /// 不能拿玩家自己的位置去量。
        /// </para>
        /// </summary>
        public static int CountMonstersAt(Map map, Point point, int radius)
        {
            if (map == null) return 0;

            int count = 0;

            foreach (MapObject ob in map.Objects)
            {
                if (!(ob is MonsterObject monster)) continue;
                if (monster.Dead || monster.Node == null) continue;

                if (BotNavigator.Distance(point, monster.CurrentLocation) > radius) continue;

                count++;
            }

            return count;
        }

        /// <summary>背包里占用的格数。</summary>
        public static int UsedInventorySlots(PlayerObject player)
        {
            if (player?.Inventory == null) return 0;

            int count = 0;

            for (int i = 0; i < player.Inventory.Length; i++)
                if (player.Inventory[i] != null) count++;

            return count;
        }

        /// <summary>背包剩余空格子数。</summary>
        public static int FreeInventorySlots(PlayerObject player)
        {
            if (player?.Inventory == null) return 0;

            int free = 0;

            for (int i = 0; i < player.Inventory.Length; i++)
                if (player.Inventory[i] == null) free++;

            return free;
        }

        /// <summary>
        /// 判断一个掉落物值不值得捡。
        /// <para>
        /// P1 修的硬伤：原先 <c>FindNearestLoot</c> 不做任何筛选，见什么捡什么 ——
        /// 垃圾、任务物品、绑定物全都往 48 格背包里塞，塞满后假人就卡死在拾取态。
        /// 这里的规则是「能卖钱 / 能用 / 是药」才捡，其余留在地上（真人也捡不了，掉了也不心疼）。
        /// </para>
        /// <para>
        /// 货币（<see cref="ItemType.Currency"/>）必须捡：它不进背包、直接进
        /// <c>UserCurrency</c>，是假人唯一的金币收入来源。
        /// </para>
        /// </summary>
        /// <summary>
        /// 药水囤积上限（瓶数）：补给目标 × 2。配置为 0/负数（关掉自动补给）= 不限。
        /// </summary>
        public static int PotionStockLimit(int restockTarget)
        {
            return restockTarget <= 0 ? int.MaxValue : Math.Max(1, restockTarget * 2);
        }

        /// <summary>
        /// 地上这瓶药还要不要捡？true = 已经够了，别捡。
        ///
        /// <para><b>为什么要拦</b>：11 倍爆率下地上到处是药，假人见什么捡什么 ——
        /// 实测有人囤了 90 瓶红药 + 46 瓶蓝药，背包总重 155 里药水占 142（92%），
        /// 而药又因为「自己要用」不许卖，于是负重降不下来、新战利品捡不进来，卡死。</para>
        ///
        /// <para><b>两道闸门，任意一条超了就不捡</b>：① 该属性药水已有 ≥ 目标×2 瓶；
        /// ② 药水总重已占负重上限的 40%。只按瓶数不够 —— 低等级角色负重上限才 58，
        /// 40 瓶药就占 69%，得让重量维度也能兜住。</para>
        /// </summary>
        public static bool IsPotionSurplus(PlayerObject player, UserItem item)
        {
            if (player?.Inventory == null || item?.Info == null) return false;
            if (item.Info.ItemType != ItemType.Consumable) return false;

            bool heals = item.Info.Stats[Stat.Health] > 0;
            bool restoresMana = item.Info.Stats[Stat.Mana] > 0;

            // 卷轴 / 食物之类不算药，走普通物品判定。
            if (!heals && !restoresMana) return false;

            Stat stat = heals ? Stat.Health : Stat.Mana;

            // 不需要蓝药的（战士 24 级前）不喝蓝药，地上的也别捡。
            if (stat == Stat.Mana && player.Character?.Class == MirClass.Warrior
                && player.Level < BotItemRules.WarriorManaPotionLevel) return true;

            int target = stat == Stat.Health ? Config.BotRestockBuyRed : Config.BotRestockBuyBlue;
            int limit = PotionStockLimit(target);

            if (limit != int.MaxValue && BotActions.CountPotion(player, stat) >= limit) return true;

            long capacity = player.Stats[Stat.BagWeight];

            if (capacity <= 0) return false;

            long potionWeight = 0;

            for (int i = 0; i < player.Inventory.Length; i++)
            {
                UserItem owned = player.Inventory[i];

                if (owned?.Info == null) continue;
                if (owned.Info.ItemType != ItemType.Consumable) continue;
                if (owned.Info.Stats[Stat.Health] <= 0 && owned.Info.Stats[Stat.Mana] <= 0) continue;

                potionWeight += (long)owned.Info.Weight * Math.Max(1, owned.Count);
            }

            return potionWeight >= capacity * 40 / 100;
        }

        /// <summary>
        /// 分级拾取的等级阈值（用户 2026-11-16 现场观察）：
        /// <para>
        /// <b>1 ~ 阈值-1 级（前期积累金币）</b>：所有能卖钱的掉落都捡 —— 包括矿石、书、卷轴、
        /// 花、宠物粮等低价值杂物，只要 <see cref="ItemInfo.Price"/> &gt; 0 就捡，最大化金币积累。
        /// 前期背包格充足、负重低，杂物卖钱比留在地上强。
        /// </para>
        /// <para>
        /// <b>阈值及以上（选择性捡）</b>：过滤掉低价值杂物（矿石/书/卷轴/花/宠物粮…），
        /// 只捡装备类、药水、货币、以及有收购价的 Nothing 类型（宝石/圣物等高价值物），
        /// 把有限的背包格留给高价值战利品，避免被杂物占满捡不到好装备。
        /// </para>
        /// </summary>
        public const int LootSelectiveLevel = 30;

        /// <summary>
        /// 判断一个掉落物值不值得捡。
        /// <para>
        /// P1 修的硬伤：原先 <c>FindNearestLoot</c> 不做任何筛选，见什么捡什么 ——
        /// 垃圾、任务物品、绑定物全都往 48 格背包里塞，塞满后假人就卡死在拾取态。
        /// 这里的规则是「能卖钱 / 能用 / 是药」才捡，其余留在地上（真人也捡不了，掉了也不心疼）。
        /// </para>
        /// <para>
        /// 货币（<see cref="ItemType.Currency"/>）必须捡：它不进背包、直接进
        /// <c>UserCurrency</c>，是假人唯一的金币收入来源。
        /// </para>
        /// <para>
        /// <b>分级拾取</b>（2026-11-16）：<paramref name="player"/> 为 null 或等级低于
        /// <see cref="LootSelectiveLevel"/> 时，所有 Price&gt;0 的都捡（前期积累金币）；
        /// 等级达到阈值后，低价值杂物不再捡（见 <see cref="LootSelectiveLevel"/>）。
        /// </para>
        /// </summary>
        /// <summary>
        /// 拾取等级过滤的余量（P157，2026-12-07 用户定案）：低于「队伍最小等级 − 10」的物品不捡。
        /// </summary>
        private const int LevelFilterMargin = 10;

        /// <summary>
        /// 队伍最小等级（单刷 / 无队伍时返回自己的等级）。
        /// <para>`PlayerObject.Bot` 是假人的 `BotBrain` 反向引用（`PlayerObject.cs:96`）。</para>
        /// </summary>
        private static int GetTeamMinLevel(PlayerObject player)
        {
            BotBrain brain = player?.Bot;

            if (brain?.Team == null) return player?.Level ?? 0;

            int min = int.MaxValue;

            for (int i = 0; i < brain.Team.Members.Count; i++)
            {
                PlayerObject p = brain.Team.Members[i]?.Player;

                if (p?.Character == null) continue;

                if (p.Level < min) min = p.Level;
            }

            return min == int.MaxValue ? (player?.Level ?? 0) : min;
        }

        public static bool IsWorthPickingUp(ItemObject item, PlayerObject player = null)
        {
            if (item?.Item?.Info == null) return false;

            UserItem userItem = item.Item;

            // 绑定的不能卖（卖掉会被引擎拒绝），捡了只是占格。
            if ((userItem.Flags & UserItemFlags.Bound) == UserItemFlags.Bound) return false;

            // 任务物品不捡。
            if ((userItem.Flags & UserItemFlags.QuestItem) == UserItemFlags.QuestItem) return false;

            // 货币直接进角色货币表，不占背包格 —— 必须捡。
            if (userItem.Info.ItemType == ItemType.Currency) return true;

            // P157（2026-12-07 用户定案）：**低于队伍最小等级 10 级的物品不捡**。
            //
            // 理由：等级高了之后，深层图满地低等级装备，全捡会把背包塞满、
            // 每次回城都要卖一堆不值钱的货。只捡「队伍里最低等级那个人还能用」的东西。
            //
            // 注意：`RequiredAmount` 只在 `RequiredType == Level` 时才是等级要求
            //（`RequiredType` 还可能是职业/性别，那时 RequiredAmount 是别的含义）。
            if (player != null
                && userItem.Info.RequiredType == RequiredType.Level
                && userItem.Info.RequiredAmount > 0)
            {
                int teamMinLevel = GetTeamMinLevel(player);

                if (teamMinLevel > 0 && userItem.Info.RequiredAmount < teamMinLevel - LevelFilterMargin)
                    return false;
            }

            // 药要捡：回城买药要钱、要时间，路上捡到的先用着。
            if (userItem.Info.ItemType == ItemType.Consumable || userItem.Info.ItemType == ItemType.Meat)
                return true;

            // 装备要捡：P1-4 会自动换上更好的，穿不上的还能卖钱。
            switch (userItem.Info.ItemType)
            {
                case ItemType.Weapon:
                case ItemType.Armour:
                case ItemType.Helmet:
                case ItemType.Necklace:
                case ItemType.Bracelet:
                case ItemType.Ring:
                case ItemType.Shoes:
                case ItemType.Shield:
                case ItemType.Costume:
                case ItemType.Emblem:
                case ItemType.SocketGem:
                    return true;
            }

            // 低等级（前期积累金币）：只要 Price > 0 就捡，什么能卖钱就捡什么。
            // Nothing 类型（潘夜宝石、圣物、材料…）和低价值类型（矿石/书/卷轴/花/宠物粮…）
            // 前期都能卖钱，有收购价就捡，最大化金币积累。
            if (player == null || player.Level < LootSelectiveLevel)
                return userItem.Info.Price > 0;

            // 高等级（选择性捡）：Nothing 类型有收购价就捡（宝石/圣物等高价值物）。
            if (userItem.Info.ItemType == ItemType.Nothing)
                return userItem.Info.Price > 0;

            // 其余低价值类型（矿石/书/卷轴/花/宠物粮/黑暗石/精炼…）：不捡，占格且假人用不上。
            return false;
        }

        /// <summary>血量百分比（0~100）。</summary>
        public static int HealthPercent(PlayerObject player)
        {
            if (player == null) return 0;

            int max = player.Stats[Stat.Health];

            if (max <= 0) return 0;

            return player.CurrentHP * 100 / max;
        }

        /// <summary>当前位置是否在安全区内（安全区不发呆乱跑，也不该在这里找怪）。</summary>
        public static bool InSafeZone(PlayerObject player)
        {
            if (player?.CurrentMap == null) return false;

            Cell cell = player.CurrentMap.GetCell(player.CurrentLocation);

            return cell != null && cell.SafeZone != null;
        }

        /// <summary>
        /// 这张图有没有安全区（城镇/村庄）。
        /// <para>
        /// 用途（2026-11-20）：跨图**等级避让**要豁免城镇 —— 城镇也刷低级怪（比奇城 5~15 级），
        /// 若按「怪等级 &gt; 自身+8 就禁行」一律处理，1 级假人连回比奇城补给都会被拦。
        /// 城镇有安全区，被怪围也能进圈脱战，风险远低于野外高危图。
        /// </para>
        /// </summary>
        public static bool HasSafeZone(MapInfo map)
        {
            if (map == null) return false;

            if (_safeZoneCache.TryGetValue(map.Index, out bool cached)) return cached;

            bool has = false;

            foreach (SafeZoneInfo zone in SEnvir.SafeZoneInfoList.Binding)
            {
                if (zone?.Region?.Map != map) continue;

                has = true;
                break;
            }

            _safeZoneCache[map.Index] = has;

            return has;
        }

        private static readonly Dictionary<int, bool> _safeZoneCache = new Dictionary<int, bool>();

        /// <summary>
        /// 找一个红名目标（P3-4）。只返回「名字红到会被系统标红」的玩家，白名一律不碰。
        /// <para>
        /// 判据与 <c>PlayerObject.ProcessNameColour</c> 完全一致：<c>Stats[Stat.PKPoint] &gt;= Config.RedPoint</c>。
        /// 安全区里的红名也不打 —— 那是系统保护的休战区，打了等于当着所有人违规。
        /// </para>
        /// </summary>
        public static PlayerObject FindRedNameTarget(PlayerObject player, int radius, int redPoint)
        {
            Map map = player?.CurrentMap;

            if (map == null) return null;

            PlayerObject best = null;
            int bestDistance = int.MaxValue;

            foreach (PlayerObject other in map.Players)
            {
                if (other == null || other == player) continue;
                if (other.Dead || other.Node == null) continue;
                if (other.Connection == null) continue;
                if (other.Stats[Stat.PKPoint] < redPoint) continue;
                if (InSafeZone(other)) continue;

                int distance = BotNavigator.Distance(player.CurrentLocation, other.CurrentLocation);

                if (distance > radius || distance >= bestDistance) continue;

                best = other;
                bestDistance = distance;
            }

            return best;
        }

        /// <summary>
        /// 这个角色现在是否在排行榜前 <paramref name="top"/> 名（P4-4 榜首降速）。
        /// <para>
        /// 直接走 <c>SEnvir.Rankings</c> 链表的头几个节点，O(top) —— 不用
        /// <c>GetRankingPosition</c>（那个是 private，而且要从节点一路往前数，O(n)）。
        /// 30 个假人每几秒调一次也不会有性能问题。
        /// </para>
        /// <para>
        /// <c>RankingNode</c> 可能为 null（角色还没进排行榜 / 刚建号），一律当作「不在榜上」。
        /// </para>
        /// </summary>
        public static bool IsTopRanked(CharacterInfo character, int top)
        {
            if (character?.RankingNode == null) return false;
            if (SEnvir.Rankings == null || top <= 0) return false;

            LinkedListNode<CharacterInfo> node = SEnvir.Rankings.First;

            for (int i = 0; i < top && node != null; i++, node = node.Next)
            {
                if (ReferenceEquals(node.Value, character)) return true;
            }

            return false;
        }

        /// <summary>
        /// 这只怪的击杀权是否在真人手上（P4-3 真人优先）。
        /// <para>
        /// <c>EXPOwner</c> 是引擎的「谁先打谁拥有」标记：怪物第一次被伤害时由 <c>PlayerObject</c> 挂上，
        /// 死亡时清空。为 null = 还没人打过，假人可以打。
        /// </para>
        /// <para>
        /// 判据用 <c>Connection.IsBot</c> 而不是角色名 / 账号：假人是伪连接，这个标记在整个
        /// 生命周期里恒为 true，重启后重建的假人也是 true。
        /// </para>
        /// </summary>
        public static bool IsOwnedByRealPlayer(MonsterObject monster)
        {
            PlayerObject owner = monster?.EXPOwner;

            if (owner == null) return false;

            // Connection 为 null 说明这个人已经下线（击杀权还挂着）。这种情况当作「没人在打」，
            // 让假人接着打，免得怪烂在地上、刷怪点被一具「僵尸所有权」卡住。
            if (owner.Connection == null) return false;

            return !owner.Connection.IsBot;
        }

        /// <summary>把坐标包成 Point（避免调用方到处 new）。</summary>
        public static Point LocationOf(MapObject ob)
        {
            return ob?.CurrentLocation ?? Point.Empty;
        }

        #region 药店

        /// <summary>
        /// 「这个 NPC 卖不卖恢复类药水」的缓存。按 NPCInfo 引用做 key（Index 在建号前可能是 0）。
        /// 12 个药店是静态数据，一次扫描终身有效，不用每次遍历整页商品。
        /// </summary>
        private static readonly Dictionary<NPCInfo, bool> PharmacyCache = new Dictionary<NPCInfo, bool>();

        /// <summary>在当前地图上找卖红/蓝药的 NPC。</summary>
        public static NPCObject FindPharmacy(Map map)
        {
            if (map?.NPCs == null) return null;

            foreach (NPCObject npc in map.NPCs)
            {
                if (npc?.NPCInfo == null) continue;

                if (IsPharmacy(npc.NPCInfo)) return npc;
            }

            return null;
        }

        #region 六合圣石（传送 NPC）

        /// <summary>
        /// 「这个 NPC 是不是传送石」的缓存。125 个 NPC 是静态数据，一次扫描终身有效。
        /// </summary>
        private static readonly Dictionary<NPCInfo, bool> TeleportStoneCache = new Dictionary<NPCInfo, bool>();

        /// <summary>「带某种 NPC 动作」的 NPC 缓存（转生用）。null 是有效值（全服没有）。</summary>
        private static readonly Dictionary<NPCActionType, NPCInfo> ActionNpcCache = new Dictionary<NPCActionType, NPCInfo>();

        /// <summary>有六合圣石的地图集合（懒加载一次）。用来在挑练级图时优先选「能传送到的」。</summary>
        private static HashSet<MapInfo> _stoneMaps;

        /// <summary>地图 → 这张图上的六合石（只缓存命中，见 <see cref="FindTeleportStone"/>）。</summary>
        private static readonly Dictionary<Map, NPCObject> TeleportStoneMapCache = new Dictionary<Map, NPCObject>();

        /// <summary>
        /// 在当前地图上找**传送 NPC**（本服叫「六合圣石」，每个主城一个）。
        /// <para>
        /// 为什么需要它：跨图用 A* 逐格走要穿过「北方通道」这类刷怪图，
        /// 低级假人一路被打死 → 复活 → 再跨图，形成活锁（D5 实测 死 77 / 杀 16）。
        /// 主城的传送石可以直接送到目标图，不用走路。
        /// </para>
        /// </summary>
        public static NPCObject FindTeleportStone(Map map)
        {
            if (map?.NPCs == null) return null;

            // 找到了就记住：每个假人每次决策都要问一次，遍历整张图的 NPC 不便宜
            // （D5 有 30 个假人 × 每秒 2~5 次决策）。
            // **只缓存命中，不缓存 null**：地图的 NPC 列表可能是懒加载的，
            // 缓存了「没有石头」会让这张图永远找不到石头。
            if (TeleportStoneMapCache.TryGetValue(map, out NPCObject cached) && cached != null)
                return cached;

            foreach (NPCObject npc in map.NPCs)
            {
                if (npc?.NPCInfo == null) continue;

                if (!IsTeleportStone(npc.NPCInfo)) continue;

                TeleportStoneMapCache[map] = npc;

                return npc;
            }

            return null;
        }

        /// <summary>
        /// 判断一个 NPC 是不是传送石：入口页的按钮目标页里，有指向别的地图的 <c>Teleport</c> 动作。
        /// <para>
        /// 引擎的传送实现在 <c>NPCObject.DoActions</c>：<c>NPCActionType.Teleport</c> 读
        /// <c>action.MapParameter1</c>（目标地图）与 <c>IntParameter1/2</c>（坐标，0,0 = 随机点）。
        /// 收费是同一页里的 <c>TakeGold</c> 动作 + <c>Gold</c> 检查，不是独立流程。
        /// </para>
        /// </summary>
        public static bool IsTeleportStone(NPCInfo npc)
        {
            if (npc == null) return false;

            if (TeleportStoneCache.TryGetValue(npc, out bool cached)) return cached;

            bool result = HasTeleportTarget(npc.EntryPage, 0);

            if (!result && npc.EntryPage?.Buttons != null)
            {
                foreach (NPCButton button in npc.EntryPage.Buttons)
                {
                    if (!HasTeleportTarget(button.DestinationPage, 0)) continue;

                    result = true;
                    break;
                }
            }

            TeleportStoneCache[npc] = result;

            return result;
        }

        /// <summary>
        /// 从按钮的目标页开始，沿 <see cref="NPCPage.SuccessPage"/> 链往下走（最多 6 层）。
        /// <para>
        /// **为什么必须串链**：引擎的 <c>NPCObject.NPCCall</c> 是「执行本页动作 → Say 为空就跳
        /// SuccessPage 继续」，所以动作可以挂在链上任意一页。
        /// </para>
        /// <para>
        /// 六合圣石的真实结构就是两段：
        /// <c>入口页 → 按钮「失乐园 10K」→ 页[TakeGold 10000] → SuccessPage「传送至失乐园」[Teleport]</c>。
        /// 只看按钮直达页会得出「这颗石头不会传送」——D5 里 30 个假人因此一次都没传送过，
        /// 全走 A* 逐格跨图，被沿途的怪打成活锁（死 441 / 杀 599）。
        /// </para>
        /// </summary>
        private static IEnumerable<NPCPage> PageChain(NPCPage start)
        {
            for (int guard = 0; start != null && guard < 6; guard++)
            {
                yield return start;

                start = start.SuccessPage;
            }
        }

        /// <summary>
        /// 这条页链里有没有「传送到 <paramref name="targetMapIndex"/>」的动作。
        /// <paramref name="targetMapIndex"/> = 0 表示只要求是一个传送动作。
        /// </summary>
        private static bool HasTeleportTarget(NPCPage start, int targetMapIndex)
        {
            if (start == null) return false;

            foreach (NPCPage page in PageChain(start))
            {
                if (page.Actions == null) continue;

                foreach (NPCAction action in page.Actions)
                {
                    if (action.ActionType != NPCActionType.Teleport) continue;
                    if (action.MapParameter1 == null) continue;

                    if (targetMapIndex > 0 && action.MapParameter1.Index != targetMapIndex) continue;

                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 按钮页链上的条件检查，假人当前等级/金币能不能过。
        /// <para>
        /// **为什么必须有**（2026-11-20 生产事故）：潘夜岛按钮是「潘夜岛 10K且等级25+」，
        /// 按钮页挂了 <c>NPCCheckType.Level = 25</c>；而 <c>MapInfo.MinimumLevel</c> 是 0。
        /// 假人选图只看地图门槛，于是 22~24 级也把潘夜岛当目标，按按钮被服务端
        /// <c>CheckPage</c> 静默拒绝（无日志），原地重按到 2 分钟超时 → 重选同一张图 → 死循环。
        /// </para>
        /// <para>
        /// 只判 <see cref="NPCCheckType.Level"/> 与 <see cref="NPCCheckType.Gold"/>：
        /// 这两类是「纯数值、假人能自证」的。职业/物品/武器/马等检查不判 ——
        /// 判不准会误杀「自由传送员」这类靠通行证的二级页，宁可交给传送失败冷却兜底。
        /// </para>
        /// </summary>
        private static bool PageChecksPass(NPCPage start, int level, long gold)
        {
            foreach (NPCPage page in PageChain(start))
            {
                if (page.Checks == null) continue;

                foreach (NPCCheck check in page.Checks)
                {
                    switch (check.CheckType)
                    {
                        case NPCCheckType.Level:
                            if (!CompareOperator(check.Operator, level, check.IntParameter1)) return false;
                            break;

                        case NPCCheckType.Gold:
                            if (!CompareOperator(check.Operator, gold, check.IntParameter1)) return false;
                            break;
                    }
                }
            }

            return true;
        }

        /// <summary>与服务端 <c>NPCObject.Compare</c> 同语义（那边是 private，这里复制一份）。</summary>
        private static bool CompareOperator(Operator op, long value, long threshold)
        {
            switch (op)
            {
                case Operator.Equal: return value == threshold;
                case Operator.NotEqual: return value != threshold;
                case Operator.LessThan: return value < threshold;
                case Operator.LessThanOrEqual: return value <= threshold;
                case Operator.GreaterThan: return value > threshold;
                case Operator.GreaterThanOrEqual: return value >= threshold;
                default: return false;
            }
        }

        /// <summary>
        /// 在传送石的入口页里找「通往 <paramref name="targetMapIndex"/> 的按钮」，返回 ButtonID；找不到返回 -1。
        /// <para>
        /// 只匹配**直达**按钮（按钮页 + 它的 SuccessPage 链里有指向目标图的 Teleport 动作）。
        /// 「自由传送员」这类二级页要先点一次父按钮再点子按钮，本版不处理 ——
        /// 高级图本来就有等级门槛，低级假人也去不了。
        /// </para>
        /// <para>
        /// <paramref name="level"/>=0 且 <paramref name="gold"/>=<see cref="long.MaxValue"/> 时不做条件过滤（旧行为）。
        /// </para>
        /// </summary>
        public static int FindTeleportButton(NPCInfo npc, int targetMapIndex, int level = 0, long gold = long.MaxValue)
        {
            if (npc?.EntryPage?.Buttons == null) return -1;
            if (targetMapIndex <= 0) return -1;

            foreach (NPCButton button in npc.EntryPage.Buttons)
            {
                if (!HasTeleportTarget(button.DestinationPage, targetMapIndex)) continue;
                if (level > 0 && !PageChecksPass(button.DestinationPage, level, gold)) continue;

                return button.ButtonID;
            }

            return -1;
        }

        /// <summary>
        /// 传送这颗石头的**最便宜一档**要多少钱（0 = 免费 / 未知）。
        /// 用来判断「钱够不够传送」，不够就走 A* 跨图。
        /// </summary>
        public static int CheapestTeleportCost(NPCInfo npc, int targetMapIndex, int level = 0, long gold = long.MaxValue)
        {
            if (npc?.EntryPage?.Buttons == null) return 0;
            foreach (NPCButton button in npc.EntryPage.Buttons)
            {
                NPCPage dest = button.DestinationPage;

                if (!HasTeleportTarget(dest, targetMapIndex)) continue;
                if (level > 0 && !PageChecksPass(dest, level, gold)) continue;

                // 收费（TakeGold）在按钮页，传送（Teleport）在 SuccessPage ——
                // 所以钱要沿整条链累加，不能只看按钮页。
                int cost = 0;

                foreach (NPCPage page in PageChain(dest))
                {
                    if (page.Actions == null) continue;

                    foreach (NPCAction action in page.Actions)
                        if (action.ActionType == NPCActionType.TakeGold && action.IntParameter1 > 0)
                            cost += action.IntParameter1;
                }

                return cost;
            }

            return 0;
        }

        #endregion

        #region 刷怪价值

        /// <summary>
        /// 这张图上有没有「自己这个等级能打」的刷怪区（只看数据，不加载地图、不判可达性）。
        /// <para>
        /// 用途：决定「本图没怪了要不要跨图」。跨图一趟 1~3 分钟，没有六合石的洞穴图
        /// 还得烧回城卷回主城再传，来回折返比留在本图等刷新更亏。
        /// 只有本图**确实没有**这个等级的怪，才值得走。
        /// </para>
        /// <para>
        /// 等级窗口与 <c>BotBrain.TryPickHuntPoint</c> / <c>TryTravelToHuntMap</c> 保持一致：
        /// 怪等级 ≤ 自己 +4（打得动）、≥ 自己 -8（还有经验价值）。
        /// </para>
        /// </summary>
        public static bool HasHuntValue(MapInfo map, int level, MirClass cls)
        {
            if (map == null) return false;

            // 城镇只当补给点（2026-11-20）：≥20 级在城镇里不算「有练级价值」，
            // 否则假人会在失乐园/比奇城打 10~16 级怪被怪群磨死（实测 24 级刺客）。
            if (level >= 20 && HasSafeZone(map)) return false;

            foreach (RespawnInfo region in SEnvir.RespawnInfoList.Binding)
            {
                if (region?.Region?.Map != map) continue;

                MonsterInfo monster = region.Monster;

                if (monster == null) continue;

                if (monster.Level > level + HuntLevelAboveFor(cls, level)) continue;
                if (monster.Level < level - 8) continue;

                return true;
            }

            return false;
        }

        #endregion

        #region 传送图（两跳规划）

        /// <summary>全服传送邻接表：出发图 → 能直达的地图索引集合。懒加载一次。</summary>
        private static Dictionary<MapInfo, HashSet<int>> _teleportGraph;

        /// <summary>地图索引 → <see cref="MapInfo"/>。懒加载一次。</summary>
        private static Dictionary<int, MapInfo> _mapInfoByIndex;

        /// <summary>「这张图没有直达按钮」时返回的空集合（避免每次 new）。</summary>
        private static readonly HashSet<int> EmptyTeleportTargets = new HashSet<int>();

        /// <summary>按索引取 <see cref="MapInfo"/>（找不到返回 null）。</summary>
        public static MapInfo GetMapInfo(int index)
        {
            if (index <= 0) return null;

            if (_mapInfoByIndex == null)
            {
                Dictionary<int, MapInfo> map = new Dictionary<int, MapInfo>();

                foreach (MapInfo info in SEnvir.MapInfoList.Binding)
                {
                    if (info == null) continue;

                    map[info.Index] = info;
                }

                // 空表说明数据还没加载完，别把空表缓存下来（否则整轮都以为全服没有地图）。
                if (map.Count == 0) return null;

                _mapInfoByIndex = map;
            }

            return _mapInfoByIndex.TryGetValue(index, out MapInfo found) ? found : null;
        }

        /// <summary>
        /// 从 <paramref name="from"/> 这张图的六合石出发，能**一跳直达**哪些地图（索引集合，可能为空）。
        /// <para>
        /// 只看 NPC 数据（<see cref="SEnvir.NPCInfoList"/>），不加载地图、不需要玩家站在那儿，
        /// 所以可以用来做「从 A 能不能经 B 到 C」的规划。
        /// </para>
        /// </summary>
        public static HashSet<int> TeleportTargetsFrom(MapInfo from)
        {
            if (from == null) return EmptyTeleportTargets;

            if (_teleportGraph == null)
            {
                Dictionary<MapInfo, HashSet<int>> graph = new Dictionary<MapInfo, HashSet<int>>();

                foreach (NPCInfo npc in SEnvir.NPCInfoList.Binding)
                {
                    MapInfo map = npc?.Region?.Map;

                    if (map == null) continue;
                    if (!IsTeleportStone(npc)) continue;

                    if (!graph.TryGetValue(map, out HashSet<int> targets))
                        graph[map] = targets = new HashSet<int>();

                    if (npc.EntryPage?.Buttons == null) continue;

                    foreach (NPCButton button in npc.EntryPage.Buttons)
                    {
                        foreach (NPCPage page in PageChain(button.DestinationPage))
                        {
                            if (page.Actions == null) continue;

                            foreach (NPCAction action in page.Actions)
                            {
                                if (action?.ActionType != NPCActionType.Teleport) continue;
                                if (action.MapParameter1 == null) continue;

                                targets.Add(action.MapParameter1.Index);
                            }
                        }
                    }
                }

                // 同 _stoneMaps：空表说明数据没加载完，别缓存。
                if (graph.Count == 0) return EmptyTeleportTargets;

                _teleportGraph = graph;
            }

            return _teleportGraph.TryGetValue(from, out HashSet<int> set) ? set : EmptyTeleportTargets;
        }

        /// <summary>
        /// <paramref name="from"/> 的六合石直达 <paramref name="target"/> 的最便宜票价（-1 = 没有直达）。
        /// 0 表示免费或未知（引擎里免费传送不带 TakeGold）。
        /// </summary>
        public static int CheapestTeleportCostFrom(MapInfo from, int target, int level = 0, long gold = long.MaxValue)
        {
            if (from == null || target <= 0) return -1;

            int best = -1;

            foreach (NPCInfo npc in SEnvir.NPCInfoList.Binding)
            {
                if (npc?.Region?.Map != from) continue;
                if (FindTeleportButton(npc, target, level, gold) < 0) continue;

                int cost = CheapestTeleportCost(npc, target, level, gold);

                if (best < 0 || cost < best) best = cost;
            }

            return best;
        }

        /// <summary>
        /// 两跳规划：<paramref name="from"/> 没有直达 <paramref name="target"/> 的按钮时，
        /// 找一个中转图 <paramref name="viaIndex"/>，使 from→via→target 两跳都成立。
        /// <para>
        /// **为什么需要**：本服的六合石按钮是「按城给」的，不是全连通。
        /// 实测沙漠土城只有「失乐园 / 沙巴克城 / 诺玛村庄」三个按钮，**没有潘夜村**；
        /// 而诺玛村落的石头能到潘夜村。没有两跳规划时，假人只能「烧一张回城卷回比奇城再传」——
        /// 白白多花一张卷 + 一次城内长途，还可能在路上被打死。
        /// </para>
        /// <para>
        /// 选路顺序：先挑「总票价最低」，同价再挑「目标图怪等级更贴近」的（由调用方决定）。
        /// 中转图不能是自己、也不能是目标图本身。
        /// </para>
        /// </summary>
        public static bool TryFindTwoHopRoute(MapInfo from, int target, out int viaIndex, int level = 0, long gold = long.MaxValue)
        {
            viaIndex = 0;

            if (from == null || target <= 0) return false;

            // 已经能直达就不用两跳。
            if (TeleportTargetsFrom(from).Contains(target)) return false;

            int bestCost = int.MaxValue;
            int bestVia = 0;

            foreach (int via in TeleportTargetsFrom(from))
            {
                if (via == target) continue;
                if (via == from.Index) continue;

                MapInfo viaInfo = GetMapInfo(via);

                if (viaInfo == null) continue;

                // 中转图本身得有石头，且能直达目标。
                if (!TeleportTargetsFrom(viaInfo).Contains(target)) continue;

                // 带等级过滤：按钮页有条件（如「等级25+」）过不了时返回 -1，这一跳直接作废。
                int cost1 = CheapestTeleportCostFrom(from, via, level, gold);
                int cost2 = CheapestTeleportCostFrom(viaInfo, target, level, gold);

                if (cost1 < 0 || cost2 < 0) continue;

                int total = cost1 + cost2;

                if (total >= bestCost) continue;

                bestCost = total;
                bestVia = via;
            }

            if (bestVia <= 0) return false;

            viaIndex = bestVia;

            return true;
        }

        #endregion

        #region 转生 / 特殊动作

        /// <summary>
        /// 这张地图上有没有六合圣石（只看 NPC 数据，不加载地图）。
        /// 挑练级图时优先挑有石头的 —— 传过去 1 秒，走 A* 过去要 1~3 分钟还容易被怪打死。
        /// </summary>
        public static bool HasTeleportStone(MapInfo info)
        {
            if (info == null) return false;

            if (_stoneMaps == null)
            {
                HashSet<MapInfo> set = new HashSet<MapInfo>();

                foreach (NPCInfo npc in SEnvir.NPCInfoList.Binding)
                {
                    if (npc?.Region?.Map == null) continue;
                    if (!IsTeleportStone(npc)) continue;

                    set.Add(npc.Region.Map);
                }

                _stoneMaps = set;
            }

            return _stoneMaps.Contains(info);
        }

        /// <summary>
        /// 找出「进哪个对话框能触发 <paramref name="type"/> 动作」的 NPC（全服唯一命中，带缓存）。
        /// 实测（mapq action:Rebirth）：全服只有 1 处 —— 市政厅[2] 的「管理员」，
        /// 路径是「入口页 按钮5 转生主页 → 按钮1 执行转生[Rebeath 动作]」。
        /// </summary>
        public static NPCInfo FindActionNpc(NPCActionType type)
        {
            if (ActionNpcCache.TryGetValue(type, out NPCInfo cached)) return cached;

            NPCInfo found = null;

            foreach (NPCInfo npc in SEnvir.NPCInfoList.Binding)
            {
                if (npc?.EntryPage == null) continue;

                if (FindButtonToward(npc.EntryPage, type) > 0 || PageHasAction(npc.EntryPage, type))
                {
                    found = npc;
                    break;
                }
            }

            ActionNpcCache[type] = found;

            return found;
        }

        /// <summary>这一页（含其 SuccessPage 链）里有没有该动作。</summary>
        public static bool PageHasAction(NPCPage page, NPCActionType type)
        {
            foreach (NPCPage p in PageChain(page))
            {
                if (p.Actions == null) continue;

                foreach (NPCAction action in p.Actions)
                    if (action?.ActionType == type)
                        return true;
            }

            return false;
        }

        /// <summary>
        /// 在当前页里找「点下去能走到带该动作的页」的按钮。返回 ButtonID，找不到返回 -1。
        /// 一次只走一层，调用方循环点，比一次性算整条路径更抗页面结构变化。
        /// </summary>
        public static int FindButtonToward(NPCPage page, NPCActionType type)
        {
            if (page?.Buttons == null) return -1;

            foreach (NPCButton button in page.Buttons)
            {
                if (button == null) continue;

                if (PageHasAction(button.DestinationPage, type))
                    return button.ButtonID;
            }

            // 再深一层（最多 3 层）：转生主页 → 执行转生 就是两层。
            foreach (NPCButton button in page.Buttons)
            {
                if (button?.DestinationPage?.Buttons == null) continue;

                foreach (NPCButton inner in button.DestinationPage.Buttons)
                    if (inner != null && PageHasAction(inner.DestinationPage, type))
                        return button.ButtonID;
            }

            return -1;
        }

        #endregion

        #region 传送（六合圣石）

        /// <summary>
        /// 在 <paramref name="map"/> 上找一颗**能直达 <paramref name="targetMapIndex"/>** 的六合石。
        /// <para>
        /// **为什么不能只取第一颗**：一个城里常常有好几颗石头，分工不同。
        /// 实测沙漠土城就有「荒漠土城内传送员」（只有「荒漠土城内城 1K」一个按钮，
        /// Teleport 指向沙漠土城自己）和「荒漠土城外传送员」（失乐园 10K / 自由传送员）。
        /// 取 map.NPCs 里第一颗会拿到**内传送员**，于是「去失乐园」永远判成「没有直达按钮」，
        /// 假人只能 A* 硬走 —— 2026-11-12 用诊断日志实测到的就是这一条。
        /// </para>
        /// </summary>
        public static NPCObject FindTeleportStoneFor(Map map, int targetMapIndex, int level = 0, long gold = long.MaxValue)
        {
            if (map?.NPCs == null) return null;
            if (targetMapIndex <= 0) return null;

            foreach (NPCObject npc in map.NPCs)
            {
                if (npc?.NPCInfo == null) continue;
                if (!IsTeleportStone(npc.NPCInfo)) continue;
                if (FindTeleportButton(npc.NPCInfo, targetMapIndex, level, gold) < 0) continue;

                return npc;
            }

            return null;
        }

        #endregion

        /// <summary>
        /// 判断一个 NPC 是不是药店：入口页、或入口页一层的按钮目标页里，有恢复生命/魔法的消耗品。
        /// 实测 12 个药店都是「入口页 → 按钮(1) → 基础药品买卖－城堡」，所以最多看一层。
        /// </summary>
        public static bool IsPharmacy(NPCInfo npc)
        {
            if (npc == null) return false;

            if (PharmacyCache.TryGetValue(npc, out bool cached)) return cached;

            bool result = SellsPotion(npc.EntryPage);

            if (!result && npc.EntryPage?.Buttons != null)
            {
                foreach (NPCButton button in npc.EntryPage.Buttons)
                {
                    if (!SellsPotion(button.DestinationPage)) continue;

                    result = true;
                    break;
                }
            }

            PharmacyCache[npc] = result;

            return result;
        }

        private static bool SellsPotion(NPCPage page)
        {
            if (page?.Goods == null) return false;

            foreach (NPCGood good in page.Goods)
            {
                if (good?.Item == null) continue;
                if (good.Item.ItemType != ItemType.Consumable) continue;

                if (good.Item.Stats[Stat.Health] > 0 || good.Item.Stats[Stat.Mana] > 0) return true;
            }

            return false;
        }

        /// <summary>把 NPC 页里「能进买卖页」的按钮号找出来（实测固定是 1，但不写死）。</summary>
        public static int FindShopButton(NPCPage page)
        {
            if (page?.Buttons == null) return -1;

            foreach (NPCButton button in page.Buttons)
            {
                if (!SellsPotion(button.DestinationPage)) continue;

                return button.ButtonID;
            }

            return -1;
        }

        #endregion

        #region 挖取（Harvest）

        /// <summary>
        /// 找一具「可以挖」的尸体。
        /// <para>
        /// **关键机制**：鸡、猪、牛这类怪（<c>MonsterInfo.AI</c> = 1/2/3）的掉落
        /// **不会直接掉在地上**，而是留在尸体里 —— 引擎的 <c>Drop</c> 里有
        /// <c>if (!NeedHarvest) return;</c>，需挖的怪只把掉落记进
        /// <c>Drops[账号]</c>。玩家必须走过去对尸体发 <c>C.Harvest</c> 才能拿到。
        /// </para>
        /// <para>
        /// 所以假人光靠捡地上掉落物是拿不到鸡猪牛身上的东西的 ——
        /// 必须补上挖取，否则假人的背包永远是空的、卖货与换装两条链路都是死的。
        /// </para>
        /// </summary>
        public static MonsterObject FindHarvestableCorpse(PlayerObject player, int radius)
            => FindHarvestableCorpse(player, radius, null);

        /// <summary>
        /// 找最近的**金币**掉落（2026-11-18 用户现场：地上有金币没捡）。
        /// <para>
        /// 单独一条通道的原因：金币不占格、不占重，值得比普通掉落多跑几格；
        /// 而普通掉落仍按 <c>LootRadius</c> 筛，不能因为金币把垃圾也一起拉进捡取范围。
        /// 归属校验与普通掉落一致（别人的金币引擎会拦）。
        /// </para>
        /// </summary>
        public static ItemObject FindNearestCurrency(PlayerObject player, int radius)
        {
            Map map = player?.CurrentMap;

            if (map == null) return null;

            ItemObject best = null;
            int bestDistance = int.MaxValue;

            foreach (MapObject ob in map.Objects)
            {
                if (!(ob is ItemObject item)) continue;
                if (item.Node == null) continue;
                if (item.Item?.Info == null) continue;
                if (item.Item.Info.ItemType != ItemType.Currency) continue;

                int distance = BotNavigator.Distance(player.CurrentLocation, item.CurrentLocation);

                if (distance > radius || distance >= bestDistance) continue;

                if (!item.CanPickUpItem(player)) continue;

                best = item;
                bestDistance = distance;
            }

            return best;
        }

        /// <summary>
        /// 找一具可挖的尸体，跳过 <paramref name="exclude"/>（2026-11-18）。
        /// <para>
        /// 为什么要能排除：实测每 40 分钟出现 7791 次「走不到尸体（3~5 格）」——
        /// 假人每 0.3 秒重进一次挖取态、试 20 帧走不到、收尾，下一帧又选中<b>同一具</b>，
        /// 表现就是站在尸体旁发呆/来回蹭。排除 60 秒后它会去挖别的、或者干脆去打怪。
        /// </para>
        /// </summary>
        public static MonsterObject FindHarvestableCorpse(PlayerObject player, int radius, MonsterObject exclude)
        {
            Map map = player?.CurrentMap;

            if (map == null) return null;

            MonsterObject best = null;
            int bestDistance = int.MaxValue;

            foreach (MapObject ob in map.Objects)
            {
                if (!(ob is MonsterObject monster)) continue;
                if (monster == exclude) continue;

                // 必须是「需挖取」的怪，且身上还挂着属于这个账号的掉落。
                if (!monster.NeedHarvest) continue;
                if (monster.Drops == null) continue;

                if (!monster.Drops.TryGetValue(player.Character?.Account, out List<UserItem> items)) continue;
                if (items == null || items.Count == 0) continue;

                int distance = BotNavigator.Distance(player.CurrentLocation, monster.CurrentLocation);

                if (distance > radius || distance >= bestDistance) continue;

                best = monster;
                bestDistance = distance;
            }

            return best;
        }

        #endregion

        #region 杂货商（回城卷卖家）

        /// <summary>
        /// 「这个 NPC 卖不卖回城卷」的缓存。按 NPCInfo 引用做 key（Index 在建号前可能是 0）。
        /// 12 个杂货商是静态数据，一次扫描终身有效。
        /// </summary>
        private static readonly Dictionary<NPCInfo, bool> ScrollShopCache = new Dictionary<NPCInfo, bool>();

        /// <summary>
        /// 在当前地图上找卖回城卷的 NPC（杂货商）。
        /// <para>
        /// ⚠ **杂货商与药店不是同一个 NPC** —— 实测 12 个主城里：
        /// 药店（大卫 / 海莉 / 凯茜…）只卖药，杂货商（伦纳德 / 科里 / 赛文…）只卖卷轴火把这类，
        /// 只有炼狱岛的拉瓦尔两个都有。所以「买药」和「买回城卷」要分别跑一趟。
        /// </para>
        /// </summary>
        public static NPCObject FindScrollShop(Map map)
        {
            if (map?.NPCs == null) return null;

            foreach (NPCObject npc in map.NPCs)
            {
                if (npc?.NPCInfo == null) continue;

                if (IsScrollShop(npc.NPCInfo)) return npc;
            }

            return null;
        }

        /// <summary>
        /// 判断一个 NPC 是不是杂货商：入口页、或入口页一层按钮的目标页里，有回城卷（Shape == 2）。
        /// </summary>
        public static bool IsScrollShop(NPCInfo npc)
        {
            if (npc == null) return false;

            if (ScrollShopCache.TryGetValue(npc, out bool cached)) return cached;

            bool result = SellsTownScroll(npc.EntryPage);

            if (!result && npc.EntryPage?.Buttons != null)
            {
                foreach (NPCButton button in npc.EntryPage.Buttons)
                {
                    if (!SellsTownScroll(button.DestinationPage)) continue;

                    result = true;
                    break;
                }
            }

            ScrollShopCache[npc] = result;

            return result;
        }

        private static bool SellsTownScroll(NPCPage page)
        {
            if (page?.Goods == null) return false;

            foreach (NPCGood good in page.Goods)
            {
                if (good?.Item == null) continue;
                if (!BotActions.IsTownScroll(good.Item)) continue;

                return true;
            }

            return false;
        }

        /// <summary>
        /// 在 NPC 的入口页里找出「通往卖回城卷的买卖页」的按钮号。
        /// 返回 -1 表示这个 NPC 不卖回城卷。
        /// </summary>
        public static int FindScrollButton(NPCInfo npc)
        {
            if (npc?.EntryPage?.Buttons == null) return -1;

            foreach (NPCButton button in npc.EntryPage.Buttons)
            {
                if (!SellsTownScroll(button.DestinationPage)) continue;

                return button.ButtonID;
            }

            return -1;
        }

        /// <summary>
        /// 在 NPC 的入口页里找出「通往卖 <paramref name="itemType"/> 这类东西的买卖页」的按钮号。
        /// 返回 -1 表示这个 NPC 不卖这类东西。
        /// <para>
        /// 与 <see cref="FindScrollButton"/> 同一套思路，只是判据从「回城卷」换成任意类型 ——
        /// 护身符 / 毒药粉和回城卷是同一个杂货商卖的，通常也在同一个买卖页里。
        /// </para>
        /// </summary>
        public static int FindGoodsButton(NPCInfo npc, ItemType itemType)
        {
            if (npc?.EntryPage?.Buttons == null) return -1;

            foreach (NPCButton button in npc.EntryPage.Buttons)
            {
                if (!SellsType(button.DestinationPage, itemType)) continue;

                return button.ButtonID;
            }

            return -1;
        }

        private static bool SellsType(NPCPage page, ItemType itemType)
        {
            if (page?.Goods == null) return false;

            foreach (NPCGood good in page.Goods)
            {
                if (good?.Item == null) continue;
                if (good.Item.ItemType != itemType) continue;

                return true;
            }

            return false;
        }

        #endregion

        #region 商店与修理铺

        /// <summary>
        /// 「这个 NPC 收不收这类东西 / 修不修装备」的缓存。
        /// 按 NPCInfo 引用做 key（Index 在建号前可能是 0）。125 个 NPC 是静态数据，缓存终身有效。
        /// </summary>
        private static readonly Dictionary<NPCInfo, HashSet<ItemType>> TraderCache = new Dictionary<NPCInfo, HashSet<ItemType>>();
        private static readonly Dictionary<NPCInfo, bool> RepairCache = new Dictionary<NPCInfo, bool>();

        /// <summary>修理页收哪些类型（武器店 / 首饰店 / 服装店各不同，见 <see cref="FindRepairShop"/>）。</summary>
        private static readonly Dictionary<NPCInfo, HashSet<ItemType>> RepairTypeCache = new Dictionary<NPCInfo, HashSet<ItemType>>();

        /// <summary>
        /// 在当前地图上找收 <paramref name="itemType"/> 这类东西的商人。
        /// <para>
        /// P1-2 卖货用。关键点：**每个商店只收自己那几类东西** ——
        /// 实测「姜先生」只收 Weapon/Ore、「艾米」只收 Necklace/Bracelet/Ring、
        /// 「琳达」只收 Armour/Helmet/Shoes、「伦纳德」只收 Torch/Poison/Amulet/Scroll/DarkStone。
        /// 卖错地方引擎会静默拒绝（<c>NPCPage.Types.Any(x => x.ItemType == item.Info.ItemType)</c>），
        /// 所以必须按类型找对应商店。
        /// </para>
        /// </summary>
        public static NPCObject FindTrader(Map map, ItemType itemType)
        {
            if (map?.NPCs == null) return null;

            foreach (NPCObject npc in map.NPCs)
            {
                if (npc?.NPCInfo == null) continue;

                if (AcceptsType(npc.NPCInfo, itemType)) return npc;
            }

            return null;
        }

        /// <summary>
        /// 在当前地图上找修理铺。
        /// <para>
        /// <b>必须按类型找</b>：修理铺分三家 —— 武器店收 <c>Weapon,Shield</c>、
        /// 首饰店收 <c>Ring,Bracelet,Necklace</c>、服装店收 <c>Armour,Helmet,Shoes,Shield</c>
        /// （<c>npcq --repair</c> 实测 34 个带修理页的 NPC）。
        /// 原来只挑「第一个带修理页的 NPC」，而 <c>map.NPCs</c> 里武器店通常排在前面，
        /// 于是 <see cref="BotBrain"/> 的 <c>BuildRepairLinks</c> 按页收类型一过滤，
        /// 衣服 / 首饰全被丢掉 → 报「没有要修的装备」→ 10 分钟冷却 → **永远修不到**。
        /// 实测（2026-11-12）<c>老酒坛</c> 衣服 0%、<c>半盏茶</c> 10%、<c>落花生</c> 武器 12%。
        /// </para>
        /// <para><paramref name="itemType"/> 传 <c>Nothing</c> 时退化成「随便找一家」，只用于诊断。</para>
        /// </summary>
        public static NPCObject FindRepairShop(Map map, ItemType itemType = ItemType.Nothing)
        {
            if (map?.NPCs == null) return null;

            NPCObject fallback = null;

            foreach (NPCObject npc in map.NPCs)
            {
                if (npc?.NPCInfo == null) continue;
                if (!HasRepairPage(npc.NPCInfo)) continue;

                if (itemType == ItemType.Nothing) return npc;

                if (RepairAcceptsType(npc.NPCInfo, itemType)) return npc;

                if (fallback == null) fallback = npc;
            }

            // 这家图没有对口的铺子 —— 返回任意一家，让上层自己判断「修不了」，
            // 总比返回 null 让调用方误以为「这张图没有修理铺」好排查。
            return fallback;
        }

        /// <summary>
        /// 这个 NPC 的修理页收不收这类装备。
        /// <para>修理页既可能就在入口页上，也可能是入口页某个按钮的目标页，两处都要看。</para>
        /// </summary>
        public static bool RepairAcceptsType(NPCInfo npc, ItemType itemType)
        {
            if (npc == null) return false;

            if (!RepairTypeCache.TryGetValue(npc, out HashSet<ItemType> types))
            {
                types = CollectRepairTypes(npc);
                RepairTypeCache[npc] = types;
            }

            return types.Contains(itemType);
        }

        /// <summary>这个 NPC 的修理页收哪些类型（入口页 + 一层按钮的目标页）。</summary>
        private static HashSet<ItemType> CollectRepairTypes(NPCInfo npc)
        {
            HashSet<ItemType> types = new HashSet<ItemType>();

            // P26（2026-11-28）：**递归遍历整棵对话树**（深度上限 30，防环），
            // 与 tools/npcq --repair 同口径。原来只看入口页 + 一层按钮，漏掉深层修理页。
            HashSet<NPCPage> seen = new HashSet<NPCPage>();

            void Walk(NPCPage page, int depth)
            {
                if (page == null || depth > 30 || !seen.Add(page)) return;

                if (page.DialogType == NPCDialogType.Repair && page.Types != null)
                {
                    foreach (NPCType type in page.Types)
                    {
                        if (type == null) continue;

                        types.Add(type.ItemType);
                    }
                }

                if (page.SuccessPage != null && page.SuccessPage != page)
                    Walk(page.SuccessPage, depth + 1);

                if (page.Buttons != null)
                {
                    foreach (NPCButton button in page.Buttons)
                    {
                        NPCPage destination = button?.DestinationPage;

                        if (destination == null || destination == page) continue;

                        Walk(destination, depth + 1);
                    }
                }

                if (page.Checks != null)
                {
                    foreach (NPCCheck check in page.Checks)
                    {
                        NPCPage next = check?.Page;

                        if (next == null || next == page) continue;

                        Walk(next, depth + 1);
                    }
                }
            }

            Walk(npc.EntryPage, 0);

            return types;
        }

        /// <summary>类型 → 「哪些地图上有收这一类的修理铺」。懒加载一次。</summary>
        private static Dictionary<ItemType, List<MapInfo>> _repairMapsByType;

        /// <summary>「哪些地图上有药店」。懒加载一次（按地图 Index 排序，保证结果稳定）。</summary>
        private static List<MapInfo> _pharmacyMaps;

        /// <summary>「地图 → 补给能力评分」。懒加载一次（D9，见 <see cref="GetMapSupplyLevel"/>）。</summary>
        private static Dictionary<MapInfo, int> _supplyLevelMaps;

        /// <summary>
        /// 全服范围内，哪些地图上有**药店**（补给目的地的候选集）。
        /// <para>
        /// <b>为什么需要它</b>：补给原先只会回「绑定点主城」，而绑定点是两回事 ——
        /// 它由「序号取模」分配，还会随「走进任意安全区」漂移（引擎 <c>UpdateBindPoint</c>）。
        /// 于是在比奇城边打怪的假人可能绑在潘夜村，断药后要横跨两张图去补给，
        /// 规划失败就干等 60 秒（2026-11-13 用户实测报的现象）。
        /// 有了这张表就能挑「**走得到的、跳数最少的**有药店的城」。
        /// </para>
        /// <para>
        /// 只读 NPC 数据里的 <c>Region.Map</c>，**不加载地图**（同 <see cref="RepairMapsFor"/>）。
        /// </para>
        /// </summary>
        public static List<MapInfo> PharmacyMaps()
        {
            if (_pharmacyMaps == null)
            {
                List<MapInfo> maps = new List<MapInfo>();

                foreach (NPCInfo npc in SEnvir.NPCInfoList.Binding)
                {
                    MapInfo map = npc?.Region?.Map;

                    if (map == null) continue;
                    if (!IsPharmacy(npc)) continue;
                    if (maps.Contains(map)) continue;

                    maps.Add(map);
                }

                // 空表说明数据还没加载完，别缓存（同 GetMapInfo）。
                if (maps.Count == 0) return maps;

                maps.Sort((a, b) => a.Index.CompareTo(b.Index));

                _pharmacyMaps = maps;
            }

            return _pharmacyMaps;
        }

        /// <summary>这张图上有药店吗（不加载地图，只查 NPC 数据）。</summary>
        public static bool HasPharmacy(MapInfo map)
        {
            if (map == null) return false;

            return PharmacyMaps().Contains(map);
        }

        /// <summary>
        /// 地图补给能力评分（D9，2026-11-16）：选图排序用，优先补给齐全的图/主城周边，
        /// 减少「练级图没补给 → 回城 → 再跨图」的来回。
        /// <para>
        /// 评分口径：药店（红蓝药）2 分 + 杂货商（回城卷/弹药）2 分 + 修理铺 1 分，满分 5。
        /// 药店与杂货商是核心补给（没药打不了、没卷回不来），修理铺次要，故权重低。
        /// </para>
        /// <para>
        /// 只读 NPC 数据（<see cref="SEnvir.NPCInfoList"/>）里的 <c>Region.Map</c>，
        /// **不加载地图**，与 <see cref="PharmacyMaps"/> 同模式，懒加载一次后终身有效。
        /// </para>
        /// </summary>
        public static int GetMapSupplyLevel(MapInfo map)
        {
            if (map == null) return 0;

            if (_supplyLevelMaps == null)
            {
                Dictionary<MapInfo, int> index = new Dictionary<MapInfo, int>();

                foreach (NPCInfo npc in SEnvir.NPCInfoList.Binding)
                {
                    MapInfo npcMap = npc?.Region?.Map;

                    if (npcMap == null) continue;

                    if (!index.TryGetValue(npcMap, out int level)) level = 0;

                    if (IsPharmacy(npc)) level += 2;       // 药店：红蓝药
                    if (IsScrollShop(npc)) level += 2;     // 杂货商：回城卷/弹药
                    if (HasRepairPage(npc)) level += 1;    // 修理铺：耐久

                    index[npcMap] = level;
                }

                // 空表说明数据还没加载完，别缓存（同 PharmacyMaps）。
                if (index.Count == 0) return 0;

                _supplyLevelMaps = index;
            }

            return _supplyLevelMaps.TryGetValue(map, out int cachedLevel) ? cachedLevel : 0;
        }

        /// <summary>
        /// 全服范围内，哪些地图上有**收这一类装备**的修理铺。
        /// <para>
        /// <b>为什么不能只看当前图 / 绑定主城</b>：修理铺按店铺分家，而小村子往往缺一家 ——
        /// <c>npcq --repair</c> 实测潘夜村(2) 只有武器店（金先生）和首饰店（达科塔），
        /// **没有服装店**；假人老家正好是潘夜村，于是「衣服耐久见底」永远找不到铺子，
        /// 只能一遍遍 10 分钟冷却（实测 <c>老酒坛</c> 衣服 0%、<c>半盏茶</c> 10%）。
        /// </para>
        /// <para>
        /// 只读 NPC 数据（<see cref="SEnvir.NPCInfoList"/>）里的 <c>Region.Map</c>，
        /// **不加载地图**，所以不会把几十张图实例化进内存。
        /// </para>
        /// </summary>
        public static List<MapInfo> RepairMapsFor(ItemType itemType)
        {
            if (_repairMapsByType == null)
            {
                Dictionary<ItemType, List<MapInfo>> index = new Dictionary<ItemType, List<MapInfo>>();

                foreach (NPCInfo npc in SEnvir.NPCInfoList.Binding)
                {
                    if (npc?.Region?.Map == null) continue;
                    if (!HasRepairPage(npc)) continue;

                    foreach (ItemType accepted in CollectRepairTypes(npc))
                    {
                        if (!index.TryGetValue(accepted, out List<MapInfo> maps))
                            index[accepted] = maps = new List<MapInfo>();

                        if (!maps.Contains(npc.Region.Map)) maps.Add(npc.Region.Map);
                    }
                }

                // 空表说明数据还没加载完，别缓存（同 GetMapInfo）。
                if (index.Count == 0) return new List<MapInfo>();

                _repairMapsByType = index;
            }

            return _repairMapsByType.TryGetValue(itemType, out List<MapInfo> found) ? found : new List<MapInfo>();
        }

        /// <summary>
        /// **所有**有修理页的 NPC 所在的地图（P26，2026-11-28）。
        /// <para>
        /// 兜底用：全服只有 4 个 <c>Repair</c> 页，而且它们的 <c>Types</c> 里可能没标全
        ///（实测 `RepairMapsFor(Weapon)` 返回空 → 武器永远修不了 → 组队修理 3 轮全空跑）。
        /// 引擎的修理页本身并不按类型限制，所以类型找不到时退到这份全量表。
        /// </para>
        /// </summary>
        private static Dictionary<ItemType, List<MapInfo>> _traderMapsByType;

        /// <summary>
        /// 全服**收这一类**的收购商所在地图（P68，2026-11-30）。
        /// <para>
        /// 兜底用：卖货时「当前图 → 主城 → 练级白名单」三级都找不到收购商就会
        /// `没有任何地图收 武器，放弃这趟卖货`（昨夜 172 次，其中武器 82 次）。
        /// 这里按 NPC 数据扫一遍（不加载地图），退到「任意一张有收购商的地图」。
        /// </para>
        /// </summary>
        public static List<MapInfo> TraderMapsFor(ItemType itemType)
        {
            if (_traderMapsByType == null)
            {
                Dictionary<ItemType, List<MapInfo>> index = new Dictionary<ItemType, List<MapInfo>>();

                foreach (NPCInfo npc in SEnvir.NPCInfoList.Binding)
                {
                    MapInfo map = npc?.Region?.Map;

                    if (map == null) continue;

                    foreach (ItemType accepted in Enum.GetValues(typeof(ItemType)))
                    {
                        if (!AcceptsType(npc, accepted)) continue;

                        if (!index.TryGetValue(accepted, out List<MapInfo> maps))
                            index[accepted] = maps = new List<MapInfo>();

                        if (!maps.Contains(map)) maps.Add(map);
                    }
                }

                if (index.Count == 0) return new List<MapInfo>();

                _traderMapsByType = index;
            }

            return _traderMapsByType.TryGetValue(itemType, out List<MapInfo> found) ? found : new List<MapInfo>();
        }

        public static List<MapInfo> AllRepairMaps()
        {
            if (_allRepairMaps != null) return _allRepairMaps;

            List<MapInfo> maps = new List<MapInfo>();

            foreach (NPCInfo npc in SEnvir.NPCInfoList.Binding)
            {
                MapInfo map = npc?.Region?.Map;

                if (map == null) continue;
                if (!HasRepairPage(npc)) continue;
                if (maps.Contains(map)) continue;

                maps.Add(map);
            }

            if (maps.Count == 0) return maps;   // 数据没加载完，不缓存

            maps.Sort((a, b) => a.Index.CompareTo(b.Index));

            _allRepairMaps = maps;

            return maps;
        }

        private static List<MapInfo> _allRepairMaps;

        /// <summary>这个 NPC 收不收这类东西（查它入口页一层按钮的目标页）。</summary>
        public static bool AcceptsType(NPCInfo npc, ItemType itemType)
        {
            if (npc == null) return false;

            if (!TraderCache.TryGetValue(npc, out HashSet<ItemType> types))
            {
                types = CollectAcceptedTypes(npc);
                TraderCache[npc] = types;
            }

            return types.Contains(itemType);
        }

        /// <summary>这个 NPC 有没有修理页。</summary>
        public static bool HasRepairPage(NPCInfo npc)
        {
            if (npc == null) return false;

            if (RepairCache.TryGetValue(npc, out bool cached)) return cached;

            // P26（2026-11-28 实测）：**必须递归**。原来只看「入口页 + 一层按钮」，
            // 而武器店的修理页在更深层（入口页 → 服务页 → 修理页）→ 判 false →
            // `RepairMapsFor(Weapon)` 返回空 → 组队修理三轮全在「没有任何地图收 武器」空跑。
            bool result = CollectRepairTypes(npc).Count > 0;

            RepairCache[npc] = result;

            return result;
        }

        /// <summary>在当前页里找修理页（当前页本身就是修理页时返回它）。</summary>
        public static NPCPage FindRepairPage(NPCPage page)
        {
            if (page == null) return null;

            if (page.DialogType == NPCDialogType.Repair) return page;

            return null;
        }

        private static bool HasRepairButton(NPCPage page)
        {
            if (page?.Buttons == null) return false;

            foreach (NPCButton button in page.Buttons)
            {
                if (button.DestinationPage?.DialogType == NPCDialogType.Repair) return true;
            }

            return false;
        }

        /// <summary>找出这个 NPC 的所有买卖页收货类型（入口页 + 一层按钮的目标页）。</summary>
        private static HashSet<ItemType> CollectAcceptedTypes(NPCInfo npc)
        {
            HashSet<ItemType> types = new HashSet<ItemType>();

            void Collect(NPCPage page)
            {
                if (page == null) return;

                if (page.DialogType == NPCDialogType.BuySell && page.Types != null)
                {
                    foreach (NPCType type in page.Types)
                    {
                        if (type?.ItemType == null) continue;

                        types.Add(type.ItemType);
                    }
                }
            }

            Collect(npc.EntryPage);

            if (npc.EntryPage?.Buttons != null)
            {
                foreach (NPCButton button in npc.EntryPage.Buttons)
                    Collect(button.DestinationPage);
            }

            return types;
        }

        /// <summary>
        /// 在 NPC 的入口页里找出「通往收 <paramref name="itemType"/> 的买卖页」的按钮号。
        /// 返回 -1 表示这个 NPC 不收这类东西。
        /// </summary>
        public static int FindTradeButton(NPCInfo npc, ItemType itemType)
        {
            if (npc?.EntryPage?.Buttons == null) return -1;

            foreach (NPCButton button in npc.EntryPage.Buttons)
            {
                NPCPage target = button.DestinationPage;

                if (target?.DialogType != NPCDialogType.BuySell) continue;
                if (target.Types == null) continue;

                foreach (NPCType type in target.Types)
                {
                    if (type?.ItemType != itemType) continue;

                    return button.ButtonID;
                }
            }

            return -1;
        }

        /// <summary>在 NPC 的入口页里找出「通往修理页」的按钮号，返回 -1 表示没有。</summary>
        public static int FindRepairButton(NPCInfo npc)
        {
            if (npc?.EntryPage?.Buttons == null) return -1;

            foreach (NPCButton button in npc.EntryPage.Buttons)
            {
                if (button.DestinationPage?.DialogType == NPCDialogType.Repair) return button.ButtonID;
            }

            return -1;
        }

        /// <summary>
        /// 负载负权重（D5，2026-11-16）：候选刷怪点的负载分 —— 该点/该区域当前假人越多分越高，
        /// 选点排序时按<b>升序</b>排（负载轻的优先），后来者自动避开人满的点和区域，避免群体挤同一点。
        /// <para>
        /// 点级 + 区域级双层：
        /// ① 点级：候选点周围 <paramref name="pointRadius"/> 格内的假人数；
        /// ② 区域级：候选点所属刷怪区（<paramref name="regionBox"/>）内的假人数，
        /// 点级已计入的不重复计，避免同一假人被算两次。
        /// </para>
        /// <para>
        /// 纯函数：不碰引擎状态，只按传入的假人位置列表计算，便于单测钉死。
        /// </para>
        /// </summary>
        /// <param name="candidate">候选刷怪点。</param>
        /// <param name="botLocations">本图其他假人的位置（不含自己）；null/空 → 负载 0。</param>
        /// <param name="pointRadius">点级统计半径（格）。</param>
        /// <param name="regionBox">候选点所属刷怪区的包围盒；null → 不做区域级统计。</param>
        public static int HuntLoadWeight(Point candidate, List<Point> botLocations, int pointRadius, HuntRegionBox? regionBox)
        {
            if (botLocations == null || botLocations.Count == 0) return 0;

            int weight = 0;

            foreach (Point bot in botLocations)
            {
                // 点级：候选点周围半径内的假人直接计入。
                if (BotNavigator.Distance(candidate, bot) <= pointRadius)
                {
                    weight++;
                    continue;
                }

                // 区域级：候选点所属刷怪区内的假人（点级已计的跳过）。
                if (regionBox == null) continue;

                HuntRegionBox box = regionBox.Value;

                if (bot.X >= box.MinX && bot.X <= box.MaxX
                    && bot.Y >= box.MinY && bot.Y <= box.MaxY)
                    weight++;
            }

            return weight;
        }

        /// <summary>刷怪区包围盒（区域级负载统计用，避免依赖 System.Drawing.Rect）。</summary>
        public readonly struct HuntRegionBox
        {
            public int MinX { get; }
            public int MaxX { get; }
            public int MinY { get; }
            public int MaxY { get; }

            public HuntRegionBox(int minX, int maxX, int minY, int maxY)
            {
                MinX = minX;
                MaxX = maxX;
                MinY = minY;
                MaxY = maxY;
            }
        }

        #endregion
    }
}
