namespace Server.Web.Models;

public sealed record ConfigurationField(
    string Section,
    string Name,
    string DisplayName,
    Type ValueType,
    string Value,
    bool IsSecret,
    string ApplyMode);

public sealed record ConfigurationSectionModel(string Name, string DisplayName, IReadOnlyList<ConfigurationField> Fields);

/// <summary>
/// 配置页「地图索引」下拉项（2026-11-28）：索引 + 地图名 + 是否洞穴类。
/// <para>
/// <c>IsCave</c> 供「组队目标地图索引」过滤用 —— 组队只去洞穴/神殿/墓穴这类刷怪图，
/// 不去城镇、野外平原。
/// </para>
/// </summary>
public sealed record MapOption(int Index, string Name, bool IsCave);
