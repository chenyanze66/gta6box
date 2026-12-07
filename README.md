# GTA6Box

> 文档入口：[docs/README.md](docs/README.md)（按场景导航）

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
