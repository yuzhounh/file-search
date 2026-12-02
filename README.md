<p align="center"><img src="src/FileSearch.App/Assets/FileSearch.svg" alt="" width="96" height="96"></p>
<h1 align="center">File Search</h1>

File Search 是 Windows 文件搜索工具。它通过 Everything 快速查找文件和文件夹，并可对指定目录启用本地正文索引。

- [下载 0.14.0](https://github.com/yuzhounh/file-search/releases/tag/v0.14.0)
- [网页版使用说明](https://yuzhounh.github.io/file-search/) · [Markdown 手册](docs/usage.md)

![File Search 主窗口显示搜索结果（示例数据）](docs/images/file-search.png)

## 快速开始

1. 使用 Windows 10 或 11 x64，安装 [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) 和 [Everything 完整版](https://www.voidtools.com/downloads/)（1.4.1 或更新版本）。
2. 从 Release 下载 Windows x64 ZIP，完整解压后打开 FileSearch.exe，保留其旁边的 Extractor 和 runtimes 目录。
3. 在搜索框输入文件名或关键词。按住鼠标左键从结果行拖动，可选中相邻多行。正文搜索需先在「设置 → 索引规则」为指定目录开启，再勾选「搜索 → 同时搜索文件内容」。

## 功能

- 关键词与引号查询，支持 AND、OR、NOT、括号分组及按目录限定搜索。
- 排除整个目录或限制递归层数，适用于之后新增的文件。右键可以排除目录并撤销最近一次排除。
- 正文索引按目录和文件类型启用，支持 PDF、Office 文档、EPUB 和常见文本格式。部分格式依赖本机注册的 Windows IFilter。
- 独立的常规、索引规则与关于窗口，记住结果表和规则表列宽。

应用设置与本地正文索引存放在当前用户的 LocalAppData 下的 FileSearch 目录。管理名称范围时会使用共享的 Everything 配置，相关操作见使用说明。

## 从源码构建

使用 .NET 10 SDK 在 Windows x64 上运行：

```powershell
dotnet build FileSearch.slnx -c Release -m:1 -p:UseSharedCompilation=false
```

生成的主程序位于 src/FileSearch.App/bin/Release/net10.0-windows/FileSearch.exe。正文解析器位于同目录的 Extractor 子目录。

项目包含核心和 WPF 冒烟检查。完成构建后可运行：

```powershell
dotnet run --project tests/FileSearch.Smoke -c Release --no-build -- --index-rules-only
dotnet run --project tests/FileSearch.UiSmoke -c Release --no-build -- --settings-save
```

二进制包中的依赖及其许可见 [第三方组件说明](THIRD-PARTY-NOTICES.md)。
