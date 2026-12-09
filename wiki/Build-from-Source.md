# 从源码构建

## 环境准备

- Windows 10/11（开发）
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

## 本地运行

```powershell
git clone https://github.com/RejTech/SETBoard.git
cd SETBoard
dotnet run
```

## 发布单文件 exe

```powershell
dotnet publish SETBoard.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:DebugType=none `
  -o publish
```

产物：`publish\SETBoard.exe`（图标等 Avalonia 资源已内嵌，单文件即可运行；目标机器需 .NET 10 运行时，自包含包则无需）。

## 版本号

`version.json` 嵌入程序集，关于对话框与自动更新读取其中的 `version` 字段。本地构建可手动修改；CI 会在编译前按「已有 tag 最高版本 +1，且不低于 60」自动写入（形如 `60.1`、`61.1`）。

## CI 流水线

### GitHub Actions（`.github/workflows/release.yml`）

- 触发：push 到 `main` / `master`，或手动运行
- windows-latest → 写入版本号（tag 最高版本 +1，从 60 起）→ 发布单文件 → 打 zip → 创建 GitHub Release（附 exe + zip）

## 官网与安装脚本

- `Page/` 目录即 GitHub Pages 站点（https://rejtech.github.io/SETBoard/）
- `Page/install.ps1`：一键安装脚本——安装 .NET 10 SDK → 下载源码 zip（Gitee 优先，GitHub 回退）→ 本地 `dotnet publish` 构建 → 创建快捷方式与自启
- `Page/uninstall.ps1`：一键卸载脚本，输出统一英文（避免 PowerShell 5.1 管道中文乱码）
- 发布安装脚本更新后无需发版，Pages 更新即生效
