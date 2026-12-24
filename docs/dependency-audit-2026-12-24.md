# 2026-12-24 依赖更新与 Native AOT 评估

范围：仓库 18 个项目文件、39 个集中声明的直接包，全部已核对；无独立版本声明和已提交的 NuGet 锁文件。新版本以官方 NuGet 稳定包为准。保持 .NET 10 LTS：官方当前 SDK 10.0.405 / runtime 10.0.16，原 global.json 已是该 SDK；不改用 STS .NET 11。

## 同代更新

| 包 | 原版本 | 新版本 |
| --- | --- | --- |
| Avalonia | 12.1.5 | 12.2.2 |
| Avalonia.Desktop | 12.1.5 | 12.2.2 |
| CompareNETObjects | 4.84.0 | 4.86.0 |
| CsvHelper | 34.0.0 | 34.1.0 |
| Hogimn.Sql.Formatter | 2.0.5 | 2.1.1 |
| Irihi.Ursa | 2.3.1 | 2.3.2 |
| Irihi.Ursa.Themes.Semi | 2.3.1 | 2.3.2 |
| Kdbndp_V9 | 10.0.1.1011 | 10.0.1.1224 |
| Microsoft.Data.SqlClient | 7.1.1 | 7.1.2 |
| Microsoft.Data.Sqlite.Core | 10.0.14 | 10.0.16 |
| Microsoft.Extensions.DependencyInjection | 10.0.14 | 10.0.16 |
| MiniExcel | 1.46.0 | 1.47.1 |
| Npgsql | 10.0.3 | 10.0.4 |
| Npgsql.NetTopologySuite | 10.0.3 | 10.0.4 |
| Oracle.ManagedDataAccess.Core | 23.26.400 | 23.26.401 |
| Semi.Avalonia | 12.1.0.2 | 12.2.0 |
| Semi.Avalonia.DataGrid | 12.1.0.2 | 12.2.0 |
| SQLite3MC.PCLRaw.bundle | 2.6.1 | 2.8.0 |
| SSH.NET | 2026.0.0 | 2026.0.1 |
| System.Data.Odbc | 10.0.14 | 10.0.16 |
| System.Security.Cryptography.ProtectedData | 10.0.14 | 10.0.16 |
| System.Security.Cryptography.Pkcs | 10.0.14 | 10.0.16 |

## AOT 及兼容性评估

- Avalonia 12.2：官方说明编译绑定减少装箱，Release XAML 生成标识符压缩，并改进渲染；Semi、Ursa 配套升级。AvaloniaEdit 12.0.0 和 DataGrid 12.1.2 已是稳定版，不人为对齐版本号。参考 [Avalonia 12.2](https://avaloniaui.net/blog/release-12-2)。
- SQLite3MC 2.8.0 带来 SQLite 3.54.1 及加密实现改进；传递 SQLitePCLRaw.core 3.0.2，必须检查已有 SQLCipher 4 文件、目标原生库和备份恢复。参考 [SQLite3MC changelog](https://github.com/utelle/SQLite3MultipleCiphers/blob/main/CHANGELOG.md)。
- SqlClient 7.1.2 含安全和验证修复；8.0 删除 SQL Server 2005 支持及变更联网回退策略，广泛数据库兼容性需要单独评估。参考 [Microsoft release notes](https://learn.microsoft.com/en-us/sql/connect/ado-net/microsoft-data-sql-client-release-notes)。
- Npgsql / Npgsql.NetTopologySuite 保持 10.0 系列配对，11.0 大版本另做类型、连接、认证及 GIS 兼容性测试。MySqlConnector 3.0、DuckDB 2.0 属大版本，不将其直接混入同代维护更新。
- MiniExcel 2.0 调整命名空间及提供器结构，暂保持 1.x API。参考 [升级说明](https://github.com/mini-software/MiniExcel/blob/master/V2-Upgrade-Notes.md)。
- 其余保留项已是当前支持系列稳定版；.NET 10 包保持 10.0.16；不强制覆盖 SkiaSharp、HarfBuzzSharp、SqlClient companion、SQLitePCLRaw 等依赖方配套解析的底层包。

## 验证门槛

明确开启全传递依赖 NuGetAuditMode=all；NU1903/NU1904 严格门槛仍有效。Windows Native AOT 的平台限制、裁剪、大小优化策略、ODBC/DuckDB/DM 的已知运行能力边界均未放松。正式 AOT 须由 Windows CI 编译并执行 P0/P2。
v1.4.8 发布 ZIP 的已核实基线：EXE 101,854,208 字节、包内文件总计 124,698,692 字节（压缩前）。脚本记录同口径数据。上游优化方向不等于本应用实测大小或启动速度变快；以 CI 实际产物为准。

已解析正式应用 98 个包；对正式解决方案入口执行官方 NuGet `dotnet list DatabaseManager.Avalonia.sln package --no-restore --vulnerable --include-transitive`，无漏洞条目，完整 restore 没有 NU1903/NU1904。传递依赖保持由上游版本约束解析：HarfBuzzSharp、SQLitePCLRaw.core、Microsoft.IdentityModel 和 Microsoft.Extensions 等个别包有进一步新版本，但不独立覆盖本次已配套验证的依赖；部分底层包的最新版本索引访问超时，不能宣称所有传递包都是最新。

真实 Avalonia Skia Headless 启动执行完整 P0/P2，均为退出码 0，且写出 passed.txt。SQLite3MC 2.6.1 创建的原 SQLCipher 4 加密测试数据库，通过 2.8.0 及应用原连接字符串构造器读中文和数字、写入新行并 `PRAGMA integrity_check` 返回 ok。Windows AOT/系统驱动、KingbaseES/Oracle/SQLServer 等现场服务器未在云端实机验证。
