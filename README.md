# GTA6Box

> **GTA6Box = Windows 端 Larp 启动器外壳：激活 → 体检 → 画质参数 → 启动 → 诊断。**

不分发游戏本体，不托管补丁；壳 + 版本分发 + 运行环境在同一个发布闭环里。

## 现状（2026-12）

| 组成 | 现状 |
|---|---|
| 玩家壳 | **当前发布壳：WPF**（`src/GTA6Box.Shell.Wpf`，产物 `gta6box-shell-wpf.exe`）。旧 WinForms 壳（`src/GTA6Box.Client.App`）仍在仓库里作对照 / 回落目标，不用于发布。 |
| 服务端 | `server/`：FastAPI + SQLite，负责激活与心跳、manifest / 运行环境分发、单槽下载队列、管理后台。 |
| 运行环境 | Larp 兼容层（外部项目，源码不在本仓库）；`payload/` 随版本分发 `bin/larp.exe`、`play.ps1`、`quality-preset.ps1`、`runtime.json`。 |
| 运行平台 | Windows x64；客户端 .NET 8（WPF 主界面，不用 WebView2）；发布用 PowerShell 脚本须为 UTF-8 BOM（兼容 PS 5.1）。 |

## 分支与门禁

`dev`（本机开发）→ `test`（调试环境 `gta6-staging`，8768，`/gta6-dev/`）→ `release`（生产 `gta6`，8767，`/gta6/`）。

- 提交先到 `dev`；`dev → test` 走四道门（构建、冒烟、AI 复检、+2 复核）后由 L2 放行。
- `test → release` 只由老板决定，必须先得到用户批准；灰度与门禁细节见[版本维护-门禁与发版节奏](docs/版本维护-门禁与发版节奏.md)。

## 文档入口

- [docs/README.md](docs/README.md) — 按场景导航
- [现行口径-索引](docs/现行口径-索引.md) — **哪份算数、指标速查、待统一冲突（新人先读）**
- [版本维护-门禁与发版节奏](docs/版本维护-门禁与发版节奏.md) — 权限、四门、+2 签字、灰度与发版节奏
- [开发与运维须知](docs/开发与运维须知.md) — 目录、环境变量、部署与排障（旧章节以索引为准）
- [踩坑记录](docs/踩坑记录.md) — 真实故障的根因、修法与防范
- 产品 / UI 定稿在工作区 `C:\Users\Administrator\.dsh\bot\workspace\gta6box\output\`：PRD v3.6、UI v3 与附件 A/B/C；入口同上索引。

M1–M6、PLAN、DELIVERY、工程文档等为历史资料，只作追溯，勿再当现状引用。

## 三条硬规则

1. **发版先问用户**：只有发到生产（`test → release`）必须先得到用户确认，其余工作可自主推进。
2. **客户端版本 = 运行环境版本**：一个版本 = 客户端 + 运行环境，`manifest.latest == manifest.client.version`，不要拆开发。
3. **凭据不进仓库**：token / 密码 / key 不进仓库、不进文档、不进聊天记录；敏感文件位置见[开发与运维须知 §9](docs/开发与运维须知.md)。
