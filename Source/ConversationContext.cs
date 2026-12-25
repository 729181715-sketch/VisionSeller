using System.Drawing;
using System.Text;
using System.Text.RegularExpressions;

namespace PddP014Capture;

// Dialogue is always from the fresh pane. Only the product may survive a scroll.
// Transcript is untrusted dialogue, not evidence for tracking numbers or product claims.
internal sealed partial record ConversationContext(string Category, string Source, string Title,
    IReadOnlyList<PatrolledChatTurn> Turns)
{
    internal string? ClippedTitle { get; init; }
    internal bool Continued { get; init; }
    internal string? TailProductCard {get;init;}
    internal int ReplyLimit {get;init;}
    internal bool EmptyOrderPanel { get; init; }
    internal static bool OrdersEmpty(IReadOnlyList<string> ids,IReadOnlyList<string> lines)=>
        ids.Count==0 && lines.Any(t=>Regex.IsMatch(t,@"^\s*3年内无订单\s*$")) &&
        !lines.Any(t=>t.Contains("成交时间"));
    internal const string Pants = "裤装", Hoodie = "连帽卫衣", Unknown = "未核实", Conflict = "商品冲突";
    internal static string Kind(string title)
    {
        bool pants = Regex.IsMatch(title, "卫裤|长裤|短裤|运动裤|休闲裤|直筒裤|束脚裤|工装裤");
        bool top = title.Contains("卫衣") && title.Contains("连帽");
        return (pants,top) switch { (true,true)=>Conflict,(true,false)=>Pants,(false,true)=>Hoodie,_=>Unknown };
    }

    internal static string Clean(string input)
    {
        var line = InboundWhitelistGate.SanitizeBuyerText(input);
        line = Regex.Replace(line, @"\s+", " ").Trim();
        if (Regex.IsMatch(line, @"\d{7,}|(?:省|市).{1,20}(?:县|区|街|路|镇)|收件人|联系方式"))
            return "[含订单或收货信息，已隐藏]";
        return line[..Math.Min(240,line.Length)];
    }

    internal static ConversationContext Read(ListenerFrame frame, WorkbenchScreenState state,
        DirectionClassificationResult chat, PaddleOcrRecEngine rec)
    {
        var elements = chat.Elements.OrderBy(e=>e.BubbleBounds.Top).ToArray();
        var turns = elements.Where(e=> e.Direction is "buyer" or "robot" or "service" && e.AvgConfidence >= .72)
            .TakeLast(16).Select(e=>new PatrolledChatTurn(e.Direction,Clean(e.RawText),e.AvgConfidence))
            .Where(t=>t.Text.Length>0).ToArray();
        int P(int x)=>ListenerVision.Scale(x,frame.Dpi);
        string Band(Rectangle box,int x,int y,int w,int h)
        {
            var line = new Rectangle(box.Left+P(x),box.Top+P(y),P(w),P(h));
            if (!box.Contains(line) || !new Rectangle(Point.Empty,frame.Image.Size).Contains(line)) return "";
            var read=rec.Recognize(frame.Image,line,box,prePadded:true);
            return read.Confidence>=.84 ? read.RawText : "";
        }
        string OriginTitle(Rectangle box,int height)
        {
            var first=Band(box,56,height-51,300,22);
            // Exclude faint diagonal shop watermarks in the unused end of line two.
            var second=new Rectangle(box.Left+P(56),box.Top+P(height-30),P(300),P(21));
            if(!box.Contains(second) || !new Rectangle(Point.Empty,frame.Image.Size).Contains(second)) return "";
            int right=second.Right-1;
            for(;right>=second.Left;right--)
            {
                int ink=0;
                for(int y=second.Top;y<second.Bottom;y++)
                    if(frame.Image.GetPixel(right,y).G<173) ink++;
                if(ink>=2) break;
            }
            int width=(int)Math.Round((right-second.Left+1)*96.0/frame.Dpi);
            return first+(width==0 ? "" : Band(box,56,height-30,Math.Clamp(width+5,24,300),21));
        }
        bool emptyOrders=false;
        int originLeft=BuyerCardExtractor.OriginLeft(frame.Image,frame.Dpi);
        string? clipped=null;
        string? tailProduct=null;
        string card="", origin="", order="", orderSource="唯一订单";
        foreach(var c in elements.Where(e=>e.Direction=="structured_card").TakeLast(5))
        {
            var b=c.BubbleBounds;
            if (c.Evidence.LeftAligned && !c.Evidence.Centered && b.Width>=P(285) && b.Width<=P(315) && b.Height>=P(110))
            {
                var content=BuyerCardExtractor.Extract(frame.Image,b,frame.Dpi,rec);
                if(!Regex.IsMatch(content.FormattedText,@"商品\s*ID[：:]\s*\d{6,}",RegexOptions.IgnoreCase)) continue;
                if(c==elements.LastOrDefault() && chat.UncertainCount==0 &&
                    elements.Count(x=>x.Direction=="structured_card" && x.Evidence.LeftAligned && !x.Evidence.Centered)==1)
                    tailProduct=content.FormattedText;
                card=string.Concat(new[]{42,60}.Select(y=>Band(b,76,y,200,18)));
                if(Kind(card)==Unknown) card=string.Join("",content.Lines.Where(x=>Kind(x)!=Unknown));
            }
            if (Math.Abs(b.Width-P(418))<=P(6) && Math.Abs(b.Height-P(98))<=P(6) &&
                Band(b,8,7,190,24).Contains("商品详情页"))
                origin=OriginTitle(b,98);
            // A floating reception badge can merge into the card's top/right.
            // Rebuild the original bounds from its unchanged left and bottom,
            // and still require the platform's own product-detail header.
            else if(b.Height>=P(95) && b.Height<=P(126) && b.Width>=P(410) && b.Width<=P(550) &&
                Math.Abs(b.Left-originLeft)<=P(8))
            {
                var originBox=new Rectangle(b.Left,b.Bottom-P(98),P(418),P(98));
                if(Band(originBox,8,7,190,24).Contains("商品详情页")) origin=OriginTitle(originBox,98);
            }
            // Without a header, use the title only to corroborate an earlier card.
            else if(b.Height>=P(53) && b.Height<P(93) && b.Width>=P(410) && b.Width<=P(550) &&
                b.Top<=P(205) && Math.Abs(b.Left-originLeft)<=P(8))
            {
                int height=(int)Math.Round(b.Height*96.0/frame.Dpi);
                clipped=OriginTitle(b,height);
            }
        }
        // Read only a unique order, never the product recommendation carousel.
        if(state.ActiveRightTab=="buyer_orders" && (card.Length==0 || Kind(card)==Unknown ||
            turns.Any(t=>t.Direction=="buyer" && Regex.IsMatch(t.Text,"收到|选项|拍的|加绒|哪款|买的"))))
        {
            var panel=WorkbenchNavigator.ReadRightPanel(frame.Image,frame.Dpi,rec);
            emptyOrders=OrdersEmpty(panel.OrderIds,panel.AllLines);
            if(panel.OrderIds.Distinct().Count()==1 && panel.AllLines.Count(t=>t.Contains("成交时间"))<=1 &&
                !panel.AllLines.Any(t=>Regex.IsMatch(t,@"^全部(?:订单)?\s*[（(]?(?:[2-9]|\d{2,})")))
            {
                order=panel.AllLines.FirstOrDefault(t=>Kind(t)!=Unknown) ?? "";
                // Thumbnail pixels can join several lines in the generic order OCR.
                // Re-read the isolated title column only in the single-order pane.
                if (order.Length==0 && panel.AllLines.Any(t=>Regex.IsMatch(t,@"^全部\s*1(?!\d)")))
                {
                    var box=new Rectangle(Point.Empty,frame.Image.Size);
                    var column = new Rectangle(frame.Image.Width-P(300),P(284),P(199),P(248));
                    var ys=box.Contains(column) ? WorkbenchNavigator.SegmentGenericPanelLines(frame.Image,column,P)
                        .Take(10).Select(line=>(int)Math.Round((line.Top+line.Height/2.0)*96/frame.Dpi)-9) : [];
                    foreach(int y in new[]{299,300,296,302}.Concat(ys).Distinct())
                    {
                        var title=Band(box,(int)Math.Round(column.Left*96.0/frame.Dpi),y,199,19);
                        if(Kind(title)==Unknown) continue;
                        order=title; break;
                    }
                }
            }
        }
        // A centered after-sales card can identify a garment but never grant
        // permission to take any action on an order.
        if (order.Length==0 && state.ActiveRightTab=="buyer_orders")
        {
            foreach(var c in elements.Where(e=>e.Direction=="structured_card" && e.Evidence.Centered &&
                e.BubbleBounds.Height>P(160)).TakeLast(1))
            {
                var text=BuyerCardExtractor.Extract(frame.Image,c.BubbleBounds,frame.Dpi,rec);
                var name=text.Lines.FirstOrDefault(t=>Kind(t)==Pants);
                if(name!=null){order=name;orderSource="售后卡";}
            }
        }
        var options=new[]{(Name:"买家商品卡",Text:card),(Name:"当前商品页",Text:origin),(Name:orderSource,Text:order)}
            .Where(x=>Kind(x.Text)!=Unknown).ToArray();
        if(options.Select(x=>Kind(x.Text)).Distinct().Count()>1)
            return new(Conflict,"商品卡与页面或订单不一致","",turns);
        if(options.Length==0) return new(Unknown,"没有可靠商品标题","",turns){ClippedTitle=clipped,EmptyOrderPanel=emptyOrders};
        var item=options[0];
        return new(Kind(item.Text),item.Name,Clean(item.Text),turns)
            {EmptyOrderPanel=emptyOrders,TailProductCard=item.Name=="买家商品卡" ? tailProduct : null};
    }

    internal bool VerifyHoodie(ListenerFrame frame,PaddleOcrRecEngine rec,DirectionClassificationResult chat) =>
        Category is not (Pants or Conflict) &&
        (BuyerCardExtractor.ShowsHeavyHoodie(frame.Image,frame.Dpi,rec,chat) ||
            Category==Hoodie && Source!="唯一订单" && Title.Contains("重磅"));

    internal string Buyers => string.Join(" ",Turns.Where(t=>t.Direction=="buyer").Select(t=>t.Text));
    internal bool HasMeasurements => Regex.IsMatch(Buyers,@"(?<!\d)1[4-9]\d(?!\d).{0,14}?(?<!\d)\d{2,3}(?!\d)(?:斤|公斤|kg|KG|磅)?");
    internal bool Denied => Regex.IsMatch(Buyers,"没.{0,5}(选项|标明|标注|写|看到|找到)|找不到|并没有|听不懂|没看见|没具体写|没有具体选项");
    internal bool HasPriorQuestion => Turns.Count(t=>t.Direction=="buyer")>1;
    internal string Describe() => $"商品类别={Category}，来源={Source}，标题={Title}。未核实的规格不允许推断。"+
        (Denied ? "买家已质疑先前回答，应重新核实，禁止重复让对方找同一选项。" : "")+
        (HasMeasurements ? "对话里已有身高体重，不要再索要相同信息。" : "");

    internal static bool GenericRobot(string question,string reply)
    {
        var a=MessageEvidence.Canonical(reply);
        var q=MessageEvidence.Canonical(question);
        if(q.Length==0 || q.Length>60 || Regex.IsMatch(q,"售后|赔|退|投诉|订单|取消|质量|介入|已经|不符|收货|换货")) return false;
        if(Regex.IsMatch(q,"起球|起毛|毛球") && Regex.IsMatch(a,"含棉|面料|聚酯|加绒|棉质|成分") &&
            !Regex.IsMatch(a,"起球|起毛|毛球|摩擦|毛粒")) return true;
        if(Regex.IsMatch(a,"^(?:亲|亲亲|您好|你好)?请问有什么可以帮(?:到)?(?:您|你)(?:的|呢|的吗)?$"))
            return Regex.IsMatch(q,"起球|起毛|多重|几克|多少克|什么绒|含棉|材质|面料|什么码|几码|穿多大");
        return Regex.IsMatch(a,"^(?:宝贝|亲)?一般是正常尺码建议亲参考下宝贝详情的尺码表购买哟?$") &&
            Regex.IsMatch(q,@"\d{2,3}(?:公斤|斤|KG)|身高.{0,8}体重");
    }

    internal static string? Issue(InboundAdmittedTicket ticket,string reply,bool checkLength=true)
    {
        if(ticket.Context is not {} c) return null;
        if(Relevance(ticket,reply) is {} mismatch) return mismatch;
        if(checkLength && c.ReplyLimit>0 && reply.Length>c.ReplyLimit)
            return $"输入框只能完整显示约{c.ReplyLimit}字，请精简到{c.ReplyLimit}字以内，保留每个问题的答案";
        bool Says(string pattern)=>Regex.IsMatch(reply,pattern);
        if (c.Category==Pants && Says("含棉|加绒|不加绒") && Says(@"有两个款|两个版本|分为|可以选|都有|带绒的有|有加绒|没有加绒|是加绒的|不加绒的|[0-9]+[％%]"))
            return "裤装规格未核实";
        if(c.Category==Pants && Says("卫衣|帽子|帽内|衣身|衣长|帽里|衣服内里"))
            return "裤装套用了上衣参数";
        if(!ticket.HeavyHoodieVerifiedOnScreen && Says(@"帽子双层|衣身.{0,4}加绒|含棉.{0,4}[0-9]+[％%]"))
                return "未核实对应款式";
        if(!ticket.HeavyHoodieVerifiedOnScreen &&
            Says(@"(?:整件|成衣|一件).{0,8}[0-9]{3,4}(?:克|[gG])")) return "未知款式的整件重量";
        if(c.Category==Conflict && Says("加绒|含棉|克重|斤|码数|有货")) return "商品信息冲突";
        if(c.Denied && Says("规格里|点开规格|带.{0,4}加绒.{0,4}字|自己看|详情页查看")) return "重复被否定的操作";
        if(c.HasMeasurements && Says("(?:告诉|提供|说下|问下|发一下|方便说).{0,6}身高|身高体重.{0,6}(多少|方便)|体重多少")) return "重复索要身高体重";
        if(Says("店里最厚|全店最厚|最厚的一档|保证合适|肯定合适|绝对合适|绝不会偏小|肯定不会")) return "无依据的比较或保证";
        if(Says("已经?.{0,3}(?:帮您|帮你)?(?:联系了快递|提交了?改址|申请了?拦截)|已经改好|改址成功了|已改好地址|已安排拦截"))
            return "未核实的操作结果";
        if(c.HasPriorQuestion && Regex.IsMatch(ticket.LastBuyerAnchor.RawText.Trim(),@"^(?:人工|在吗|人呢|[?？]+)$") &&
            Says("想了解哪|有什么可以帮|想问什么|查快递、改地址")) return "忽略买家之前的问题";
        if(c.Turns.Any(t=>t.Direction=="service" && MessageEvidence.Canonical(t.Text)==MessageEvidence.Canonical(reply) && reply.Length>=12))
            return "重复已发过的回答";
        return null;
    }

    internal static AgentPlanOutcome? Local(InboundAdmittedTicket ticket)
    {
        if(ticket.Context is not {} c || ticket.RiskTags.Count!=0 || ticket.RequiresImmediateHumanHandoff ||
            ticket.ContainsBuyerImage) return null;
        if(FleeceLining.CaptionFor(ticket) is {} caption)
            return new("auto_reply_ready","加绒内里实拍",caption,["店主提供的加绒内里照片"],null,0,[],0);
        if(ticket.BuyerTextLines.Count==0) return null;
        if(QuickAnswer(ticket,c) is {} quick) return quick;
        string q=string.Join(" ",ticket.BuyerTextLines);
        if(Regex.IsMatch(q,"售后|赔|退|投诉|取消|介入|欺骗|骗人|发错|虚假|质量|退款|不符|你是人|听不懂|收到"))return null;
        if(c.HasMeasurements && c.Turns.LastOrDefault() is {Direction:"robot"} sizeRobot &&
            GenericRobot(c.Buyers,sizeRobot.Text) && Regex.IsMatch(ticket.LastBuyerAnchor.RawText.Trim(),@"^\d{2,3}(?:公斤|斤|kg|KG)$") &&
            !Regex.IsMatch(c.Buyers,"宽松|合身|修身|紧身|退款|发货|订单|取消|换货"))
        {
            const string ask="身高体重看到了，您想穿得合身一点，还是喜欢宽松些？";
            if(Issue(ticket,ask)==null) return new("auto_reply_ready","尺码追问",ask,[],null,0,[],0);
        }
        if (Regex.IsMatch(q.Trim(),@"^(人工|人工客服|人呢|在吗)[？?！!]*$") && c.HasMeasurements &&
            Regex.IsMatch(c.Buyers,"码|多大|尺寸|合适") && !Regex.IsMatch(c.Buyers,"退款|快递|订单|换货|退货"))
        {
            string answer="看到您之前发的身高体重了，您喜欢穿合身一点还是宽松一点？";
            if (!Regex.IsMatch(c.Buyers,"合身|宽松|别太肥|紧身|修身") && Issue(ticket,answer)==null)
                return new("auto_reply_ready","尺码追问",answer,[],null,0,[],0);
        }
        if(Regex.IsMatch(q.Trim(),@"^(?:亲|麻烦|能|可以|给我|帮我|请|发|发个|一下|个|把|这款|那个|的)*链接(?:发一下|看看|呢|吗|吧|给我|发我|来一个|[？?！!])*$"))
        {
            var line=c.Source=="买家商品卡" && c.Category is Hoodie or Pants && !c.Buyers.Contains("最厚")
                ? $"您刚发的{(c.Category==Hoodie?"连帽卫衣":"裤子")}，点上面的商品卡就能看。您还想看其他款吗？"
                : c.Buyers.Contains("最厚") ? "您想找厚一点的对吧？我得先核对下款式，免得给您发错链接。"
                : "您想看刚才那款，还是想对比一下别的款？";
            if(Issue(ticket,line)==null) return new("auto_reply_ready","商品链接待核实",line,[],null,0,[],0);
        }
        if(c.Category==Pants && Regex.IsMatch(q,"加绒|有绒|带绒|绒的|绒款") && q.Length<=120)
        {
            string response=c.Denied || c.Turns.Any(t=>t.Direction=="service" && Regex.IsMatch(t.Text,"帽子|衣身|卫衣"))
                ? "抱歉，刚才没说清楚。您问的是这条卫裤，我这边没查到明确的加绒选项，需要再核实一下。"
                : "您问的是这条卫裤吧？我这边还没核实到这款是否加绒，得先确认一下。";
            if(Issue(ticket,response)==null)
                return new("auto_reply_ready","裤装规格待核实",response,["当前商品为裤装，未确认加绒规格"],null,0,[],0);
        }
        return null;
    }
}

// One short-lived product reference per dispatcher. No buyer text, replies,
// orders, drafts or permissions are copied to the next ticket.
internal sealed class RecentChatProduct
{
    private sealed record Snapshot(string Store,long Selection,DateTimeOffset At,string Source,
        string Title,(string Role,string Text)[] Trail);
    private Snapshot? previous;

    internal void ObserveSelection(string store)
    {
        if(previous is {} p && (store!=p.Store || CurrentChat.SelectionVersion!=p.Selection))
            previous=null;
    }

    internal ConversationContext Resolve(ConversationContext fresh,InboundAdmittedTicket ticket,
        DateTimeOffset now,int cards,bool uncertain)
    {
        var store=ticket.CustomerToken.StoreName;
        var selection=CurrentChat.SelectionVersion;
        var p=previous;
        previous=null;
        if(!CurrentChat.Enabled || string.IsNullOrWhiteSpace(store) || store=="unknown_store" ||
            !ticket.CustomerToken.VisualCustomerKey.StartsWith($"turn:{store}:{selection}:",StringComparison.Ordinal) ||
            ticket.ContainsBuyerImage || ticket.RequiresImmediateHumanHandoff || ticket.RiskTags.Count!=0 ||
            uncertain || cards>1) return fresh;
        var trail=fresh.Turns.Select(t=>(Role:t.Direction,Text:MessageEvidence.Canonical(t.Text))).ToArray();
        if(trail.Length==0 || trail[^1].Role!="buyer" ||
            trail[^1].Text!=MessageEvidence.Canonical(ticket.LastBuyerAnchor.RawText)) return fresh;
        if(fresh.Category!=ConversationContext.Unknown)
        {
            if(cards==1 && (fresh.Source is "当前商品页" or "买家商品卡") &&
                    fresh.Category==ConversationContext.Hoodie && fresh.Title.Length>0)
                previous=new(store,selection,now,fresh.Source,fresh.Title,trail);
            return fresh;
        }
        if(p==null || p.Store!=store || p.Selection!=selection || now<p.At || now-p.At>TimeSpan.FromMinutes(5) ||
            ticket.ContainsBuyerCard || ticket.BuyerCardLines.Count!=0 ||
            (cards!=0 && (fresh.ClippedTitle==null ||
                MessageEvidence.Canonical(fresh.ClippedTitle)!=MessageEvidence.Canonical(p.Title))) ||
            ticket.BuyerTextLines.Any(t=>Regex.IsMatch(t,"换一|换个|另[一外]|其他款|别的款|那款|上款|裤|马甲|套装|新链接|发错"))) return fresh;

        // The old tail must remain contiguous, with both sides represented.
        // Punctuation can vary after moving up a few pixels during scrolling.
        for(int n=Math.Min(p.Trail.Length,trail.Length);n>=2;n--)
        {
            var tail=p.Trail.AsSpan(p.Trail.Length-n);
            if(trail.AsSpan().IndexOf(tail)<0) continue;
            bool buyer=false,service=false;
            foreach(var (role,text) in tail)
            {
                if(role=="buyer" && text.Length>=3 && !ConversationContext.Nudge(text)) buyer=true;
                if(role=="service" && text.Length>=5) service=true;
            }
            if(!buyer || !service) continue;
            previous=p with {Trail=trail};
            return fresh with {Category=ConversationContext.Hoodie,Source=p.Source,Title=p.Title,Continued=true};
        }
        return fresh;
    }
}
