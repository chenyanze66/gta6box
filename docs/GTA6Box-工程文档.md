> **历史文档（已过时，仅追溯用）** — 最新口径见 [现行口径-索引](现行口径-索引.md)。

# GTA6Box 工程说明

版本：2026.12.06.0427（客户端与服务端同号）
编写日期：2026-12-06
适用范围：Windows 客户端、更新服务、官网与教程、运维脚本

---

## 1. 概述

GTA6Box 是一套面向非技术用户的「安装 → 激活 → 更新 → 启动」工具链。用户只接触一个安装器和一个托盘面板；版本下发、文件校验、失败回滚、设备绑定全部由客户端与服务端协作完成。

**验收基线**

| 指标 | 数值 |
| --- | --- |
| 全新机器首装耗时 | 60 秒（实测，24.2 MB 必需文件） |
| 运行环境总大小 | 必需 24.2 MB + 可选 67.7 MB（DLSS 组件后台补） |
| 客户端形态 | .NET 8 单文件自包含，约 67.8 MB |
| 服务端 | FastAPI + SQLite（WAL），单机单进程 |
| 双环境 | 线上 8767 / 调试 8768，数据与文件隔离 |

---

## 2. 术语

| 术语 | 含义 |
| --- | --- |
| 运行环境（payload） | 客户端下载的实际游戏兼容层与脚本，按版本目录存放 |
| 版本指针 | `current.txt` / `prev.txt`，记录当前与上一版本 |
| 槽位（slot） | 服务端单下载并发控制，同一时刻只允许一台设备下载 |
| 可选文件 | manifest 中 `optional=true` 的文件，首装不阻塞 |
| 诊断包 | 客户端采集的硬件与日志摘要，供后台排查 |

---

## 3. 系统架构

```
┌──────────────────────┐     HTTPS      ┌──────────────────────┐
│  Windows 客户端      │ ─────────────► │  Caddy（反代/静态）   │
│  .NET 8 单文件       │                └─────────┬────────────┘
│  ├ 版本引擎          │                          │
│  ├ 启动器 / 解压     │                ┌─────────▼────────────┐
│  └ 托盘 / 设置       │                │ FastAPI 服务端        │
└──────────────────────┘                │  ├ manifest 生成      │
                                        │  ├ 文件 Range 分发    │
┌──────────────────────┐                │  ├ 槽位队列 / 灰度    │
│ 官网 / 教程（静态）  │ ◄───────────── │  └ 激活码 / 设备 / RBAC│
└──────────────────────┘                └─────────┬────────────┘
                                                  │
                                        ┌─────────▼────────────┐
                                        │ SQLite（WAL）         │
                                        └──────────────────────┘
```

**对外路径**

| 路径 | 用途 | 后端 |
| --- | --- | --- |
| `/gta6/api/*` | 客户端 API | 8767 |
| `/gta6/f/<ver>/*` | 版本文件下载（需设备鉴权） | 8767 |
| `/gta6/c/*` | 客户端 exe 下载 | 8767 |
| `/gta6-ops-k7m3x9/` | 后台控制台 | 8767 |
| `/gta6-dev/*` | 调试环境（同上结构） | 8768 |
| `/gta6box/` | 官网 | 静态 |
| `/gta6box/guide` | 使用教程 | 静态 |

---

## 4. 客户端设计

### 4.1 目录布局

```
<安装目录>/
├─ GTA6Box.exe          单文件主程序
├─ current.txt          当前版本
├─ prev.txt             上一版本（回滚用）
├─ versions/<ver>/      运行环境各版本
├─ data/
│  ├─ device.json       设备 ID / token / 指纹
│  ├─ config.json       服务端地址、启动脚本、游戏目录
│  ├─ hardware.json     显卡/显存/分辨率缓存
│  ├─ progress.json     实时进度（面板读取）
│  ├─ user-settings/    用户画质配置（启动时套入 payload）
│  └─ tools/            内嵌解压工具、灵敏度热键脚本
└─ logs/app.log         运行日志
```

### 4.2 启动流程

1. 单实例互斥锁；已存在实例则通过命名事件唤起面板
2. 读取设备身份；未激活则弹出激活窗口
3. 后台同步线程：获取 manifest → 规划 → 下载 → 校验 → 原子切换
4. 面板展示版本、游戏目录、设备、上次同步、进度、日志
5. 点击「启动游戏」：拉起 `play.ps1`（包内相对路径）→ `darner.exe play`
6. 60 秒看门狗：确认启动成功或上报失败并回滚

### 4.3 版本切换与回滚

- 新版本先写入 `versions/<ver>`，校验全部通过后才写 `current.txt`
- 切换前把旧版本写入 `prev.txt`
- 启动失败累计到阈值（2 次）自动切回 `prev`
- 每个版本目录带 `.manifest.json`，可离线校验

---

## 5. 更新引擎

### 5.1 manifest 结构

```json
{
  "schema": 1,
  "latest": "2026.12.06.0427",
  "client": { "version": "2026.12.06.0427", "url": "/c/GTA6Box.exe", "size": 0, "sha256": "" },
  "files": [
    { "path": "play.ps1", "size": 3021, "sha256": "...", "url": "/f/2026.12.06.0427/play.ps1", "optional": false },
    { "path": "nvidia-sdk/Streamline/bin/x64/nvngx_dlss.dll", "size": 59340184, "optional": true }
  ],
  "revoked": [], "min": null, "rollout": { "mode": "all", "percent": 100 }
}
```

### 5.2 下载流程

1. 服务端按设备分配槽位（TTL 租约），未拿到返回 429 + 建议等待时间
2. 客户端按文件粒度断点续传，`.part` 保留，下次接着下
3. 每个文件校验 sha256，失败删除该文件并重试
4. 全部必需文件就绪 → 写 manifest → 切指针 → 上报 `applied`
5. 可选文件由后台任务补齐，不阻塞启动

### 5.3 体积优化

| 项 | 变化 |
| --- | --- |
| 重复的 `darner.exe` | 剔除（-19.9 MB） |
| DLSS/Streamline 组件 | 标为可选，首装不下（-67.7 MB） |
| 结果 | 首装从 110.9 MB 降到 24.2 MB，耗时 4 分 38 秒 → 60 秒 |

---

## 6. 服务端设计

### 6.1 数据模型

| 表 | 用途 |
| --- | --- |
| `devices` | 设备、指纹、版本、显卡、卸载标记、诊断时间 |
| `codes` | 激活码、绑定设备、停用状态 |
| `users` / `sessions` | 后台账号与登录会话 |
| `reports` | 上报事件（含 gpu / duration / os） |
| `events` | 后台操作审计 |
| `slot` | 下载槽位租约 |
| `instructions` | 下发给客户端的指令（如抓诊断） |

### 6.2 主要接口

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| POST | `/api/register` | 设备注册/激活（需激活码） |
| GET | `/api/latest` | 拉取 manifest（含灰度判定） |
| POST | `/api/slot/claim` `/release` | 下载槽位 |
| POST | `/api/report` | 上报（applied / game_ok / game_crash / uninstalled …） |
| GET | `/api/compat` | 显卡兼容性聚合 |
| POST | `/api/auth/login` | 后台登录 |
| GET/POST | `/api/admin/*` | 设备、版本、激活码、账号、清理 |
| POST | `/api/admin/upload/client|payload` | 发布版本（自动重建 manifest） |

### 6.3 权限模型

| 角色 | 能力 |
| --- | --- |
| 维护员（maintainer） | 只读：设备、上报、兼容性 |
| 管理员（admin） | 发布版本、生成激活码、删除设备 |
| 超级管理员（super） | 清理数据、剪枝版本、账号管理 |

---

## 7. 安全设计

- 文件分发需要 `X-Device-Id` + `X-Device-Token`，链接外泄不可直接下载
- 写接口需 `X-Admin-Token` 或后台会话；无凭证返回 401
- 密码 PBKDF2-SHA256（20 万次）存储；会话 token 有效期可控，前端 401 自动回登录页
- 激活码一码一机，绑定硬件指纹，后台可解绑迁移
- 调试环境只读保护（`GTA6_READONLY_FILES=1`），禁止删除共享版本文件
- 待办：GPL-3.0 组件的 LICENSE 与源码获取说明；Windows 代码签名

---

## 8. 部署与运维

| 项 | 线上 | 调试 |
| --- | --- | --- |
| 目录 | `/opt/gta6` | `/opt/gta6-staging` |
| 服务 | `gta6.service`（8767） | `gta6-staging.service`（8768） |
| 数据 | 独立 SQLite | 独立 SQLite |
| 文件 | 独立目录 | 硬链接复用 + 只读保护 |
| 部署 | `tools/deploy-server.ps1` | `tools/deploy-staging.ps1` |

**发布流程**：改代码 → 发调试 → 后台验证 → 发线上 → 后台点「全员」rollout。

**清理策略**：服务端只保留最新版本 + 基线版本（`baseline.txt`），其余由 `prune` 删除，删前记事件。

**备份**：`tools/sync-backup.ps1` 把历史版本同步到本机 `D:\GTA6Box-backup`。

---

## 9. 可观测与排障

| 能力 | 说明 |
| --- | --- |
| 运行日志 | 客户端 `logs/app.log`，面板内可折叠查看、滚动 |
| 上报事件 | 应用结果、启动成功/失败、卸载、诊断包 |
| 兼容性表 | 按显卡型号聚合成功率，自动判定「可用 / 可疑」 |
| 卸载统计 | 设备标记 `uninstalled_at`，后台显示总数与最近列表 |
| 诊断包 | 后台下发指令，客户端上传硬件与日志摘要 |

---

## 10. 验收记录

### 10.1 服务端与教程（21 项，全部通过）

| 检查项 | 结果 |
| --- | --- |
| 线上 / 调试健康检查 | 200 / 200 |
| manifest 客户端与运行环境同号 | 2026.12.06.0427 |
| manifest 可选文件 | 13 个 |
| 写接口无 token | 401 |
| 后台概览、卸载统计、兼容性接口 | 可读 |
| 只读保护 | 线上 false / 调试 true |
| 官网、教程、配图、安装包 | 200 |

### 10.2 客户端（13 项，全部通过）

| 检查项 | 结果 |
| --- | --- |
| 生成激活码并激活 | 成功（一码一机） |
| 增量拉取 | 完成，24,775 KB |
| 首装耗时 | 60 秒 |
| 版本指针 / 版本目录 | 写入正确 |
| 补丁版 darner 在包内 | 是 |
| 启动脚本路径无关、语法正确 | 是 |
| 必需文件体积 | 24.2 MB |
| 卸载上报入库 | 计数 +1 |

> 说明：DLSS 组件为可选文件，命令行拉取不会触发后台补全；GUI 常驻时自动补齐。此为设计行为，非缺陷。

### 10.3 复现方式

```powershell
D:\Apps\GTA6Box\tools\verify-all.ps1      # 服务端 + 教程
D:\Apps\GTA6Box\tools\verify-client.ps1   # 客户端全新目录流程
```

结果同时落盘为 `E:\verify-server.json` 与 `E:\verify-client.json`。

---

## 11. 已知限制与路线

| 优先级 | 事项 | 说明 |
| --- | --- | --- |
| 高 | 真实硬件矩阵 | 目前仅一台 NVIDIA 显卡跑通启动；AMD / Intel / 旧驱动待覆盖 |
| 高 | 代码签名 | 未签名触发 SmartScreen，影响安装转化 |
| 中 | GPL 合规 | 随包附 LICENSE 与源码地址 |
| 中 | 压测 | 1000 人并发下的槽位与带宽表现 |
| 低 | 安装包同步 | 网盘/官网与线上版本保持一致 |

---

## 12. 附录

### 12.1 目录结构（仓库）

```
src/           客户端（Core / Client.Core / Client.App / Cli）
server/        服务端（app.py / store.py / web/）
site/          官网与教程
tools/         部署、上传、备份、验收脚本
docs/          本文档与 PPT
```

### 12.2 常用命令

```powershell
# 构建单文件客户端
dotnet publish src/GTA6Box.Client.App/GTA6Box.Client.App.csproj -c Release -r win-x64 `
  --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true

# 发布运行环境
tools\publish-remote.ps1 -PayloadDir D:\Apps\Darner-421

# 上传客户端
tools\upload.ps1 -Type client -Path dist\GTA6Box.exe -Version 2026.12.06.0427
```

### 12.3 关键配置

| 变量 | 作用 |
| --- | --- |
| `GTA6_DATA_DIR` | 数据目录 |
| `GTA6_FILES_DIR` | 版本文件目录 |
| `GTA6_ADMIN_TOKEN` | 后台管理 token |
| `GTA6_READONLY_FILES` | 调试环境只读保护 |
| `GTA6_RATE_KBPS` | 单槽限速 |

---

*文档随版本更新，最新版本号见 manifest。*
