# <img src="src/DataDrift.App/DataDrift.png" width="36" alt=""> DataDrift

在 Windows 上迁移应用目录后，用 DataDrift 检查原路径是否仍指向目标目录，并比较两边的文件和后续变化。

**[下载 V0.7.0 · Windows x64 便携包](https://github.com/Jay-Cheng630/DataDrift-Public/releases/download/v0.7.0/DataDrift-0.7.0-win-x64.zip)** · [SHA-256](https://github.com/Jay-Cheng630/DataDrift-Public/releases/download/v0.7.0/DataDrift-0.7.0-win-x64.zip.sha256) · [最新发行说明](https://github.com/Jay-Cheng630/DataDrift-Public/releases/latest)

完整解压后运行 `DataDrift.exe`，保留同目录的其他文件。不用另装 .NET。可用 PowerShell 的 `Get-FileHash .\DataDrift-0.7.0-win-x64.zip` 核对下载文件。

![目录关系和扫描结果](docs/screenshots/v0.7.0/scan.png)

[深色界面](docs/screenshots/v0.7.0/dark.png) · [文件差异](docs/screenshots/v0.7.0/differences.png) · [历史对比](docs/screenshots/v0.7.0/history.png)

## 使用

1. 点击“添加迁移关系”，填写原目录和预期目标。原目录已消失时直接填原路径，不用重建。
2. 点击“扫描”，核对目录身份、Junction 或符号链接的指向。确认两端扫描完整、结果符合预期后，再点“确认基线”。
3. 在“空间变化”查看哪些文件增长最多。可以对照基线、上次有效扫描，也可以在“扫描历史”选一条记录设为参照，再选择另一次扫描并点“对比所选”。
4. 在“文件差异”搜索路径。大小和修改时间相同的文件也可能内容不同。选择两侧都有的文件，按需校验 SHA-256。

![按去重逻辑字节对比两次扫描](docs/screenshots/v0.7.0/growth.png)

## 自动监测

选中登记，点击“开启监测”。程序会先检查一次，随后合并文件变动通知，只将有变化的登记排入复核队列。每 15 分钟也会复查，以补上可能遗漏的事件。每次复核都重新检查文件身份和元数据，不会自动替换基线或读取文件内容做哈希。

点击“暂停”可暂时停用，恢复后会复核。“关闭监测”可改回手动扫描。退出程序后监测停止，下次打开会继续检查已启用的登记。批量扫描按顺序处理未暂停的登记。

## 使用限制

- 仅检查本地目录。两端指向同一个对象时不能把两侧大小相加。大小按逻辑字节统计，实际占用和可释放空间未知。
- 增长或疑似回流不能说明哪个应用写了文件。遇到权限不足、链接失效或扫描中断，先查看“完整路径、身份与检测依据”。
- 每端最多扫描 10 万个文件，列表最多展示匹配后的 2,000 项。筛选导出包含全部匹配项。单文件 SHA-256 每侧上限 64 GiB。
- 软件不会自动迁移、删除、同步或修复文件。状态和历史保存在本机。分享 JSON、HTML 或截图前，请检查登记名称、路径和文件名。

[检测条件](docs/detection-model.md) · [安全边界](docs/safety-boundaries.md) · [全部下载](https://github.com/Jay-Cheng630/DataDrift-Public/releases) · [版本变化](CHANGELOG.md)

## 从源码构建

在 Windows x64 上安装 .NET 10 SDK，在仓库根目录运行 PowerShell。

```powershell
./scripts/Build.ps1
```

脚本优先使用项目内的 `.tools/dotnet/dotnet.exe`，找不到时使用 PATH 中的 dotnet。它会还原依赖、构建 Release 并运行测试。单独运行测试可用 `dotnet run --project tests/DataDrift.Tests -c Release`。

[工程结构](docs/architecture.md)

DataDrift 尚未指定开源许可证。[第三方许可与声明](licenses/README.md)适用于随包分发的组件。
