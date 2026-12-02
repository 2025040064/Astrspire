# Astrspire Serial for Windows

适用于 Windows 11 x64。解压 ZIP 到普通目录，双击 `Astrspire Serial.exe`。程序启动时使用包里的 .NET 运行时。

## 使用

- 选择 COM 口，填写波特率，必要时打开「串口参数」设置数据位、校验、停止位、流控和控制线，再点「连接」。
- 在下方输入文本或 HEX，选择附加换行。Ctrl+Enter 发送，Esc 取消当前发送并停止定时。「驱动接受」表示 Windows 驱动接受了相应字节。要确认设备是否收到，请使用设备回显或协议应答。
- 选择「实时波形」，按设备输出选择 FireWater 或 JustFloat。滚轮缩放，拖动查看历史，点绘图区放置当前选中的 A 或 B 游标。也可以选内置信号试用。
- 开始记录后，应用保存原始 RX、带时间的 HEX 日志、分段 CSV 和元数据。「导出」可以导出当前记录的文件前缀，未记录时导出内存快照。历史记录目录可从导出菜单打开。
- 在「预设」里保存、应用、导入或导出配置。导入只新增预设。Windows 本机选中的端口和设备身份单独保存。

配置在 `%LOCALAPPDATA%\Astrspire Serial\`，采集在其中的 `Captures` 子目录。

## 构建、测试与打包

从仓库根目录用 PowerShell 执行。开发机需有 .NET 10 SDK。

```powershell
dotnet run --project Windows/Tests -c Release
dotnet run --project Windows/UiTests -c Release -- Windows/artifacts
pwsh -NoProfile -File Windows/Build-Portable.ps1
```

脚本默认输出到 `Windows/artifacts`，包含 ZIP 和 SHA-256 文件。用 `-OutputDirectory` 指定输出目录，用 `-Dotnet` 指定解压版 SDK 中的 `dotnet.exe`。

验证结果与尚需检查的项目见 [测试报告](VALIDATION.md)。
