# SBE1V1K Flasher — V0.2

Windows 专用 C# / .NET 8 / WPF 固件管理与安装准备工具。

## V0.2 新增

- 在线固件窗口：通过 OpenWrt 官方 Snapshot 的 sha256sums 发现该型号的 sysupgrade 镜像。
- 公开 GitHub Releases 查询：输入 owner/repo，查询最近 25 个 Release，筛选名称属于 SBE1V1K 的 sysupgrade.bin / sysupgrade.tar。无需 Git Bash 或 GitHub Token。
- 显示 Release、镜像文件、大小；在 GitHub 提供摘要时读取 SHA256，缺少时必须手工填写独立可信的摘要。
- 下载使用 HTTPS、限制来源、重定向次数、最大文件大小；先保存到随机临时文件，通过 SHA256 和容器板型检查后才导入。取消、失败不保留未验证的目标文件，也不覆盖现有文件。
- 安装交接目标可选择已经启动的 Web 恢复环境或 OpenWrt 自带管理页；仅打开浏览器，不自动上传或写盘。
- 增加 Windows GitHub Actions 构建配置，允许在用户自行推送的 GitHub 仓库中构建 Windows EXE。尚未创建或修改任何远端仓库。

## 目前边界

此版本不是完整的一键刷机程序。它不安装、下载或自动启动二阶段引导器，不使用厂商非标准命令执行方式，不改写启动环境，不直接操作 eMMC，不自动获取原厂备份。需要设备已经运行提供管理页的环境，并由用户根据该设备支持的官方/可信说明手动完成安装。
镜像只能通过字节校验和预期 TAR 成员检查；不证明厂商签名、发布者身份或实际分区布局兼容性。GitHub Release 摘要不是安全信誉凭据。已有备份文件散列计算不证明备份完整或属于当前设备，需人工确认。

## 使用

1. 选择电脑直连设备的有线网卡（只读）。
2. 选择本地 sysupgrade 镜像，或打开“在线固件”查询官方 Snapshot 或你信任的公开 GitHub 仓库。
3. 核对发布来源和 SHA256；下载并导入或检查本地文件。
4. 选择已有完整备份并独立确认设备身份。
5. 核对型号与分区布局，选择已启动的管理环境。
6. 完成检查后打开已有管理页；软件不自动刷写。

Snapshot 为滚动更新，镜像和清单会变化；若校验失败，应重新查询目录，而不是绕过校验。
原项目上传的固件没有随源码重复打包。本版本严格接受原包中带 sysupgrade-askey_sbe1v1k/CONTROL、kernel、root 的容器；其他格式不会自动通过。

## Windows 构建

安装 .NET 8 SDK，在项目目录打开 PowerShell：

    .\build.ps1

脚本先运行无第三方依赖的本地测试，再发布 x64 自包含单文件 EXE：

    dist/win-x64/SBE1V1K.Flasher.exe

ARM64：

    .\build.ps1 -Runtime win-arm64

Visual Studio 用户可以打开 src/SBE1V1K.Flasher/SBE1V1K.Flasher.csproj。
若本地不能运行 PowerShell 脚本，可手动运行：

    dotnet run --project tests/SBE1V1K.Core.Tests.csproj -c Release
    dotnet publish src/SBE1V1K.Flasher/SBE1V1K.Flasher.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishTrimmed=false -o dist/win-x64

运行时包的还原可能需要网络连接。自包含单文件运行可能临时解包本机库。

如果你希望使用 GitHub Actions，请将整个项目（包含 .github）推送到自己的仓库，在 Actions 运行 Windows build，成功后下载构建 Artifact。当前没有运行过该 CI。

## 参考

- OpenWrt 固件目录：https://downloads.openwrt.org/snapshots/targets/qualcommbe/ipq95xx/
- GitHub REST Releases：https://docs.github.com/en/rest/releases/releases
- .NET 单文件发布：https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/

## 验证状态

已静态检查 XAML/XML、事件名称及归档完整性，尚未编译、运行 WPF、执行测试程序集或连接实际设备；开发环境没有 .NET SDK，且未经实时 API 集成测试。不能将源代码包视作已经验收的可执行应用。
