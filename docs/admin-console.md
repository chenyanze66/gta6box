# 管理后台 — 实现记录（v2 已上线）

> 线上：https://chuanpiao.ltd/gta6/  ·  写操作需管理 token（服务端 `/opt/gta6/.env` 的 `GTA6_ADMIN_TOKEN`，页面「设置」里填一次记住）

## 一、块A（只读 + 灰度编排）

| 接口 | 说明 |
|---|---|
| `GET /api/overview` | KPI、覆盖率、版本分布、失败聚合、名额、ETA、rollout |
| `GET /api/devices?q=&ver=&status=&page=&size=` | 分页 + 过滤（服务端过滤，不在前端全量拉） |
| `GET /api/devices/{id}` | 设备 + 最近 20 条上报（含 L1 摘要）+ 指令 |
| `GET /api/versions` | 扫 `files/payload/*` + 设备数 + latest/revoked |
| `GET /api/events?level=&device=&page=` | reports ∪ events 合并时间线 |
| `GET /api/health/full` | 磁盘、DB、payload 数量、诊断包数量、运行时长、token 是否配置 |
| `GET /api/rollout`（隐含在 overview） | 当前灰度 |
| `POST /api/rollout` | 改灰度（需 token） |

灰度模型：`manifest.rollout = {mode, percent, allowlist}`；客户端 `claim` 时服务端按 `sha256(device_id)%100 < percent` 判定可见性，不可见返回 `granted=false, reason=rollout, retry_after=1800`。

## 二、块B（写操作 + 诊断包）

| 接口 | 说明 | 鉴权 |
|---|---|---|
| `POST /api/versions/{v}/revoke` / `unrevoke` | 撤销/恢复版本（写 manifest.revoked） | 是 |
| `POST /api/devices/{id}/retry` | 下发重试指令（客户端解除本地封锁） | 是 |
| `POST /api/devices/{id}/diag` | 下发抓诊断指令 | 是 |
| `GET /api/diag/{id}` | 下载最近一次诊断包（gzip） | 是 |
| `POST /api/slot/release` | 收回下载名额 | 是 |
| `GET /api/pending` / `POST /api/ack` | 客户端拉取/确认指令 | 设备 token |
| `POST /api/diag` | 客户端上传诊断包 | 设备 token |

诊断包两级：**L1 摘要**（末 20 行）随每次 `report` 上报；**L2 全量**（环形日志 2MB + 环境快照，gzip 后通常 <100KB）只在管理页点「抓诊断」时上传，存 `/opt/gta6/files/diag/<device>-<时间>.gz`。

## 三、验证

| 脚本 | 范围 | 结果 |
|---|---|---|
| `tools/verify-m7a.ps1` | 块A：overview/devices/detail/versions/events/health/rollout/看板 | **27 全过** |
| `tools/verify-m7b.ps1` | 块B：token 鉴权/诊断包/重试/撤销恢复/收回名额/审计 | **24 全过** |
| `tools/verify-m7-online.ps1` | 线上：真实域名 + 客户端真跑诊断 + 撤销恢复 + 名额 | **23 全过** |

线上截图：`E:\GTA6Box-work\live-overview.png`、`live-devices.png`、`live-versions.png`。

## 四、顺手补的

- **老库迁移**：线上 DB 是旧 schema，`CREATE TABLE IF NOT EXISTS` 不会补列 → 加 `ALTER TABLE` 迁移（`reports.summary`、`devices.note/diag_at`）。不加这步，`/api/devices` 直接 500。
- **rollout 兼容**：客户端 `Manifest.Rollout` 原来是 string，现在服务端发对象 → 加 `RolloutConverter` 兼容两种写法，老客户端不会炸。
- **客户端本地日志**：新增 `logs/client.log`（2MB 环形），L1/L2 都从它取。

## 五、已知未做

| 项 | 说明 |
|---|---|
| 告警外发 | 目前只在页内 toast/红条；`notify` 钩子未接（企业微信/邮件待定） |
| GPU 列 | 客户端未实现自动检测，表里为空；platform 是原始 `Microsoft Windows NT 10.0.x` |
| 事件分页 | 只取最近 500 条合并，够日常但没做深分页 |
| 审计 actor | 现在固定 `admin`，单人使用可接受 |
| 诊断包查看 | 页面只提供状态，下载走接口（未做内嵌日志预览） |
