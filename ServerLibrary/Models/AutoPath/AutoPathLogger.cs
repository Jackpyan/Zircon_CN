using Library.SystemModels;
using Server.Envir;
using System;
using System.Collections.Generic;
using System.Drawing;

namespace Server.Models.AutoPath
{
    internal static class AutoPathLogger
    {
        public static void Started(MapObject actor, MapInfo sourceMap, Point source, MapInfo destinationMap, Point destination,
            string caller = "")
        {
            Log("STARTED", actor, sourceMap, source, destinationMap, destination, caller);
        }

        public static void Ended(MapObject actor, MapInfo sourceMap, Point source, MapInfo destinationMap, Point destination)
        {
            Log("ENDED", actor, sourceMap, source, destinationMap, destination);
        }

        /// <summary>
        /// 结束时的补充说明：**停在哪、用了多久、离终点还有多远**。
        ///
        /// <para>
        /// <c>ENDED</c> 那行里的坐标是「起点」，所以光看日志分不清「走到了」和「原地卡了 30 秒被放弃」——
        /// 这两种在假人侧的表现完全不同：前者正常，后者会触发大脑的「30 秒没能靠近一格，换张图卖」，
        /// 白扔一张传送卷还把整张图拉黑 5 分钟。把落点补上就能一眼分开。
        /// </para>
        /// </summary>
        public static void Stopped(MapObject actor, MapInfo destinationMap, Point destination, Point current, MapInfo currentMap, long elapsedMs, int remaining)
        {
            // 2026-12-01：假人 60 秒折叠一次（见 AllowBotLog 的说明）。
            if (!AllowBotLog(actor, "STOPPED")) return;

            string where = currentMap == null ? "未知地图" : GetMapDescription(currentMap);

            SEnvir.Log($"[AUTO PATH STOPPED] {GetActorDescription(actor)} 用时 {elapsedMs / 1000d:F1}s，" +
                       $"停在 {where} ({current.X}, {current.Y})，距终点 " +
                       $"{(currentMap == destinationMap ? Distance(current, destination).ToString() + " 格" : "跨图")}，" +
                       $"剩余路径 {remaining} 点。");
        }

        /// <summary>
        /// 长路周期追踪：一条自动寻路跑了超过 10 秒还没结束，就每 10 秒报一次「在哪、还剩多少」。
        /// 用来区分「稳步在走但路远」和「一直在原地/来回摆」—— 后者是 <c>StallCount</c> 抓不到的
        /// （每迈出一步都会清零，来回摆动也算「动了」）。
        /// </summary>
        public static void Progress(MapObject actor, MapInfo destinationMap, Point destination, Point current, MapInfo currentMap, long elapsedMs, int remaining, int stallCount)
        {
            // 2026-12-01：假人 60 秒折叠一次（见 AllowBotLog 的说明）。
            if (!AllowBotLog(actor, "TRACE")) return;

            string where = currentMap == null ? "未知地图" : GetMapDescription(currentMap);

            SEnvir.Log($"[AUTO PATH TRACE] {GetActorDescription(actor)} 已走 {elapsedMs / 1000d:F1}s，" +
                       $"当前 {where} ({current.X}, {current.Y})，距终点 " +
                       $"{(currentMap == destinationMap ? Distance(current, destination).ToString() + " 格" : "跨图")}，" +
                       $"剩余路径 {remaining} 点，停滞计数 {stallCount}。");
        }

        private static int Distance(Point a, Point b)
        {
            return Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
        }

        /// <summary>
        /// 同类失败在这个间隔内只打一行（热循环时否则会一秒刷几十行）。
        /// <para>
        /// P4（2026-11-21）：10 秒 → **60 秒**。5 小时实测 `AUTO PATH FAIL` 有 146,364 行，
        /// 占窗口日志总量 26.6% —— 全是「潘夜岛到不了跳蚤洞穴」这类同一原因重复刷屏，
        /// 把真正的异常淹掉了。折叠后的计数仍保留在「此前同类失败 N 次」里，信息不丢。
        /// </para>
        /// </summary>
        private const int FailureLogIntervalMs = 60000;

        /// <summary>节流表的安全上限 —— 原因是带坐标的字符串，不设上限会随地图探索无限长。</summary>
        private const int FailureKeyLimit = 2000;

        private static readonly Dictionary<string, (long Tick, int Count)> Failures =
            new Dictionary<string, (long Tick, int Count)>();

        /// <summary>
        /// 自动寻路被放弃时打一行**带原因**的日志。
        ///
        /// <para>
        /// 没有这一行的话，线上只能看到 <c>STARTED</c> 和 <c>ENDED</c> 落在同一秒，
        /// 而失败有八九种可能（角色死亡 / 起点格不存在 / 目标集合空 / 出口被规则卡住 /
        /// 避让活物的 A* 无路可走……），根本没法定位。
        /// </para>
        /// </summary>
        public static void Failed(MapObject actor, string destination, string reason)
        {
            string key = (actor?.Name ?? "?") + "|" + reason;
            long now = Environment.TickCount64;
            int count = 1;

            if (Failures.TryGetValue(key, out (long Tick, int Count) record))
            {
                if (now - record.Tick < FailureLogIntervalMs)
                {
                    Failures[key] = (record.Tick, record.Count + 1);
                    return;
                }

                count = record.Count + 1;
            }

            if (Failures.Count > FailureKeyLimit) Failures.Clear();

            Failures[key] = (now, count);

            SEnvir.Log($"[AUTO PATH FAIL] {GetActorDescription(actor)} 目的地 {destination}，原因：{reason}" +
                       (count > 1 ? $"（此前同类失败 {count - 1} 次已折叠）" : ""));
        }

        /// <summary>
        /// 假人的自动寻路日志节流（2026-12-01 日志治理）。
        /// <para>
        /// 部署 BotLogLevel=1 之后实测：假人自己的 BotLog 降到 3 行/秒，
        /// 而 <b>AutoPath 日志变成第一大头</b>（TRACE 2.75 行/秒 + STARTED/STOPPED/ENDED 2 行/秒）。
        /// 原因：假人每几分钟就重启一次寻路，每次一对 STARTED/ENDED，
        /// 而 TRACE 是每 10 秒一条 —— 100 个假人同时在跨图就是每秒十几行。
        /// </para>
        /// <para>
        /// 这些日志是给**真人**排查用的（真人不会几分钟重启一次寻路），
        /// 对假人按 60 秒折叠即可：真出现「假人寻路异常」，BotLog 那边有
        /// 「跨图进行中 / 赶路无进展 / 走不到刷怪点」更贴题的记录。
        /// </para>
        /// </summary>
        private const int BotPathLogIntervalMs = 60000;

        /// <summary>节流表安全上限（key 带角色名，不设上限会随人数增长）。</summary>
        private const int BotPathLogKeyLimit = 500;

        private static readonly Dictionary<string, long> BotPathLogTicks = new Dictionary<string, long>();

        /// <summary>这个对象是不是假人（假人 = 挂了 BotBrain 的 PlayerObject）。</summary>
        private static bool IsBot(MapObject actor)
        {
            return actor is PlayerObject player && player.Bot != null;
        }

        /// <summary>
        /// 假人日志节流：同一个「角色 + 类别」60 秒内只放行一次。
        /// </summary>
        /// <param name="actor">日志主体。</param>
        /// <param name="category">日志类别（STARTED / ENDED / STOPPED），同类才互相压制。</param>
        /// <returns>true = 这次可以打（或不是假人，一律放行）。</returns>
        private static bool AllowBotLog(MapObject actor, string category)
        {
            if (!IsBot(actor)) return true;

            string key = (actor.Name ?? "?") + "|" + category;
            long now = Environment.TickCount64;

            if (BotPathLogTicks.TryGetValue(key, out long tick) && now - tick < BotPathLogIntervalMs)
                return false;

            if (BotPathLogTicks.Count > BotPathLogKeyLimit) BotPathLogTicks.Clear();

            BotPathLogTicks[key] = now;

            return true;
        }

        private static void Log(string status, MapObject actor, MapInfo sourceMap, Point source, MapInfo destinationMap, Point destination,
            string _caller = "")
        {
            if (!AllowBotLog(actor, status)) return;

            SEnvir.Log($"[AUTO PATH {status}] {GetActorDescription(actor)} from {GetMapDescription(sourceMap)} ({source.X}, {source.Y}) to {GetMapDescription(destinationMap)} ({destination.X}, {destination.Y}).{(_caller.Length > 0 ? " caller=" + _caller : string.Empty)}");
        }

        private static string GetActorDescription(MapObject actor)
        {
            switch (actor)
            {
                case PlayerObject player:
                    return $"Player '{player.Name}'";
                case MonsterObject monster:
                    return $"Monster '{monster.MonsterInfo?.MonsterName ?? "Unknown"}'";
                default:
                    return $"{actor?.Race.ToString() ?? "Object"} '{actor?.Name ?? "Unknown"}'";
            }
        }

        private static string GetMapDescription(MapInfo map)
        {
            if (map == null) return "Unknown Map [Unknown File]";

            return $"{map.Description ?? "Unknown Map"} [{map.FileName ?? "Unknown File"}]";
        }
    }
}
