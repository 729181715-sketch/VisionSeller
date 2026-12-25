using System.Drawing;
using System.Security.Cryptography;
using System.Text;

namespace PddP014Capture;

// Stage 6 only. A sidebar hint is a navigation address, never authority to
// reuse a transcript, an order lookup, a callback or a prepared reply.
internal static class CurrentChat
{
    internal static bool Enabled { get; set; }
    private static long selection;
    internal static long SelectionVersion => Interlocked.Read(ref selection);
    private static (string Store, Rectangle Bounds, string? PriorDigest)? navigation;
    internal static void NewSelection()
    {
        Interlocked.Increment(ref selection);
        navigation=null;
    }
    internal static void Navigate(string store,Rectangle row,string? prior)
    {
        NewSelection();
        navigation=(store,row,prior?.Split(':').Last());
    }
    internal static bool Turn(string? key) => key?.StartsWith("turn:", StringComparison.Ordinal) == true;
    // Scheduling only. An unchanged selection never grants permission to send.
    internal static bool SameSelection(CustomerIdentityToken previous, string? nextKey)
    {
        string prefix = $"turn:{previous.StoreName}:{SelectionVersion}:";
        return previous.VisualCustomerKey.StartsWith(prefix, StringComparison.Ordinal) &&
            nextKey?.StartsWith(prefix, StringComparison.Ordinal) == true;
    }
    internal static bool Seed(string? key) => key?.StartsWith("row:", StringComparison.Ordinal) == true;
    internal static bool Direct(string? key) => Turn(key) || Seed(key);
    internal static string Address(string store, VisualSidebarCustomer row) =>
        $"row:{store}:{row.RowBounds.Top}:{row.Preview:X16}";
    internal static bool SameRow(VisualSidebarCustomer row, CustomerIdentityToken token) =>
        row.InPendingSection && Address(token.StoreName, row) == token.VisualCustomerKey;

    // Use content inside bubbles only. Exterior read receipts, the clock,
    // the header, animated stickers and the robot suggestion are not messages.
    private static string? Content(Bitmap image, int dpi, bool includeReplies)
    {
        int P(int v) => ListenerVision.Scale(v, dpi);
        if (image.Width < P(1200) || image.Height < P(590)) return null;
        var rect = Rectangle.FromLTRB(P(362), P(159), image.Width-P(386),
            ListenerVision.EditorDivider(image,dpi) ?? image.Height-P(245));
        if (rect.Height <= 0) return null;
        var items = ChatBubbleLocator.Locate(image, rect, dpi).Elements.OrderBy(e => e.BubbleBounds.Top)
            .Where(e => e.Kind == "white_text_bubble" ||
                e.Kind == "structured_card" && e.BubbleBounds.Left < rect.Left + rect.Width/2 ||
                e.Kind == "non_text_bubble" && e.BubbleBounds.Left <= rect.Left + P(72) ||
                includeReplies && e.Kind is "blue_text_bubble" or "structured_card" or "non_text_bubble")
            .ToArray();
        if (items.Length == 0) return null;
        var sig = new StringBuilder();
        foreach (var item in includeReplies ? items : items.TakeLast(2))
        {
            var box = item.BubbleBounds;
            sig.Append(item.Kind).Append(':').Append(box.Width).Append('x').Append(box.Height);
            if (item.Kind == "non_text_bubble") continue; // only detect arrival/removal
            var inside = Rectangle.Inflate(box, -P(3), -P(3));
            if (inside.Width < 1 || inside.Height < 1) return null;
            sig.Append(MessageEvidence.Pixels(image,inside));
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sig.ToString())))[..32];
    }
    // Compare the complete unanswered suffix. For one original question,
    // also compare the preceding visible context when available. Never infer
    // ownership of an editor draft from this result alone.
    internal static bool BuyerAppended(ListenerFrame before, ListenerFrame after)
    {
        if (before.Dpi!=after.Dpi || before.Image.Size!=after.Image.Size ||
            before.ScreenBounds!=after.ScreenBounds) return false;
        // The platform watermark moves relative to scrolled bubbles. Compare
        // the complete dark ink mask, never fuzzy-match OCR or short prefixes.
        string Ink(System.Drawing.Bitmap image,Rectangle box)
        {
            var bits=new byte[(box.Width*box.Height+7)/8];
            int i=0,count=0;
            for(int y=box.Top;y<box.Bottom;y++)
                for(int x=box.Left;x<box.Right;x++,i++)
                    if(image.GetPixel(x,y).G<160) { bits[i/8]|=(byte)(1<<(i%8)); count++; }
            return count<10 ? "" : Convert.ToHexString(SHA256.HashData(bits));
        }
        (string[] Buyer,string? Previous) Tail(ListenerFrame f)
        {
            int P(int n)=>ListenerVision.Scale(n,f.Dpi);
            var rect=Rectangle.FromLTRB(P(362),P(159),f.Image.Width-P(386),
                ListenerVision.EditorDivider(f.Image,f.Dpi) ?? f.Image.Height-P(245));
            if(rect.Width<=0 || rect.Height<=0) return ([],null);
            var bubbles=ChatBubbleLocator.Locate(f.Image,rect,f.Dpi).Elements
                .OrderByDescending(e=>e.BubbleBounds.Top)
                .Where(e=>e.Kind is "white_text_bubble" or "blue_text_bubble" or "structured_card" or "non_text_bubble")
                .Take(8).ToArray();
            var buyer=new List<string>();
            foreach(var e in bubbles)
            {
                var b=Rectangle.Inflate(e.BubbleBounds,-P(3),-P(3));
                if(b.Width<=0 || b.Height<=0 || b.Height>P(240)) return (buyer.ToArray(),null);
                var ink=Ink(f.Image,b);
                if(ink.Length==0) return (buyer.ToArray(),null);
                var stamp=$"{e.Kind}/{b.Left}/{b.Width}/{b.Height}/{ink}";
                if(e.Kind!="white_text_bubble" || e.BubbleBounds.Left>=rect.Left+P(80) ||
                    e.BubbleBounds.Height>P(100)) return (buyer.ToArray(),stamp);
                buyer.Add(stamp);
                if(buyer.Count>6) return ([],null);
            }
            return (buyer.ToArray(),"start");
        }
        var older=Tail(before);
        var newer=Tail(after);
        int n=older.Buyer.Length;
        if(n==0 || newer.Buyer.Length<=n || !newer.Buyer.TakeLast(n).SequenceEqual(older.Buyer)) return false;
        if(n>=2) return older.Buyer[0]!=older.Buyer[1];
        return older.Previous!=null && older.Previous==newer.Previous;
    }

    // Same store and buyer-content key used by Read(). Avoid redoing OCR for
    // every sidebar row while a verified draft is sitting in the editor.
    internal static bool? MatchesBuyerPane(ListenerFrame frame,CustomerIdentityToken target,PaddleOcrRecEngine? rec)
    {
        if(!Enabled || !Turn(target.VisualCustomerKey)) return null;
        var (store,_)=CustomerIdentityResolver.ResolveStore(frame.Image,frame.Dpi,rec);
        if(store!=target.StoreName || string.IsNullOrWhiteSpace(store) || store=="unknown_store") return false;
        var digest=Content(frame.Image,frame.Dpi,false);
        if(digest==null) return null;
        return target.VisualCustomerKey==$"turn:{store}:{SelectionVersion}:{digest}";
    }

    internal static string? Transcript(ListenerFrame frame) => Content(frame.Image,frame.Dpi,true);

    internal static VisualCustomerIdentity Read(Bitmap bitmap, int dpi, string store, string basis,
        string nickname, string first, IReadOnlyList<VisualSidebarCustomer> rows)
    {
        var selected = rows.Where(r => r.InPendingSection && r.IsHighlighted).ToArray();
        var digest = Content(bitmap,dpi,false);
        VisualSidebarCustomer? row = null;
        // When PDD highlights several rows, prefer the row just opened,
        // but never attach a new selection to an unchanged old pane.
        if (navigation is { } click && click.Store == store && digest != null &&
            click.PriorDigest != digest && selected.Length != 1)
            row = rows.FirstOrDefault(r => r.RowBounds == click.Bounds && r.InPendingSection);
        if (row == null && selected.Length == 1) row=selected[0];
        if (row != null && navigation is { } nav && row.RowBounds != nav.Bounds)
            navigation=null;
        if (digest == null && row != null) digest = Content(bitmap,dpi,true);
        bool ok = store != "unknown_store" && !string.IsNullOrWhiteSpace(store) && digest != null;
        var key = ok ? $"turn:{store}:{Interlocked.Read(ref selection)}:{digest}" : null;
        return new(ok ? "resolved_visual_customer" : "unknown_identity", ok ? null : "no_chat_content",
            store,basis,key,null,true,nickname,first,null,row,null,null,selected.Length,rows.Count,"current_chat",rows);
    }

    internal static CustomerIdentityToken Token(VisualCustomerIdentity id) =>
        new(id.StoreName, id.VisualCustomerKey!, "", "", false, id.HeaderFirstChar,
            !string.IsNullOrWhiteSpace(id.HeaderNicknameRaw) ? id.HeaderNicknameRaw :
            !string.IsNullOrWhiteSpace(id.MatchedSidebarRow?.RawNickname) ? id.MatchedSidebarRow.RawNickname : "当前会话");
}
