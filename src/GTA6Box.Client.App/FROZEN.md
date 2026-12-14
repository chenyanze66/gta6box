# 旧 WinForms 壳（GTA6Box.Client.App）— 已冻结

状态：2026-12-15 起冻结，不再新增功能。当前发布物是 `src\GTA6Box.Shell.Wpf`（WPF 壳）。

- 旧壳只作为回落与历史对照保留；`tools\release.ps1` 发布的是 WPF 壳，不发布本目录。
- 旧壳里的 `Ui\` 目录是早期 WinForms 原型，同样冻结。
- 改动规则：只接受阻塞级（构建失败 / 安全）修复，其他一律进 WPF 壳。
