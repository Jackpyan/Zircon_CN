using Library;
using Library.SystemModels;
using Server.Envir;
using Server.DBModels;
using Server.Models;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Server.Bots
{
    /// <summary>
    /// 按「职业 + 等级」给假人补一整套装备（2026-11-29 用户方案 B）。
    /// <para>
    /// 背景：假人 33~36 级仍戴着「耐久上限 14」的 1 级首饰/鞋子，耐久掉到 0 后
    /// 引擎判定已损坏、修理铺不收（不可逆），于是永久 0%。
    /// </para>
    /// <para>
    /// 关键设计（用户定案）：
    /// <list type="bullet">
    /// <item>装备写 <c>Equipment[slot]</c>，**不占背包**，背包满不影响；</item>
    /// <item>负重检查用 <c>Stat.HandWeight</c>（武器/盾/火把）与 <c>Stat.WearWeight</c>（其余），
    /// 不是背包负重；</item>
    /// <item>候选池 = 分数 ≥ 最高分 × **85%** 的装备，池内**随机**（不千篇一律），只取适合职业/性别的；</item>
    /// <item>覆盖规则：空槽 / 耐久 0 / **当前评分 &lt; 候选评分 × 30%** 才换；</item>
    /// <item>法师/道士等穿不上盾的槽位自动跳过。</item>
    /// </list>
    /// </para>
    /// </summary>
    public static class BotGearService
    {
        /// <summary>补装槽位（手镯/戒指各两个槽）。</summary>
        private static readonly EquipmentSlot[] Slots =
        [
            EquipmentSlot.Weapon,
            EquipmentSlot.Armour,
            EquipmentSlot.Helmet,
            EquipmentSlot.Necklace,
            EquipmentSlot.BraceletL,
            EquipmentSlot.BraceletR,
            EquipmentSlot.RingL,
            EquipmentSlot.RingR,
            EquipmentSlot.Shoes,
            EquipmentSlot.Shield,
        ];

        /// <summary>候选池下限：最高分的 85%（用户定案）。</summary>
        private const int PoolPercent = 85;

        /// <summary>覆盖阈值：当前评分低于候选的 30% 才换（用户定案）。</summary>
        private const int ReplacePercent = 30;

        /// <summary>
        /// 等级下限窗口（方案 C，2026-11-29 用户定案）：只考虑「等级 ≥ 角色等级 − 10」的装备。
        /// <para>
        /// 现场：33 级假人全员穿 `活力项链(Lv17, 597分)` / `活力护腕(Lv17, 557分)` ——
        /// 活力系列属性是同级散装的 4 倍，把 85% 候选池挤成唯一解，全员雷同。
        /// 排除低 16 级的套装后，唤灵系列(Lv30)成为该段最优，同段内还有陨石/教主等可选。
        /// </para>
        /// </summary>
        private const int LevelWindow = 10;

        /// <summary>候选池最少件数（方案 C）：不足就取前 N 名，保证不雷同。</summary>
        private const int MinPoolSize = 3;

        public sealed record GearResult(int Changed, int Skipped, List<string> Details);

        /// <summary>单个假人的补装备报告（后台弹窗按这个结构渲染）。</summary>
        public sealed record BotGearReport(string Name, int Level, string Class, IReadOnlyList<string> Changes);

        /// <summary>整批补装备的汇总（后台弹窗用）。</summary>
        public sealed record GearBatchResult(int Bots, int Changed, IReadOnlyList<BotGearReport> Reports);

        /// <summary>
        /// 给一个在线假人补装备。<paramref name="dryRun"/> = true 时只算不改。
        /// </summary>
        public static GearResult ApplyToPlayer(PlayerObject player, bool dryRun)
        {
            List<string> details = new List<string>();

            if (player?.Character == null) return new GearResult(0, 0, details);

            int changed = 0;
            int skipped = 0;

            foreach (EquipmentSlot slot in Slots)
            {
                List<ItemInfo> candidates = BuildCandidates(player, slot);

                if (candidates.Count == 0)
                {
                    skipped++;
                    continue;
                }

                ItemInfo pick = Choose(player, slot, candidates);

                if (pick == null)
                {
                    skipped++;
                    details.Add($"{SlotText(slot)}：全部超重或穿不上，已跳过");
                    continue;
                }

                UserItem current = player.Equipment[(int)slot];

                if (current?.Info != null)
                {
                    bool broken = current.CurrentDurability <= 0;

                    // 用户定案：当前评分 ≥ 候选 × 30% 就不换（不抢假人自己捡的好装备）。
                    if (!broken && Score(current.Info) >= Score(pick) * ReplacePercent / 100)
                        continue;

                    details.Add(string.Format("{0}：{1}（耐久 {2}/{3}）→ {4}",
                        SlotText(slot), current.Info.ItemName, current.CurrentDurability, current.MaxDurability, pick.ItemName));
                }
                else
                {
                    details.Add($"{SlotText(slot)}：空槽 → {pick.ItemName}");
                }

                if (dryRun) { changed++; continue; }

                // 旧装备直接删（都是 0 耐久或明显差的，留着只会占背包）
                if (current != null)
                {
                    player.Equipment[(int)slot] = null;
                    current.Delete();
                }

                UserItem item = SEnvir.CreateFreshItem(pick);

                // ⚠ 2026-11-29 实测：**必须绑定角色 + 标记非临时，否则重启后全部消失**。
                // 只写 `player.Equipment[slot]` 是纯内存操作：`CreateFreshItem` 出来的物品
                // 默认是临时对象（`IsTemporary = true`），且没有 `Character` 关联，
                // 存库时不会被写进 Users.db —— 现场「补装备后重启，全部装备没了」。
                // 参照 `PlayerObject.GainItem` 的标准写法：`item.Character = Character; item.SetTemporary(false);`
                item.Character = player.Character;
                item.Slot = Globals.EquipmentOffSet + (int)slot;
                item.SetTemporary(false);

                player.Equipment[(int)slot] = item;

                changed++;
            }

            if (!dryRun && changed > 0) player.RefreshStats();

            return new GearResult(changed, skipped, details);
        }

        /// <summary>给所有在线假人补装备。</summary>
        public static GearBatchResult ApplyToAllBots(bool dryRun)
        {
            int bots = 0;
            int changed = 0;
            List<BotGearReport> reports = new List<BotGearReport>();

            if (SEnvir.Players == null) return new GearBatchResult(0, 0, reports);

            foreach (PlayerObject player in SEnvir.Players.ToArray())
            {
                if (player?.Bot == null || player.Character == null) continue;

                bots++;

                GearResult result = ApplyToPlayer(player, dryRun);

                changed += result.Changed;

                if (result.Changed > 0)
                {
                    reports.Add(new BotGearReport(
                        player.Name ?? "?",
                        player.Level,
                        ClassText(player.Class),
                        result.Details));
                }
            }

            // 立即存库：否则要等下一次周期存库（DBSaveDelay），期间重启会丢。
            if (!dryRun && changed > 0)
                SEnvir.SaveNow();

            return new GearBatchResult(bots, changed, reports);
        }

        private static string ClassText(MirClass cls) => cls switch
        {
            MirClass.Warrior => "战士",
            MirClass.Wizard => "法师",
            MirClass.Taoist => "道士",
            MirClass.Assassin => "刺客",
            _ => cls.ToString(),
        };

        #region 选装

        private static List<ItemInfo> BuildCandidates(PlayerObject player, EquipmentSlot slot)
        {
            if (SEnvir.ItemInfoList?.Binding == null) return [];

            ItemType type = TypeOf(slot);
            int level = player.Level;
            MirClass cls = player.Class;
            MirGender gender = player.Gender;

            return SEnvir.ItemInfoList.Binding
                .Where(info => info != null)
                .Where(info => info.ItemType == type)
                .Where(info => info.RequiredAmount <= level)
                // 方案 C：排除明显低级的套装（33 级穿 Lv17 的活力套不合理）
                .Where(info => info.RequiredAmount >= level - LevelWindow)
                .Where(info => ClassMatches(info, cls))
                .Where(info => GenderMatches(info, gender))
                .Where(info => info.Durability > 0 && info.CanRepair)
                // **排除 Lv0 / 0 重量的特殊物品**（2026-11-29 实测）：
                // 库里存在 `女武神审判之刃`（Lv0、重0、耐久100000、分3810）这类 GM/活动装备，
                // 不限等级、无限耐久 —— 按「最高分」选会让 100 个假人全穿上它，直接破坏平衡。
                .Where(info => info.RequiredAmount > 0)
                .Where(info => info.Weight > 0)
                .Where(info => Functions.CorrectSlot(type, slot))
                .OrderByDescending(Score)
                .ToList();
        }

        /// <summary>在 85% 候选池里随机取一件「穿得上」的。</summary>
        private static ItemInfo Choose(PlayerObject player, EquipmentSlot slot, List<ItemInfo> sorted)
        {
            int best = Score(sorted[0]);
            int floor = best * PoolPercent / 100;

            List<ItemInfo> pool = sorted.Where(info => Score(info) >= floor).ToList();

            // 方案 C：85% 线内不足 3 件时，强制补到前 3 名 —— 否则武器/项链/手镯/戒指
            // 因为「唤灵/活力」系列断层，候选池只剩 1 件，全员穿得一模一样。
            if (pool.Count < MinPoolSize)
                pool = sorted.Take(MinPoolSize).ToList();

            // 池内随机：先打乱，再按「能否穿戴」筛，第一个通过的就是选中件。
            pool = pool.OrderBy(_ => SEnvir.Random.Next()).ToList();

            foreach (ItemInfo info in pool)
                if (CanCarry(player, slot, info)) return info;

            // 池内全超重 → 全量按重量升序再试一次（宁可穿轻一点的也不留空）。
            foreach (ItemInfo info in sorted.OrderBy(info => info.Weight))
                if (CanCarry(player, slot, info)) return info;

            return null;
        }

        /// <summary>
        /// 负重校验（与 <c>PlayerObject.CanWearItem</c> 同口径）：
        /// 武器/盾/火把看腕力，其余看穿戴负重 —— **不是背包负重**。
        /// </summary>
        private static bool CanCarry(PlayerObject player, EquipmentSlot slot, ItemInfo info)
        {
            int oldWeight = player.Equipment[(int)slot]?.Info?.Weight ?? 0;

            switch (info.ItemType)
            {
                case ItemType.Weapon:
                case ItemType.Torch:
                case ItemType.Shield:
                    return player.HandWeight - oldWeight + info.Weight <= player.Stats[Stat.HandWeight];

                default:
                    return player.WearWeight - oldWeight + info.Weight <= player.Stats[Stat.WearWeight];
            }
        }

        private static string SlotText(EquipmentSlot slot) => slot switch
        {
            EquipmentSlot.Weapon => "武器",
            EquipmentSlot.Armour => "衣服",
            EquipmentSlot.Helmet => "头盔",
            EquipmentSlot.Necklace => "项链",
            EquipmentSlot.BraceletL => "左手镯",
            EquipmentSlot.BraceletR => "右手镯",
            EquipmentSlot.RingL => "左戒指",
            EquipmentSlot.RingR => "右戒指",
            EquipmentSlot.Shoes => "鞋",
            EquipmentSlot.Shield => "盾",
            _ => slot.ToString(),
        };

        private static ItemType TypeOf(EquipmentSlot slot) => slot switch
        {
            EquipmentSlot.Weapon => ItemType.Weapon,
            EquipmentSlot.Armour => ItemType.Armour,
            EquipmentSlot.Helmet => ItemType.Helmet,
            EquipmentSlot.Necklace => ItemType.Necklace,
            EquipmentSlot.BraceletL or EquipmentSlot.BraceletR => ItemType.Bracelet,
            EquipmentSlot.RingL or EquipmentSlot.RingR => ItemType.Ring,
            EquipmentSlot.Shoes => ItemType.Shoes,
            EquipmentSlot.Shield => ItemType.Shield,
            _ => ItemType.Nothing,
        };

        private static bool ClassMatches(ItemInfo info, MirClass cls)
        {
            if (info.RequiredClass == RequiredClass.None) return true;

            RequiredClass flag = cls switch
            {
                MirClass.Warrior => RequiredClass.Warrior,
                MirClass.Wizard => RequiredClass.Wizard,
                MirClass.Taoist => RequiredClass.Taoist,
                MirClass.Assassin => RequiredClass.Assassin,
                _ => RequiredClass.None,
            };

            return flag == RequiredClass.None || ((int)info.RequiredClass & (int)flag) != 0;
        }

        private static bool GenderMatches(ItemInfo info, MirGender gender)
        {
            if (info.RequiredGender == RequiredGender.None) return true;

            return info.RequiredGender.ToString() == gender.ToString();
        }

        /// <summary>与 <c>BotBrain.EquipmentScore</c> 同口径（ItemInfo 版）。</summary>
        private static int Score(ItemInfo info)
        {
            if (info?.Stats == null) return 0;

            int score = 0;

            foreach (Stat stat in new[]
            {
                Stat.MinAC, Stat.MaxAC, Stat.MinMR, Stat.MaxMR,
                Stat.MinDC, Stat.MaxDC, Stat.MinMC, Stat.MaxMC,
                Stat.MinSC, Stat.MaxSC,
                Stat.Health, Stat.Mana,
                Stat.Accuracy, Stat.Agility, Stat.AttackSpeed,
                Stat.Strength, Stat.Luck,
            })
                score += info.Stats[stat] * 10;

            return score + info.RequiredAmount;
        }

        #endregion
    }
}
