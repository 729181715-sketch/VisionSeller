using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace PddP014Capture;

internal sealed record FleecePane(CustomerIdentityToken Customer,CustomerIdentityToken VisibleAfterText,
    string Transcript,uint Tick,Rectangle Bounds,int Dpi);

// A single merchant-supplied photo. No file names or send decisions from the language model.
internal sealed class FleeceLining
{
    internal const string Caption="加绒款里面是这样的，给你看下实拍图～";
    internal const string Material="这张是加绒款的内里实拍，具体材质以对应款式的详情为准。";
    private const string MaterialFollowup="我发张内里近照，你看下细节。";
    internal const string ShippingMaterial="这是加绒款的内里实拍，预计发货时间以下单页为准。";
    private const string ShippingPhoto="给你看下加绒款的内里实拍～预计发货时间以下单页显示的为准。";
    private const string ShipQuestion=@"(?:亲|你好|您好)?(?:请问)?(?:现在拍|现在下单|下单后|今天拍)?(?:什么时候|啥时候|几时|多久|几天|哪天|几号)(?:能|可以)?发货(?:呢|呀|啊|吗)?";
    private readonly Dictionary<string,(string Store,string Key,string Anchor,string Text)> pending=new();
    internal static bool IsCaption(string? text)=>text is Caption or Material or MaterialFollowup or ShippingMaterial or ShippingPhoto;

    internal static readonly bool HasLocalPhoto =
        typeof(FleeceLining).Assembly.GetManifestResourceInfo("FleeceLining.png") != null;
    internal static bool Requested(InboundAdmittedTicket t)=>CaptionFor(t)!=null;

    internal static string? CaptionFor(InboundAdmittedTicket t)
    {
        if(!HasLocalPhoto) return null;
        var caption=Parse(t,out bool shipping);
        if(!shipping || caption==null) return caption;
        if(t.Context?.EmptyOrderPanel!=true) return null;
        return caption==Caption ? ShippingPhoto : ShippingMaterial;
    }

    internal static bool NeedsOrderCheck(InboundAdmittedTicket t)=>
        HasLocalPhoto && t.Context is {EmptyOrderPanel:false} && Parse(t,out bool shipping)!=null && shipping;

    internal static InboundAdmittedTicket ApplyOrderEvidence(InboundAdmittedTicket t,ToolExecutionResult result)=>
        t.Context is {} c && result is {ToolName:CourierTasks.Tool,Allowed:true,ExecutedSuccessfully:true,
            CustomerLockVerified:true,EmptyOrderPanel:true}
            ? t with {Context=c with {EmptyOrderPanel=true}} : t;

    private static string? Parse(InboundAdmittedTicket t,out bool shipping)
    {
        shipping=false;
        if(t.RequiresImmediateHumanHandoff || t.RiskTags.Count!=0 || t.ContainsBuyerImage ||
            t.Context?.Category is ConversationContext.Pants or ConversationContext.Conflict ||
            !t.LastBuyerAnchor.TailIsBuyer) return null;
        IEnumerable<string> questions=t.BuyerTextLines;
        if(t.LastBuyerAnchor.Direction=="buyer_card")
        {
            // Only the card and request visible together on THIS screen can
            // continue a question. Never carry an intent across conversations.
            if(!t.HeavyHoodieVerifiedOnScreen || !t.ContainsBuyerCard || t.BuyerCardLines.Count!=1 ||
                t.BuyerCardLines[0]!=t.LastBuyerAnchor.RawText || t.ContextSystemNotices.Count!=0 ||
                t.Context is not {Category:ConversationContext.Hoodie,Source:"买家商品卡",TailProductCard:{} card} c ||
                card!=t.LastBuyerAnchor.RawText) return null;
            if(t.BuyerTextLines.Count==0)
            {
                if(c.Turns.TakeLast(2).ToArray() is not [{Direction:"buyer"} buyer,{Direction:"service"} request] ||
                    !Regex.IsMatch(MessageEvidence.Canonical(request.Text),@"(?:发|给|补).{0,8}商品(?:卡|链接)") ||
                    Regex.IsMatch(request.Text,"实拍|照片|退款|换货|售后|投诉")) return null;
                questions=c.Turns.SkipLast(1).Reverse().TakeWhile(m=>m.Direction=="buyer").Reverse().Select(m=>m.Text);
            }
        }
        else if(t.LastBuyerAnchor.Direction!="buyer" || t.BuyerTextLines.Count==0 ||
            t.BuyerTextLines[^1]!=t.LastBuyerAnchor.RawText) return null;
        var q=string.Concat(questions.Where(s=>!ConversationContext.Nudge(s))
            .Select(s=>Regex.Replace(MessageEvidence.Canonical(s),
                @"^(?:(?:亲亲?|老板|客服|你好|您好|请问|还在吗|在吗|在不在|有人吗|麻烦问下)(?:呀|啊|呢)?)+","",RegexOptions.NonBacktracking)));
        if(q.Length is <2 or >48) return null;
        // A buying remark in the last bubble doesn't cancel the request before it.
        q=Regex.Replace(q,@"(?:好的话|合适的话|好看就|合适就|好就)(?:我就|我再|我|就|再)?(?:多买|买|多拍|拍)(?:几|两|一|三)件[啊呀哦]?$","");
        if(!q.Contains('绒')) return WantsLiningExample(t,q) ? Caption : null;
        if(q.Length<3) return null;
        // Consume only a complete shipping question at either edge. The rest
        // must still match the entire fleece request, including across bubbles.
        var ship=Regex.Match(q,"^"+ShipQuestion+"|"+ShipQuestion+"$");
        if(ship.Success)
        {
            if(t.ContextSystemNotices.Count!=0 || t.BuyerCardLines.Count>1) return null;
            shipping=true;
            q=q.Remove(ship.Index,ship.Length);
        }
        // When the buyer asks about the fleece type, answer the material question
        // and attach the same photo. Never infer composition from the photo.
        if(t.ContextSystemNotices.Count==0 && t.BuyerCardLines.Count<=1 &&
            Regex.IsMatch(q,@"^(?:亲|你好|您好)?(?:请问)?(?:这件|这款|这个|衣服|卫衣)?(?:加绒吗|加绒款|加绒的|衣身|里面|里边|内里)?(?:是加的|是用的|是|用的|加的|加的是|加|用的是|用|里面是)?(?:什么|啥|哪种)绒(?:的)?(?:吗|嘛|呀|啊|呢|么)?(?:给我看看|有图吗|发张图|能看看吗)?$"))
        {
            // After a restart the product card can already be off screen.
            // Show the supplied example without asserting an unverified fibre type.
            if(!t.HeavyHoodieVerifiedOnScreen) return Caption;
            return t.Context?.Turns.Any(m=>m.Direction=="service" &&
                MessageEvidence.Canonical(m.Text)==MessageEvidence.Canonical(Material))==true ? MaterialFollowup : Material;
        }
        if(!Regex.IsMatch(q,"什么样|啥样|长怎样|看|照片|实拍|图|来张|拍照")) return null;
        // A pure visual request only. Leave mixed questions, complaints, materials
        // and negations to the regular planner.
        return Regex.IsMatch(q,
            @"^(?:亲|你好|您好|请问|这个|这件|这款|衣服|卫衣|我|给|让|帮|想|能不能|能|可不可以|可以|麻烦|请|发|来|张|个|把|图|照片|片|实拍|拍照|细节|有|没有|一|下|看|加厚|加绒|带绒|绒|毛|款|的|是|内里|内衬|内侧|里面|里边|里子|里|面|长|什么样|啥样|怎样|子|吗|呢|呀|啊|嘛|呗|吧|哦)+$",
            RegexOptions.NonBacktracking) && !Regex.IsMatch(q,"不加绒|不要|不用|没有绒|不想|不看|别发|不是|不带绒|没加绒") ? Caption : null;
    }

    // A generic photo request only inherits the topic of this visible exchange.
    // Product names, old orders and earlier conversations cannot supply the topic.
    private static bool WantsLiningExample(InboundAdmittedTicket t,string q)
    {
        if(t.LastBuyerAnchor.Direction!="buyer" || t.ContextSystemNotices.Count!=0 || t.ContainsBuyerCard ||
            t.Context is not {Category:ConversationContext.Hoodie} c) return false;
        var prior=c.Turns.Count-t.BuyerTextLines.Count;
        if(prior<0) return false;
        for(int i=0;i<t.BuyerTextLines.Count;i++)
        {
            var turn=c.Turns[prior+i];
            if(turn.Direction!="buyer" || MessageEvidence.Canonical(turn.Text)!=MessageEvidence.Canonical(t.BuyerTextLines[i]))
                return false;
        }
        // A direct answer to our question about which view the buyer wants.
        if(prior>0 && c.Turns[prior-1] is {Direction:"service"} previous &&
            Regex.IsMatch(previous.Text,"加绒.{0,3}内里.{0,6}上身"))
            return Regex.IsMatch(q,@"^(?:想看|看|要)?(?:里面|内里|内衬)(?:的|图|照片)?[啊呀呢]?$");

        var topic=Regex.Match(q,@"^(?:不是薄的就好|厚的就好|厚的就行|不要太薄|厚点好)");
        var ask=q[topic.Length..];
        const string picture=@"(?:我|麻烦)?(?:有没有|有|能不能|能|可以|想|给我|帮我)?"+
            @"(?:发|来|拍|发给我|给我看|看)?(?:一?张|个|下|一下|看)?(?:内里|里面|里边|内衬)?的?"+
            @"(?:实拍图?|照片|图片|图|相片)(?:吗|嘛|没|有没有)?(?:(?:让|给)?我?(?:看一下|看下|看看))?";
        const string lining=@"(?:想|能|可以|给我)?(?:看下|看看|看一下)(?:里面|内里|内衬|里边)|(?:内里|里面|里边)(?:什么样|啥样)子?";
        if(!Regex.IsMatch(ask,"^(?:"+picture+"|"+lining+")[吗么呗吧呢呀啊]?$",RegexOptions.NonBacktracking)) return false;
        bool aboutThickness=topic.Success;
        foreach(var m in c.Turns.Take(prior).TakeLast(5).Reverse())
        {
            if(m.Direction=="robot") return false;
            var text=MessageEvidence.Canonical(m.Text);
            if(Regex.IsMatch(text,@"^(?:好的?|嗯+|哦+|谢谢|OK(?:OK)?)$")) continue;
            if(Regex.IsMatch(text,"不加绒|不带绒|没加绒|没有绒|不是加绒|薄款|上身|外观|颜色|尺码|不想|不要|别发|不用|帽子|裤子|退货|退款|投诉")) return false;
            aboutThickness|=Regex.IsMatch(text,@"^(?:这款|这个|这件|衣身)?是?(?:薄的厚的|厚的薄的|厚不厚|厚的|挺厚的|比较厚|加厚的|加绒款?|加绒的|里面加绒|衣身加绒)(?:吗|的|哦|呢|呀|啊|哈)?$");
            if(!aboutThickness || m.Direction=="buyer") break;
        }
        return aboutThickness;
    }

    internal void Register(InboundAdmittedTicket t)
    {
        if(CaptionFor(t) is not {} text) return;
        if(pending.Count>=32) pending.Remove(pending.Keys.First());
        pending[t.TicketId]=(t.CustomerToken.StoreName,t.CustomerToken.VisualCustomerKey,t.LastBuyerAnchor.AnchorId,text);
    }
    internal bool Take(string ticket,CustomerIdentityToken target,string anchor,OutboundExecutionSummary sent)
    {
        if(sent.Outcome=="deferred_before_paste" || !pending.Remove(ticket,out var request)) return false;
        return request.Store==target.StoreName && request.Key==target.VisualCustomerKey && request.Anchor==anchor &&
            sent.Outcome=="settled_sent_and_verified_on_screen" &&
            sent.LedgerRecord is {Status:"SettledVerifiedOnScreen"} r && r.ApprovedReplyText==request.Text &&
            r.TicketId==ticket && r.TargetBuyerAnchorId==anchor && r.CustomerToken.VisualCustomerKey==target.VisualCustomerKey &&
            r.CustomerToken.StoreName==target.StoreName;
    }

    internal static Bitmap Open()
    {
        using var stream=typeof(FleeceLining).Assembly.GetManifestResourceStream("FleeceLining.png")
            ?? throw new InvalidOperationException("missing_fleece_image");
        using var bitmap=new Bitmap(stream);
        return bitmap.Clone(new Rectangle(Point.Empty,bitmap.Size),PixelFormat.Format24bppRgb);
    }
    internal static readonly Lazy<byte[]> Dib=new(()=>
    {
        using var image=Open();
        using var data=new MemoryStream();
        image.Save(data,ImageFormat.Bmp);
        return data.ToArray()[14..]; // CF_DIB omits the BITMAPFILEHEADER.
    });

    // Sample the actual photo, so a different image, icon or text cannot authorize Send.
    private static readonly Lazy<(int W,int H,Color[] Colors)> sample=new(()=>
    {
        using var b=Open();
        return (b.Width,b.Height,Enumerable.Range(0,99)
            .Select(i=>b.GetPixel((i%9*2+1)*b.Width/18,(i/9*2+1)*b.Height/22)).ToArray());
    });

    internal static Rectangle Locate(Bitmap image,Rectangle region)
    {
        var area=Rectangle.Intersect(region,new Rectangle(Point.Empty,image.Size));
        if(area.Width<34 || area.Height<44) return Rectangle.Empty;
        var (w,h,colors)=sample.Value;
        using var copy=image.Clone(area,PixelFormat.Format32bppArgb);
        var bits=copy.LockBits(new Rectangle(Point.Empty,area.Size),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
        var stride=bits.Stride;
        byte[] pixels=new byte[stride*area.Height];
        try { Marshal.Copy(bits.Scan0,pixels,0,pixels.Length); } finally { copy.UnlockBits(bits); }
        int best=99*3*18;
        Rectangle match=Rectangle.Empty;
        int[] order=[0,8,90,98,49,21,70,..Enumerable.Range(0,99).Except([0,8,90,98,49,21,70])];
        for(int height=44;height<=Math.Min(area.Height,720);height+=Math.Max(2,height/25))
        {
            int width=(int)Math.Round(height*w/(double)h);
            if(width>area.Width) break;
            int step=Math.Max(1,width/25);
            var offsets=order.Select(i=>(i/9*2+1)*height/22*stride+(i%9*2+1)*width/18*4).ToArray();
            for(int y=0;y<=area.Height-height;y+=step)
            for(int x=0;x<=area.Width-width;x+=step)
            {
                int error=0,start=y*stride+x*4;
                for(int j=0;j<order.Length;j++)
                {
                    int i=start+offsets[j];
                    var c=colors[order[j]];
                    error+=Math.Abs(c.B-pixels[i])+Math.Abs(c.G-pixels[i+1])+Math.Abs(c.R-pixels[i+2]);
                    if(error>=best || (j==3 && error>480) || (j==6 && error>690)) break;
                    if(j==98) { best=error; match=new(area.Left+x,area.Top+y,width,height); }
                }
            }
        }
        return match;
    }
}

internal sealed partial class WorkbenchNavigator
{
    internal bool FleeceTarget(ListenerFrame frame,FleecePane pane) =>
        frame.ScreenBounds==pane.Bounds && frame.Dpi==pane.Dpi &&
        CurrentChat.MatchesBuyerPane(frame,pane.VisibleAfterText,_recEngine)==true &&
        CurrentChat.Transcript(frame)==pane.Transcript;

    internal static bool OnlyPhoto(Bitmap image,Rectangle area)
    {
        var photo=FleeceLining.Locate(image,area);
        if(photo.IsEmpty) return false;
        var margin=Math.Max(3,photo.Width/20);
        photo.Inflate(margin,margin);
        for(int y=area.Top;y<area.Bottom;y++)
        for(int x=area.Left;x<area.Right;x++)
        {
            if(photo.Contains(x,y)) continue;
            var c=image.GetPixel(x,y);
            if(c.G<185 || c.R<185 || c.B<185) return false;
        }
        return true;
    }

    private Rectangle SentPhoto(ListenerFrame frame)
    {
        int P(int x)=>ListenerVision.Scale(x,frame.Dpi);
        var chat=ListenerVision.Regions(frame).Messages;
        var right=Rectangle.FromLTRB(chat.Right-P(390),Math.Max(chat.Top,chat.Bottom-P(385)),chat.Right,chat.Bottom);
        var match=FleeceLining.Locate(frame.Image,right);
        return !match.IsEmpty && Math.Abs(match.Right-(chat.Right-P(73)))<=P(18) &&
            chat.Bottom-match.Bottom<=P(52) ? match : Rectangle.Empty;
    }

    internal string SendFleecePhoto(FleecePane pane,string anchor,string evidence)
    {
        uint tick=pane.Tick;
        bool Quiet()=>UnicodeClipboardPaste.LastInputTick()==tick;
        if(!Quiet()) return "operator_active";
        uint elapsed=unchecked((uint)Environment.TickCount-tick);
        if(elapsed<4000) Thread.Sleep((int)(4050-elapsed));
        CheckTarget();
        using var start=CaptureSilent();
        if(!Quiet() || !FleeceTarget(start,pane) || !CheckDraftEditorEmpty(start,pane.VisibleAfterText,out var area) ||
            !SentPhoto(start).IsEmpty) return "pane_or_editor_changed";
        var screen=MapFramePointToWindowScreen(EditorFocusPoint(area),start.Image.Size);
        var (editor,_,point,hit)=ResolveChildTargetHwnd(screen);
        if(hit!=HtClient) return "editor_unavailable";
        bool Ready()
        {
            using var f=CaptureSilent();
            return Quiet() && FleeceTarget(f,pane) && IsClearedAfterSend(f) && Quiet();
        }
        if(Health!=null && !Health.AllowClick(pane.Customer.StoreName,pane.Customer.VisualCustomerKey,anchor+":fleece",true))
            return "photo_already_attempted";
        var pasted=UnicodeClipboardPaste.PasteFleece(new IntPtr(_hwnd),editor,PackSigned16(point.X,point.Y),Ready);
        if(!pasted.Pasted && pasted.Detail!="paste_focus_lost_after_shortcut_no_retry") return pasted.Detail;
        tick=pasted.LastInputTick;
        bool clicked=false;
        for(int i=0;i<5;i++)
        {
            Thread.Sleep(i==0 ? 180 : 420);
            using var f=CaptureSilent();
            if(!Quiet() || f.ScreenBounds!=pane.Bounds || f.Dpi!=pane.Dpi) return "interrupted";
            if(i==0 || i==4) f.Image.Save(evidence,ImageFormat.Png);
            if(!FleeceTarget(f,pane))
            {
                if(CurrentChat.SameSelection(pane.Customer,pane.Customer.VisualCustomerKey) &&
                    CustomerIdentityResolver.ResolveStore(f.Image,f.Dpi,_recEngine).StoreName==pane.Customer.StoreName &&
                    IsClearedAfterSend(f) && SentPhoto(f) is { IsEmpty:false } photo &&
                    DeliveryCue(f,photo)!="warning")
                {
                    f.Image.Save(evidence,ImageFormat.Png);
                    return "verified_on_screen";
                }
                return "chat_changed_check_image";
            }
            if(clicked) continue;
            var dialog=OwnedPhotoDialog();
            if(dialog!=IntPtr.Zero)
            {
                if(!ConfirmPhotoDialog(dialog,pane,tick,evidence)) return "photo_dialog_check_required";
                clicked=true;
                continue;
            }
            var box=CheckedDraftEditorBounds(f);
            if(box.IsEmpty || !OnlyPhoto(f.Image,box)) continue;
            using var check=CaptureSilent();
            if(!Quiet() || !FleeceTarget(check,pane) || CheckedDraftEditorBounds(check)!=box ||
                !OnlyPhoto(check.Image,box)) return "preview_changed";
            int P(int x)=>ListenerVision.Scale(x,check.Dpi);
            var send=new Point(check.Image.Width-P(438),check.Image.Height-P(23));
            if(!ClickPhotoButton(new IntPtr(_hwnd),pane.Bounds,send,tick)) return "image_click_unconfirmed";
            clicked=true;
        }
        return clicked ? "image_click_unconfirmed" : "no_recognized_preview";
    }

    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window,uint mode);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window,out uint pid);

    private IntPtr OwnedPhotoDialog()
    {
        var fg=new IntPtr(WindowFinder.GetForegroundWindow());
        if(fg==IntPtr.Zero || fg.ToInt64()==_hwnd || GetAncestor(fg,3).ToInt64()!=_hwnd) return IntPtr.Zero;
        GetWindowThreadProcessId(fg,out var pid);
        return pid==_processId ? fg : IntPtr.Zero;
    }

    private bool ConfirmPhotoDialog(IntPtr dialog,FleecePane pane,uint tick,string evidence)
    {
        var bounds=ListenerCapture.Bounds(dialog);
        if(bounds.Width is <180 or >1050 || bounds.Height is <150 or >1100) return false;
        using var preview=WgcFrameCapture.CaptureFrame(dialog.ToInt64(),excludePointer:true);
        preview.Save(Path.ChangeExtension(evidence,"dialog.png"),ImageFormat.Png);
        var button=PhotoConfirmation(preview,pane.Dpi);
        if(button==null || preview.Size!=bounds.Size) return false;
        using var main=CaptureSilent();
        if(!FleeceTarget(main,pane) || !IsClearedAfterSend(main) || dialog!=OwnedPhotoDialog()) return false;
        using var current=WgcFrameCapture.CaptureFrame(dialog.ToInt64(),excludePointer:true);
        return current.Size==bounds.Size && PhotoConfirmation(current,pane.Dpi)==button &&
            dialog==OwnedPhotoDialog() && ClickPhotoButton(dialog,bounds,button.Value,tick);
    }

    // Only a separate owned dialog with this picture and an exact Send label.
    internal Point? PhotoConfirmation(Bitmap b,int dpi)
    {
        int P(int n)=>ListenerVision.Scale(n,dpi);
        var picture=FleeceLining.Locate(b,new Rectangle(Point.Empty,b.Size));
        if(picture.IsEmpty || _recEngine==null) return null;
        var strip=Rectangle.FromLTRB(b.Width/2,Math.Max(picture.Bottom,b.Height-P(90)),b.Width,b.Height);
        if(strip.Height<P(20)) return null;
        bool Blue(int x,int y)
        {
            var c=b.GetPixel(x,y);
            return c.B>165 && c.B>c.R+40 && c.B>c.G+15;
        }
        for(int y=strip.Top;y<strip.Bottom;y+=P(3))
        for(int x=strip.Left;x<strip.Right;x++)
        {
            if(!Blue(x,y)) continue;
            int left=x;
            while(x<strip.Right && Blue(x,y)) x++;
            int width=x-left;
            if(width<P(52) || width>P(155)) continue;
            int top=y,bottom=y,probe=left+P(7);
            while(top>strip.Top && Blue(probe,top-1)) top--;
            while(bottom<strip.Bottom && Blue(probe,bottom)) bottom++;
            if(bottom-top<P(22) || bottom-top>P(52)) continue;
            var center=new Point(left+width/2,(top+bottom)/2);
            var label=new Rectangle(center.X-P(21),center.Y-P(11),P(42),P(22));
            if(!strip.Contains(label)) continue;
            var read=_recEngine.Recognize(b,label,strip,prePadded:true);
            if(read.Confidence>=.90 && read.RawText.Trim()=="发送") return center;
        }
        return null;
    }

    private bool ClickPhotoButton(IntPtr root,Rectangle bounds,Point location,uint tick)
    {
        CheckTarget();
        var (hwnd,_,pt,hit)=ResolveChildTargetHwnd(new Point(bounds.Left+location.X,bounds.Top+location.Y),root);
        if(hit!=HtClient || ListenerCapture.Bounds(root)!=bounds || tick!=UnicodeClipboardPaste.LastInputTick()) return false;
        var xy=PackSigned16(pt.X,pt.Y);
        if(!PostMessage(hwnd,WmLButtonDown,MkLButton,xy)) return false;
        Thread.Sleep(30);
        return PostMessage(hwnd,WmLButtonUp,IntPtr.Zero,xy);
    }
}
