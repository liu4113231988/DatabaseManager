using DatabaseInterpreter.Model;

namespace DatabaseManager.AppCore.Services;

/// <summary>
/// 阶段 F 发布标注数据源：区分「代码级已接入」与「真实实例已验收」，避免发布说明误报。
/// 真实 KingbaseES V8 实例（PG 兼容模式）已完成验收（2026-12-27）。
/// </summary>
public static class KingbaseSupportStatus
{
    public const string DriverPackage = "Kdbndp_V9 10.0.1.1011";
    public const string DefaultPort = "54321";

    public static DatabaseType DatabaseType => DatabaseType.KingbaseES;
    public static string VerifiedMode => KingbaseCompatibilityModes.Postgres;
    public static bool IsInstanceVerified => true;

    public static IReadOnlyList<string> CodeLevelModes { get; } =
        new[] { KingbaseCompatibilityModes.Auto, KingbaseCompatibilityModes.Postgres };
    public static IReadOnlyList<string> ExperimentalModes { get; } =
        new[] { KingbaseCompatibilityModes.Oracle, KingbaseCompatibilityModes.SqlServer };

    public static string GetReleaseNote() =>
        $"KingbaseES：{DriverPackage}，默认端口 {DefaultPort}；{KingbaseCompatibilityModes.GetReleaseSupportLabel(VerifiedMode)}；"
        + "Oracle / SQL Server 兼容模式实验性或不可用。阶段 E 运维能力已通过真实 V8 实例验收。";

    public static bool IsAdminFeatureEnabled(string? mode)
        => KingbaseCompatibilityModes.GetAdminFeatureBlockReason(mode) is null;
}
