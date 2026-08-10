<p align="center">
    <img src="logo.png" alt="WLKS-Uninstaller" width="200">
</p>

<h1 align="center">WLKS-Uninstaller</h1>

<div align="center">
    <img alt="Language" src="https://img.shields.io/badge/Language-C%23-%23239120?logo=csharp&logoColor=white">
    <img alt="Framework" src="https://img.shields.io/badge/Framework-WinForms%20.NET%20Framework%204.8.1-%23512BD4?logo=.net&logoColor=white">
    <br>
    <img alt="Platform" src="https://img.shields.io/badge/platform-Windows-blueviolet">
    <img alt="License" src="https://img.shields.io/badge/license-MIT-%23D22128">
</div>

<br>

<p align="center">
WLKS-Uninstaller 是一个轻量级 EXE 小工具<br>
一键检测并清理「万维考试系统」留在本机的文件、注册表项与快捷方式<br>
审阅式删除 + 安全备份
</p>

## 功能

- **一键检测**：定点清单 + 动态规则，覆盖 C 盘文件/目录、桌面和开始菜单快捷方式，以及文件关联、TypeLib/CLSID、ASUS 奥创追踪、磁贴残留等 4 类 19 项注册表残留；检测结果保存为 `logs\detect-时间戳.json`，方便事后核对；
- **审阅式删除**：检测结果在只读弹窗里分组展示，看清楚了再删，绝不盲删；
- **安全删除**：文件移入回收站（可恢复）；注册表删除前自动 `reg export` 备份到 `backup\`；删除后自动复查并标出「已删 / 残留 / 再生」；
- **防误删**：`SysWOW64` 里的同名文件要先和 `C:\WLKS` 里的比对 SHA1，一致才删；排除清单在检测和删除两个阶段各校验一遍；相关进程还在运行时会拒绝删除；
- **零依赖**：一个 EXE（约 50KB），靠 .NET Framework 4.8.1 内置运行时运行，解压双击即用，不写自身注册表，也没有安装程序。

## 使用方法

1. 双击 `WLKS-Uninstaller.exe`，同意弹出的 UAC 提权（删除 `HKLM` 注册表和系统目录文件需要管理员权限）；
2. 点 **「检测」** ——后台扫描，扫完弹出只读结果窗（按文件 / 注册表 / 快捷方式分组）；
3. 看过结果再点 **「删除」** ——确认弹窗里会列出要删的条目数，删完在状态栏显示成功/失败数量。

## 相关文档

- [万维考试系统残留清理清单](docs/万维考试系统残留清理清单.md) —— 工具检测项和删除规格的依据

## 许可证

本项目基于 [MIT 许可证](LICENSE) 开源，Copyright (c) 2026 Laplac_heroin。允许自由使用、修改与再分发，但须保留上述版权声明与许可证文本。

**声明**：本工具仅用于清理「万维考试系统」留在本机的文件、考试记录等数据，与「万维考试系统」及其开发者无任何关联；工具按现状（AS IS）提供，使用造成的后果由使用者自行承担。