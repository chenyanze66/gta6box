# 裸体状态逆向：让 AI 对裸体产生反应

> 目标：Kerosene 的 Undressing 目前只改外观（服装条目），游戏内部的裸体状态位不变，
> 因此 NPC、警察、路人完全不反应。本任务的目标是找到并改写那个状态位，让游戏世界"知道"玩家裸体。

## 一、已验证的事实（2026-12-09）

| 项目 | 结果 |
|---|---|
| Kerosene Undressing 视觉生效 | 是（截图确认角色裸体） |
| NPC 反应 | 无（柜台店员、加油站路人、警察均无视） |
| 游戏 exe 明文符号 | 无（`game_scarlett_master.exe` 113 MB，搜 Naked/IsNaked 0 命中） |
| core 编译 | 成功（`shvi_core.dll` 2.7 MB，含 larp_entry 启动器） |
| core 加载 | 成功（`mods\shvi_core.asi` 被 larp 加载） |
| 插件加载 | 成功（`mods\plugins\nude_probe.asi`，`script_register rc=0`） |
| native 调用 | **不可用**（`native_exists(PLAYER_PED_ID)=0`、`GET/SET_PED_CONFIG_FLAG=0`） |
| world_get_all | 可用（场上 21 个 ped，返回 `{lo, hi}` 实体引用） |
| entity_ptr | 可用（core 提供，实体引用 → 内存指针） |

### 结论

```
native 表在 larp 下未绑定 → 所有 native 调用返回 0
路线只剩：直接读 CPed 结构体字段（内存层）
```

## 二、技术路线

### 路线 A（主攻）：CPed 内存结构扫描

```
1. world_get_all(SHVI_ENTITY_PED) 拿玩家 ped 引用
2. entity_ptr(ref) 拿到 CPed 基址
3. 抓两份内存快照：穿衣时 / 脱衣后
4. 比对 0x0000~0x4000 区间差异，找候选偏移
5. 对候选偏移写入值，观察 NPC 是否出现反应（报警、注视、掏手机）
6. 命中后固化成一个插件开关（热键切换）
```

关键风险：

```
1. 读错地址会崩溃 —— 只读，且逐块 try/except
2. CPed 布局随游戏版本变化 —— 偏移必须按 build 1794606036 固定
3. 写错字段可能损坏存档 —— 只在运行时改，退出前恢复
```

### 路线 B（备选）：借用 Kerosene 的 engine 层

```
Kerosene 的 Body Shape 能直接改角色模型，说明它持有 ped 结构知识。
可读它的 src/engine_vicehook.cpp + builds/b1794606036.h，找可直接复用的偏移常量。
优点：偏移已被验证；缺点：需要它公开源码中对应字段（目前看只有 combat flags）。
```

### 路线 C（放弃项）：等上游修 native

```
ViceHook 在 larp 下绑定 native 表失败，属上游问题。
已记录，不阻塞主线。
```

## 三、里程碑与验收

| 阶段 | 内容 | 验收 |
|---|---|---|
| M1 | 探针升级为内存快照 diff | 输出穿/脱两态差异偏移列表 |
| M2 | 人工筛选候选偏移 | 锁定 3-5 个可疑字段 |
| M3 | 写入候选值，观察反应 | NPC/警察出现反应，且不崩溃 |
| M4 | 固化为插件开关 | 热键切换，游戏内即时生效 |
| M5 | 打包发布 | 随 payload 分发，默认关闭 |

## 四、工具与路径

```
工具链    D:\llvm-mingw\llvm-mingw-20261202-ucrt-x86_64\bin\clang++.exe
SDK       E:\lt\vendor\shvi\sdk\include
源码      D:\Apps\NudeProbe\nude_probe.cpp
构建      D:\Apps\NudeProbe\build-core.ps1（core）+ 直接 clang 编译插件
部署      <版本>\mods\shvi_core.asi + <版本>\mods\plugins\nude_probe.asi
输出      D:\nude-probe.txt
```

## M1 结果（2026-12-09 19:38）,,探针升级为内存快照比对：`entity_ptr` 拿 CPed 指针，抓 0x4000 字节，穿衣/脱衣各一份。,,```,total byte diffs = 7582 / 16384 bytes,小值差异（A/B 均为 0x00 或 0x01 的状态位）= 0 条,```,,解读：,,```,7582 字节变化全部是模型资源指针、变换矩阵、缓存地址,没有任何一个 0/1 状态位发生变化,→ Kerosene 的 Undressing 只重建了模型，游戏内部完全不知道玩家裸体,→ 与截图观察一致（NPC、警察、工人都无反应）,```,,## 下一步（M1.5）,,要找到真正的状态字段，需要一份「原生裸体」样本做对照：,,```,1. 在游戏中触发原生脱衣场景（任务、泳池、更衣室、脱衣舞俱乐部等）,   使游戏自己把玩家标记为裸体,2. 同一探针抓该状态下的 CPed 内存,3. 与 Kerosene 脱衣后的内存三方对比：,   原生裸体 vs Kerosene 裸体 vs 正常穿衣,4. 只在「原生裸体」出现、Kerosene 裸体没有的字段 = 真正的裸体状态位,```,,难点：需要找到游戏内可重复触发的原生脱衣场景。,,备选：逆向 CPed 结构，从 flags 数组位置入手（GTA5 的 CPed config flags 在 CPed 基址固定偏移，GTA6 需重新定位）。,,## M2 结果（2026-12-09 19:46）：找到两个状态字节并成功写入

三方对比（同一 CPed 指针 `00000007764885C0`）：

| 偏移 | 穿衣 | 游戏原生洗澡 | Kerosene 脱衣 |
|---|---|---|---|
| 0x0933 | 1 | 0 | 1 |
| 0x1f33 | 1 | 0 | 1 |

写入实验：

```
capture 0:  A=3  B=1     （Kerosene 脱衣后，A 变成 3）
write nude: A 3->0  B 1->0
capture 1:  A=0  B=0
```

观察结果：写入后 8 秒内，附近工人无报警、无注视、无对话，未观察到明确 AI 反应。

判断：这两个字节是服装状态计数（1=穿着、0=裸体、3=Kerosene 拆衣后的中间态），不等于 AI 判定裸体所用的可视状态位。AI 可能读的是另外 31 个「洗澡与 Kerosene 都会改」的字段之一，或需要眼睛接触/距离条件。

## M3 计划

```
1. 把 31 个共同变化字段分组（服装槽位、可见性、模型指针），逐组实验
2. 增加 watchdog：写入后 10 秒内无反应则自动恢复原值
3. 用警察做对照（报警是最明确的反应信号）
4. 若都不行，转向扫描 CPed 可见性字段
```

## 五、当前进度

```
[x] core 编译链打通
[x] 插件加载链打通（core → plugins → script）
[x] world_get_all 可用，能拿到 ped 引用
[ ] M1 内存快照 diff
[ ] M2-M5
```

## 六、变更记录

```
2026-12-09  立项；完成环境与加载链；确认 native 不可用，转内存路线
```