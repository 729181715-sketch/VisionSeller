# VisionSeller

**用 C# 观察 Windows 电商客服工作台，跟踪一轮对话从提问到回复确认的全过程。**

Windows x64 · .NET 10 · PaddleOCR / ONNX Runtime · DeepSeek · 实验性预览

VisionSeller is an experimental Windows desktop assistant for e-commerce support. Start with the offline demo. No login, API key, model weights or real customer data are needed for the demo.

## 先试一轮虚构对话

在 Windows 上安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，从仓库根目录运行下面的命令。首次构建会通过 NuGet 还原依赖。

```powershell
dotnet run --project .\Source\PddP014Capture.csproj -c Release -- --demo
```

也可以双击 `Demo.cmd`。演示使用合成输入，运行本地回复规则和保护检查。它不会打开工作台、读取真实聊天、调用模型或向买家发消息。

```text
[OK] 你好 → 在的，想问什么呀？
[OK] 这件衣服会起球吗 → 经常摩擦的地方可能会起球，洗的时候把衣服翻过来，尽量别和粗糙的衣物一起洗。
[OK] 转人工会话不走快捷回复
[OK] 买家未问物流，拦截无关的发货话术
```

## 一条消息怎么走

```mermaid
flowchart LR
    A[截取工作台窗口] --> B[文字和气泡方向]
    B --> C[店铺与会话队列]
    C --> D{当前问题}
    D --> E[本地规则或模型拟稿]
    D --> F[转人工]
    E --> G{允许发送且会话未变}
    G -->|否| H[保留草稿或重新读取]
    G -->|是| I[粘贴并核对输入框]
    I --> J[点击后检查聊天气泡]
```

| 从这里读 | 负责的工作 |
|---|---|
| [OfflineDemo](Source/OfflineDemo.cs) | 从零构造对话，验证本地规则 |
| [AutoBubblePaddleOcr](Source/AutoBubblePaddleOcr.cs) | 找出气泡区域并识别文字 |
| [SessionDispatcher](Source/SessionDispatcher.cs) | 选择店铺、按会话处理、让出人工操作 |
| [ConversationContext](Source/ConversationContext.cs) | 整理当前可见对话，判断商品与追问 |
| [DeepSeekAgentPlanner](Source/DeepSeekAgentPlanner.cs) | 模型决策、工具调用与转人工 |
| [WorkbenchOutboundSender](Source/WorkbenchOutboundSender.cs) | 发送前检查与发送后核对 |
| [OrderedReplyLedger](Source/OrderedReplyLedger.cs) | 分开记录拟稿、发送尝试和屏幕确认 |

## 接入前要知道

- 这是面向拼多多 Windows 商家工作台的独立实验项目，与平台无隶属关系。界面更新、遮挡、缩放、锁屏和输入焦点都会影响识别。请遵守平台规则，仅在获授权的测试环境中验证。
- 未传参数时只运行演示。使用现场模式需要自己提供匹配的 OCR 模型。启用语言模型还要在本机提供自己的 API Key。仓库不提供商家账号、模型权重、商品照片、私有商品参数或真实回放。
- 当前可见的发送气泡只能证明屏幕出现了回复，无法证明买家已收到或问题已解决。图文发送和连续追问需要分别验收，不能以演示通过作为无人值守依据。

详见 [接入与验收](docs/WORKBENCH.md) 和 [数据与凭据](SECURITY.md)。本预览只包含主程序源码，不含店铺部署脚本、管理员启动项或运营数据。
