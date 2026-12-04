using Library;
using System;
using System.IO;
using System.Security.Cryptography;

namespace Server.Envir
{
    [ConfigPath(@".\Server.ini")]
    public static class Config
    {
        [ConfigSection("Network")]
        public static string IPAddress { get; set; } = "127.0.0.1";
        public static ushort Port { get; set; } = 7000;
        public static TimeSpan TimeOut { get; set; } = TimeSpan.FromSeconds(20);
        public static TimeSpan PingDelay { get; set; } = TimeSpan.FromSeconds(2);
        public static ushort UserCountPort { get; set; } = 3000;
        public static int MaxPacket { get; set; } = 50;
        public static TimeSpan PacketBanTime { get; set; } = TimeSpan.FromMinutes(5);
        public static string SyncRemotePreffix { get; set; } = "http://127.0.0.1:80/Command/";

        [ConfigSection("System")]
        public static bool CheckVersion { get; set; } = true;
        public static string VersionPath { get; set; } = @".\Zircon.dll";

        public static string MapPath { get; set; } = @".\Map\";
        public static byte[] ClientHash;
        public static string MasterPassword { get; set; } = @"REDACTED";
        public static string SyncKey { get; set; } = "REDACTED";
        public static string ClientPath { get; set; }
        public static DateTime ReleaseDate { get; set; } = new DateTime(2017, 12, 22, 18, 00, 00, DateTimeKind.Utc);
        public static bool TestServer { get; set; } = false;
        public static string StarterGuildName { get; set; } = "Starter Guild";
        public static bool LazyLoadMaps { get; set; } = true;
        public static DateTime EasterEventEnd { get; set; } = new DateTime(2018, 04, 09, 00, 00, 00, DateTimeKind.Utc);
        public static DateTime HalloweenEventEnd { get; set; } = new DateTime(2018, 11, 07, 00, 00, 00, DateTimeKind.Utc);
        public static DateTime ChristmasEventEnd { get; set; } = new DateTime(2019, 01, 03, 00, 00, 00, DateTimeKind.Utc);
        public static TimeSpan DBSaveDelay { get; set; } = TimeSpan.FromMinutes(5);
        public static bool EncryptionEnabled { get; set; } = false;
        public static string EncryptionKey { get; set; } = string.Empty;

        [ConfigSection("Control")]
        public static bool AllowLogin { get; set; } = true;
        public static bool AllowNewAccount { get; set; } = true;
        public static bool AllowChangePassword { get; set; } = true;

        public static bool AllowRequestPasswordReset { get; set; } = true;
        public static bool AllowWebResetPassword { get; set; } = true;
        public static bool AllowManualResetPassword { get; set; } = true;

        public static bool AllowDeleteAccount { get; set; } = true;

        public static bool AllowManualActivation { get; set; } = true;
        public static bool AllowWebActivation { get; set; } = true;
        public static bool AllowRequestActivation { get; set; } = true;
        public static bool AllowSystemDBSync { get; set; } = false;

        public static bool AllowNewCharacter { get; set; } = true;
        public static bool AllowDeleteCharacter { get; set; } = true;
        public static bool AllowStartGame { get; set; }
        public static TimeSpan RelogDelay { get; set; } = TimeSpan.FromSeconds(10);
        public static bool AllowWarrior { get; set; } = true;
        public static bool AllowWizard { get; set; } = true;
        public static bool AllowTaoist { get; set; } = true;
        public static bool AllowAssassin { get; set; } = true;

        [ConfigSection("Mail")]
        public static string MailServer { get; set; } = @"smtp.gmail.com";
        public static int MailPort { get; set; } = 587;
        public static bool MailUseSSL { get; set; } = true;
        public static string MailAccount { get; set; } = @"admin@zirconserver.com";
        public static string MailPassword { get; set; } = @"REDACTED";
        public static string MailFrom { get; set; } = "admin@zirconserver.com";
        public static string MailDisplayName { get; set; } = "Admin";

        [ConfigSection("WebServer")]
        public static bool EnableWebServer { get; set; } = false;
        public static string WebPrefix { get; set; } = @"http://*:80/Command/";
        public static string WebCommandLink { get; set; } = @"https://www.zirconserver.com/Command";

        public static string ActivationSuccessLink { get; set; } = @"https://www.zirconserver.com/activation-successful/";
        public static string ActivationFailLink { get; set; } = @"https://www.zirconserver.com/activation-unsuccessful/";
        public static string ResetSuccessLink { get; set; } = @"https://www.zirconserver.com/password-reset-successful/";
        public static string ResetFailLink { get; set; } = @"https://www.zirconserver.com/password-reset-unsuccessful/";
        public static string DeleteSuccessLink { get; set; } = @"https://www.zirconserver.com/account-deletetion-successful/";
        public static string DeleteFailLink { get; set; } = @"https://www.zirconserver.com/account-deletetion-unsuccessful/";

        public static string BuyPrefix { get; set; } = @"http://*:80/BuyGameGold/";
        public static string BuyAddress { get; set; } = @"http://145.239.204.13/BuyGameGold";
        public static string IPNPrefix { get; set; } = @"http://*:80/IPN/";
        public static string ReceiverEMail { get; set; } = @"REDACTED";
        public static bool ProcessGameGold { get; set; } = true;
        public static bool AllowBuyGameGold { get; set; } = true;


        [ConfigSection("Players")]
        public static int MaxViewRange { get; set; } = 18;
        public static TimeSpan ShoutDelay { get; set; } = TimeSpan.FromSeconds(10);
        public static TimeSpan GlobalDelay { get; set; } = TimeSpan.FromSeconds(60);
        private static int _maxLevel = Globals.MaxExperienceLevel;

        /// <summary>
        /// 全服等级上限（<c>[System] MaxLevel</c>）。**真人和假人走同一条判定**
        /// （<c>PlayerObject.GainExperience</c>），不是假人专属。
        /// <para>
        /// 2026-11-10：默认从 10 放开到 75。2026-11-13：再放开到 100（经验表上限）。
        /// </para>
        /// <para>
        /// **setter 会把值夹到 <c>[1, Globals.MaxExperienceLevel]</c>**，不是单纯存值。
        /// 原因见 <see cref="Globals.MaxExperienceLevel"/>：写 101 会让「加一次经验 = 瞬间满级」，
        /// 而且现象是「等级突然变成 101」而不是报错，极难联想到配置。
        /// 夹取放在属性里而不是加载处，是因为 ini、后台表单、GM 命令三条路都会写这个值。
        /// </para>
        /// </summary>
        public static int MaxLevel
        {
            get => _maxLevel;
            set => _maxLevel = Math.Clamp(value, 1, Globals.MaxExperienceLevel);
        }
        public static int DayCycleCount { get; set; } = 3;
        public static int SkillExp { get; set; } = 3;
        public static bool AllowObservation { get; set; } = true;
        public static bool AllowWaypoints { get; set; } = true;
        public static int MaxWaypoints { get; set; } = 5;
        public static TimeSpan BrownDuration { get; set; } = TimeSpan.FromSeconds(60);
        public static int PKPointRate { get; set; } = 50;
        public static TimeSpan PKPointTickRate { get; set; } = TimeSpan.FromSeconds(60);
        public static int RedPoint { get; set; } = 200;
        public static TimeSpan PvPCurseDuration { get; set; } = TimeSpan.FromMinutes(60);
        public static int PvPCurseRate { get; set; } = 4;
        public static TimeSpan AutoReviveDelay { get; set; } = TimeSpan.FromMinutes(10);
        public static TimeSpan RankChangeResetDelay { get; set; } = TimeSpan.FromHours(24);
        public static bool EnableStruck { get; set; } = false;
        public static bool EnableHermit { get; set; } = false;
        public static bool EnableGroupLoot { get; set; } = false;

        [ConfigSection("Monsters")]
        public static TimeSpan DeadDuration { get; set; } = TimeSpan.FromMinutes(1);
        public static TimeSpan HarvestDuration { get; set; } = TimeSpan.FromMinutes(5);
        public static int MysteryShipRegionIndex { get; set; } = 0;
        public static int LairRegionIndex { get; set; } = 0;

        [ConfigSection("Items")]
        public static TimeSpan DropDuration { get; set; } = TimeSpan.FromMinutes(60);
        public static int DropDistance { get; set; } = 5;
        public static int DropLayers { get; set; } = 5;
        public static int TorchRate { get; set; } = 10;

        /// <summary>
        /// 装备耐久消耗调整（%，2026-11-30 用户定案）。
        /// <para>
        /// 0 = 基准；<b>+100 = 比基准快一倍</b>（掉耐久概率 ×2）；<b>-100 = 比基准慢一倍</b>（×0.5）。
        /// 正值消耗更快、负值消耗更慢，倍率按 <c>2^(值/100)</c> 计算。
        /// </para>
        /// <para>
        /// 作用点在 <see cref="Models.PlayerObject.DamageItem"/> 的概率判定上，
        /// 所以覆盖全部耐久损耗路径（攻击 / 受击 / 挖矿 / 钓鱼 / 驯马 / 火把）。
        /// </para>
        /// </summary>
        public static int DurabilityLossPercent { get; set; } = 0;

        /// <summary>
        /// 耐久消耗调整是否<b>只对假人生效</b>（2026-11-30 用户定案）。
        /// <para>true = 只有假人吃 <see cref="DurabilityLossPercent"/>，真人保持基准；false = 所有人。</para>
        /// </summary>
        public static bool DurabilityLossPercentBotOnly { get; set; } = true;
        public static int MaxGemPurity { get; set; } = 100;
        public static TimeSpan SpecialRepairDelay { get; set; } = TimeSpan.FromHours(8);
        public static int MaxLuck { get; set; } = 7;
        public static int MaxCurse { get; set; } = -10;
        public static int CurseRate { get; set; } = 20;
        public static int LuckRate { get; set; } = 10;
        public static int MaxStrength { get; set; } = 5;
        public static int StrengthAddRate { get; set; } = 10;
        public static int StrengthLossRate { get; set; } = 20;
        public static bool DropVisibleOtherPlayers { get; set; } = false;
        public static bool EnableFortune { get; set; } = true;
        public static bool AdminStartInGamemasterMode { get; set; } = true;
        public static bool AdminStartInObserverMode { get; set; } = true;
        public static bool AdminStartInSupermanMode { get; set; } = true;

        [ConfigSection("Rates")]
        public static int ExperienceRate { get; set; } = 0;
        public static int DropRate { get; set; } = 0;
        public static int GoldRate { get; set; } = 0;
        public static int SkillRate { get; set; } = 0;
        public static int CompanionRate { get; set; } = 0;

        /// <summary>寄售上架费率：按挂单总价（单价×数量）的百分比收取，0.01 = 1%。</summary>
        public static decimal MarketPlaceFeeRate { get; set; } = 0.01M;
        /// <summary>寄售上架费最低值。</summary>
        public static int MarketPlaceFeeMinimum { get; set; } = 100;
        /// <summary>寄售成交税率：从货款中扣除，0.07 = 7%。</summary>
        public static decimal MarketPlaceTaxRate { get; set; } = 0.07M;

        [ConfigSection("Fishing")]
        public static bool FishEnablePerfectCatch { get; set; } = true;
        public static int FishNibbleChanceBase { get; set; } = 10;
        public static int FishPointsRequired { get; set; } = 50;
        public static int FishPointSuccessRewardMin { get; set; } = 2;
        public static int FishPointSuccessRewardMax { get; set; } = 5;
        public static int FishPointFailureRewardMin { get; set; } = 0;
        public static int FishPointFailureRewardMax { get; set; } = 5;

        [ConfigSection("AdminWeb")]
        public static bool AdminWebEnabled { get; set; } = true;
        public static string AdminWebHost { get; set; } = "127.0.0.1";
        public static ushort AdminWebPort { get; set; } = 8080;
        public static string AdminUserName { get; set; } = "admin";
        public static bool AdminAutoStartGameServer { get; set; } = false;

        /// <summary>
        /// 是否允许用「AdminUserName + MasterPassword」登录 Web 后台（应急入口，仅限内网）。
        /// 关闭后只能使用带 WebAdmin 权限的玩家账号登录。
        /// </summary>
        public static bool WebAllowMasterLogin { get; set; } = true;

        /// <summary>
        /// 主密码登录是否要求 TOTP 二次验证（默认关闭）。
        /// 关闭时 TOTP 功能整体失效（已绑定的也不校验），可用于手机丢失时的应急放行；
        /// 开启后若尚未绑定，登录会强制进入绑定页。
        /// </summary>
        public static bool AdminWebRequireTotp { get; set; } = false;

        /// <summary>
        /// 后台会话空闲超时（分钟）。0 = 不启用空闲超时。
        /// 浏览器每分钟心跳一次；超过该时长无任何鼠标/键盘操作 → 自动登出并跳登录页。
        /// </summary>
        public static int AdminWebIdleTimeoutMinutes { get; set; } = 30;

        /// <summary>
        /// 后台单点登录：同一账号只保留最新一次登录，后登录的会把先登录的踢下线（默认关闭，避免多设备运维被误踢）。
        /// </summary>
        public static bool AdminWebSingleSession { get; set; } = false;

        /// <summary>
        /// AI 假人系统开关组。默认全部关闭，由管理员在后台手动开启。
        /// 改动即时生效（每轮调度都重读这些静态属性），无需重启。
        /// </summary>
        [ConfigSection("Bots")]
        public static bool BotEnabled { get; set; } = false;
        /// <summary>目标在线人数（真人在线 + 假人在线）。水位 = 目标 - 真人数，夹在 Min/Max 之间。</summary>
        public static int BotTargetOnline { get; set; } = 30;

        /// <summary>
        /// 假人职业比例（2026-11-30 用户定案）。格式「战士:刺客:道士:法师」，默认 <c>1:1:2:2</c>。
        /// <para>
        /// 某一职业的**在线数**达到「目标在线数 × 该职业占比」后，跳过该职业的后续上线，
        /// 直到 4 职业总数达到目标在线数为止。配额按 <c>BotRoster.EffectiveTarget</c> 算
        /// （已含夜间缩水 + 真人挤占 + 熔断压制）。
        /// </para>
        /// <para>
        /// 留空 / 格式错误 / 全 0 = **不限制**（保持旧行为）。
        /// 若某职业号不足导致配额填不满，调度器会「放开配额补位」并打 Warn 日志。
        /// </para>
        /// </summary>
        public static string BotClassRatio { get; set; } = "1:1:2:2";
        public static int BotMinOnline { get; set; } = 0;
        public static int BotMaxOnline { get; set; } = 30;
        /// <summary>每轮调度最多新增/下线几个假人（避免同一帧 30 个登录把主循环卡死）。</summary>
        public static int BotMaxChangePerTick { get; set; } = 1;
        /// <summary>水位重算间隔（秒）。稳态补水/撤人按这个节奏。</summary>
        public static int BotRosterIntervalSeconds { get; set; } = 5;
        /// <summary>
        /// 冷启动铺量间隔（秒）：服务器起来后第一次把人铺满时，每放一个等这么久，之后转回
        /// <see cref="BotRosterIntervalSeconds"/>。默认 45 秒——D2 实测假人 45 秒已走出出生点 20 多格，
        /// 足够错开、又不至于像 5 分钟那样两小时才有人气。
        /// </summary>
        public static int BotStartupRampSeconds { get; set; } = 45;
        /// <summary>上线分步的最小/最大间隔（毫秒），连接、登录、进图每一步之间随机等待。</summary>
        public static int BotStepDelayMinMs { get; set; } = 300;
        public static int BotStepDelayMaxMs { get; set; } = 1200;
        /// <summary>
        /// 新号一次性启动金币（0 = 不发放）。
        /// <para>
        /// 默认 <b>50 万</b>，不是 5000。5000 连一趟跨图传送都不够 ——
        /// 六合石按次收费（几千金一次）、回城卷几百金一张、修装备和买药另算，
        /// 结果就是 <c>BotBrain</c> 里 <c>GoldAmount() &lt; cost</c> 判「没钱」，
        /// 跨图只能退化成 A* 逐格走，洞穴图一绕就规划失败、卡死在半路
        /// （2026-11-13 用户实测：「在比奇城打怪，触发回城后规划到潘夜村并且路线失败」）。
        /// </para>
        /// <para>
        /// 只补一次：低于本值的 10% 才发放（见 <c>BotFactory.GrantNewbieKit</c>），
        /// 有满额之后永远跳过，不会无限刷钱。假人靠打怪卖垃圾自己滚起来。
        /// </para>
        /// </summary>
        public static int BotNewbieGold { get; set; } = 500000;
        /// <summary>
        /// 新号一次性启动药水数量（红蓝**各**这么多，0 = 不发放）。
        /// <para>
        /// 默认 6 而不是 20：药是按堆叠发的，20 红 + 20 蓝 = 40 点负重，
        /// 1 级号的基础负重只有几十点，出生即超重 → 捡不了任何东西（2026-11-13 用户实测）。
        /// 而且现在有「负重预算」兜底（见 <c>BotFactory.GrantPotions</c>），
        /// 配大了也只会按剩余负重发，不会再把号压垮。
        /// </para>
        /// </summary>
        public static int BotNewbiePotionCount { get; set; } = 6;

        /// <summary>
        /// 新号一次性启动**回城卷**张数（0 = 不发放）。
        /// <para>
        /// 给 2 张的理由：回城卷只能回绑定点，而假人的绑定点是「序号取模」分的，
        /// 常在离练级图很远的城 —— 没有卷就只能腿儿着跨图，低级号在路上容易被打死。
        /// 2 张够「断药回城 → 买完卷再出来」跑通一次闭环，之后靠杂货商补货。
        /// </para>
        /// </summary>
        public static int BotNewbieTownScrollCount { get; set; } = 2;
        /// <summary>是否按等级自动补技能（法师/道士不补会一直平砍，一眼假）。</summary>
        public static bool BotAutoSkill { get; set; } = true;
        /// <summary>假人等级上限，0 = 不封顶（已决策不封顶，留这个开关只为应急）。</summary>
        public static int BotLevelCap { get; set; } = 0;
        /// <summary>允许练级的 MapInfo.Index，逗号分隔；留空 = 不限制（P0 建议填 3~5 张低级图）。</summary>
        public static string BotHuntMaps { get; set; } = string.Empty;

        /// <summary>
        /// 假人**绝对不进**的高危地图（MapInfo.Index，逗号分隔），2026-11-20 用户要求。
        /// <para>
        /// 默认幽灵船全系：入口 68、4层 69、3层 70、2层 71、1层 72、飞行甲板 73。
        /// 这些图怪等级 75、还有 250 级 BOSS，单人进去必死 —— 连**路过/中转都不许**。
        /// </para>
        /// <para>
        /// 生效点：① 跨图 A* 规划（既不作为目标，也不作为中途跳板）；
        /// ② 练级图候选；③ 六合石传送目标；④ 若假人已在图内 → 上线时直接传回绑定点。
        /// </para>
        /// </summary>
        public static string BotAvoidMaps { get; set; } = "68,69,70,71,72,73";
        /// <summary>
        /// 日志级别：0=Debug 1=Info 2=Warn 3=Error。
        /// <para>
        /// 默认 1（Info）：原来是 2，结果<b>后台「运行日志」里全是 WARN</b> ——
        /// 因为所有正常事件（死亡、补给成功、进排行榜、跨图决策）都被逼着用 Warn 才显示得出来，
        /// 级别语义彻底失效，真出异常时反而看不出来（2026-11-13 用户反馈）。
        /// 现在恢复语义：正常事件 Info、真异常 Warn、每帧细节 Debug（默认不出）。
        /// 嫌吵就调 2，只想看异常就调 3。
        /// </para>
        /// </summary>
        public static int BotLogLevel { get; set; } = 1;
        /// <summary>连续上线失败多少次后标记 Broken，不再自动拉起（后台可手动重置）。</summary>
        public static int BotMaxFailures { get; set; } = 3;

        /// <summary>
        /// 假人全局熔断（P4-5）：假人段占单核 CPU 的百分比（绝对量口径，2026-11-14 改动点 5）
        /// 连续超阈值，就把水位上限<b>临时</b>压到当前在线数。
        /// <para>
        /// 默认<b>关闭</b>。原因：阈值定多少要先看真实基线，猜一个数字上去万一误触发，
        /// 现象是「假人再也不涨了」—— 比卡顿更难发现。先在后台「假人性能」卡片观察几天
        /// （看假人段占比的平均值和峰值），确认 <see cref="BotBreakerSharePercent"/> 有余量再打开。
        /// </para>
        /// </summary>
        public static bool BotBreakerEnabled { get; set; } = false;

        /// <summary>
        /// 熔断阈值：假人段占单核 CPU 的百分比（默认 25%，即 250 ms/秒）。
        /// <para>
        /// 2026-11-14 改动点 5：原口径「占主循环百分比」会被自旋帧率稀释（帧率一变，
        /// 同一真实开销算出的占比就变，阈值失真）。现口径 <c>BotMsPerSecond / 10.0</c>，
        /// 1000ms/秒 = 100% = 占满一个核，与帧率无关，直接回答「假人段吃掉了几个核的 CPU」。
        /// </para>
        /// </summary>
        public static int BotBreakerSharePercent { get; set; } = 25;

        /// <summary>连续超标多少秒才触发（默认 60）。设太小会被单次 GC / 存库尖峰误触发。</summary>
        public static int BotBreakerTripSeconds { get; set; } = 60;

        /// <summary>耗时回落到阈值一半以下并持续多少秒才解除（默认 60）。</summary>
        public static int BotBreakerRecoverSeconds { get; set; } = 60;

        /// <summary>同一张地图上最多放几个假人练级，超了就跨图分流（防止一堆人抢一片刷怪区）。</summary>
        /// <summary>
        /// 同一张地图上最多放几个假人练级（2026-11-22 由 12 调到 18）。
        /// <para>
        /// 依据：W7 诊断日志显示「选点失败」里 **同图满员占 50.6%**（519/1025），
        /// 一半的选点尝试撞在容量上，进而触发跨图（Travel 34.6%）。
        /// 容量本身是**软上限**（满员时会忽略容量再选一次），但频繁触发说明 12 对 100 个假人太紧。
        /// </para>
        /// </summary>
        public static int BotMapCapacity { get; set; } = 18;

        /// <summary>
        /// 真人优先：已经被真人打过的怪（引擎的 <c>MonsterObject.EXPOwner</c> = 谁先打谁拥有）假人不再抢。
        /// <para>
        /// 不开这个，假人会围着真人正在打的怪一起砍 —— 这是真人最容易察觉、也最容易反感的一条。
        /// </para>
        /// </summary>
        public static bool BotRespectRealPlayerTags { get; set; } = true;

        /// <summary>BOSS 留给真人：假人跳过 <c>MonsterInfo.IsBoss</c> 的怪（抢掉落 + 容易被围死）。</summary>
        public static bool BotSkipBoss { get; set; } = true;

        /// <summary>
        /// 假人说话总开关（默认关）。
        /// <para>
        /// 关着的时候假人一句不说；开着才按 <c>Bots/chat.txt</c> 的语料说话。
        /// 默认关是因为它会往全服聊天频道和 <c>Logs.txt</c> 里写字，属于「上线前要人确认」的行为。
        /// </para>
        /// </summary>
        public static bool BotChatEnabled { get; set; } = false;

        /// <summary>同一个假人两次说话的最小间隔（秒）。默认 15 分钟。</summary>
        public static int BotChatIntervalMinSeconds { get; set; } = 900;

        /// <summary>同一个假人两次说话的最大间隔（秒）。默认 40 分钟。</summary>
        public static int BotChatIntervalMaxSeconds { get; set; } = 2400;

        /// <summary>是否允许上世界频道（<c>!@</c>）。关掉就只在本图普通频道说话。</summary>
        public static bool BotChatWorldEnabled { get; set; } = true;

        /// <summary>世界频道的最低等级。引擎硬要求 33 级，配低了也发不出去。</summary>
        public static int BotChatWorldMinLevel { get; set; } = 33;

        /// <summary>说世界频道的概率（0~100）。默认 35%，其余走本图普通频道。</summary>
        public static int BotChatWorldPercent { get; set; } = 35;

        /// <summary>全服两次世界频道说话的最小间隔（秒）。防止几个假人同时刷世界。</summary>
        public static int BotChatWorldCooldownSeconds { get; set; } = 40;

        /// <summary>
        /// 走路停顿（P2-2）：每走 5~15 步随机站 0.4~1.2 秒，消除「机器人匀速巡逻」的观感。
        /// 打架 / 掉血 / 目标贴脸时会自动打断。
        /// </summary>
        public static bool BotWalkPauseEnabled { get; set; } = true;

        /// <summary>
        /// 假人跑动（P2-7）：直线连续无阻挡时按「跑」移动（distance=2，600ms 走 2 格），
        /// 转弯 / 最后一步 / 被挡时退回「走」（distance=1）。复刻真人「直线跑、转弯走」的观感，
        /// 同时把移动效率从 1 格/600ms 提升到 2 格/600ms（跑速是走的 2 倍）。
        /// 关闭则永远走（与改造前一致）。
        /// </summary>
        public static bool BotRunEnabled { get; set; } = true;

        /// <summary>城里闲逛（P2-3）：补给/卖货办完后按概率在主城多待 1~3 分钟，让城里有人。</summary>
        public static bool BotTownStrollEnabled { get; set; } = true;

        /// <summary>闲逛概率（0~100），默认 30%。</summary>
        public static int BotTownStrollPercent { get; set; } = 30;

        /// <summary>
        /// 误操作（P2-5）：极小概率走岔一步，破「完美脚本」感。
        /// <para>默认开启但概率极低（0.5%）、每小时最多 2 次、血 &lt; 30% 与安全区不触发。</para>
        /// </summary>
        public static bool BotMistakeEnabled { get; set; } = true;

        /// <summary>每个假人每小时最多犯几次错。硬上限，别调太高。</summary>
        public static int BotMistakePerHour { get; set; } = 2;

        /// <summary>
        /// 作息（P2-6）：夜间时段把在线目标按比例缩水。
        /// 缩水是「一个一个下线」（受 <see cref="BotMaxChangePerTick"/> 约束），不是整点集体消失。
        /// </summary>
        public static bool BotNightEnabled { get; set; } = true;

        /// <summary>夜间时段起点（0~23）。默认 1 点。</summary>
        public static int BotNightMinHour { get; set; } = 1;

        /// <summary>夜间时段终点（0~23，不含）。默认 7 点。与起点相等 = 不启用。</summary>
        public static int BotNightMaxHour { get; set; } = 7;

        /// <summary>夜间目标百分比（默认 50 = 减半）。</summary>
        public static int BotNightScalePercent { get; set; } = 50;

        /// <summary>
        /// 换图流动（P2-4）：在同一张图待满 25~45 分钟后，按等级段随机换一张练级图。
        /// 目的不是效率，是让地图上的人「在流动」。复用 90 秒换图冷却 + 5 分钟防折返。
        /// </summary>
        public static bool BotMapRotateEnabled { get; set; } = true;

        /// <summary>
        /// 社交总开关（P3）。关着的时候行会 / 组队 / 交易 / PK 全部不动作。
        /// <para>
        /// 三条硬禁令写在 <see cref="Server.Bots.BotSocial"/> 里：不邀请真人、不私聊真人、不向真人发起交易。
        /// </para>
        /// </summary>
        public static bool BotSocialEnabled { get; set; } = false;

        /// <summary>假人行会（P3-1）。需要 <see cref="BotSocialEnabled"/> 一起打开。</summary>
        public static bool BotGuildEnabled { get; set; } = true;

        /// <summary>要建几个假人行会（不超过 <see cref="BotGuildNames"/> 的条数）。</summary>
        public static int BotGuildCount { get; set; } = 5;

        /// <summary>
        /// 假人要建的行会名，逗号（或分号）分隔。
        /// <para>
        /// <b>⚠ 已停用（2026-11-22）</b>：行会名**唯一来源是 <c>Bots/guilds.txt</c>**，
        /// 本配置不再参与逻辑，保留字段只为兼容旧 ini 文件、不报未知键。
        /// 名单文件用后台「服务器配置 → 初始化行会名单」创建；文件缺失时行会流程全部暂停。
        /// </para>
        /// <para>
        /// 2026-11-22 起**支持中文**：<c>Globals.GuildNameRegex</c> 已放开 CJK 字符，
        /// 2~15 个字符（中文一字算一个）。名字重复会被引擎拒绝，所以列表里别写重复项。
        /// </para>
        /// </summary>
        public static string BotGuildNames { get; set; } = "明月楼,旧时光,铁血同盟,听雨轩,长安城";

        /// <summary>建会资格等级（真人客户端也是 30 级才能建会）。</summary>
        public static int BotGuildMinLevel { get; set; } = 30;

        /// <summary>
        /// **建会人数上限**（后台文案，P105 2026-12-02 用户定案）。
        /// <para>
        /// 建会时买多少「成员格」（每格 100 万金币），引擎的
        /// <c>MemberLimit = 10 + 这个值</c>。默认 20 → **30 个位置/会**。
        /// </para>
        /// <para>
        /// 建会金币**不再用固定注资额**（原 <c>BotGuildGrantGold</c> 已删）：
        /// 建会前一步按「建会成本 + 500 万缓冲」自动补差额，见 <c>BotSocial.CreateGuild</c>。
        /// </para>
        /// </summary>
        public static int BotGuildMembers { get; set; } = 20;

        /// <summary>
        /// 每个假人行会最多放几个**假人**（2026-11-22）。
        /// <para>
        /// 引擎的 <c>MemberLimit</c> 是「10 + <see cref="BotGuildMembers"/>」= 30，
        /// 这个值只限制假人数量，剩下的位置留给真人玩家。
        /// 默认 20 → 每会 20 假人 + 10 真人位；5 个会正好装下 100 个假人。
        /// </para>
        /// </summary>
        public static int BotGuildBotLimit { get; set; } = 20;

        /// <summary>
        /// 换会时相邻两次退会的最小间隔（分钟，2026-11-22）。
        /// <para>
        /// 退会要向全会广播 <c>GuildKick</c> / <c>GuildChanged</c>，100 个假人同时退会
        /// 会顶住主循环、客户端也会刷出一片「XX 离开了行会」。用户要求「间隔退会」。
        /// </para>
        /// </summary>
        public static int BotGuildLeaveMinMinutes { get; set; } = 10;

        /// <summary>换会时相邻两次退会的最大间隔（分钟，2026-11-22）。</summary>
        public static int BotGuildLeaveMaxMinutes { get; set; } = 60;

        /// <summary>
        /// 红名 PK（P3-4）。<b>会主动攻击真人红名</b>，是整个假人系统里唯一这么做的功能。
        /// 只打红名、只吓唬（对方血 &lt; 30% 收手）、有分钟级间隔。
        /// </summary>
        public static bool BotPkEnabled { get; set; } = true;

        /// <summary>同一个假人两次主动 PK 的最小间隔（分钟）。默认 30。</summary>
        public static int BotPkIntervalMinutes { get; set; } = 30;

        /// <summary>发现红名的半径（格）。默认 8。</summary>
        public static int BotPkRadius { get; set; } = 8;

        /// <summary>
        /// 假人互组（P3-2）：同图、等级接近、都没队的假人互相组队。
        /// 只影响观感（城里/野外有队伍），不影响各自练级路线。
        /// </summary>
        public static bool BotGroupEnabled { get; set; } = true;

        /// <summary>组队的最低等级（太低级的号组队没意义，也容易被当成脚本）。</summary>
        public static int BotGroupMinLevel { get; set; } = 5;

        /// <summary>组队的最大等级差。超过这个差距引擎分经验也不划算。</summary>
        public static int BotGroupLevelGap { get; set; } = 5;

        /// <summary>
        /// 假人和平攻击模式（2026-11-25）。
        /// <para>
        /// 打开后假人上线即把 <c>AttackMode</c> 强制设为 <c>Peace</c>：<b>不攻击任何玩家</b>
        /// （含红名、含他人宠物/傀儡），也不主动 PK；群攻 AOE 同样被引擎的
        /// <c>CanAttackTarget</c> 拦下，不会误伤队友或路人。打怪、治疗队友均不受影响
        /// （<c>CanHelpTarget</c> 在 Peace 下对所有玩家返回 true）。
        /// </para>
        /// <para>
        /// <b>暂定全和平</b>：后期若要「遇红名随机决定打不打」，把本开关关掉并另加红名判定，
        /// 不要在 <c>BotBrain</c> 里硬写模式 —— 单一来源在 <c>BotSession.StepEnter</c>。
        /// </para>
        /// </summary>
        public static bool BotAttackModePeace { get; set; } = true;

        /// <summary>
        /// 组队协同总开关（2026-11-25，P0）。
        /// <para>
        /// 打开后走新的<b>编队器</b>（<see cref="Server.Bots.BotSocial"/> 的 <c>BuildTeams</c>）：
        /// 只在安全区按职业配比凑 6 人队（1 战 + 2 道 + 2 法 + 1 刺），缺员降 5 人，&lt;5 人不组。
        /// 队员跟随队长移动，且<b>禁止自主跨图 / 传送 / 卖货</b>（回城补给仍允许，生存优先）。
        /// </para>
        /// <para>关掉即恢复原来的「随机两人一组」观感组队。</para>
        /// </summary>
        public static bool BotTeamEnabled { get; set; } = false;

        /// <summary>满编队伍人数（默认 6：1 战 + 2 道 + 2 法 + 1 刺）。</summary>
        public static int BotTeamSize { get; set; } = 6;

        /// <summary>
        /// **全局队伍数量上限**（默认 3，D-13 2026-11-27）。
        /// <para>
        /// 逻辑树 §1 一直写着这个上限，但代码里从来没实现 → 编队器每 45 秒最多组 2 队、
        /// 没有总量限制 → 队伍一路累积。实测 16 支（96 人）全挤在失乐园：
        /// 城里互相挡路 → 队员距离 >45 触发点名 → 队长反复 Idle→Travel，**谁也走不出去**。
        /// </para>
        /// <para>3 队 = 18 人，主城还能正常通行；调大要同步看 `BotTeamMapCapacity`。</para>
        /// </summary>
        public static int BotTeamCount { get; set; } = 3;

        /// <summary>
        /// 队伍最小可用人数（2026-11-25 用户定案：剩 5 人继续打，**剩 ≤4 人整队解散**）。
        /// <para>配置值是「解散阈值」：成员数 &lt; 该值即解散（默认 5 → 剩 4 人解散）。</para>
        /// </summary>
        public static int BotTeamMinSize { get; set; } = 5;

        /// <summary>
        /// 集合判定半径（格，默认 40，2026-11-26 实测从 30 再放宽）：全员都在队长这个范围内才算集合完成。
        /// <para>
        /// 15 → 25 → 30 → 40 的演进：15 太挤、25/30 反复出现「最远 31 格差 1 格」卡死
        /// （T1 现场：全员到齐但集合=0s 永远不完成，队长过图也不等）。
        /// </para>
        /// </summary>
        public static int BotTeamAssembleRadius { get; set; } = 40;

        /// <summary>
        /// 集合超时（秒，默认 300，M1 2026-11-26）：到点还没齐 → **同图即出发**（不再要求走拢）。
        /// <para>
        /// 人齐时仍由 `AllMembersNear` 立即出发，本项只在「等不到」时降级 —— 不是「硬等 5 分钟」。
        /// </para>
        /// </summary>
        public static int BotTeamAssembleTimeoutSeconds { get; set; } = 300;

        /// <summary>
        /// 过图后等待超时（秒，默认 180，M2）：队长换图后等全员到齐，超时就继续走。
        /// <para>
        /// 没有这个出口时，一个永远到不了的队员会让队长停在中间图无限等
        /// （队员走传送直达终点图、队长却在中间图要求「全员同图」）。
        /// </para>
        /// </summary>
        public static int BotTeamRegroupWaitTimeoutSeconds { get; set; } = 180;

        /// <summary>
        /// 战斗态经验线（格，默认 18，M4）：队员超出这个距离，队长停止推进（等其进线）。
        /// <para>
        /// 18 = `Config.MaxViewRange`，组队经验/掉落的共享上限；超过 18 格的队员拿不到经验。
        /// </para>
        /// </summary>
        public static int BotTeamFightRadius { get; set; } = 18;

        /// <summary>推进清空半径（格，默认 6，M6）：锚点这个范围内没怪才允许继续前进。</summary>
        public static int BotTeamAdvanceClearRadius { get; set; } = 6;

        /// <summary>推进单步距离（格，默认 12，M6）：每次最多前进这么多，再清一遍。</summary>
        public static int BotTeamAdvanceStep { get; set; } = 12;

        /// <summary>
        /// 单次点名等待上限（秒，默认 120，D-3 2026-11-26 实测新增）。
        /// <para>
        /// 超过就记一次失败并继续走 —— 否则一个卡住的队员能把队长永久钉在原地
        /// （实测：每 30 秒「带队 → 等掉队 → Idle → 再带队」，一步没走出去）。
        /// </para>
        /// </summary>
        public static int BotTeamMarchWaitTimeoutSeconds { get; set; } = 120;

        /// <summary>队员死亡后等道士复活的时长（秒，默认 20，M7；0 = 立即退队）。</summary>
        public static int BotTeamWaitResurrectSeconds { get; set; } = 20;

        /// <summary>全队撤退血量阈值（%，默认 30，M8）：存活成员 ≥3 人低于此值 → 整队后撤。</summary>
        public static int BotTeamRetreatHpPercent { get; set; } = 30;

        /// <summary>
        /// 过图后等待半径（格，默认 15，2026-11-26 用户定案）。
        /// <para>
        /// **与 <see cref="BotTeamAssembleRadius"/>（40）分开**：集合在城里可以宽松（人多、安全区大），
        /// 但「过图后等齐」必须真的挨在一起 —— 复用 40 时，队员只要跟到入口 40 格内就算齐，
        /// 队长继续走、一个人冲进 2 层被 18 只怪围死（现场 T1 17:39）。
        /// </para>
        /// </summary>
        public static int BotTeamRegroupRadius { get; set; } = 15;

        /// <summary>
        /// 行进点名半径（格，默认 45，2026-11-26 实测从 35 再放宽）。
        /// <para>
        /// **必须大于 <see cref="BotTeamAssembleRadius"/>**：20 → 35 → 45。
        /// 35 时实测队员卡在 36 格边缘反复触发点名，队长每 15 秒「启动 Travel → 1 秒被打断」。
        /// </para>
        /// </summary>
        public static int BotTeamMarchRadius { get; set; } = 45;

        /// <summary>
        /// 无进展摘人时间（分钟，默认 10）：某队员与队长的距离在这个时间内一次都没有缩短 → 判卡死、摘出队伍。
        /// <para>替代时间超时：不催人，只止损（用户 2026-11-25 定案「不设超时」）。</para>
        /// </summary>
        public static int BotTeamNoProgressMinutes { get; set; } = 10;

        /// <summary>
        /// 【已废弃，M13 2026-11-26】安全图例外已取消（用户定案「每次过图都要等齐，没有例外」）。
        /// 保留属性只为兼容老 ini 的显式键，逻辑里不再读取。
        /// </summary>
        [Obsolete("安全图例外已取消，逻辑不再读取；保留仅为兼容老 ini。")]
        public static int BotTeamSafeMapLevelGap { get; set; } = 5;

        /// <summary>
        /// 死亡后不进队冷却（分钟，默认 5，2026-11-25 v2 用户定案）。
        /// <para>复活 2 秒 + 回城 + 补给大约就是这个时间；冷却期内不进队，避免「刚复活就被拉进集合」。</para>
        /// </summary>
        public static int BotTeamDeathCooldownMinutes { get; set; } = 5;

        /// <summary>
        /// 战士开火兜底（秒，默认 3）：战士锁定目标后超过这个时间还没出手 → 远程自动开火。
        /// <para>防「战士被怪围住打不到目标，远程干看着全队团灭」（用户 2026-11-25 定案）。</para>
        /// </summary>
        public static int BotTeamEngageTimeoutSeconds { get; set; } = 3;

        /// <summary>
        /// 群攻触发怪数（默认 3）：**战士周围**这个范围内 ≥N 只怪 → 远程改用群攻。
        /// <para>判据看战士周围（怪都围着战士），不是看远程目标周围（用户 2026-11-25 定案）。</para>
        /// </summary>
        public static int BotTeamGroupAttackCount { get; set; } = 3;

        /// <summary>跟随距离（格）：与队长超过这个距离才开始靠拢。</summary>
        public static int BotTeamFollowDistance { get; set; } = 8;

        /// <summary>掉队距离（格）：超过这个距离立刻放弃当前动作、全速归队。</summary>
        public static int BotTeamRegroupDistance { get; set; } = 15;

        /// <summary>队内最大等级差（默认 8；比旧 <see cref="BotGroupLevelGap"/> 宽，便于凑齐职业）。</summary>
        public static int BotTeamMaxLevelGap { get; set; } = 8;

        /// <summary>
        /// 允许组队的地图索引（逗号分隔）。<b>留空 = 不限图</b>。
        /// 灰度时只填密集图（石刻墓穴 2 层等），确认有效后再扩。
        /// <para>
        /// 语义（2026-11-25 二次修正）：这是队伍的<b>目标图</b> —— 队长不在该图就一直带队过去；
        /// 组队本身不受它限制（安全区即可组）。
        /// </para>
        /// </summary>
        public static string BotTeamMaps { get; set; } = string.Empty;

        /// <summary>
        /// 队伍图的地图容量（2026-11-25 实测修正）。
        /// <para>
        /// 一队 6 人，按人头算 3 队就把 <see cref="BotMapCapacity"/>（默认 18）撑爆 ——
        /// 生产实测 7 队被带队拉进石刻墓穴 2 层，容量 18 被撑到 36/18，
        /// 队长选不出刷怪点，**原地卡了 20 分钟**。
        /// </para>
        /// <para>
        /// 现在有两层保护：① 队伍在 <see cref="CountBotsOnMap"/> 里只算 1 个名额；
        /// ② 队伍成员在目标图用这个容量（默认 45，2026-11-27 从 30 提高：实测失乐园挤 24~27 人时
        /// `同图满员 24/18` 会把 A\* 起点判成走不通，队伍卡在主城出不去）。
        /// </para>
        /// </summary>
        public static int BotTeamMapCapacity { get; set; } = 45;

        /// <summary>刺客护卫（P3）：远程队友被近身时由刺客接手清怪，法师不必自己脱离。</summary>
        public static bool BotTeamGuard { get; set; } = false;

        /// <summary>刺客接单半径（格）：以被袭击的远程队友为中心，超出不追。</summary>
        public static int BotTeamGuardRadius { get; set; } = 10;

        /// <summary>刺客掉队回位距离（格）：与队伍超过这个距离立刻放弃目标归队。</summary>
        public static int BotTeamGuardReturnDistance { get; set; } = 12;

        /// <summary>刺客单个护卫目标的处理超时（秒），超时回游走位。</summary>
        public static int BotTeamGuardTimeoutSeconds { get; set; } = 15;

        /// <summary>
        /// 榜首降速（P4-4）：假人连续占住排行榜前几名就暂停练级，把位置让给真人。
        /// <para>
        /// 这是「不设等级封顶」的配套措施 —— 封顶会让等级停成一条直线，比占榜还假；
        /// 降速是「跑一阵、歇两小时」，看起来像玩家自己下线了。
        /// </para>
        /// </summary>
        public static bool BotTopSlowEnabled { get; set; } = true;

        /// <summary>「前几名」算占榜。默认 3。</summary>
        public static int BotTopRankLimit { get; set; } = 3;

        /// <summary>连续占榜多少分钟后开始降速。默认 30 分钟。</summary>
        public static int BotTopHoldMinutes { get; set; } = 30;

        /// <summary>降速持续多少分钟。默认 120 分钟（2 小时）。</summary>
        public static int BotTopSlowMinutes { get; set; } = 120;

        /// <summary>
        /// 降速的等级门槛（2026-11-13）：低于这个等级<b>永不降速</b>，连计时都不开始。
        /// <para>
        /// 为什么要有：降速原本只看「是否在前 N 名」。真人普遍还在 60 级以下时，
        /// 30 个假人会把前 3 名长期占死，然后集体被降速 —— 假人既不长个也不干活，
        /// 白白浪费在线水位（在线人数是给别人看的，站着不动比不在线更难看）。
        /// </para>
        /// <para>
        /// 75 是「假人该开始让位」的分界：到这一级已经跑完大半练级曲线，
        /// 再往上（75~100）本来就是给真人留的空间。
        /// </para>
        /// </summary>
        public static int BotTopSlowMinLevel { get; set; } = 75;

        /// <summary>
        /// 假人转生的等级下限（含）。与 <see cref="BotRebirthMaxLevel"/> 一起构成
        /// 「每个假人自己的转生阈值」区间，默认 75~100。
        /// <para>
        /// 不是「到 75 就转」：阈值 = <c>Min + Hash(角色名+转生次数) % (Max-Min+1)</c>，
        /// 每个假人一个固定值，转生一次重抽一次。这样 30 个假人不会同一时刻集体转生
        /// （那一下在线等级会整齐地掉到 1 级，比不转还假）。
        /// </para>
        /// </summary>
        public static int BotRebirthMinLevel { get; set; } = 75;

        /// <summary>
        /// 假人转生的等级上限（含）。默认 100 = 练到顶必转。
        /// <para>
        /// 最终阈值还会被 <see cref="MaxLevel"/> 夹一次：夹完等于上限时到顶必转，
        /// 不会出现「阈值 100 但上限 90 → 永远等不到」的卡死。
        /// </para>
        /// </summary>
        public static int BotRebirthMaxLevel { get; set; } = 100;


        /// <summary>红药低于这个瓶数就回城补给（0 = 不自动补给）。</summary>
        public static int BotRestockPotionLow { get; set; } = 5;
        /// <summary>每次补给买多少瓶红药。</summary>
        /// <summary>
        /// 是否优先买**零负重**药（生命丸 / 魔法丸 系列，2026-11-27 用户定案）。
        /// <para>
        /// 药店实测（tools/itemq shops）：生命丸 I~IV、魔法丸 I~IV 都是 Weight=0、堆叠 750，
        /// 一格装 750 瓶，完全不受负重限制；金创药/魔法药 IV、V 档每瓶重 3。
        /// 代价是单价贵 2~3 倍（生命丸 IV 3500 / 金创药 V 2500，但恢复量 170 vs 250）。
        /// </para>
        /// </summary>
        public static bool BotRestockPreferZeroWeight { get; set; } = true;

        /// <summary>
        /// 零负重模式下每种药的目标数量（默认 750 = 堆叠上限，2026-11-27 用户定案）。
        /// <para>750 瓶生命丸(IV) ≈ 263 万金币，红+蓝合计 ≈ 578 万，在 1000 万援助金币以内。</para>
        /// </summary>
        public static int BotRestockPotionTargetCount { get; set; } = 750;

        /// <summary>战士红药目标（2026-11-27：按职业分开，且受负重动态封顶）。</summary>
        public static int BotRestockRedWarrior { get; set; } = 75;

        /// <summary>
        /// 战士蓝药目标（P24，2026-11-28 用户要求）。
        /// <para>
        /// 战士 24 级起有耗蓝技能（<see cref="Server.Bots.BotItemRules.WarriorManaPotionLevel"/>），
        /// 但补给分支原来写死 `blueCfg = 0`，一个蓝药都不买 → 技能放不出来。
        /// </para>
        /// </summary>
        public static int BotRestockBlueWarrior { get; set; } = 20;

        /// <summary>刺客红药目标。</summary>
        public static int BotRestockRedAssassin { get; set; } = 60;

        /// <summary>刺客蓝药目标（P24，2026-11-28 用户要求）：刺客技能同样耗蓝。</summary>
        public static int BotRestockBlueAssassin { get; set; } = 20;

        /// <summary>法师红药目标（血少，主要靠盾和风筝）。</summary>
        public static int BotRestockRedWizard { get; set; } = 10;

        /// <summary>法师蓝药目标（耗蓝大头）。</summary>
        public static int BotRestockBlueWizard { get; set; } = 40;

        /// <summary>道士红药目标（有治疗术，红药需求低）。</summary>
        public static int BotRestockRedTaoist { get; set; } = 20;

        /// <summary>道士蓝药目标（治疗 + 施毒）。</summary>
        public static int BotRestockBlueTaoist { get; set; } = 40;

        /// <summary>
        /// 旧的红药目标（2026-11-27 起不再用于计算，仅兼容老 ini；新逻辑见 BotRestockRed*）。
        /// </summary>
        public static int BotRestockBuyRed { get; set; } = 20;
        /// <summary>每次补给买多少瓶蓝药（法师/道士用，战士用不上会剩下）。</summary>
        public static int BotRestockBuyBlue { get; set; } = 10;
        /// <summary>
        /// 每次补给顺路买多少张回城卷（0 = 不买）。
        /// <para>
        /// 回城卷（ItemInfo 156，价 500）是「断药后一秒回主城」的道具：
        /// 断药时最费时间的不是买药，是走回主城（实测 60 秒以上）。
        /// 假人用它省下这段路，用来在城外多打一会儿怪。
        /// </para>
        /// <para>
        /// 回城卷在**杂货商**处卖（药店只卖药，是两个不同的 NPC），
        /// 所以一次回城要跑两趟：先药店买药，再杂货商买卷。
        /// </para>
        /// </summary>
        public static int BotRestockBuyTownScroll { get; set; } = 12;

        /// <summary>
        /// 一键出售倍数（回收功能，2026-11-22）。
        /// 出售单价 = ItemInfo.Price（数据库价格）× OneKeySellMultiplier。
        /// 服务端直接改此配置即生效，无需改代码、无需重新编译。
        /// </summary>
        public static double OneKeySellMultiplier { get; set; } = 1.0;

        // P101（2026-12-02 用户定案）：**删除 `BotRestockPotionLevel`（药品保留等级）**。
        //
        // 它原本用于「OneKeySell 时按等级卖掉低级的红蓝药」，但 `背包保护` 早已
        // 无条件保留**所有**红蓝药 + 卷/符/毒 —— 参数传进去也从不生效（`蓝红药保留` 无调用点）。
        // 后台那个「药品保留等级」输入框是死设置，删掉避免误导。

        /// <summary>
        /// 假人金币援助开关（2026-11-22）。**只对假人有效**，真人玩家完全不受影响。
        /// <para>
        /// 触发点：回城补给进门时（在「一键出售」之后、记基线之前）。
        /// 自身金币 &lt; <see cref="BotGoldAidTarget"/> → 补齐到该值；≥ 该值 → 不援助，流程照常。
        /// </para>
        /// <para>
        /// 为什么需要：法师 25~26 级会掉进「死亡→没钱→买不起蓝药→不能施法→平砍无伤害
        /// →收入≈0」的死循环（实测一个法师从 17.5 万掉到 75 金币，
        /// 同期战士 588 万、道士 572 万、刺客 4842 万）。
        /// </para>
        /// </summary>
        public static bool BotGoldAidEnabled { get; set; } = true;

        /// <summary>金币援助目标金额（默认 50 万）。低于它才补，补到这个数为止。</summary>
        public static long BotGoldAidTarget { get; set; } = 500000;

        public static void LoadVersion()
        {
            try
            {
                string versionPath = PlatformPath.Resolve(VersionPath);
                if (File.Exists(versionPath))
                    using (FileStream stream = File.OpenRead(versionPath))
                    using (SHA256 sha256 = SHA256.Create())
                    {
                        ClientHash = sha256.ComputeHash(stream);
                    }
                else ClientHash = null;
            }
            catch (Exception ex)
            {
                SEnvir.Log(ex.ToString());
            }
        }
    }
}
