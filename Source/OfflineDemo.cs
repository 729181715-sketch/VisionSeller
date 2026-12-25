namespace PddP014Capture;

// Synthetic inputs only. This entry point never constructs the live workbench or HTTP client.
internal static class OfflineDemo
{
    internal static int Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine("VisionSeller  |  离线演示  |  仅使用虚构对话");
        var token = new CustomerIdentityToken("示例店铺", "demo:local", "", "", false, "", "演示");
        var now = DateTimeOffset.UtcNow;
        InboundAdmittedTicket Ticket(string question)
        {
            var anchor = new CustomerTailAnchor("demo-turn", token.VisualCustomerKey, 1, "buyer",
                question, new EvidenceBox(0, 0, 100, 20), "demo", 1, true, 1, now);
            return new("demo-ticket", 1, "offline", 1, now, 1, token, anchor, [question], [], [], [],
                question, false, false, false, [], "", "") {
                Context = new ConversationContext(ConversationContext.Unknown, "", "",
                    [new("buyer", question, 1)])
            };
        }
        int failed = 0;
        void Check(string label, bool passed)
        {
            Console.WriteLine((passed ? "[OK] " : "[FAIL] ") + label);
            if (!passed) failed++;
        }
        foreach (var text in new[] { "你好", "谢谢", "这件衣服会起球吗" })
        {
            var ticket = Ticket(text);
            var plan = ConversationContext.Local(ticket) ?? DeepSeekAgentPlanner.TryCourtesyReply(ticket);
            Check(text + " → " + (plan?.ReplyDraft ?? "未生成"), plan is { Decision: "auto_reply_ready" });
        }
        var risk = Ticket("你好") with { RequiresImmediateHumanHandoff = true };
        Check("转人工会话不走快捷回复", ConversationContext.Local(risk) == null &&
            DeepSeekAgentPlanner.TryCourtesyReply(risk) == null);
        Check("买家未问物流，拦截无关的发货话术",
            ConversationContext.Issue(Ticket("什么颜色"), "已发货，注意查收。") != null);
        Check("无本地图片时不承诺配图", FleeceLining.HasLocalPhoto ||
            FleeceLining.CaptionFor(Ticket("加绒什么样的")) == null);
        var sentinel = Guid.NewGuid().ToString("N");
        var config = new DeepSeekAgentConfig("https://example.invalid", sentinel, "test", "test", 10, 10, 1,
            VisionApiKey: sentinel);
        Check("配置日志和 JSON 忽略凭据", !config.ToString().Contains(sentinel) &&
            !System.Text.Json.JsonSerializer.Serialize(config).Contains(sentinel));
        Console.WriteLine($"完成，失败 {failed} 项。未连接工作台或模型服务。");
        return failed == 0 ? 0 : 1;
    }
}
