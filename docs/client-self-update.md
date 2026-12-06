# 客户端自更新（0.1.1 起）

## 链路

```
publish-remote.ps1
  └─ gta6box pack --client-exe dist\GTA6Box.exe --client-version 0.1.1 --client-url-base https://chuanpiao.ltd/gta6
       → manifest.client = { version, url: /gta6/c/GTA6Box.exe, sha256, size }
       → exe 上传到 /opt/gta6/files/client/GTA6Box.exe（固定文件名）
服务端 GET /c/{name} → files/client/ 带 Range
客户端每 5 分钟一次 tick：
  读 manifest.client → 比版本 → 下载到 data\update\GTA6Box.new.exe
  → 校验 size + sha256 → cmd 等 3 秒 → move 覆盖旧 exe → 重新拉起 → 退出
```

## 为什么用固定文件名

manifest 里写的是 `/c/GTA6Box.exe`。**不能**带版本号：发布脚本上传名和 manifest 里写的不一致会直接 404（第一次就踩到了）。版本号只存在于 JSON 里。

## 限制

- Windows 不能覆盖正在运行的 exe → 必须先退出再替换，所以用 cmd 延迟 3 秒等进程退出。
- 首次安装仍需手动给一个 exe（0.1.1）；之后所有客户端都能自更新。
- 68.3MB 在 3Mbps 下约 3 分钟；更新期间界面无感（后台下载），下载完自动重启。

## 实测（2026-12-05）

```
20:07:22 发现客户端新版本 0.1.2（当前 0.1.1）
20:10:11 客户端下载完成，准备替换并重启
20:10:11 客户端更新：已安排替换，程序即将重启
20:10:14 壳启动，root=D:\GTA6Box        ← 新进程
exe mtime 20:04:41 → 20:10:11（确实被替换）
进程数 1（没有多开）
```

## 发布命令

```powershell
# 改完客户端后：1) 改 UpdateClient.ClientVersion  2) 打包  3) 发布
dotnet publish src/GTA6Box.Client.App -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o E:\...\out
copy out\gta6box-shell.exe dist\GTA6Box.exe
.\tools\publish-remote.ps1 -PayloadDir 'D:\Apps\Darner' -Version 1.2.1
# 发布后把 rollout 改回 all（pack 会重置成 gray）
```
## 版本号方案（2026-12-05 起）

统一用**构建时间戳**，精确到分钟：`YYYY.MM.DD.HHmm`，例如 `2026.12.05.2028`。

| 位置 | 来源 |
|---|---|
| 客户端版本 | `GTA6Box.Client.App.csproj` 的 `BuildStamp`（编译时生成）→ `InformationalVersion` → `UpdateClient.ClientVersion` 动态读取 |
| payload 版本 | `publish-remote.ps1` 的 `-Version` 默认值 = 运行时刻 |
| 目录/文件名 | 直接用作 `files/payload/<版本>/`，Windows 文件名合法 |

为什么四段定长（`4.2.2.4`）：引擎里既有字符串比较（`min` 版本门槛），也有数字段比较（客户端自更新）。定长零填充两种都能正确排序；`2026.12.5.2028` 这种非定长会排错。

实测（2026-12-05 20:29 → 20:32）：

```
开始更新 1.2.0 -> 2026.12.05.2028（写入 0 文件，全部硬链接）
发现客户端新版本 2026.12.05.2028（当前 0.1.1）
客户端下载完成，准备替换并重启 → 20:32:10 新进程
升级后版本 2026.12.05.2028
```
