using Library;
using System;
using System.IO;

namespace Server.Envir
{
    /// <summary>
    /// 日志文件分片（2026-11-25）。
    /// <para>
    /// 规则：落在<b>运行目录的 <c>logs/</c> 子目录</b>，<b>每 8 小时一个文件、按整点切</b>，
    /// 一天三个分片：00:00~08:00 / 08:00~16:00 / 16:00~24:00。
    /// </para>
    /// <para>
    /// 文件名：<c>年月日_开始时间-结束时间.log</c>，例如
    /// <c>20261125_0000-0800.log</c> / <c>20261125_0800-1600.log</c> / <c>20261125_1600-2400.log</c>。
    /// <b>中间的 <c>-</c> 只是连接符</b>，不是减法；结束时间 24:00 写作 <c>2400</c>（跨零点的那一片）。
    /// </para>
    /// <para>
    /// 为什么用 8 小时：线上主日志一天能长到 2 GB 以上（假人 Debug 档刷得很凶），
    /// 单片 8 小时既方便按时间段捞，也不至于一天三次切分把目录塞满。
    /// 旧版固定写 <c>Logs.txt</c> 不轮转，只能手工清空，出问题时反而丢历史。
    /// </para>
    /// </summary>
    public static class LogFiles
    {
        /// <summary>每个分片的小时数（固定 8，改这里等于改分片规则）。</summary>
        public const int SliceHours = 8;

        /// <summary>日志目录（运行目录下的 <c>logs</c>）。</summary>
        public static string DirectoryPath => PlatformPath.Resolve(@".\logs");

        /// <summary>
        /// 某个时刻所属分片的文件全路径。
        /// <para>时间一律传 <see cref="Time.LocalNow"/>（服务器本地时区），不要用 UTC。</para>
        /// </summary>
        public static string PathFor(DateTime now)
        {
            int slice = now.Hour / SliceHours;

            DateTime start = now.Date.AddHours(slice * SliceHours);
            DateTime end = start.AddHours(SliceHours);

            // 最后一片跨到次日 00:00，按「当天 24:00」显示成 2400，避免出现两个日期。
            string endText = end.Date == start.Date ? end.ToString("HHmm") : "2400";

            string name = string.Format("{0:yyyyMMdd}_{0:HHmm}-{1}.log", start, endText);

            return Path.Combine(DirectoryPath, name);
        }

        /// <summary>当前分片的文件全路径。</summary>
        public static string CurrentPath => PathFor(Time.LocalNow);

        /// <summary>确保日志目录存在（首次运行时建）。建不出来就抛，由调用方兜底。</summary>
        public static void EnsureDirectory()
        {
            string dir = DirectoryPath;

            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);
        }
    }
}
