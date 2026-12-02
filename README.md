<p align="center">
  <img src="src/FileSearch.App/Assets/FileSearch.svg" width="112" height="112" alt="File Search 图标">
</p>

<h1 align="center">File Search</h1>

<p align="center"><strong>免安装的 Windows 文件搜索工具，支持目录规则和按需正文检索。</strong></p>

<p align="center">
  <a href="https://github.com/yuzhounh/file-search/releases/latest"><img src="https://img.shields.io/github/v/release/yuzhounh/file-search?style=flat&amp;color=0969da&amp;label=Release" alt="最新发布版"></a>
  <img src="https://img.shields.io/badge/Platform-Windows%20x64-0078d4?style=flat" alt="平台 Windows x64">
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-f59e0b?style=flat" alt="MIT 许可证"></a>
</p>

<p align="center">
  <a href="https://github.com/yuzhounh/file-search/releases/latest">下载免安装版</a> ·
  <a href="https://yuzhounh.github.io/file-search/">使用说明</a> ·
  <a href="#从源码构建">从源码构建</a> ·
  <a href="LICENSE">MIT 许可证</a>
</p>

<p align="center">
  <img src="docs/images/file-search-window.png" width="800" alt="File Search 的完整窗口，显示用示例文件进行搜索后的结果">
</p>

## 功能特点

- **快速查找文件**。用 Everything 搜索文件名和目录名，支持关键词组合、引号查询和按路径限定范围。
- **鼠标框选**。从结果行按住左键拖动，连续选中多项。
- **目录规则**。排除目录、限制索引层数，或为指定目录开启本地正文索引。右键可以排除目录并撤销最近一次排除。
- **独立设置窗口**。常规、索引规则和关于各有入口。结果表和索引规则表会保存列宽。

## 快速开始

1. 在 Windows 10 或 11 x64 上安装 [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) 和 [Everything 完整版](https://www.voidtools.com/downloads/)（1.4.1 或更新版本）。
2. 从 [Release](https://github.com/yuzhounh/file-search/releases/latest) 下载 Windows x64 ZIP，完整解压后直接运行 `FileSearch.exe`。和它同目录的 Extractor、runtimes 及依赖文件要一起保留。
3. 打开 File Search，在搜索框输入文件名。要搜索正文，先在「设置 → 索引规则」给指定目录开启内容检索，再勾选「搜索 → 同时搜索文件内容」。

设置和本地正文索引存放在当前用户的 `%LOCALAPPDATA%\FileSearch`。名称搜索使用共享的 Everything 索引。详细操作见[网页版使用说明](https://yuzhounh.github.io/file-search/)和 [Markdown 手册](docs/usage.md)。

## 从源码构建

在 Windows x64 上安装 .NET 10 SDK，在仓库根目录运行：

```powershell
dotnet build FileSearch.slnx -c Release -m:1 -p:UseSharedCompilation=false
```

主程序生成在 `src/FileSearch.App/bin/Release/net10.0-windows/FileSearch.exe`。用于检查设置保存的冒烟命令：

```powershell
dotnet run --project tests/FileSearch.UiSmoke -c Release --no-build -- --settings-save
```

## 许可

File Search 自有代码采用 [MIT 许可证](LICENSE)。Everything SDK 和其他第三方组件沿用各自的许可，见[第三方组件说明](THIRD-PARTY-NOTICES.md)。
