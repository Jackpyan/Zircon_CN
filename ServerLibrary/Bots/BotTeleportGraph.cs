using Library;
using Library.SystemModels;
using Server.Envir;
using Server.Models;
using System;
using System.Collections.Generic;

namespace Server.Bots
{
    /// <summary>
    /// 六合石城际传送图 + 最短跳数路径搜索（2026-11-26 用户要求）。
    /// <para>
    /// <b>为什么需要</b>：六合石只能连**主城**，而假人的目标往往是洞穴/野外。
    /// 用户定案：「去任何一个地方（同图除外），优先使用六合石，一跳不能直达就 2 跳、3 跳、4 跳，
    /// 节约出来的时间比跑路划算」。
    /// </para>
    /// <para>
    /// <b>实测最远 3 跳</b>：潘夜岛[292] → 潘夜村[6] → 比奇城[1] → 失乐园[5]。
    /// 最大跳数配置 4（3 跳 + 1 余量）。
    /// </para>
    /// <para>
    /// <b>图怎么建</b>：遍历所有「有六合石」的地图（约 10 张），对每张图遍历全部 244 张图，
    /// 用 <see cref="BotPerception.FindTeleportStoneFor"/> 判断能否直达。约 2400 次查询，启动时算一次。
    /// 用「100 级 + 1 亿金币」构建**完整图**（不受假人当前等级/金币限制），
    /// 执行时再按实际条件验证每一跳 —— 否则每个假人都要重建一份图。
    /// </para>
    /// </summary>
    public static class BotTeleportGraph
    {
        /// <summary>MapInfo.Index → 能直达的 MapInfo.Index 列表。</summary>
        private static Dictionary<int, List<int>> _graph;

        private static DateTime _builtAt;

        /// <summary>构建/复用传送图（1 小时过期，地图数据改动后自动重建）。</summary>
        public static void EnsureBuilt()
        {
            if (_graph != null && SEnvir.Now - _builtAt < TimeSpan.FromHours(1)) return;

            _builtAt = SEnvir.Now;

            Dictionary<int, List<int>> graph = new Dictionary<int, List<int>>();

            foreach (MapInfo from in SEnvir.MapInfoList.Binding)
            {
                if (from == null) continue;

                Map fromMap = SEnvir.GetMap(from);

                if (fromMap == null) continue;

                // 只处理「本身有六合石」的图（否则第一跳就出不去）。
                if (BotPerception.FindTeleportStone(fromMap) == null) continue;

                List<int> targets = new List<int>();

                foreach (MapInfo to in SEnvir.MapInfoList.Binding)
                {
                    if (to == null || to.Index == from.Index) continue;

                    // 用「100 级 + 1 亿」构建完整图，执行时再按实际条件验证。
                    if (BotPerception.FindTeleportStoneFor(fromMap, to.Index, 100, 100_000_000) == null)
                        continue;

                    targets.Add(to.Index);
                }

                if (targets.Count > 0)
                    graph[from.Index] = targets;
            }

            _graph = graph;

            BotLog.Info(0, string.Format("六合石传送图已构建：{0} 个有石头的图，共 {1} 条边",
                graph.Count, CountEdges(graph)));
        }

        private static int CountEdges(Dictionary<int, List<int>> graph)
        {
            int total = 0;

            foreach (List<int> list in graph.Values)
                total += list.Count;

            return total;
        }

        /// <summary>
        /// BFS 找最短跳数路径（不含起点，含目标）。
        /// <para>返回 null = 找不到（图不连通 / 超过最大跳数）。</para>
        /// </summary>
        public static List<int> FindRoute(int fromIndex, int toIndex, int maxHops = 4)
        {
            if (fromIndex == toIndex) return null;

            EnsureBuilt();

            if (_graph == null || _graph.Count == 0) return null;

            // BFS：记录每个节点由谁扩展来，回溯出路径。
            Dictionary<int, int> parent = new Dictionary<int, int> { [fromIndex] = -1 };
            Queue<int> queue = new Queue<int>();
            queue.Enqueue(fromIndex);

            int hops = 0;

            while (queue.Count > 0 && hops < maxHops)
            {
                int layerCount = queue.Count;

                for (int i = 0; i < layerCount; i++)
                {
                    int current = queue.Dequeue();

                    if (!_graph.TryGetValue(current, out List<int> nexts)) continue;

                    foreach (int next in nexts)
                    {
                        if (parent.ContainsKey(next)) continue;

                        parent[next] = current;

                        if (next == toIndex)
                            return BuildPath(parent, fromIndex, toIndex);

                        queue.Enqueue(next);
                    }
                }

                hops++;
            }

            return null;
        }

        private static List<int> BuildPath(Dictionary<int, int> parent, int from, int to)
        {
            List<int> path = new List<int>();

            int current = to;

            while (current != -1 && current != from)
            {
                path.Insert(0, current);

                if (!parent.TryGetValue(current, out current)) break;
            }

            return path.Count > 0 ? path : null;
        }

        /// <summary>
        /// 某个 MapInfo.Index 是否在传送图里（= 该图有六合石、能作为传送节点）。
        /// <para>
        /// 用途（2026-11-26 A″）：目标图是**洞穴**（如石刻墓穴 155/156）时它不在图里，
        /// 需要先 BFS 到「门户城」（失乐园/比奇城），再 A\* 收尾。
        /// </para>
        /// </summary>
        public static bool HasNode(int index)
        {
            EnsureBuilt();

            return _graph != null && _graph.ContainsKey(index);
        }

        /// <summary>把 MapInfo.Index 解析成 MapInfo（找不到返回 null）。</summary>
        public static MapInfo Resolve(int index)
        {
            foreach (MapInfo map in SEnvir.MapInfoList.Binding)
            {
                if (map.Index == index) return map;
            }

            return null;
        }
    }
}
