> **历史文档（已过时，仅追溯用）** — 最新口径见 [现行口径-索引](现行口径-索引.md)。

# 交付清单（GTA6Box v1）

> 目标达成：线上可用的静默更新客户端，真实环境验证完成。

## 一、系统构成

| 部分 | 位置 | 说明 |
|---|---|---|
| 更新引擎 | `src/GTA6Box.Core` | 计划/增量/续传/校验/原子切换/回滚/看门狗 |
| 客户端引擎 | `src/GTA6Box.Client.Core` | 设备指纹、claim 队列、本体检测、解压、启停 |
| 命令行 | `src/GTA6Box.Client` | update/status/locate/extract/verify-game/launch/close/rollback/claim/release |
| 托盘壳 | `src/GTA6Box.Client.App` | 常驻托盘 + 面板 + 设置 + 开机自启 + `--install` |
| 服务端 | `server/` | FastAPI + SQLite + 单槽租约 + Range 分发 + 看板 |
| 发布工具 | `tools/publish.ps1`、`tools/publish-remote.ps1`、`tools/deploy-server.ps1` | 本机打包 / 发线上 / 部署服务 |
| 验证脚本 | `tools/verify-m1..m6.ps1`、`run-m1.ps1` | 每个里程碑可复现证据 |

## 二、线上部署现状

| 项 | 值 |
|---|---|
| 地址 | `https://chuanpiao.ltd/gta6/` |
| 服务 | `systemd gta6.service` → uvicorn `0.0.0.0:8767`（MemoryMax 256M） |
| 代码/数据 | `/opt/gta6/{app.py,store.py,venv,data, files}` |
| 当前版本 | **1.2.0 = 真实 Darner payload，32 文件 / 110.9 MB** |
| 路由 | Caddy `chuanpiao.ltd` 内 `handle_path /gta6/*` → `172.18.0.1:8767`（8767 不对外） |
| 看板 | `https://chuanpiao.ltd/gta6/`（设备、版本分布、名额占用、最近上报） |

## 三、验证证据汇总（可复现）

| 里程碑 | 脚本 | 结果 |
|---|---|---|
| M1 引擎 | `run-m1.ps1` + `tools/verify-m1.ps1` | 63 + 14 全过 |
| M2 服务端 | `tools/verify-m2.ps1` | 26 全过（真 HTTP、206 续传、单槽、宕机） |
| M3 客户端 | `tools/verify-m3.ps1` + `verify-m3b.ps1` | 28 + 24 全过 |
| M4 线上灰度 | `tools/verify-m4.ps1` | 16 全过（真实域名、406 KB/s、双设备排队） |
| M5 故障演练 | `tools/verify-m5.ps1` | 24 全过（断网/停服/半包/只读/吊销/回滚） |
| M6 本体解压 | `tools/verify-m6.ps1` | 15 全过（真机检测、49 卷预检、多卷端到端） |
| 端到端 | `--install` 从线上装 | 4.6 分钟、110.9MB、32/32 文件到位 |

**关键实测**：线上真实下载 413 KB/s（≈3.3Mbps，与 3Mbps 链路吻合）；千人全量按此速率约 81 小时。

## 四、日常运维

```powershell
# 发新版本（本机一条命令：打包 + 上传 + 生成 manifest + 校验）
./tools/publish-remote.ps1 -PayloadDir 'D:\Apps\Darner' -Version 1.2.1

# 重新部署服务端（幂等）
./tools/deploy-server.ps1

# 回滚（客户端侧，自动挑 prev）
gta6box-client rollback --root D:\GTA6Box --reason 手动回滚
```

服务端撤销某个版本：编辑 `/opt/gta6/files/manifest.json` 的 `revoked` 数组，客户端会自动拒装并回退。

## 五、已知限制（都不是隐藏问题）

| 限制 | 影响 | 后续 |
|---|---|---|
| 客户端无代码签名 | 首次运行 SmartScreen 警告 | 买证书 |
| 壳单文件 68.3MB（自包含） | 客户端发版成本高（3Mbps 下 1000 台约 50 小时） | 换 NativeAOT+WebView2 可到 <10MB |
| 单槽队列 | 1000 台全量更新约 81 小时 | 加 CDN 后可并发 |
| 未做多游戏 | 只支持这一个项目 | 需要时把 console/路径抽成配置 |
| 真实 208GB 解压未在本机实测 | 本机空闲 143GB < 500GB 预检线 | 用户机器满足空间即可，路径已用同代码验证 |
| 客户端未自动检测 GPU | 看板 GPU 字段可能为空 | 可接 WMI/DXGI |

## 六、目录约定

| 用途 | 路径 |
|---|---|
| 源码 | `D:\Apps\GTA6Box` |
| 测试产物 | `E:\GTA6Box-work` |
| 用户安装（默认） | `D:\GTA6Box`；无 D 盘回落 `%LOCALAPPDATA%\GTA6Box` |
| 用户数据（永不覆盖） | `<安装目录>\data`、`%LOCALAPPDATA%\darner`（存档/bindings） |
