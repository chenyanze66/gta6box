# GTA6Box

GTA6Box 是面向 Windows 10 / 11 64 位的 GTA6 PC 版启动器：激活后下载并管理客户端与 VODKA 运行环境，帮助玩家准备游戏、匹配画质、管理多套存档和排查问题。

[官网](https://chuanpiao.ltd/gta6box/) · [使用教程](https://chuanpiao.ltd/gta6box/guide.html) · [正式下载](https://chuanpiao.ltd/gta6/setup/v1/GTA6Box-Setup.exe)

> 使用前需要激活；不含游戏本体，也不含个人手柄插件。功能说明按正式版 **2026.12.19.1235** 核实，实际版本以官网为准。

## 为什么选 GTA6Box

- **多套存档，随时切换**：首页可直接切换整套存档；自动扫描 Darner、LARP、VODKA 的旧存档，确认后复制导入独立目录，原文件保持不动，也支持 ZIP 导入导出。切换前先备份，备份失败不切换；恢复前先保留当前存档。按整套目录管理，不识别角色或游戏内部存档槽位。
- **客户端和 VODKA 一起装**：同一个安装器下载客户端与 VODKA 运行环境；按 4MB 分块校验，断点续传只补损坏或缺失的块；需要时可以选择修复安装。
- **自动识别目录和分卷**：自动识别已解压的游戏目录和分卷；先预检磁盘空间，校验成功后才清理压缩包。
- **按你的硬件配画质**：根据显卡、显存和显示器给出画质设置，并匹配可用的 DLSS / FSR 选项。
- **中文诊断和自动更新**：用中文诊断信息说明问题；新版本验证通过后自动下载并切换。首次从旧通道升级，请按官网引导下载并安装新版安装器。

存档操作请先退出游戏并在管理页确认；实际画质和体验受系统、显卡及游戏环境影响，不承诺零丢档或绝对帧率。游戏本体需自行准备。

## 运行环境来源与许可

- 本客户端不托管游戏本体或补丁；VODKA 是独立上游项目，遵循其自身许可与来源声明。
- 当前配套 VODKA 0.7.3 对应提交：[skuza-oss/vodka@8ae22b0](https://github.com/skuza-oss/vodka/tree/8ae22b02f19c15bf0da60a8f0d4fb076004e88f7)；官网同时提供[源码归档](https://chuanpiao.ltd/gta6/source/vodka-v0.7.3.tar.gz)。
- 本仓库原有第三方许可与来源文件保留不变；下载和更新仍通过官网正式渠道提供。

---

<details>
<summary>早期开发记录（原文保留）</summary>

# GTA6Box

给 Darner + VIctory-RTX 这套 Xbox→PC 兼容层套一层的客户端：壳 + 版本管理 + 静默更新。

- 交付计划与验收标准：[PLAN.md](PLAN.md)
- M1 更新引擎设计：[docs/M1.md](docs/M1.md)
- 当前进度：M1 完成（63 + 14 项全过），M2 进行中

## 快速开始

```powershell
.\run-m1.ps1            # 构建 + 跑全部场景
.\tools\verify-m1.ps1  # 独立验证（certutil，不依赖引擎自校验）
```

## 结构

```
src/GTA6Box.Core/     更新引擎（无 UI、无网络依赖）
src/GTA6Box.Cli/      测试台 + pack/verify 工具
server/               M2 服务端（进行中）
tools/                独立验证脚本
docs/                 设计与验收记录
```

## 底线

1. 用户数据绝不覆盖：`data/` 与 `%LOCALAPPDATA%\darner\`（存档、bindings）只读不写。
2. 不切指针就没生效：切换前必须全量 hash 通过。
3. 坏版本能退：启动失败两次自动回滚，旧版本目录保留。
4. 不碰游戏本体：208.5GB 本体用户自备，客户端只记录路径。

</details>
