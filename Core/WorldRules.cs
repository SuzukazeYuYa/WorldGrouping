namespace WorldGrouping;

/// <summary>
/// 一条 World.exd 行改写规则。
/// <para>
/// Expected* 是改包前的原值，用于确认定位到的确实是当前版本的 World 表；
/// Target* 是恢复大区分组后应写入的值。
/// </para>
/// </summary>
internal sealed record WorldPatchRule(
    uint RowId,
    string InternalName,
    string DisplayName,
    byte ExpectedUnknown11,
    byte TargetDataCenter,
    byte TargetLogicalDataCenter,
    byte ExpectedDataCenter = 101,
    byte ExpectedLogicalDataCenter = 101,
    byte ExpectedUserType = 101,
    byte ExpectedRegion = 2,
    byte ExpectedPackedBool13 = 0);

/// <summary>
/// 从 XivWorldGrouping 的 WorldPatchRules 移植而来的固定规则表。
/// 国服把原来四个大区合并为一个（101），这里把需要恢复归属的 23 行改回 102/103/104。
/// </summary>
internal static class WorldRules
{
    internal static readonly IReadOnlyList<WorldPatchRule> All =
    [
        new(168,  "Namazu",           "鲶鱼精",     6, 102, 102),
        new(190,  "Mameshiba",        "豆豆柴",     6, 102, 102),
        new(1043, "ZiShuiZhanQiao",   "紫水栈桥",   2, 103, 103),
        new(1045, "MoDuNa",           "摩杜纳",     2, 103, 103),
        new(1076, "BaiJinHuanXiang",  "白金幻象",   2, 102, 102),
        new(1106, "JingYuZhuangYuan", "静语庄园",   2, 103, 103),
        new(1113, "LvRenZhanQiao",    "旅人栈桥",   2, 102, 102),
        new(1121, "FuXiaoZhiJian",    "拂晓之间",   2, 102, 102),
        new(1166, "Longchaoshendian", "龙巢神殿",   2, 102, 102),
        new(1169, "YanXia",           "延夏",       2, 103, 103),
        new(1170, "ChaoFengTing",     "潮风亭",     2, 102, 102),
        new(1171, "ShenQuanHen",      "神拳痕",     2, 102, 102),
        new(1172, "BaiYinXiang",      "白银乡",     2, 102, 102),
        new(1176, "MengYuBaoJing",    "梦羽宝境",   2, 102, 102),
        new(1177, "HaiMaoChaWu",      "海猫茶屋",   2, 103, 103),
        new(1178, "RouFengHaiWan",    "柔风海湾",   2, 103, 103),
        new(1179, "HuPoYuan",         "琥珀原",     2, 103, 103),
        new(1180, "TaiYangHaiAn2",    "太阳海岸",   2, 104, 104),
        new(1183, "YinLeiHu2",        "银泪湖",     2, 104, 104),
        new(1186, "YiXiuJiaDe2",      "伊修加德",   2, 104, 104),
        new(1192, "ShuiJingTa2",      "水晶塔",     2, 104, 104),
        new(1200, "YaMaWuLuoTi",      "亚马乌罗提", 2, 104, 104),
        new(1201, "HongChaChuan2",    "红茶川",     2, 104, 104),
    ];

    /// <summary>补丁恢复出的三个目标大区，按游戏原顺序排列。</summary>
    internal static readonly byte[] TargetDataCenters = [102, 103, 104];

    internal static string DataCenterName(byte id) => id switch
    {
        101 => "陆行鸟",
        102 => "莫古力",
        103 => "猫小胖",
        104 => "豆豆柴",
        _ => $"未知({id})",
    };

    internal static string CurrentDataCenterText(byte dataCenter, byte logicalDataCenter)
    {
        if (dataCenter != logicalDataCenter)
            return $"{dataCenter}/{logicalDataCenter}（字段不一致）";

        return dataCenter switch
        {
            101 => "陆行鸟（合并后原值）",
            102 or 103 or 104 => DataCenterName(dataCenter),
            _ => $"未知({dataCenter})",
        };
    }
}
