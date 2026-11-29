using Library.SystemModels;
using Server.Envir;
using System;
using System.Collections.Generic;

namespace Server.Bots
{
    /// <summary>
    /// 地图跳数（2026-11-28，P23 彻底方案）。
    /// <para>
    /// 队伍「无进展检测」原来用「队员在哪张图 / 与目标图 Index 差几层」来判断，
    /// 阈值一旦写死就有漏洞：`<= 1` 时 155→157（石刻墓穴 1 层 → 3 层）会被判成掉队，
    /// 改成 `<= 2` 之后，遇到 4 层、5 层的图（如真天宫 6 层、冰雪地牢 6 层）照样会重演。
    /// </para>
    /// <para>
    /// 这里改成**结构性判据**：用地图出入口（<c>MapRegion.SourceMovements</c>）建连通图，
    /// 求「队员图 → 目标图」的最短跳数。跳数在减少 = 队员在往目标推进，无论洞穴几层都不会误判。
    /// </para>
    /// </summary>
    public static class BotMapHops
    {
        private const int MaxDepth = 12;

        /// <summary>相邻图列表缓存（地图数据 1 小时可能变一次）。</summary>
        private static Dictionary<int, List<int>> _graph;
        private static DateTime _graphAt;

        /// <summary>结果缓存：(from,to) → 跳数，30 秒过期（成员每 30 秒查一次，够用）。</summary>
        private static readonly Dictionary<long, (int Hops, DateTime At)> Cache = new Dictionary<long, (int Hops, DateTime At)>();

        /// <summary>
        /// 从 <paramref name="from"/> 走到 <paramref name="to"/> 的最少地图跳数；
        /// 同图返回 0，走不到返回 -1。
        /// </summary>
        public static int Hops(MapInfo from, MapInfo to)
        {
            if (from == null || to == null) return -1;
            if (from == to) return 0;

            long key = ((long)from.Index << 32) | (uint)to.Index;

            if (Cache.TryGetValue(key, out (int Hops, DateTime At) cached)
                && SEnvir.Now - cached.At < TimeSpan.FromSeconds(30))
                return cached.Hops;

            int hops = Compute(from.Index, to.Index);

            Cache[key] = (hops, SEnvir.Now);

            return hops;
        }

        /// <summary>
        /// 从 <paramref name="from"/> 出发，BFS 找最近的「城镇」（有安全区的图），最多 <paramref name="maxHops"/> 跳。
        /// <para>
        /// P53（2026-11-29）用途：**去洞穴前先传送到它的入口城**。
        /// 例：潘夜石窟3层 → 2层 → 1层 → 潘夜村（4 跳内命中）。
        /// </para>
        /// </summary>
        public static MapInfo FindNearestCity(MapInfo from, int maxHops = 6)
        {
            List<MapInfo> cities = FindCitiesAround(from, maxHops);

            return cities.Count > 0 ? cities[0] : null;
        }

        /// <summary>
        /// 从 <paramref name="from"/> 出发，按「跳数由近到远」返回所有相邻的城镇（有安全区的图）。
        /// <para>P53 用它挑「当前图石头能直达的那个入口城」，而不是盲选最近的一个。</para>
        /// </summary>
        public static List<MapInfo> FindCitiesAround(MapInfo from, int maxHops = 6)
        {
            List<MapInfo> result = new List<MapInfo>();

            if (from == null) return result;

            EnsureGraph();

            if (_graph == null || SEnvir.MapInfoList?.Binding == null) return result;

            Dictionary<int, MapInfo> byIndex = new Dictionary<int, MapInfo>();

            foreach (MapInfo map in SEnvir.MapInfoList.Binding)
                if (map != null) byIndex[map.Index] = map;

            HashSet<int> seen = new HashSet<int> { from.Index };
            List<int> frontier = new List<int> { from.Index };

            for (int depth = 1; depth <= maxHops && frontier.Count > 0; depth++)
            {
                List<int> next = new List<int>();

                foreach (int mapIndex in frontier)
                {
                    if (!_graph.TryGetValue(mapIndex, out List<int> neighbors)) continue;

                    foreach (int neighbor in neighbors)
                    {
                        if (!seen.Add(neighbor)) continue;

                        if (byIndex.TryGetValue(neighbor, out MapInfo info)
                            && info != null
                            && BotPerception.HasSafeZone(info))
                        {
                            result.Add(info);
                            continue;      // 城不再往外扩（避免绕远）
                        }

                        next.Add(neighbor);
                    }
                }

                frontier = next;
            }

            return result;
        }

        private static int Compute(int from, int to)
        {
            EnsureGraph();

            if (_graph == null || !_graph.ContainsKey(from)) return -1;

            HashSet<int> seen = new HashSet<int> { from };
            List<int> frontier = new List<int> { from };

            for (int depth = 1; depth <= MaxDepth && frontier.Count > 0; depth++)
            {
                List<int> next = new List<int>();

                foreach (int map in frontier)
                {
                    if (!_graph.TryGetValue(map, out List<int> neighbors)) continue;

                    foreach (int neighbor in neighbors)
                    {
                        if (neighbor == to) return depth;
                        if (!seen.Add(neighbor)) continue;

                        next.Add(neighbor);
                    }
                }

                frontier = next;
            }

            return -1;
        }

        private static void EnsureGraph()
        {
            if (_graph != null && SEnvir.Now - _graphAt < TimeSpan.FromHours(1)) return;

            _graphAt = SEnvir.Now;

            Dictionary<int, List<int>> graph = new Dictionary<int, List<int>>();

            if (SEnvir.MapInfoList?.Binding == null)
            {
                _graph = graph;
                return;
            }

            foreach (MapInfo map in SEnvir.MapInfoList.Binding)
            {
                if (map?.Regions == null) continue;

                List<int> exits = new List<int>();

                foreach (MapRegion region in map.Regions)
                {
                    if (region?.SourceMovements == null) continue;

                    foreach (MovementInfo movement in region.SourceMovements)
                    {
                        MapInfo target = movement?.DestinationRegion?.Map;

                        if (target == null || target.Index == map.Index) continue;
                        if (exits.Contains(target.Index)) continue;

                        exits.Add(target.Index);
                    }
                }

                if (exits.Count > 0) graph[map.Index] = exits;
            }

            _graph = graph;
            Cache.Clear();
        }
    }
}
