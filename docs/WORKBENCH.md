# 接入与验收

## 1. 本地资源

现场识别使用带 `character` 字符表元数据的 PP-OCRv4 中文识别 ONNX 模型。自行核实来源与使用许可，放在 `Source/Models/ch_PP-OCRv4_rec_infer.onnx`。文件应与 [识别器](../Source/AutoBubblePaddleOcr.cs) 的输入布局和 CTC 字典对应。仅更改不兼容模型的文件名无法工作。

内里图是可选资源。仅在适用商品和店铺都能使用同一张图片的场景中，将有权使用的实拍图放在 `Source/FleeceLining.png` 并重新编译。图像会嵌入本地程序集，勿上传该文件或编译结果。缺图时不会触发本地配图分支。

## 2. 编译

```powershell
dotnet build .\Source\PddP014Capture.csproj -c Release
```

使用 Windows x64 和 .NET 10 SDK。依赖由项目文件声明，包括 [WgcSharp](https://www.nuget.org/packages/WgcSharp/1.1.1) 和 [Microsoft.ML.OnnxRuntime](https://www.nuget.org/packages/Microsoft.ML.OnnxRuntime/1.20.1)。第三方软件和模型遵循各自条款。

## 3. 隔离测试

先退出其他自动化程序，准备授权的测试店、模拟买家和已登录的交互式桌面。建议从 100% 缩放开始。先阅读 [数据说明](../SECURITY.md)。

可选模型配置只从当前进程环境读取。用本机凭据管理方式向测试进程注入 `DEEPSEEK_API_KEY`。不提供时不启用 DeepSeek 规划器。模型名可用 `VISIONSELLER_CHAT_MODEL`、`VISIONSELLER_REASONER_MODEL` 指定。仅旧版单店监听和回放需要本地绑定时，查看 [StoreBoundBuyer](../Source/StoreBoundBuyer.cs) 的三个可选变量。

以下示例会真实读取和操作工作台，可能切换窗口及会话，并将日志和截图写到本机用户目录。启用模型后可能向模型提供方发送对话、商品、订单或工具查询结果。使用虚构信息。确认同意后，在仓库根目录用 PowerShell 运行一次 60 秒拟稿测试。

```powershell
$session = (Get-Process -Id $PID).SessionId
$output = Join-Path $env:LOCALAPPDATA 'VisionSeller\LiveRuns'
dotnet run --no-build --project .\Source\PddP014Capture.csproj -c Release -- --dispatch-listen $output 60 $session
```

时间参数为秒，0 表示持续运行。拟稿模式不会主动发送。实发需要同时提供进程变量 `VISIONSELLER_ALLOW_SEND=1` 和最后一个参数 `--auto-send`。请勿在真实店铺直接开始无人值守测试。

## 4. 验收清单

- 两家店分别发起咨询，确保回答、订单和图片没有跨店混用。
- 买家在拟稿时追加问题，检查旧稿是否失效。人工已回复时检查是否停止发送。
- 输入框预放未发送文字，验证原文不会被覆盖。
- 模拟窗口变化，核对未知发送结果没有被重复点击。
- 检查本地账本，分别统计已核实文字、图片和需要人工复核的结果。抽查实际答案是否解决问题。

公开版没有安装定时维护程序。测试结束后按本地数据留存要求清理输出目录。
