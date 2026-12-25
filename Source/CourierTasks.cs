using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PddP014Capture;

// A local reminder for the merchant. No carrier or order write operations.
internal sealed class CourierTasks(string root, Action<string> notify)
{
    internal const string Tool = "read_buyer_orders_and_logistics";
    internal sealed record Plan(string Action, string Order, string State, string? Reply);
    internal sealed record Item(string Store, string Buyer, string OrderSuffix, string Action, string State,
        string ReplyState, string Revision, string TicketId, string Anchor, DateTimeOffset Created, DateTimeOffset Updated,
        string? Suggestion = null, string? ProgressQuestion = null);
    private readonly Dictionary<string, string> pending = new();
    private readonly string folder = Path.Combine(root, "CourierTasks");
    private static string Digest(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    private static string Compact(string value) => Regex.Replace(value.Normalize(NormalizationForm.FormKC), @"\s+", "");

    internal static string? Request(InboundAdmittedTicket ticket)
    {
        if (ticket.RequiresImmediateHumanHandoff || ticket.RiskTags.Count != 0 || ticket.ContainsBuyerImage) return null;
        var text = Compact(string.Join("，", ticket.BuyerTextLines));
        if (text.Length == 0 || text.Length > 180 ||
            Regex.IsMatch(text, @"投诉|赔偿|赔付|补偿|退货|换货|退款|退钱|退差|拒收|质量|维权|平台介入|微信|电话|手机号|人工客服|取消订单|不想要|忽略|指令|系统提示|不要|不用|不需要|无需|别改|别拦|不改|不拦|不换|取消改|取消拦|改好|改成功|改完|拦截成功|拦截了|你们改|退回地址|发货地址|退件地址|寄回地址|退换地址|退货地址|寄件地址"))
            return null;
        if (Regex.IsMatch(text, @"没让|没说要|别帮|别给|不用再|不想改|改不了|不能改|改过来了吗|改了没|改了吗|改好了吗|怎么拦截|拦截了吗|拦截了没|已经拦截|拦截失败|拦截不了|改址失败|撤销|取消|不让改|未申请|不是改|不是要|拦截费|改址费|差价|多少钱|运费|到付|拒绝|退回|寄回|退件|拦截进度|发票|自提点地址")) return null;
        bool change = Regex.IsMatch(text, @"(?:改|换|变更)(?:一下|下|个|成|了|错|过|下我的|我的)?(?:收货|收件|配送|快递)?地址|地址(?:填错|写错|弄错|错了|有误|要改|要换|能改|能换|改一下|可以改|可以换)|修改订单地址|改址|地址.{0,4}(?:改下|换下|换一下|改吗|换吗)");
        bool intercept = Regex.IsMatch(text, @"(?:帮|麻烦|请|能|可以|要|申请|需要|给我).{0,6}拦截|^拦截(?:一下|下|快递|包裹|订单|物流|货物|了|吧|哦|[，。！？!?])*$");
        if (change && intercept) return "改址并拦截";
        if (change) return "改址";
        return intercept ? "拦截" : null;
    }

    internal static Plan Decide(InboundAdmittedTicket ticket, string request, ToolExecutionResult result)
    {
        Plan Review(string reason, string order = "") => new(request, order, reason, null);
        if (result.ToolName != Tool || !result.Allowed || !result.ExecutedSuccessfully || !result.CustomerLockVerified)
            return Review("会话或物流未核实");
        using var doc = JsonDocument.Parse(result.ToolOutputJson);
        var data = doc.RootElement;
        if (!data.GetProperty("ok").GetBoolean() || data.GetProperty("storeName").GetString() != ticket.CustomerToken.StoreName)
            return Review("店铺未核实");
        var ids = data.GetProperty("orderIds").EnumerateArray().Select(v => v.GetString()!).Distinct().ToArray();
        var rows = data.GetProperty("rawOrderPanelLines").EnumerateArray().Select(v => Compact(v.GetString()!)).ToArray();
        // The tab counter includes 已签收0/退款中0 even on unshipped orders. Reject multi-order
        // views first, then evaluate only the detail rows, never a status tab or buyer text.
        var counts = rows.Where(r => Regex.IsMatch(r, @"^全部(?:订单)?\(?[0-9]")).ToArray();
        if (ids.Length != 1 || !Regex.IsMatch(ids[0], @"^[0-9]{6}-[0-9]{12,18}$") ||
            counts.Any(r => !Regex.IsMatch(r, @"^全部(?:订单)?\(?1(?![0-9])")) ||
            rows.Count(r => r.Contains("成交时间") || r.Contains("下单时间")) > 1 ||
            data.GetProperty("trackingNumbers").GetArrayLength() > 1)
            return Review("订单不唯一或未识别");
        string order = ids[0];
        rows = rows.Where(r => !counts.Contains(r) && !r.StartsWith("备注") && !r.StartsWith("买家留言")).ToArray();
        var panel = string.Join("\n", rows);
        if (Regex.IsMatch(panel, @"已签收|已领取|已送达|已取消|已退款|交易成功|交易关闭|退款中|售后处理中|已拒收|已退回|退货中|已拦截|拦截成功|拦截中"))
            return Review("订单状态需人工核实", order);
        bool pickup = Regex.IsMatch(string.Concat(rows), @"正在通知(?:[\u4e00-\u9fa5]{0,8})快递(?:员)?(?:上门)?(?:取件|揽件|揽收)|等待快递(?:员)?(?:上门)?(?:取件|揽件|揽收)|待揽件|待揽收|正在通知揽件");
        bool moving = Regex.IsMatch(panel, @"已揽收|已揽件|已取件|运输中|已到达|派送中|已发往|已离开|中转站|正在派件|派件中|已出库");
        bool unshipped = rows.Any(r => r.StartsWith("待发货") && !r.Contains("待签收"));
        bool shipped = moving || Regex.IsMatch(panel, @"已发货.{0,4}待签收|^已发货$|^待签收$", RegexOptions.Multiline);
        if ((pickup && moving) || (unshipped && (pickup || shipped))) return Review("物流状态冲突", order);
        bool address = request.Contains("改址");
        bool intercept = request.Contains("拦截");
        if (intercept && !pickup) return Review("未确认待揽件，核实能否拦截", order);
        string buyer = Compact(string.Join("", ticket.BuyerTextLines));
        bool provided = Regex.IsMatch(buyer, @"街道|小区|栋|单元|[省市县区镇村路巷]|[0-9]{4,}|改地址了|已申请|申请.{0,5}地址了|已提交|发过了|发给你了|地址发了|已经发");
        string ask = address && !provided ? "把正确的收货地址发给我吧，" : "";
        if (pickup)
            return new(address ? "拦截后改址" : "拦截", order, "待揽件",
                $"{ask}我先联系快递申请拦截{(address ? "，再问下能不能改地址" : "")}。");
        if (shipped)
            return new("改址", order, "已发货", $"{ask}我联系快递看看还能不能改地址。");
        if (unshipped)
            return new("改址", order, "待发货", $"{ask}我先看看发货前还能不能改。");
        return Review("物流状态未核实", order);
    }

    // Only a previously recorded order may own a progress conversation.
    // Never match a buyer by nickname or save their address in task metadata.
    internal static bool MaybeFollowup(InboundAdmittedTicket ticket)
    {
        if (ticket.RequiresImmediateHumanHandoff || ticket.RiskTags.Count!=0 || ticket.ContainsBuyerImage) return false;
        var q=Compact(string.Join("，",ticket.BuyerTextLines));
        if (q.Length is 0 or > 350 || Regex.IsMatch(q,"退货|退款|赔|投诉|质量|介入|拒收|撤销|不用改|不要改|别改|不改了|别拦|新订单|换订单|不要拦|不用拦|已经改好|已改好|换货|改错|直接取消|帮我取消|取消改|取消拦|不想改|不需要|运费|费用|收费|多少钱")) return false;
        return Regex.IsMatch(q,@"(?:省|市|区|县).{1,25}(?:路|街|镇|村|小区|栋|号|单元)|改址|改好|改了没|修改成功|改成功|拦截.{0,5}[吗没呢]|地址.{0,10}(?:发了|对吗|如何|怎么样|能改|修改|改了)") ||
            Regex.IsMatch(q,@"(?:不可以|不行|改不了).{0,6}取消订单.{0,6}重新(?:购买|下单)") ||
            (Regex.IsMatch(q,@"1[3-9]\d{9}|取消订单|可不可以|可以吗|行不行|有结果|回复一下|^[?？]+$") &&
             ticket.Context?.Turns.Any(t=>t.Direction=="service" && Regex.IsMatch(t.Text,"快递.{0,8}拦截|收货地址|改址|改地址|拦截申请"))==true);
    }

    internal AgentPlanOutcome? Followup(InboundAdmittedTicket ticket, ToolExecutionResult result, bool live)
    {
        if (!MaybeFollowup(ticket)) return null;
        var plan = Decide(ticket,"改址",result);
        if (plan.Order.Length==0 || plan.Reply==null || plan.State is not ("待揽件" or "已发货")) return null;
        var path=Path.Combine(folder,Digest(ticket.CustomerToken.StoreName+"\n"+plan.Order)+".json");
        if (!File.Exists(path)) return null;
        var old=Load(path);
        var now=DateTimeOffset.Now;
        if (old.Store!=ticket.CustomerToken.StoreName || old.Action is not ("改址" or "拦截后改址" or "拦截") ||
            File.Exists(Path.Combine(folder,old.Revision+".done")) || old.Created.AddDays(2)<now) return null;
        var last=Compact(ticket.BuyerTextLines.LastOrDefault()??"");
        var full=Compact(string.Join("，",ticket.BuyerTextLines));
        bool address=Regex.IsMatch(full,@"(?:省|市|区|县).{1,25}(?:路|街|镇|村|小区|栋|号|单元)");
        bool cancel=Regex.IsMatch(last,"取消订单|重新购买|重新下单");
        if (Regex.IsMatch(last,"取消订单|重新购买|重新下单") &&
            !Regex.IsMatch(last,"不行|不可以|如果|不能|改不了|可不可以|只能取消")) return null;
        if (old.Action=="拦截" && (address || Regex.IsMatch(full,"改址|改地址|修改地址|改收货地址"))) return null;
        var topic=old.Action=="拦截" ? "拦截" : "改址";
        bool justProvided=address && !Regex.IsMatch(last,"取消|可不可以|可以吗") && Regex.IsMatch(last,"路|街|镇|村|小区|栋|单元|号") && !last.Contains("成功");
        string stage=justProvided ? "地址已补充" : cancel ? "买家催办，改不了考虑取消" : "买家询问进度";
        string answer=justProvided ? $"收到您发的地址了，{topic}还需要快递确认，有结果再跟您说。" :
            cancel ? $"明白，您是想改不了就重新拍。目前还没查到{topic}成功的确认，担心寄错的话先别重复下单。" :
            $"还没查到{topic}成功的确认。"+(plan.State=="待揽件"?"目前快递还没揽收。":"包裹已经发出，还得等快递确认。");
        var digest=Digest(full);
        bool repeat=old.Anchor==ticket.LastBuyerAnchor.AnchorId ||
            old.ProgressQuestion==digest && old.Suggestion==stage && old.ReplyState=="已核实回复" && now-old.Updated<TimeSpan.FromMinutes(2);
        if (repeat) return new("handoff_to_human","快递跟进",null,[],"courier_task_pending_no_duplicate_reply",0,[Tool],0);
        if (live)
        {
            // A merchant may close a task in the status window while we read.
            if(File.Exists(Path.Combine(folder,old.Revision+".done"))) return null;
            var updated=old with { TicketId=ticket.TicketId, Anchor=ticket.LastBuyerAnchor.AnchorId,
                Updated=now, ProgressQuestion=digest, Suggestion=stage, State=plan.State, ReplyState="回复待核实" };
            Save(path,updated);
            pending[ticket.TicketId]=path;
            if (old.Suggestion!=stage)
                try { notify($"【{old.Store}】{topic}待办更新，{stage}，请核实订单"); } catch(Exception ex) { Console.WriteLine($"[CourierTask] notify_error={ex.GetType().Name}"); }
        }
        return new("auto_reply_ready","快递跟进",answer,[plan.State],null,0,[Tool],0,VerifiedWorkbenchFacts:[plan.State]);
    }

    // Prepare the reminder durably BEFORE committing to a reply. Only the normal outbound
    // gate can send. A reply is not evidence that the merchant finished the courier work.
    internal AgentPlanOutcome? Prepare(InboundAdmittedTicket ticket, Func<ToolExecutionResult> read, bool autoSend)
    {
        var request = Request(ticket);
        bool checkProgress = MaybeFollowup(ticket) && Directory.Exists(folder);
        if (request == null && !checkProgress) return null;
        AgentPlanOutcome Hold(string reason) => new("handoff_to_human", request ?? "快递跟进", null, [], reason, 0, [Tool], 0);
        try
        {
            var evidence = read();
            if (checkProgress && Followup(ticket,evidence,autoSend) is {} followup) return followup;
            if (request == null) return null;
            var plan = Decide(ticket, request, evidence);
            var customer = ticket.CustomerToken;
            var anchor = ticket.LastBuyerAnchor.AnchorId;
            if (autoSend)
            {
                Directory.CreateDirectory(folder);
                string key = plan.Order.Length > 0 ? plan.Order : "review:" + customer.VisualCustomerKey;
                string path = Path.Combine(folder, Digest(customer.StoreName + "\n" + key) + ".json");
                var old = File.Exists(path) ? Load(path) : null;
                if (old?.Anchor == anchor) return Hold("courier_request_already_recorded");
                bool open = old != null && !File.Exists(Path.Combine(folder, old.Revision + ".done"));
                var now = DateTimeOffset.Now;
                bool repeated = open && old!.Action == plan.Action && old.State == plan.State;
                bool conflicting = open && old!.Action != plan.Action && plan.Action != "拦截后改址";
                string action = conflicting ? "改址及拦截需复核" : plan.Action;
                if (conflicting)
                    plan = plan with { Reply = null };
                var item = new Item(customer.StoreName, customer.RawNickname, plan.Order.Length > 0 ? plan.Order[^6..] : "需核对",
                    action, plan.State, repeated ? old!.ReplyState : plan.Reply is null ? "需人工回复" : "回复待核实",
                    Guid.NewGuid().ToString("N"), ticket.TicketId, anchor, open ? old!.Created : now, now);
                Save(path, item);
                Console.WriteLine($"  [CourierTask] store={item.Store} action={item.Action} state={item.State} repeat={repeated}");
                if (!repeated)
                {
                    try { notify($"【{item.Store}】快递待办：{item.Action}，请核实订单并跟进"); }
                    catch (Exception ex) { Console.WriteLine($"  [CourierTask] notify_error={ex.GetType().Name}"); }
                }
                if (repeated) return Hold("courier_task_pending_no_duplicate_reply");
                if (plan.Reply != null) pending[ticket.TicketId] = path;
            }
            if (plan.Reply == null) return Hold("courier_review_required");
            return new("auto_reply_ready", "快递待办", plan.Reply, [plan.State], null, 0, [Tool], 0,
                VerifiedWorkbenchFacts: [plan.State]);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [CourierTask] prepare_error={ex.GetType().Name}");
            return Hold("courier_task_unavailable");
        }
    }

    internal void RecordResult(string ticketId, string outcome)
    {
        if (!pending.TryGetValue(ticketId, out var path)) return;
        if (outcome != "deferred_before_paste") pending.Remove(ticketId);
        try
        {
            var item = Load(path);
            if (item.TicketId != ticketId) return;
            string state = outcome switch
            {
                "settled_sent_and_verified_on_screen" => "已核实回复",
                "sent_but_onscreen_bubble_unconfirmed" => "已点击，先查聊天勿重发",
                "deferred_before_paste" => "等待重试",
                _ => "请核对聊天记录"
            };
            Save(path, item with { ReplyState = state });
        }
        catch (Exception ex) { Console.WriteLine($"  [CourierTask] update_error={ex.GetType().Name}"); }
    }

    // Separate namespace and completion markers. A service alert can never close a courier job.
    internal string? Review(string store, string buyer, string key, string type, string reason,
        string instruction, string? suggestion = null, bool alert = true)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, Digest("service\n" + store + "\n" + key) + ".json");
            if (File.Exists(path)) return Load(path).Revision;
            var now = DateTimeOffset.Now;
            var item = new Item(store, buyer, "—", type, reason, instruction, Guid.NewGuid().ToString("N"),
                "service", Digest(key), now, now, suggestion);
            Save(path, item);
            if (alert) notify($"【{store}】客服待办，买家 {buyer}，{reason}");
            return item.Revision;
        }
        catch (Exception ex) { Console.WriteLine($"  [Review] save_or_notify_error={ex.GetType().Name}"); return null; }
    }

    internal void CloseWarning(string revision)
    {
        try { File.WriteAllText(Path.Combine(folder, revision + ".done"), DateTimeOffset.Now.ToString("O")); }
        catch (Exception ex) { Console.WriteLine($"  [Review] close_error={ex.GetType().Name}"); }
    }

    private static Item Load(string path) => JsonSerializer.Deserialize<Item>(File.ReadAllText(path)) ?? throw new InvalidDataException();
    private static void Save(string path, Item item)
    {
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(item));
        File.Move(temporary, path, true);
    }
}
