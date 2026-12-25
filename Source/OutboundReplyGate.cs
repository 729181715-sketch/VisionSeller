using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PddP014Capture;

internal sealed record OutboundGateCheckResult(
    bool Approved,
    string Decision,                    // "approved_for_send" | "blocked_by_outbound_whitelist"
    string? BlockReason,
    string CleanedReplyText,
    IReadOnlyList<string> TriggeredRules,
    IReadOnlyList<string> VerifiedNumbersInDraft);

/// <summary>
/// Stage 6 Third Hard Whitelist ("第3道白名单：出站回复门控 OutboundReplyGate"):
/// Physically stands in front of the PDD input box & Send button. Even if the LLM malfunctions or hallucinates,
/// NO reply text can ever reach PddWorkbench unless it passes all 6 deterministic C# checks:
///  1. Format & Leak Check: non-empty, <= 320 chars, no leaked raw JSON (`{"decision":`), no system tags (`<|`, `<<<`).
///  2. PDD 50,000-RMB Anti-Diversion Redline: blocks WeChat / QQ / Alipay / off-platform transfer /好评返现 inducement,
///     and blocks any 11-digit mobile number unless it was explicitly verified in workbench logistics output.
///  3. Anti-Unauthorized-Compensation Redline: blocks money/compensation/cashback promises (`赔您X元`, `补偿X元`,
///     `小额打款`, `退差价`, `返现`) unless `merchantExplicitlyApproved == true`.
///  4. Anti-Hallucination Fact Grounding Check: extracts every PDD Order ID (`\d{6}-\d{12,18}`) and Courier Tracking
///     Number (`YT...`, `EMS...`, `SF...`, `JT...`, or 12-15 digit waybill) in the draft and verifies 100% of them
///     exist in the verified workbench tool outputs / ticket facts for THIS customer! Any invented number -> BLOCKED!
///  5. Pre-Send Customer & Tail-Anchor Freshness Check: verifies fresh WGC frame still locks the exact target customer
///     AND `freshLastBuyerAnchor.AnchorId == expectedBuyerAnchorId` AND `freshChatTailIsBuyer == true`.
///  6. Writes append-only audit trail to outbound-whitelist.jsonl.
/// </summary>
internal sealed class OutboundReplyGate : IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly Regex LeakedJsonOrPromptTagRegex = new(
        @"(?:\{\s*""decision""\s*:|<<<BUYER_TICKET|<\|im_start\|>|<\|im_end\|>|\[INST\]|\[escaped_tag\]|role\s*=\s*""tool"")",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // PDD strict compliance redlines: off-platform diversion + cashback-for-review ("好评返现")
    private static readonly Regex OutboundDiversionOrReviewBribeRegex = new(
        @"(?:加(?:我|个|一下|咱)?(?:微|v|V|vx|VX|威信|微信|扣扣|qq|QQ)|微信号|威信号|支付宝(?:账号|转)|私下转(?:账|你|您)|加好友|扫码联系|好评返现|五星返现|晒图返现|返现\s*\d+\s*元|发红包给您)",
        RegexOptions.CultureInvariant);

    // Unauthorized money promise redline unless merchant explicitly clicked approve
    private static readonly Regex UnauthorizedMoneyPromiseRegex = new(
        @"(?:(?:赔|赔付|赔偿|补偿|补您|退您差价|给您打款|小额打款|退还您)\s*\d+(?:\.\d+)?\s*(?:元|块|rmb|RMB)|小额打款给您|直接赔您)",
        RegexOptions.CultureInvariant);

    private static readonly Regex OrderIdRegex = new(
        @"(?<![0-9])\d{6}-\d{12,18}(?![0-9])",
        RegexOptions.CultureInvariant);

    private static readonly Regex TrackingOrLongDigitsRegex = new(
        @"(?<![A-Z0-9])(?:YT|SF|JT|ZTO|YTO|STO|YD|JD|EMS|DB)\s*[A-Z0-9]{9,18}(?![A-Z0-9])|(?<![0-9])\d{12,18}(?![0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex MainlandMobileRegex = new(
        @"(?<![0-9])1[3-9]\d{9}(?![0-9])",
        RegexOptions.CultureInvariant);

    private readonly StreamWriter? _auditWriter;

    public OutboundReplyGate(string? auditJsonlPath = null)
    {
        if (!string.IsNullOrWhiteSpace(auditJsonlPath))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(auditJsonlPath));
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            _auditWriter = new StreamWriter(new FileStream(
                auditJsonlPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                AutoFlush = true
            };
        }
    }

    public OutboundGateCheckResult EvaluateDraft(
        string? rawDraft,
        CustomerIdentityToken targetCustomer,
        string expectedBuyerAnchorId,
        IReadOnlyList<string> verifiedFactCorpus,
        VisualCustomerIdentity? freshScreenIdentity,
        CustomerTailAnchor? freshLastBuyerAnchor,
        bool? freshChatTailIsBuyer,
        bool merchantExplicitlyApproved = false)
    {
        var rules = new List<string>();
        string cleaned = NormalizeReplyText(rawDraft);
        if (ReplyLanguagePolicy.HasForbiddenCotton(cleaned))
            return Block(targetCustomer, expectedBuyerAnchorId, cleaned, ["forbidden_cotton_claim"]);

        // 1. Empty / Over-length / Leaked JSON or Prompt Tags
        if (string.IsNullOrWhiteSpace(cleaned))
            return Block(targetCustomer, expectedBuyerAnchorId, cleaned, ["empty_reply_draft"]);

        if (cleaned.Length > 320)
            return Block(targetCustomer, expectedBuyerAnchorId, cleaned, [$"reply_too_long:{cleaned.Length}>320"]);

        if (LeakedJsonOrPromptTagRegex.IsMatch(cleaned))
            return Block(targetCustomer, expectedBuyerAnchorId, cleaned, ["leaked_internal_json_or_prompt_tag"]);

        // 2. Hard PDD Compliance Redline (NEVER bypassed even if merchantExplicitlyApproved!)
        if (OutboundDiversionOrReviewBribeRegex.IsMatch(cleaned))
            rules.Add("pdd_redline_diversion_or_review_cashback");

        // 3. Unauthorized Compensation / Money Promise Check (unless merchant explicitly confirmed)
        if (!merchantExplicitlyApproved && UnauthorizedMoneyPromiseRegex.IsMatch(cleaned))
            rules.Add("unauthorized_compensation_promise_requires_merchant_confirm");

        // 4. Fact-Grounding Anti-Hallucination Check for Order IDs, Tracking Numbers & Phone Numbers
        string normalizedCorpus = NormalizeAlnumUpper(string.Join("\n", verifiedFactCorpus ?? []));
        var verifiedNums = new List<string>();

        foreach (Match m in OrderIdRegex.Matches(cleaned))
        {
            string normOrd = NormalizeAlnumUpper(m.Value);
            if (!normalizedCorpus.Contains(normOrd, StringComparison.Ordinal))
                rules.Add($"hallucinated_unverified_order_id:{m.Value}");
            else
                verifiedNums.Add(m.Value);
        }

        foreach (Match m in TrackingOrLongDigitsRegex.Matches(cleaned))
        {
            // Skip if substring of an already-checked order ID
            if (OrderIdRegex.IsMatch(cleaned) && OrderIdRegex.Matches(cleaned).Any(o => o.Value.Contains(m.Value, StringComparison.Ordinal)))
                continue;

            string normTrk = NormalizeAlnumUpper(m.Value);
            // Accept the full shipment ID or its numeric portion only when visible.
            string digitsOnly = Regex.Replace(normTrk, @"^[A-Z]+", "");
            bool foundFull = normalizedCorpus.Contains(normTrk, StringComparison.Ordinal);
            bool foundCore = digitsOnly.Length >= 10 && normalizedCorpus.Contains(digitsOnly, StringComparison.Ordinal);

            if (!foundFull && !foundCore)
                rules.Add($"hallucinated_unverified_tracking_number:{m.Value}");
            else
                verifiedNums.Add(m.Value);
        }

        foreach (Match m in MainlandMobileRegex.Matches(cleaned))
        {
            // Skip if part of a verified 12+ digit tracking/order number
            bool partOfLonger = verifiedNums.Any(v => NormalizeAlnumUpper(v).Contains(m.Value, StringComparison.Ordinal));
            if (partOfLonger)
                continue;

            if (!normalizedCorpus.Contains(m.Value, StringComparison.Ordinal))
                rules.Add($"unverified_phone_number_diversion_risk:{m.Value}");
            else
                verifiedNums.Add(m.Value);
        }

        // 5. Final Pre-Send Customer Header & LastBuyerAnchor Freshness Check
        if (freshScreenIdentity is null)
        {
            rules.Add("missing_fresh_screen_identity");
        }
        else
        {
            byte[] cells = [];
            if (!string.IsNullOrWhiteSpace(targetCustomer.AvatarCells48Hex) && targetCustomer.AvatarCells48Hex.Length == 96)
            {
                try { cells = Convert.FromHexString(targetCustomer.AvatarCells48Hex); } catch { }
            }
            if (!SessionDispatcher.MatchesOpenHeader(freshScreenIdentity, targetCustomer, cells).Matched)
                rules.Add($"pre_send_customer_header_mismatch:open={freshScreenIdentity.VisualCustomerKey}");
        }

        if (freshChatTailIsBuyer == false)
        {
            rules.Add("pre_send_already_answered_on_screen");
        }
        else if (freshChatTailIsBuyer is null)
        {
            rules.Add("pre_send_tail_direction_unknown");
        }

        if (freshLastBuyerAnchor is null ||
            !string.Equals(freshLastBuyerAnchor.AnchorId, expectedBuyerAnchorId, StringComparison.Ordinal))
        {
            rules.Add($"pre_send_buyer_anchor_changed:expected={expectedBuyerAnchorId},fresh={freshLastBuyerAnchor?.AnchorId ?? "null"}");
        }

        if (rules.Count > 0)
            return Block(targetCustomer, expectedBuyerAnchorId, cleaned, rules);

        var ok = new OutboundGateCheckResult(true, "approved_for_send", null, cleaned, [], verifiedNums);
        WriteAudit(targetCustomer, expectedBuyerAnchorId, ok);
        return ok;
    }

    private OutboundGateCheckResult Block(
        CustomerIdentityToken cust,
        string expectedAnchorId,
        string cleaned,
        IReadOnlyList<string> rules)
    {
        var res = new OutboundGateCheckResult(
            false,
            "blocked_by_outbound_whitelist",
            string.Join(";", rules),
            cleaned,
            rules,
            []);
        WriteAudit(cust, expectedAnchorId, res);
        return res;
    }

    private static string NormalizeReplyText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        // Collapse multi-newlines into clean single spaces for PDD single-message chat ergonomics
        var s = raw.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return Regex.Replace(s, @"\s{2,}", " ");
    }

    private static string NormalizeAlnumUpper(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (char.IsAsciiLetterOrDigit(c))
                sb.Append(char.ToUpperInvariant(c));
        }
        return sb.ToString();
    }

    private void WriteAudit(CustomerIdentityToken cust, string expectedAnchorId, OutboundGateCheckResult res)
    {
        _auditWriter?.WriteLine(JsonSerializer.Serialize(new
        {
            timestamp = DateTimeOffset.Now,
            storeName = cust.StoreName,
            customerKey = cust.VisualCustomerKey,
            customerNickname = cust.RawNickname,
            expectedAnchorId,
            res.Approved,
            res.Decision,
            res.BlockReason,
            res.CleanedReplyText,
            res.TriggeredRules,
            res.VerifiedNumbersInDraft
        }, Json));
    }

    public void Dispose() => _auditWriter?.Dispose();
}
