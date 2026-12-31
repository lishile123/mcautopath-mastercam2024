# McAutoPath — Mastercam 2024 智能刀路助手

> 目标：把「看图纸 → 一条条手动建刀路」变成「导入几何 → 识别特征 → 自动配刀填参数 → 人工只做确认」。
> 不追求一键出完整程序，而是把 **80% 的重复动作（认孔、认轮廓、配刀、填 S/F 参数）自动化**，剩下 20% 的判断留给人工在清单上勾一下。

## 它做什么

| 层 | 实现 | 产物 |
|---|---|---|
| ① 特征识别 | `src/FeatureScanner.cs`（SDK 适配薄层）→ `src/FeatureRecognizer.cs`（纯算法）：整圆/圆弧合并 → 按 Z 分层、同心圆分组 → 孔/沉孔/螺纹底孔/锥面倒角/外形/型腔/开放轮廓/飞面；`ChainManager.ChainAll()` 补链式特征 | 特征清单（类型、位置、直径、深度、数量、置信度、证据链） |
| ② 工艺决策 | `src/RuleEngine.cs`：`Rules/feature_rules.csv` + `Rules/material.csv` 算 S/F；叠加 `Rules/learned_rules.csv` 历史学习结果 | 方案清单（刀路、刀具、刀号、S/F、余量、来源） |
| ③ 刀路生成 | `src/PlanGenerator.cs`：孔系走 `DrillOperation` 直建；其余走模板导入或半自动引导（预选几何） | 刀路 + 生成报告 |
| ④ 交互校验 | `src/McAutoPathHook.cs`：可勾选可改参数的清单表格、上机前自检、方案 CSV / 报告导出 | 自检报告、方案清单 CSV |

**从历史程序学习**：`SampleMiner` 采集老程序 → `learn_rules.ps1` 统计出「特征族 + 几何档 → 常用刀路/刀具/S/F」→ 插件里点「刷新历史学习规则」同步 → 新零件照表出方案。人工在清单里改过的参数可再回写样本库，形成闭环。

## 特征识别优化（v2）

识别层已拆成 **SDK 适配层 + 纯算法层**：`FeatureScanner` 只把 `ArcGeometry`/`Chain` 读成 `GeometryModel.cs` 里的 DTO，`FeatureRecognizer` 不调用任何 Mastercam API。因此识别算法可以脱离主程序，用合成几何跑离线回归测试（`tests/run_tests.ps1`，12 个用例全通过）。

修掉的实际问题（都有回归用例锁定）：

| 问题 | 旧行为 | 现在 |
|---|---|---|
| 跨 0° 圆弧 | `\|End-Start\|` 把 350°→10° 算成 340°，与非整圆弧叠加后**误判整圆** | 按逆时针归一化求跨度，再用**角度区间并集**求覆盖 |
| 多段弧合并 | 圆心/半径用 `F3` 字符串精确键，导入图纸 0.01 偏差就拆成多组，**整孔漏识别** | 容差网格聚类（自适应半径容差 + 欧氏距离），近 O(n) |
| 重叠弧 | 跨度简单求和，重叠段虚增覆盖（200+200=400°）**误判整圆** | 区间并集，重复段只算一次 |
| 圆心聚类 | `\|dx\|`、`\|dy\|` 方形窗口 + 固定 0.02 容差 | 欧氏距离 + `max(0.05, R×0.005)` 自适应容差 + 空间哈希 |
| 台阶/沉孔 | 只看 `maxR-minR`，倒角圆也算台阶；沉孔深度错取总深度 | 按 Z 层结构判上大下小，`台阶深 = 大径层Z − 小径层Z`；`ΔR/ΔZ` 另判锥面沉头/倒角并给锥角 |
| 螺纹底孔 | 固定 0.15 绝对容差，D6.6 过孔误匹配 M8 底孔 | `max(0.08, dia×0.02)` 相对容差 |
| 外形判定 | 全局最大面积闭合链 → 多层零件只有 1 个外形 | 按图层/Z 分组，同组最大闭合链为外形，其余为型腔；**圆形链直接跳过**，不再与孔系重复计数 |
| 置信度 | 按特征类型硬编码 0.65~0.90 | 可解释证据加权：整圆来源/覆盖度/圆心散布/同层同色/深度已知/底孔表/阵列规律/同规格数量，输出 `Evidence` 并写进备注 |

另外新增：矩形/圆周**阵列规律识别**、图层与颜色/线型证据（隐藏实体与中心线不参与识别）、忽略隐藏实体、`ScanReport` 诊断报告（几何→弧段→整圆→特征各层数量、丢弃弧组的最大覆盖度、圆心散布、低置信数、耗时与调参提示）、界面「识别诊断」按钮与「仅识别选中几何」开关。

容差集中在 `src/GeometryModel.cs` 的 `ScanOptions`（`XyTol=0.05`、`ZTol=0.05`、`RTol=0.02`+相对项、`CoverageMin=358°`、`AngleTol=2°`…）。诊断里若提示"有弧组覆盖接近 360° 被丢弃"，按提示调 `CoverageMin` 即可，不用改算法。

## 安全线（不可省）

1. 默认只勾选「文件里已有刀具 + 识别/规则置信度 ≥ 0.8」的项。
2. 学习规则必须 **样本数 ≥ 20 且置信度 ≥ 0.8** 才允许自动执行；不足的只显示参考值，标「默认规则(学习仅参考)」。
3. 生成前自动 `FileManager.Save()`；生成后刀路仍是「待确认状态」，必须人工复核才允许后处理。
4. 任何异常都兜在 `try/catch`（含 `HandleProcessCorruptedStateExceptions`），不让插件拖垮 Mastercam。

## 快速开始

```powershell
# 编译 + 安装到 D:\Program Files\Mastercam 2024\chooks\
powershell -ExecutionPolicy Bypass -File D:\MastercamDev\McAutoPath\build.ps1
# 跑识别算法离线回归测试（不需要打开 Mastercam）
powershell -ExecutionPolicy Bypass -File D:\MastercamDev\McAutoPath\tests\run_tests.ps1
# 若编译时机上 Mastercam 正在运行导致 DLL 被锁：退出 Mastercam 后仅执行安装
powershell -ExecutionPolicy Bypass -File D:\MastercamDev\McAutoPath\install.ps1
# 若从 GitHub 克隆（仓库内 .ft 为 UTF-8 可读文本），部署前转成 GBK
powershell -ExecutionPolicy Bypass -File D:\MastercamDev\McAutoPath\tools\convert_ft.ps1
```

Mastercam 2024 里 `Alt+C` → 选 `McAutoPath.dll` → 打开；或在「设置 → 自定义功能区」把 `Run`（.ft 中 `FNAME 智能刀路助手`）加进功能区。

界面顺序：**选材料 → 扫描几何并出方案 → 识别诊断（可选）→ 看清单改参数 → 自检报告 → 生成勾选刀路 → 人工复核刀路**。

## 规则库（改文件即改工艺，不用改代码）

`Rules/feature_rules.csv`：`特征,最小直径,最大直径,刀路,刀具类型,刀具直径规则,余量,备注`
刀具直径规则支持 `SAME`（等于孔径）、`HALF`（半孔径）、`MINOR`（0.8×）、`NEAREST:12`、`FIXED:63`。

`Rules/material.csv`：`材料,Vc(m/min),fz(mm/z),默认刃数`
计算式：`S = 1000×Vc×刀具系数/(π×D)`，`F = fz×刃数×S`（攻丝改为 `F = 螺距×S`）。
刀具系数：钻/铰/丝锥 0.30、面铣刀 0.85、立铣刀 1.0（Vc 基准为硬质合金立铣，避免钻头直接套用导致断刀）。

`Rules/learned_rules.csv`：与 `SampleMiner/out/规则草案.csv` 同格式，9 列。几何档分档口径与 `learn_rules.ps1` 完全一致：孔系=`孔数档/孔径档`，闭合轮廓=`面积档/深档`，开放轮廓=`链数档/深档`。

## 技术底座（已在 Mastercam 2024 Update2 SDK 上反射核对）

`D:\Program Files\Mastercam 2024\NETHook3_0.dll`（26.0.0.0），.NET Framework 4.x / x64：

- `SearchManager.GetGeometry() / GetSelectedGeometry() / GetTools() / GetOperations()`、`ChainManager.ChainAll() / GetGeometryInChain()`
- `Geometry.Level / Color / LineStyle / Blanked / GetEntityID()`（图层与颜色是识别一致性的重要证据）、`LineGeometry.EndPoint1/2`、`Line3D.Point1/2`
- `ArcGeometry.Data`（`Arc3D` 结构体：`CenterPoint` / `Radius` / `StartAngleDegrees` / `EndAngleDegrees`）
- `Chain.IsClosed / Area / Perimeter / Depth / CurvesCount`、`Tool.Diameter / Flutes / Number / ToolTypeID`
- `new DrillOperation()` + `DrillPoints`(ArrayList) + `DrillCycle`(Drill/PeckDrill/Tap) + `Commit(true)`
- `OperationsManager.ImportAllOperations(ImportOptions)` 模板导入、`DialogManager`、`FileManager.Save()`

两个硬约束：`Tool` / `Chain` 无公开构造函数（只能复用文件已有刀具或随模板导入的刀）；深度等参数分散在各刀路参数对象里，所以主路线是「模板导入 + 改参数」，API 直建只覆盖孔系。

## 目录

```
McAutoPath/
├─ src/                     7 个 C# 源文件
│   ├─ Models.cs            特征/方案/规则数据模型 + CSV 工具
│   ├─ GeometryModel.cs     识别层 DTO + Buckets 分档 + ScanOptions + ScanReport
│   ├─ FeatureRecognizer.cs 纯算法识别引擎（可离线测试）
│   ├─ FeatureScanner.cs    Mastercam SDK 适配层（只读几何 + 回填 Chain）
│   ├─ RuleEngine.cs / PlanGenerator.cs / McAutoPathHook.cs
├─ Rules/                   feature_rules.csv、material.csv、learned_rules.csv
├─ Templates/               *.mcam 标准工序模板（可选，按刀路类型命名）
├─ tests/                   RecognizerTests.cs（12 个回归用例）+ run_tests.ps1
├─ tools/convert_ft.ps1       从 GitHub 克隆后把 UTF-8 的 .ft 转成 GBK 再部署
├─ docs/                    两份方案文档
├─ out/                     方案清单 CSV、生成报告、识别诊断、回归测试结果
├─ build.ps1                csc 编译 + 安装（Mastercam 运行时自动延后安装）
├─ install.ps1              仅安装（关闭 Mastercam 后运行）
├─ McAutoPath.ft            函数表；**本机部署件为 GBK/ANSI**，仓库内保存为 UTF-8 可读文本（部署前用 tools/convert_ft.ps1 转换）
└─ 使用说明.md
```

## 验收与现状

- 编译通过：`csc /target:library /platform:x64 /codepage:65001`，产出 `bin/McAutoPath.dll`（≈56 KB）。
- 程序集校验：`McAutoPath.McAutoPathHook : Mastercam.App.NetHook3App`，入口 `Run(int)` 正确。
- **识别回归测试 12/12 通过**（`tests/run_tests.ps1`，结果存 `out/recognizer_tests.txt`）；同口径复刻的旧版逻辑在这 9 个针对性场景上仅 1/9 正确。
- 规则引擎冒烟通过：规则表 8 条、材料 6 种、学习规则 9 档（当前 0 档达自动执行门槛，符合"样本不足只作参考"纪律）；方案生成、自检、CSV 导出全部跑通 —— 识别层重构未破坏下游。
- 安装注意：Mastercam 运行时会锁定 `chooks\McAutoPath.dll`，`build.ps1` 会自动"延后安装"并继续编译；**关闭 Mastercam 后跑 `install.ps1`**（或重跑 `build.ps1`）即可换上新版本。
- 待在真实零件上做：识别准确率 ≥95% 的核对、模板库补齐、20+ 历史程序采集后统计回归。

> 回归测试的 12 个用例是针对上述已发现缺陷构造的合成几何，用于锁定算法正确性，**不等于真实零件上的 95% 识别准确率**。真实准确率仍需拿 2~3 个实际零件核对。

## 同步到 GitHub

仓库：**https://github.com/lishile123/mcautopath-mastercam2024**（Public，`main` 分支），全套 22 个文件已推送并逐项核对一致。

一个环境限制值得记下：WorkBuddy 的 GitHub 连接器（`CodeBuddy-Connector` GitHub App 的用户授权）只有**读权限**，建仓 `POST /user/repos`、写文件 `PUT /contents/...`、建树 `POST /git/trees` 全部返回 `403 Resource not accessible by integration`；账号下也没有可配置的 App 安装，所以不能靠"补权限"让连接器写。实际路径是：在 github.com 网页端建空仓库 → 用一个短期 classic PAT（`repo` scope）走 `api.github.com` 的 Git Data API 一次提交推完全套文件。

后续同步任选一种：

```powershell
# 方式 A：本地 git 推送（已初始化并提交，需本机配置 GitHub 凭据）
powershell -ExecutionPolicy Bypass -File D:\MastercamDev\McAutoPath\push_to_github.ps1 -Repo mcautopath-mastercam2024
# 方式 B：在 github.com 网页端直接改文件 / 上传文件
```

从 GitHub 克隆后记得跑 `tools/convert_ft.ps1` 把 UTF-8 的 `.ft` 转成 GBK 再部署。

配套文档见仓库 `docs/方案_特征识别自动编程.md` 与 `docs/方案_从历史程序学习.md`。
