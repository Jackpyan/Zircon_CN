using Library;
using Server.DBModels;
using Server.Envir;
using System;
using System.Collections.Generic;
using System.Drawing;

using S = Library.Network.ServerPackets;

namespace Server.Models.Magics
{
    [MagicType(MagicType.ChainLightning)]
    public class ChainLightning : MagicObject
    {
        protected override Element Element => Element.Lightning;

        public ChainLightning(PlayerObject player, UserMagic magic) : base(player, magic)
        {

        }

        public override int GetShock(int shock, Stats stats = null)
        {
            var shocked = GetAugmentedSkill(MagicType.Shocked);

            if (shocked != null && SEnvir.Random.Next(Globals.MagicMaxLevel) <= shocked.Level)
            {
                return shocked.GetPower();
            }

            return base.GetShock(shock, stats);
        }

        public override MagicCast MagicCast(MapObject target, Point location, MirDirection direction)
        {
            var response = new MagicCast
            {
                Ob = target
            };

            if (target != null)
            {
                if (ChainLightningStart(new List<Point> { target.CurrentLocation }, new List<Point>(), true))
                    response.Locations.Add(target.CurrentLocation);
            }

            return response;
        }

        private bool ChainLightningStart(List<Point> locations, List<Point> previousLocations, bool primary, int powerDivisor = 0)
        {
            DateTime delay = SEnvir.Now.AddMilliseconds(primary ? 600 : 200);

            var newLocations = new List<Point>();

            if (primary)
            {
                newLocations.AddRange(locations);
            }
            else
            {
                foreach (var location in locations)
                {
                    var cells = CurrentMap.GetCells(location, 0, 1);

                    if (cells == null) continue;

                    foreach (var cell in cells)
                    {
                        if (cell == null || cell.Objects == null) continue;

                        if (previousLocations.Contains(cell.Location)) continue;

                        foreach (var ob in cell.Objects)
                        {
                            if (ob.Race != ObjectType.Monster || !Player.CanAttackTarget(ob) || !Functions.InRange(CurrentLocation, ob.CurrentLocation, Globals.MagicRange))
                                continue;

                            if (SEnvir.Random.Next(powerDivisor) == 0)
                                newLocations.Add(cell.Location);

                            break;
                        }
                    }
                }
            }

            if (newLocations.Count > 0)
            {
                ActionList.Add(new DelayedAction(delay, ActionType.DelayMagic, Type, newLocations, previousLocations, primary, powerDivisor));
            }

            return true;
        }

        public override void MagicComplete(params object[] data)
        {
            // P123（2026-12-02 生产实测）：**空值保护**。
            //
            // 现场 `Errors.txt`（21:25:21，来源=主循环 EnvirLoop）：
            //   NullReferenceException at ChainLightning.MagicComplete
            // 假人频繁施法 + 目标/地图在延迟动作（600ms / 200ms）期间消失就会触发：
            //   · `data` 长度不足（动作被截断）
            //   · `locations` 为 null（`ChainLightningStart` 没加进队列）
            //   · `CurrentMap` 为 null（玩家换图/下线，延迟动作还在队列里）
            // 主循环异常会中断当帧剩余逻辑（虽然被捕获写 Errors.txt），必须挡住。
            if (data == null || data.Length < 5) return;

            List<Point> locations = data[1] as List<Point>;
            List<Point> previousLocations = data[2] as List<Point>;

            if (locations == null || previousLocations == null) return;
            if (CurrentMap == null || Player == null) return;

            bool primary = (bool)data[3];
            int powerDivisor = (int)data[4];

            var actualTargets = new List<MapObject>();

            foreach (var location in locations)
            {
                var cell = CurrentMap.GetCell(location);

                // P129（2026-12-03 生产实测）：`GetCell` 可能返回 null（坐标越界/地图已卸载），
                // 上一版只判了 `CurrentMap` 和 `data`，漏了这里 → 08:41 又报一次 NRE。
                if (cell == null || cell.Objects == null) continue;

                foreach (var ob in cell.Objects)
                {
                    if (ob.Race != ObjectType.Monster || !Player.CanAttackTarget(ob) || !Functions.InRange(CurrentLocation, ob.CurrentLocation, Globals.MagicRange))
                        continue;

                    actualTargets.Add(ob);
                }
            }

            foreach (var ob in actualTargets)
            {
                if (Player.MagicAttack(new List<MagicType> { Type }, ob, true, null, powerDivisor) < 1)
                    locations.Remove(ob.CurrentLocation);
            }

            if (!primary)
            {
                Player.Broadcast(new S.ObjectProjectile
                {
                    ObjectID = Player.ObjectID,
                    Direction = Direction,
                    CurrentLocation = CurrentLocation,
                    Type = Type,
                    Targets = new List<uint>(),
                    Locations = locations
                });
            }

            previousLocations.AddRange(locations);

            if (locations.Count > 0)
            {
                ChainLightningStart(locations, previousLocations, false, ++powerDivisor);
            }
        }

        public override int ModifyPowerAdditionner(bool primary, int power, MapObject ob, Stats stats = null, int extra = 0)
        {
            power += Magic.GetPower() + Player.GetMC();

            return power;
        }

        public override int ModifyPowerMultiplier(bool primary, int power, Stats stats = null, int extra = 0)
        {
            power = power * 5 / (extra + 5);

            return power;
        }
    }
}
