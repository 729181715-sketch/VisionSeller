using System.Text.RegularExpressions;

namespace PddP014Capture;

internal sealed partial record ConversationContext
{
    internal static bool Nudge(string s) => Regex.IsMatch(s.Trim(),
        @"^(?:[?？!！。…]+|(?:亲|客服)?(?:说话啊?|人呢|在吗|有人吗|回话|怎么不回|还在吗|请回复一下|麻烦回复|回复一下|快点(?:回|回复)?)[啊呀呢吗哦?？!！。…]*)$");


    internal static string Question(InboundAdmittedTicket ticket)
    {
        var lines=ticket.BuyerTextLines.Where(s=>!Nudge(s)).ToArray();
        if(lines.Length!=0) return string.Join(" ",lines);
        // A ping never fetches the previous customer's transcript.
        return ticket.Context?.Turns.LastOrDefault(t=>t.Direction=="buyer" && !Nudge(t.Text))?.Text ?? "";
    }

    private static string? Relevance(InboundAdmittedTicket ticket,string reply)
    {
        var q=Question(ticket);
        var text=reply.Normalize(System.Text.NormalizationForm.FormKC);
        bool Asks(string pattern)=>Regex.IsMatch(q,pattern);
        bool Says(string pattern)=>Regex.IsMatch(text,pattern);
        if(!Asks("单号|快递号|物流号|运单|快递编号|订单编号|订单号码|快递号码") &&
            Says(@"单号|运单号|快递编号|订单编号|(?<!\d)(?:\d{6}-)?\d{9,}"))
            return "没问单号，不报编号";
        if(!Asks("单号|运单|发货|发出|寄出|什么时候发|多久发|啥时发|几时发|几号发|催发|快递|包裹|物流|揽收|在途|到哪|几天到|能到|到货|送达|签收|收货|地址|改址|拦截|包邮|运费|怎么还没到") &&
            Says(@"已发货|发货了|已寄出|已发出|物流|快递|转运中心|预计.{0,8}到|在途|派送|揽收|圆通|中通|韵达|申通|顺丰|送达"))
            return "没问物流，只回答商品问题";
        if(!Asks("怎么退|怎么换|如何退|能退|能换|可以退|可以换|退换|退货|退款|换货|申请退|退运费|退回去|售后") &&
            Says("退换|申请退|申请换|退货|退款|换货|可以退|可以换|支持退|七天无理由"))
            return "没问退换，不引导售后";
        if(Says(@"【.{1,15}】.{4,}|您拍的是.{8,}(?:卫衣|外套|长裤|卫裤)|重磅.{0,14}百搭连帽卫衣"))
            return "不要照抄商品标题";
        if(Asks("起球|起毛|毛球") && !Says("起球|起毛|毛球|摩擦|毛粒")) return "要直接答起球问题";
        if(Says("绝不.{0,3}起球|不起球的|不会起球|保证不起球") && !Says("不能保证|无法保证|不敢保证")) return "不能保证不起球";
        return null;
    }

    private static AgentPlanOutcome? QuickAnswer(InboundAdmittedTicket ticket,ConversationContext c)
    {
        if(ticket.LastBuyerAnchor is not {Direction:"buyer",TailIsBuyer:true} || ticket.BuyerCardLines.Count>1) return null;
        var question=Question(ticket);
        var q=MessageEvidence.Canonical(question);
        if(q.Length is 0 or >80 || Regex.IsMatch(q,"质量|投诉|赔偿|纠纷|退款|退货|维权|补偿|退钱|取消订单|发错|售后|假货")) return null;
        var last=MessageEvidence.Canonical(ticket.BuyerTextLines.LastOrDefault(t=>!Nudge(t))??question);
        string? answer=null;
        var questions=ticket.BuyerTextLines.Where(t=>!Nudge(t)).Select(MessageEvidence.Canonical).ToArray();
        if(c.Category!=Conflict && ticket.ContextSystemNotices.Count==0 && questions.Length is 1 or 2 &&
            ticket.BuyerTextLines.Count==ticket.LastBuyerAnchor.UnansweredTrailingBuyerCount &&
            MessageEvidence.Canonical(ticket.BuyerTextLines[^1])==MessageEvidence.Canonical(ticket.LastBuyerAnchor.RawText))
        {
            var combined=questions.Length==2 && questions[0].Contains("发货")
                ? questions[1]+questions[0] : string.Concat(questions);
            var color=Regex.Match(combined,
                @"^(?:亲|你好|请问)?(?:这款|这个|这件)?(?:有|还有|有没有)?(?<c>藏青|深蓝|浅蓝|天蓝|宝蓝|蓝|黑|灰|白|红|绿|黄|粉|紫|棕|咖啡|米白)色(?:的|款)?(?:有货|还有|有吗|有没有|吗|嘛|么|不|呢)?(?<ship>(?:现在拍|下单后)?(?:什么时候|啥时候|几时|多久|几天|哪天)(?:能|可以)?发货(?:呢|呀|啊)?)?$");
            if(color.Success && Regex.IsMatch(combined,"有|吗|嘛|么|不|呢") &&
                (!color.Groups["ship"].Success || c.EmptyOrderPanel))
            {
                var name=color.Groups["c"].Value+"色";
                answer=$"{name}要看对应尺码，你想看哪个码？";
                if(color.Groups["ship"].Success) answer+="预计发货时间在下单页就能看到。";
                if(Issue(ticket,answer)==null)
                        return new("auto_reply_ready","售前颜色库存",answer,[],null,0,[],0);
            }
        }
        // Fit follow-ups use only the visible turns. A relative fit suggestion
        // does not supply a guessed SKU when no size chart is visible.
        if(c.Category is Hoodie or Unknown && ticket.ContextSystemNotices.Count==0 &&
            ticket.BuyerCardLines.Count==0 && c.HasMeasurements &&
            Regex.IsMatch(q,@"^(?:身高1[4-9]\d(?:厘米|CM)?体重\d{2,3}(?:斤|公斤|KG))?(?:我想穿|想要|我想要|想穿|那|要)?宽松(?:一点|点|一些|些)?(?:是)?(?:什么样|怎么样|穿什么码|多大|怎么选)?的?(?:呢|啊|呀|吗)?$") &&
            c.Turns.TakeLast(5).Any(t=>t.Direction is "service" or "robot" &&
                Regex.IsMatch(t.Text,@"身高.{0,4}体重|体重.{0,12}(?:推荐|[A-Z]+码)|建议.{0,5}[A-Z]+码")) &&
            !Regex.IsMatch(c.Buyers,"退货|退款|换货|换款|其他款|另一款|裤子|投诉"))
        {
            const string fit="想穿宽松点，可以比平时选大一码，肩膀和胸口更松，衣摆也会长一点。";
            if(Issue(ticket,fit)==null)
                return new("auto_reply_ready","宽松版型追问",fit,[],null,0,[],0);
        }
        if(c.Category==Unknown && ticket.BuyerCardLines.Count==0 && ticket.ContextSystemNotices.Count==0 &&
            Regex.IsMatch(q,@"^身高1[4-9]\d(?:CM|厘米)?体重\d{2,3}(?:斤|公斤|KG)$") &&
            c.Turns.TakeLast(3).ToArray() is [{Direction:"buyer"} size,{Direction:"service"} sizePrompt,{Direction:"buyer"}] &&
            Regex.IsMatch(size.Text,"尺码|穿多大|几码|选码") && Regex.IsMatch(sizePrompt.Text,"身高.{0,4}体重") &&
            !Regex.IsMatch(c.Buyers,"宽松|合身|修身|退货|退款|换货|换款|投诉"))
        {
            const string preference="你平时喜欢穿合身一点，还是宽松一点？";
            if(Issue(ticket,preference)==null)
                return new("auto_reply_ready","尺码偏好",preference,[],null,0,[],0);
        }
        // A fast path for the last question must not consume an unrelated earlier one.
        if(questions.SkipLast(1).Any(x=>Regex.IsMatch(x,"颜色|色|有货|发货|物流|什么绒|什么面料|多大|几码|尺码|起球|几度|含棉|价格|多少钱"))) return null;
        if(ticket.ContextSystemNotices.Count==0 && c.Category is Hoodie or Unknown &&
            !Regex.IsMatch(c.Buyers,@"(?:零下)?[0-9一二三四五六七八九十两]+(?:到|至)?[0-9一二三四五六七八九十两]*(?:度|℃)") &&
            Regex.IsMatch(q,@"^(?:亲|请问|那|这个|这款|这件|衣服|卫衣|加绒款?的?|不加绒款?的?|大概|单穿|最低|气温|外面)*(?:(?:适合|能|可以)?穿到?(?:多[少大]|几)度|(?:能|可以|适合)?(?:几|多少)度(?:左右)?穿)(?:的|啊|呀|呢|吗|天|天气)*$"))
        {
            answer=ticket.HeavyHoodieVerifiedOnScreen && c.Category==Hoodie && !q.Contains("不加绒") &&
                (q.Contains("加绒") || c.Title.Contains("加绒") && !c.Title.Contains("不加绒"))
                ? "加绒款能单穿到几度得看个人怕不怕冷，风大的话建议搭件外套。你那边现在几度呀？"
                : "单穿和搭外套差别挺大的，也得看风大不大。你那边现在多少度，打算单穿吗？";
        }
        else if(Regex.IsMatch(q,@"^(?:亲|请问|你好|这个|这件|这款|衣服|卫衣|面料|洗了|穿久了)*(?:会不会|会|容易|会不会容易|起不|爱)?(?:起球|起毛球|起毛|起不起球)(?:吗|啊|不|嘛|呢)?$"))
            answer="经常摩擦的地方可能会起球，洗的时候把衣服翻过来，尽量别和粗糙的衣物一起洗。";
        if(answer==null || Issue(ticket,answer)!=null) return null;
        return new("auto_reply_ready","商品追问",answer,[],null,0,[],0,VerifiedWorkbenchFacts:[answer]);
    }
}
