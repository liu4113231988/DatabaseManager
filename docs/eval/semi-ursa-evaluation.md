# Semi.Avalonia + Ursa 评估（semi-test）

> 状态：已完成。评估在 `semi-test` 分支进行，作为后续全项目迁移的依据。
> 评估日期：2026-12-04
> 评估应用：`DatabaseManager.Avalonia/DatabaseManager.UiEval`
> 产物：`artifacts/ui-eval/`（35 张截图 + `selfcheck.log` + `aot-launch.log`），以及 `artifacts/ui-eval-aot/`（AOT 构建下复跑的自检产物）

## 结论摘要

| 项目 | 结论 |
| --- | --- |
| Semi.Avalonia 主题 | 可用。标准控件、DataGrid、四套高对比变体均能正常渲染 |
| Semi.Avalonia.DataGrid | 可用。10 万行虚拟化生效，仅 21 行进入视觉树 |
| Semi.Avalonia.TreeDataGrid | **仅主题包，不含控件**。包内唯一导出类型是 `TreeDataGridSemiTheme : Styles` |
| TreeDataGrid 控件 | Semi 与 Ursa 均不提供；唯一实现是官方 `Avalonia.Controls.TreeDataGrid`，自 11.2.0 起需 Avalonia Accelerate 商业许可 |
| TreeView 替代 | 可用。Avalonia 内置 TreeView（MIT）+ Semi 主题，显式设置 `VirtualizingStackPanel` 后 8 万节点仅实例化 29 个容器 |
| Ursa 2.3.1 + Semi 主题 | 可用。MessageBox、DatePicker、TimePicker、DateTimePicker 正常，中文日期格式正确 |
| NativeAOT | 通过。发布成功，`dynamicCodeSupported=False` 下完成启动与全量自检 |
| 真实窗口迁移 | SettingsWindow / QueryHistoryWindow 机械替换即可运行，主题令牌与 DialogFrame 可复用 |
| 总体建议 | 推荐 Semi + Ursa；树表用内置 TreeView 替代；若确需 TreeDataGrid 的列式层次表格，再评估 Accelerate 许可成本 |

## 版本与环境

- .NET SDK 11.0.100，运行时 10.0.15，目标 `net10.0`，Windows x64
- Avalonia 12.1.5
- Semi.Avalonia 12.1.0.2 / Semi.Avalonia.DataGrid 12.1.0.2
- Avalonia.Controls.DataGrid 12.1.2（与主应用一致，显式引用覆盖 Semi 传递依赖的 12.1.0）
- Irihi.Ursa 2.3.1 / Irihi.Ursa.Themes.Semi 2.3.1
- 未加载 AtomUI、未加载 FluentTheme；`App.axaml` 仅加载 `SemiTheme + DataGridSemiTheme + SemiPopupAnimations + UrsaSemiTheme`

复现：

```powershell
dotnet build DatabaseManager.Avalonia/DatabaseManager.UiEval/DatabaseManager.UiEval.csproj -c Debug
DatabaseManager.Avalonia/DatabaseManager.UiEval/bin/Debug/net10.0/DatabaseManager.UiEval.exe --selfcheck --out-dir artifacts/ui-eval
```

## 验证结果

### 1. 主题与高对比

已逐一渲染 6 个具体主题：Light、Dark、Aquatic、Desert、Dusk、NightSky。

- 每套主题均能正常切换，无 XAML 资源缺失异常。
- Aquatic / Dusk / NightSky 呈现深色高对比（黑底、亮色文字与描边）；Desert 呈现浅色高对比。
- 迁移窗口使用的 `App*` 画刷在评估项目中补齐了四套高对比映射（见 `Themes/AppTokens.axaml`），NightSky 下为黑底白字/黄色描边。
- 系统高对比检测已实现：`Application.PlatformSettings.GetColorValues().ContrastPreference == ColorContrastPreference.High` 时，系统深色映射 NightSky、浅色映射 Desert。本次未在系统设置中实际切换高对比做端到端验证，仅验证了代码路径与手动选择四套预设。

截图：`light|dark|aquatic|desert|dusk|nightsky-gallery.png`

### 2. DataGrid 虚拟化

`light-datagrid.png` 等 6 张截图均为 10 万行数据集。

| 指标 | 结果 |
| --- | --- |
| 行数 | 100,000 |
| 视觉树中的 `DataGridRow` 数量 | 21 |
| 首帧渲染耗时（含窗口/主题初始化） | 约 0.48 – 0.88 s |
| 工作集 | 约 252 – 373 MB（含 AppCore 与整套数据库驱动，不能单独归因于 DataGrid） |

结论：默认虚拟化生效，滚动条按 10 万行计算，内存不随行数线性增长。

高对比兼容性：`Semi.Avalonia.DataGrid` 只提供 Light/Dark 两套资源字典，但其画刷条目通过 `StaticResource` 别名到 `SemiColor*` 令牌；令牌会随高对比变体切换，因此 DataGrid 在实际渲染中跟随高对比配色。6 套主题截图未见白底白字或黑底黑字。风险在于：若后续版本在 DataGrid 字典里写入固定色值，高对比将失效，建议应用层补充高对比覆盖资源并在升级时回归。

### 3. TreeDataGrid 核实与替代

核实方法：下载并解包 NuGet 包，读取 nuspec / README / build props，并用反射列出程序集导出类型。

| 包 | 包内实际内容 | 许可元数据 | 依赖 |
| --- | --- | --- | --- |
| Semi.Avalonia.TreeDataGrid 12.0.0 | 仅 1 个导出类型 `TreeDataGridSemiTheme : Styles`，是主题，不含控件 | nuspec 无 `<license>` 字段（本项目不以许可证类型作为迁移依据） | Avalonia.Controls.TreeDataGrid 12.0.0 |
| Irihi.Ursa 2.3.1 | 与 Tree 相关的只有 `TreeComboBox` / `TreeComboBoxItem`，没有 TreeDataGrid | MIT | Avalonia 12.0.2 |
| Avalonia.Controls.TreeDataGrid 12.0.0 | 47 个导出类型，含 `Avalonia.Controls.TreeDataGrid` 控件、列与数据源 | nuspec 无 `<license>` 字段；README 明示「自 11.2.0 起需要 Avalonia Accelerate 许可」；build props 声明 `AvaloniaUILicenseKeyProduct=Avalonia.Controls.TreeDataGrid` | Avalonia 12.0.0 + AvaloniaUI.Licensing 3.0.7 |
| Avalonia 内置 TreeView | `Avalonia.Controls` 自带控件 | Avalonia 本体 MIT | — |

结论：Semi 与 Ursa 都没有提供可用的 TreeDataGrid 控件；唯一实现是官方 `Avalonia.Controls.TreeDataGrid`，运行时强制校验 Avalonia Accelerate 许可（缺许可证无法启动），属于必须替换的组件，因此改用内置 `TreeView`。本项目为开源非商业项目，许可证类型本身不作为迁移依据，但运行时必须凭授权才能启动的组件仍需替换。

无许可时的构建错误原文：

```text
AvaloniaUI.Licensing error AVLIC0001: No valid AvaloniaUI license keys found for required commercial products: "Avalonia.Controls.TreeDataGrid".
Please ensure the <AvaloniaUILicenseKey /> item contains a valid license key from the Avalonia Portal.
```

替代方案与虚拟化验证：使用 Avalonia 内置 MIT 的 `TreeView` + Semi 主题，数据为 20,000 个根节点、共 80,000 个节点。

| 配置 | 视觉树中的 `TreeViewItem` | 首帧渲染 |
| --- | --- | --- |
| TreeView 默认 | 20,009 | 约 57 s |
| TreeView + 显式 `ItemsPanel=VirtualizingStackPanel` | 29 | 0.33 – 0.46 s |

说明：Avalonia 12 的 TreeView 默认会把 2 万个根节点全部实例化，不能直接承担大数据量；显式替换 ItemsPanel 后虚拟化生效。该结论已写入自检日志与截图。

截图：`light|dark|aquatic|desert|dusk|nightsky-treeview.png`；许可证据页 `light-treedatagrid-license.png`

### 4. Ursa 对话框与日期时间

- `MessageBox.ShowAsync(owner, message, title, icon, button)` 正常创建独立模态窗口，Semi 主题生效，深色/高对比下文字与按钮对比度正常；抓取尺寸 381 × 171。
- `DatePicker`、`TimePicker`、`DateTimePicker` 均正常渲染，`SelectedDate / SelectedTime` 赋值生效。
- 中文 locale：SemiTheme 与 UrsaSemiTheme 均设置 `Locale="zh-CN"`；DateTimePicker 显示「星期五, 04 十二月 2026 15:30」与 24 小时制时间，说明中文资源已加载。
- 图标：本次使用内联 `PathIcon` 几何图形验证矢量图标渲染，未依赖 Semi 图标资源字典。

截图：`*-ursa.png`、`dark-messagebox.png`、`aquatic-messagebox.png`

### 5. 真实窗口迁移

迁移了 `SettingsWindow` 与 `QueryHistoryWindow`（含 `DialogFrame`、`App*` 画刷、`QueryHistoryViewModel`、`DefaultAppSettingsService`）。

实际改动：

- `atom:ComboBox / TextBox / Button / CheckBox` → 标准 Avalonia 控件。
- `ButtonType="Primary"` → `Classes="Primary"`。
- `IsCancel` / `IsDefault` 是 AtomUI 的按钮扩展，标准 Button 不支持；迁移时移除，Escape 关闭继续由窗口 `KeyDown` 处理，回车默认按钮需另行实现。
- 窗口 `Icon` 指向主应用 `Assets`，评估项目未复制图标资源，已移除。
- `DialogFrame` 与既有 `App*` 令牌无需改动即可复用。

截图：`light|dark|aquatic|nightsky-settings.png`、`light|dark|aquatic|nightsky-query-history.png`

## 迁移工作量估算

静态统计（`DatabaseManager.Avalonia/DatabaseManager.Avalonia`）：

- 51 个 `.axaml`，其中 36 个使用 `atom:`，共 386 处控件用法。
- 27 个 `.cs` 文件引用 `AtomUI` 命名空间/API。
- 使用最密集：ScheduleWindow 37、ConnectWindow 29、TableDesignerWindow 26、UserManagementWindow 22。

估算（不含 TreeDataGrid 许可决策）：

| 工作项 | 估算 |
| --- | --- |
| 替换 386 处 `atom:` 控件 + 按钮样式/扩展属性 | 1–2 天 |
| 启动链改造（移除 AtomUI / FluentTheme、接入 Semi + Ursa） | 0.5 天 |
| 编译修复与 38 个窗口逐个跑通 | 2–3 天 |
| 高对比与主题令牌回归（6 个变体） | 1–2 天 |
| AvaloniaEdit SQL 编辑器主题适配（Semi 无现成主题，风险项） | 0.5–1 天 |
| 全量 UI 回归与截图基线 | 1–2 天 |
| 合计 | 约 6–10 人日 |

说明：机械替换本身不慢，主要成本在视觉回归、高对比细节和 AvaloniaEdit 这类第三方控件没有 Semi 主题的部分。

## NativeAOT

```powershell
dotnet publish DatabaseManager.Avalonia/DatabaseManager.UiEval/DatabaseManager.UiEval.csproj -c Release -p:DatabaseManagerNativeAot=true
DatabaseManager.UiEval.exe --aot-smoke --out artifacts/ui-eval/aot-launch.log
DatabaseManager.UiEval.exe --selfcheck --out-dir artifacts/ui-eval-aot
```

结果：

- 发布成功，生成 `bin/ui-eval-aot/DatabaseManager.UiEval.exe`（约 23 MB，单文件自包含）。
- 启动冒烟通过：`dynamicCodeSupported=False`，Semi.Avalonia 12.1.0.2 / Ursa 2.3.1.0 加载成功，主窗口显示，结果 `PASS`。
- 在 AOT 构建下复跑完整自检：35 张截图、0 失败；DataGrid 10 万行仍为 21 个可视行，TreeView 8 万节点仍为 29 个容器，Ursa MessageBox 与迁移窗口均正常。
- ILC 告警：`Ursa`、`Ursa.Themes.Semi`、`Avalonia.Controls.DataGrid 12.1.2` 产生 IL2104（裁剪告警）与 IL3053（AOT 分析告警）。本次运行未触发缺失成员异常，但建议把 AOT 自检纳入升级回归。

## 风险与待办

1. **TreeDataGrid 运行时需许可证**：Semi/Ursa 均不提供控件；官方包在运行时强制校验 Avalonia Accelerate 许可，属于必须替换的一类。本开源非商业项目不采购许可，改用内置 TreeView。若业务确需列式层次表格，再另行评估。
2. **TreeView 默认不虚拟化**：2 万根节点默认会实例化 20,009 个容器、首帧约 57 s；必须显式设置 `ItemsPanel` 为 `VirtualizingStackPanel`（降至 29 个、约 0.4 s），升级 Avalonia 时需回归。
3. **AvaloniaEdit**：Semi 不提供编辑器主题；改用 AvaloniaEdit 自带 Simple 主题，并用 `Resources/EditorTokens.axaml` 补齐其依赖的少量 Fluent 资源键（否则布局阶段会抛 KeyNotFoundException）。
4. **高对比资源覆盖**：DataGrid 卫星包没有独立高对比字典，依赖 Semi 令牌别名；建议升级时加入截图回归。
5. **AtomUI 扩展 API**：`ButtonType` 不是标准 Avalonia 能力（`IsCancel` / `IsDefault` 本身是标准属性），需逐项找替代。
6. **Ursa 对话框体系**：本次覆盖 MessageBox 与日期控件；`Dialog / OverlayDialog / StandardDialogWindow` 的 ViewModel 契约未做业务级验证。
7. **系统高对比端到端**：代码路径已实现，未在真实系统高对比模式下做切换验证。

## 产物清单

- 每主题：`artifacts/ui-eval/{light,dark,aquatic,desert,dusk,nightsky}-{gallery,datagrid,treeview,ursa}.png`
- TreeDataGrid 许可证据：`artifacts/ui-eval/light-treedatagrid-license.png`
- 迁移窗口：`artifacts/ui-eval/{light,dark,aquatic,nightsky}-{settings,query-history}.png`
- MessageBox：`artifacts/ui-eval/{dark,aquatic}-messagebox.png`
- 自检日志：`artifacts/ui-eval/selfcheck.log`
- AOT 启动日志：`artifacts/ui-eval/aot-launch.log`
- AOT 自检：`artifacts/ui-eval-aot/`（`selfcheck.log` + 35 张截图）
