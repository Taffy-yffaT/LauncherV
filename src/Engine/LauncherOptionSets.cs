namespace LauncherVI.Engine;

/// <summary>
/// 界面选项集与规范化白名单的唯一来源。
///
/// 以前每个 Pane 各自维护一份 (Key, Value) 数组，<see cref="LauncherSettings"/> 又
/// 单独维护一份 Normalize 白名单，两边只靠人肉保持一致，于是出现了「界面能选的值
/// 引擎不接受」「保存瞬间被 Normalize 抹掉」这类静默改写。这里把三份数据收到一处：
///
/// <list type="bullet">
/// <item>UI 选项集 —— 必须能原样通过 <see cref="LauncherSettings.Normalize"/>；</item>
/// <item>Normalize 白名单 —— 必须覆盖 UI 选项集，且不得引入引擎契约外的值；</item>
/// <item>适配器契约 —— <c>Resources/adapters.json</c> 里每个 port 自己声明的
///   <c>options</c>，由 <c>tests/adapter-contract</c> 断言前两者都是它的子集。</item>
/// </list>
///
/// 本文件刻意不引用 WinUI：测试项目可以直接编译它，不需要 UI 依赖。
/// </summary>
internal static class LauncherOptionSets
{
    /// <summary>
    /// 分辨率档。适配器契约只有三档：<c>1440</c>、<c>1080to1440</c>（内部 1080p
    /// 升采样到 1440p）、<c>4k</c>。UI 曾经提供 1080/900/720/自定义四档，全都不在
    /// 契约内，会在 <c>ReconcileParams</c> 里被静默回退成 1440。
    /// </summary>
    internal static readonly (string Key, string Value)[] Resolutions =
    [
        ("launchParamsRes1440", "1440"),
        ("launchParamsRes1080to1440", "1080to1440"),
        ("launchParamsRes4k", "4k"),
    ];

    /// <summary>DLSS 档位：是所有适配器 <c>dlss.options</c> 的交集。</summary>
    internal static readonly (string Key, string Value)[] DlssModes =
    [
        ("launchParamsDlssQuality", "quality"),
        ("launchParamsDlssBalanced", "balanced"),
        ("launchParamsDlssPerformance", "performance"),
        ("launchParamsDlssOff", "off"),
    ];

    /// <summary>
    /// 帧生成类型。适配器契约是 <c>auto/dlss/fsr/fsr4</c>；界面曾经提供 <c>off</c>，
    /// 而 <c>off</c> 既不在契约里、也不在 Normalize 白名单里（关闭帧生成靠倍率 0 表达）。
    /// </summary>
    internal static readonly (string Key, string Value)[] FgTypes =
    [
        ("launchParamsFgAuto", "auto"),
        ("launchParamsFgDlss", "dlss"),
        ("launchParamsFgFsr", "fsr"),
        ("launchParamsFgFsr4", "fsr4"),
    ];

    /// <summary>帧生成倍率（0 = 关闭，2/3/4 = 多帧生成），供设置页与右侧浮层共用。</summary>
    internal static readonly (string Key, int Value)[] FramegenMultipliers =
    [
        ("launchParamsFgMultiOff", 0),
        ("launchParamsFgMulti2x", 2),
        ("launchParamsFgMulti3x", 3),
        ("launchParamsFgMulti4x", 4),
    ];

    internal static readonly (string Key, string Value)[] RayTracingModes =
    [
        ("launchParamsRtOff", "off"),
        ("launchParamsRtLow", "low"),
        ("launchParamsRtMedium", "medium"),
        ("launchParamsRtHigh", "high"),
        ("launchParamsRtUltra", "ultra"),
    ];

    internal static readonly (string Key, string Value)[] TextureQualityModes =
    [
        ("launchParamsTexLow", "low"),
        ("launchParamsTexMedium", "medium"),
        ("launchParamsTexHigh", "high"),
        ("launchParamsTexUltra", "ultra"),
    ];

    internal static readonly (string Key, string Value)[] VSyncModes =
    [
        ("launchParamsVSyncOff", "off"),
        ("launchParamsVSyncOn", "on"),
        ("launchParamsVSyncAdaptive", "adaptive"),
    ];

    /// <summary>
    /// 预编译策略。引擎只认 <c>--used</c> / <c>--all</c> 两个开关，对应
    /// <c>used</c> 与 <c>all</c>；界面曾经写 <c>full</c> / <c>fast</c>，
    /// 保存时被 Normalize 一律改回 <c>auto</c>，等于选择无效。
    /// </summary>
    internal static readonly (string Key, string Value)[] PrecompileModes =
    [
        ("precompileModeAuto", "auto"),
        ("precompileModeUsed", "used"),
        ("precompileModeAll", "all"),
    ];

    internal static readonly (string Key, string Value)[] PrecompileCacheModes =
    [
        ("precompileCacheShared", "shared"),
        ("precompileCachePerPort", "perPort"),
    ];

    // Normalize 白名单：与适配器契约一致，且必须是 UI 选项集的超集。
    internal static readonly string[] ResValues = ["1440", "1080to1440", "4k"];
    internal static readonly string[] FgTypeValues = ["auto", "fsr", "fsr4", "dlss"];
    internal static readonly string[] PrecompileModeValues = ["auto", "used", "all"];
    internal static readonly string[] DlssValues = ["off", "dlaa", "quality", "balanced", "performance", "ultraperformance"];
    internal static readonly string[] RayTracingValues = ["off", "low", "medium", "high", "ultra"];
    internal static readonly string[] TextureQualityValues = ["low", "medium", "high", "ultra"];
    internal static readonly string[] VSyncValues = ["off", "on", "adaptive"];
}
