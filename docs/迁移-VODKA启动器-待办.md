# 迁移到 VODKA 启动器 + 统一版本号（待办 / 决策记录）

> 2026-12-15 用户裁定：**GTA6Box 更新到 VODKA 启动器；不要单独内核版本，所有组件统一版本号。**
> 状态：仅记录决策 + 初步包检查；**未改代码、未动本机 D:\GTA6Box、未部署、未发版**。

## 已确认事实（只读检查）

- 上游：`https://github.com/skuza-oss/vodka`（GPL-3.0，公开）；GitHub latest `v0.7.5`（2026-12-15，资产 `vodka-win64.zip` 19.3MB / `VODKA-Setup.exe` 14.3MB / `SHA256SUMS.txt`）。镜像 `git.gtahub.st/skuza/vodka` 当前同步到 v0.7.3。
- 镜像下载的 `vodka-win64-0.7.3.zip`（20,104,631B，只读检查在 `E:\GTA6Box-work\vodka-inspect`）共 195 个条目，顶层：`vodka.exe`（30.2MB）、`vodka-launcher.exe`（18.4MB）、`shader-replace/`（大量 dxil）、`linux/`、`LICENSE`、`README.md`、`CHANGELOG.md`、`scripts/get-runtimes.ps1`、`licenses/`。**没有 `bin\larp.exe`**，目录结构与 Larp 包完全不同。
- 自述：独立 Windows x64 的 larp 分支，自带桌面启动器；不含游戏文件，需用户自备 Xbox Series 副本；Win10/11 x64 + AVX2 CPU；NVIDIA 已测，AMD RDNA2+ 实验性，Intel 未验证。

## 迁移清单（待实施，按依赖顺序）

1. **版本口径落文**：更新 `docs\现行口径-索引.md`（已补裁定）；PRD v3.6 §12 的独立版本描述标注作废/待回写；`release.ps1` 继续强制 `latest==client.version==ProductVersion`。VODKA 上游版本（0.7.x）只作内部来源记录，**UI/接口/菜单不展示为“内核版本”**，统一用 GTA6Box 版本号。
2. **运行环境包结构**：`tools\pack-payload.ps1` 目前按 Larp 写死（`bin\larp.exe` ≥15MB、`bin\` ≥200 文件、二进制版本双锚点）；需改为 VODKA 结构闸（`vodka.exe`/`vodka-launcher.exe`/`shader-replace` 等）与版本策略（不再从 larp.exe 抽内核版本，统一写包版本）。`payload/` 覆盖层（play.ps1 / quality-preset.ps1 / options.ini / runtime.json 等）需对照 VODKA 配置/启动方式重做或适配。
3. **客户端**：`LarpRuntime`/`RuntimeTag`/`LaunchRunner`/`LaunchPage`/`TrayContext`/`SelfTest` 等对 `larp.exe`、进程名 `larp`/`darner`、缓存/存档目录、运行标记的假设需逐项改（VODKA 进程名推测为 `vodka`/`vodka-launcher`，需实测）；页面与上报里的『内核』字样/版本号一并统一。
4. **更新链路**：服务端 payload 频道/版本清单切到新的 VODKA 包；旧 Larp 基线如何保留/回滚；缓存与着色器迁移（VODKA 自带 shader-replace，是否会与旧 Larp cache 冲突需实测）。
5. **许可（GPL-3.0）**：只在我们的分发里打包 VODKA 二进制/脚本，就要按 GPL-3.0 提供对应源码/许可/声明并确认 GTA6Box 自身许可不冲突；离线发布包/关于页需带 LICENSE/来源；不能捆绑游戏本体。
6. **验证**：包闸、客户端启动/停止/检测、更新/回滚、缓存清理、显存/帧率（真游戏待做）；至少先把本地 mock/静态检查补齐。**不推线上、不推进 release。**

## 待确认/风险

- VODKA 0.7.5 资产从 GitHub 下载在本机超时（只拿到 48KB），本次只验证了镜像 0.7.3 的 zip 结构；正式迁移需重新下载并核对 SHA256SUMS。
- VODKA 与 Larp 的 options/quality-preset/环境变量兼容程度未知（它是 larp 分支，可能沿用部分 LARP_* 变量）；需读 README/CHANGELOG 与实测。
- GPL-3.0 与现有发布/授权模型的兼容性需先确认。
- 用户口径的“所有统一版本号”是否包括 VODKA 上游版本展示、安装后 About/诊断页的『内核版本』字段：暂按“不展示独立内核版本、统一为 GTA6Box 版本”执行。

---

## 更新（2026-12-15 晚）：本地初步替换已完成（未上线）

- 用户指令：先不要提交线上，先本地。
- 已在本地 dev 实施：`payload\play.ps1`（启动 `bin\vodka.exe`、`nvprofile` 无参数、`LARP_MFG_UNLOCKER` 改 DLL 路径、去掉 VODKA 不认的 `LARP_FG_BACKEND`/`LARP_TRAINER`、加 `LARP_STREAMLINE_DIR`）、`payload\runtime.json`（name=vodka, version=统一版本, processes=[vodka]）、`tools\pack-payload.ps1`（VODKA 结构闸 + 统一版本写入）、`tools\release.ps1` 前检、`UpdateEngine` 关键文件 `bin\vodka.exe`、`GameLauncher`/`RuntimeInfo`/`LaunchRunner`/`App.xaml.cs`/`GTA6Box.Runtime\LarpRuntime` 的进程与路径兼容、`RuntimeTag.cs` 改为单一版本源（runtime.json，不再读 larp.exe 内核版本）。
- 本机 `D:\GTA6Box`：已安装 `versions\2026.12.15.2150`（415 文件，含 VODKA 0.7.3 vodka.exe/shader-replace + 复用并哈希核对过的 D3D12/DLSS/FSR/Streamline + mods），`current.txt` 已切到 `2026.12.15.2150`，`prev.txt=2026.12.15.0140`；`GTA6Box.exe` 已备份为 `GTA6Box.exe.old-2026.12.15.0140` 后替换为本机新构建（ProductVersion `2026.12.15.2150`）；老进程 pid 仍在运行旧映像，需用户重启壳才会用新客户端。
- 详细验证与限制见 `docs\本轮开发验证-20261215-VODKA本地替换.md`。
