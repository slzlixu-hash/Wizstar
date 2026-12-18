using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Wizstar.E2E.Harness;

public sealed record PricingAssumptionsSpec(
    int TargetRetailCents = 0,
    double TargetMarginRate = 0.35,
    int FulfillmentShippingCents = 350,
    double PlatformCommissionRate = 0.05,
    double ReturnLossRate = 0.08,
    double AdRate = 0.12);

public sealed record SupplierQuoteSpec(int UnitPriceCents, int ShippingFeeCents);

public sealed record ExpectedMarginResult(
    int MarketMedianCents,
    int MarketAvgCents,
    int RecommendedRetailCents,
    int AppliedRetailCents,
    int SupplierUnitPriceCents,
    int SupplierShippingCents,
    int FulfillmentShippingCents,
    int PlatformFeeCents,
    int ReturnLossCents,
    int AdCostCents,
    int TotalCostCents,
    int GrossProfitCents,
    double GrossMarginRate,
    int MaxAcceptablePurchaseCents,
    bool MeetsTargetMargin);

public static class ContractValidators
{
    private static readonly string[] AllowedRiskLevels = ["none", "low", "medium", "high"];
    private static readonly string[] AllowedAiReviewStatuses = ["passed", "flagged", "rejected", "failed", "completed"];
    private static readonly string[] AllowedBatchAiReviewItemStatuses = ["passed", "flagged", "rejected", "failed"];
    private static readonly string[] AllowedStoreAuthStatuses = ["valid", "expiring", "expired"];
    private static readonly string[] AllowedPromoteStatuses = ["scouted", "sourced", "creative_ready"];
    private static readonly string[] AllowedStudioMediaTypes = ["image_main", "image_detail", "video_source", "video_generated"];
    private static readonly string[] AllowedStudioSourceTypes = ["raw_1688", "ai_generated", "manual"];
    private static readonly string[] AllowedListingChannelStatuses = ["draft", "pending", "auditing", "online", "rejected", "delisted"];

    public static void ValidateApiEnvelope(
        JsonElement root,
        bool expectSuccess,
        bool requireNonEmptyTraceId = false)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException($"ApiEnvelope must be a JSON object, got {root.ValueKind}.");
        }

        if (!root.TryGetProperty("success", out var successEl) ||
            successEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new ContractValidationException("ApiEnvelope is missing boolean property 'success'.");
        }

        var actualSuccess = successEl.GetBoolean();
        if (actualSuccess != expectSuccess)
        {
            throw new ContractValidationException($"Expected ApiEnvelope.success={expectSuccess}, got {actualSuccess}.");
        }

        if (!root.TryGetProperty("traceId", out var traceEl) || traceEl.ValueKind != JsonValueKind.String)
        {
            throw new ContractValidationException("ApiEnvelope is missing string property 'traceId'.");
        }

        if (requireNonEmptyTraceId && string.IsNullOrWhiteSpace(traceEl.GetString()))
        {
            throw new ContractValidationException("ApiEnvelope.traceId is empty.");
        }

        if (!root.TryGetProperty("data", out _))
        {
            throw new ContractValidationException("ApiEnvelope is missing property 'data'.");
        }

        if (!root.TryGetProperty("error", out var errorEl))
        {
            throw new ContractValidationException("ApiEnvelope is missing property 'error'.");
        }

        if (expectSuccess)
        {
            if (errorEl.ValueKind != JsonValueKind.Null)
            {
                throw new ContractValidationException("ApiEnvelope.error must be null when success=true.");
            }
        }
        else
        {
            if (errorEl.ValueKind != JsonValueKind.Object)
            {
                throw new ContractValidationException("ApiEnvelope.error must be an object when success=false.");
            }

            if (!errorEl.TryGetProperty("code", out var codeEl) || codeEl.ValueKind != JsonValueKind.Number)
            {
                throw new ContractValidationException("ApiEnvelope.error.code must be an integer.");
            }

            if (!errorEl.TryGetProperty("message", out var msgEl) ||
                msgEl.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(msgEl.GetString()))
            {
                throw new ContractValidationException("ApiEnvelope.error.message must be a non-empty string.");
            }
        }
    }

    public static void ValidateToolEnvelope(
        JsonElement root,
        bool expectSuccess,
        bool allowStringErrorCode = true)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException($"ToolEnvelope must be a JSON object, got {root.ValueKind}.");
        }

        if (!root.TryGetProperty("success", out var successEl) ||
            successEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new ContractValidationException("ToolEnvelope is missing boolean property 'success'.");
        }

        var actualSuccess = successEl.GetBoolean();
        if (actualSuccess != expectSuccess)
        {
            throw new ContractValidationException($"Expected ToolEnvelope.success={expectSuccess}, got {actualSuccess}.");
        }

        if (!root.TryGetProperty("traceId", out var traceEl) || traceEl.ValueKind != JsonValueKind.String)
        {
            throw new ContractValidationException("ToolEnvelope is missing string property 'traceId'.");
        }

        if (!root.TryGetProperty("data", out _))
        {
            throw new ContractValidationException("ToolEnvelope is missing property 'data'.");
        }

        if (!root.TryGetProperty("usage", out _))
        {
            throw new ContractValidationException("ToolEnvelope is missing property 'usage'.");
        }

        if (!root.TryGetProperty("server", out var serverEl) || serverEl.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("ToolEnvelope is missing object property 'server'.");
        }

        if (!serverEl.TryGetProperty("name", out var serverNameEl) ||
            serverNameEl.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(serverNameEl.GetString()))
        {
            throw new ContractValidationException("ToolEnvelope.server.name must be a non-empty string.");
        }

        if (!root.TryGetProperty("error", out var errorEl))
        {
            throw new ContractValidationException("ToolEnvelope is missing property 'error'.");
        }

        if (expectSuccess)
        {
            if (errorEl.ValueKind != JsonValueKind.Null)
            {
                throw new ContractValidationException("ToolEnvelope.error must be null when success=true.");
            }
        }
        else
        {
            if (errorEl.ValueKind != JsonValueKind.Object)
            {
                throw new ContractValidationException("ToolEnvelope.error must be an object when success=false.");
            }

            if (!errorEl.TryGetProperty("code", out var codeEl))
            {
                throw new ContractValidationException("ToolEnvelope.error.code is missing.");
            }

            var validCode = codeEl.ValueKind == JsonValueKind.Number ||
                            (allowStringErrorCode && codeEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(codeEl.GetString()));
            if (!validCode)
            {
                throw new ContractValidationException($"ToolEnvelope.error.code has invalid type {codeEl.ValueKind}.");
            }

            if (!errorEl.TryGetProperty("message", out var msgEl) ||
                msgEl.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(msgEl.GetString()))
            {
                throw new ContractValidationException("ToolEnvelope.error.message must be a non-empty string.");
            }

            if (!errorEl.TryGetProperty("retryable", out var retryEl) ||
                retryEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new ContractValidationException("ToolEnvelope.error.retryable must be a boolean.");
            }
        }
    }

    public static void ValidateSpillEnvelope(JsonElement root, int maxDirectChars = 16000)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException($"SpillEnvelope must be a JSON object, got {root.ValueKind}.");
        }

        var raw = root.GetRawText();
        if (raw.Length > maxDirectChars)
        {
            throw new ContractValidationException($"SpillEnvelope raw length ({raw.Length}) exceeds maxDirectChars ({maxDirectChars}).");
        }

        if (!root.TryGetProperty("resultRef", out var refEl) ||
            refEl.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(refEl.GetString()) ||
            !refEl.GetString()!.StartsWith("res_", StringComparison.Ordinal))
        {
            throw new ContractValidationException("SpillEnvelope.resultRef must be a non-empty string starting with 'res_'.");
        }

        if (!root.TryGetProperty("totalChars", out var totalCharsEl) ||
            totalCharsEl.ValueKind != JsonValueKind.Number ||
            !totalCharsEl.TryGetInt32(out var totalChars) ||
            totalChars <= maxDirectChars)
        {
            throw new ContractValidationException($"SpillEnvelope.totalChars must be > maxDirectChars ({maxDirectChars}).");
        }

        if (!root.TryGetProperty("totalItems", out var totalItemsEl) ||
            totalItemsEl.ValueKind != JsonValueKind.Number ||
            !totalItemsEl.TryGetInt32(out var totalItems) ||
            totalItems < 0)
        {
            throw new ContractValidationException("SpillEnvelope.totalItems must be a non-negative integer.");
        }

        if (!root.TryGetProperty("truncatedAtArrayBoundary", out var truncEl) ||
            truncEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new ContractValidationException("SpillEnvelope.truncatedAtArrayBoundary must be a boolean.");
        }

        var truncatedAtArrayBoundary = truncEl.GetBoolean();

        if (!root.TryGetProperty("ttlSeconds", out var ttlEl) ||
            ttlEl.ValueKind != JsonValueKind.Number ||
            !ttlEl.TryGetInt32(out var ttlSeconds) ||
            ttlSeconds <= 0)
        {
            throw new ContractValidationException("SpillEnvelope.ttlSeconds must be a positive integer.");
        }

        if (!root.TryGetProperty("summary", out var summaryEl) ||
            summaryEl.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            throw new ContractValidationException("SpillEnvelope.summary must be present and non-null.");
        }

        if (!root.TryGetProperty("preview", out var previewEl))
        {
            throw new ContractValidationException("SpillEnvelope is missing property 'preview'.");
        }

        if (truncatedAtArrayBoundary)
        {
            if (previewEl.ValueKind != JsonValueKind.Array)
            {
                throw new ContractValidationException("SpillEnvelope.preview must be a JSON array when truncatedAtArrayBoundary is true.");
            }
        }
        else
        {
            if (previewEl.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(previewEl.GetString()))
            {
                throw new ContractValidationException("SpillEnvelope.preview must be a non-empty string when truncatedAtArrayBoundary is false.");
            }
        }
    }

    public static void ValidateArrayBoundaryTruncation(string jsonText, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(jsonText))
        {
            throw new ContractValidationException("Truncated JSON text cannot be empty.");
        }

        if (jsonText.Length > maxChars)
        {
            throw new ContractValidationException($"Truncated JSON length ({jsonText.Length}) exceeds maxChars ({maxChars}).");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonText);
        }
        catch (JsonException ex)
        {
            throw new ContractValidationException($"Truncated output is not valid JSON (mid-element cut): {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                return;
            }

            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("preview", out var preview) &&
                preview.ValueKind == JsonValueKind.Array)
            {
                return;
            }

            throw new ContractValidationException("Truncated JSON must be a JSON array or an object containing a 'preview' array.");
        }
    }

    public static void ValidateMarkdownTable(
        string markdown,
        int expectedMinColumns,
        int expectedMinDataRows,
        int? maxChars = null)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            throw new ContractValidationException("Markdown table cannot be empty.");
        }

        if (maxChars.HasValue && markdown.Length > maxChars.Value)
        {
            throw new ContractValidationException($"Markdown table length ({markdown.Length}) exceeds budget ({maxChars.Value}).");
        }

        var lines = markdown
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.StartsWith('|') && l.EndsWith('|'))
            .ToList();

        if (lines.Count < 2 + expectedMinDataRows)
        {
            throw new ContractValidationException($"Markdown table requires at least {2 + expectedMinDataRows} pipe rows (header + separator + data), found {lines.Count}.");
        }

        var headerCols = SplitPipeCells(lines[0]);
        if (headerCols.Length < expectedMinColumns)
        {
            throw new ContractValidationException($"Markdown table header has {headerCols.Length} columns, expected >= {expectedMinColumns}.");
        }

        var separatorCols = SplitPipeCells(lines[1]);
        if (separatorCols.Length != headerCols.Length ||
            separatorCols.Any(c => !IsValidMarkdownSeparatorCell(c)))
        {
            throw new ContractValidationException("Markdown table separator row is invalid or mismatched.");
        }

        for (var i = 2; i < lines.Count; i++)
        {
            var rowCols = SplitPipeCells(lines[i]);
            if (rowCols.Length != headerCols.Length)
            {
                throw new ContractValidationException($"Markdown data row {i - 1} has {rowCols.Length} columns, expected {headerCols.Length}.");
            }
        }
    }

    public static void ValidateTsvTable(
        string tsv,
        int expectedMinColumns,
        int expectedMinDataRows,
        int? maxChars = null)
    {
        if (string.IsNullOrWhiteSpace(tsv))
        {
            throw new ContractValidationException("TSV table cannot be empty.");
        }

        if (maxChars.HasValue && tsv.Length > maxChars.Value)
        {
            throw new ContractValidationException($"TSV table length ({tsv.Length}) exceeds budget ({maxChars.Value}).");
        }

        var lines = tsv.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 1 + expectedMinDataRows)
        {
            throw new ContractValidationException($"TSV table requires at least {1 + expectedMinDataRows} lines (header + data), found {lines.Length}.");
        }

        var headerCols = lines[0].Split('\t');
        if (headerCols.Length < expectedMinColumns)
        {
            throw new ContractValidationException($"TSV header has {headerCols.Length} columns, expected >= {expectedMinColumns}.");
        }

        for (var i = 1; i < lines.Length; i++)
        {
            var rowCols = lines[i].Split('\t');
            if (rowCols.Length != headerCols.Length)
            {
                throw new ContractValidationException($"TSV data row {i} has {rowCols.Length} columns, expected {headerCols.Length}.");
            }
        }
    }

    public static void ValidateAiReviewRecord(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("AI review record must be a JSON object.");
        }

        var status = ReadCamelOrPascalString(item, "aiReviewStatus", "AiReviewStatus");
        if (string.IsNullOrWhiteSpace(status) ||
            !AllowedAiReviewStatuses.Contains(status.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            throw new ContractValidationException($"AI review record has invalid 'aiReviewStatus': '{status}'.");
        }

        var risk = ReadCamelOrPascalString(item, "infringeRiskLevel", "InfringeRiskLevel");
        if (string.IsNullOrWhiteSpace(risk) ||
            !AllowedRiskLevels.Contains(risk.Trim().ToLowerInvariant(), StringComparer.Ordinal))
        {
            throw new ContractValidationException($"AI review record has invalid 'infringeRiskLevel': '{risk}'.");
        }

        if (!TryGetCamelOrPascal(item, "infringeReason", "InfringeReason", out var reasonEl) ||
            reasonEl.ValueKind != JsonValueKind.String)
        {
            throw new ContractValidationException("AI review record missing string 'infringeReason'.");
        }

        if (!TryGetCamelOrPascal(item, "sellingPointsJson", "SellingPointsJson", out var spEl))
        {
            throw new ContractValidationException("AI review record missing 'sellingPointsJson'.");
        }

        if (spEl.ValueKind == JsonValueKind.String)
        {
            var spRaw = spEl.GetString();
            if (string.IsNullOrWhiteSpace(spRaw))
            {
                throw new ContractValidationException("AI review record 'sellingPointsJson' string cannot be empty.");
            }
            try
            {
                using var spDoc = JsonDocument.Parse(spRaw);
                if (spDoc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    throw new ContractValidationException("AI review record 'sellingPointsJson' must parse to a JSON array.");
                }
            }
            catch (JsonException ex)
            {
                throw new ContractValidationException($"AI review record 'sellingPointsJson' is invalid JSON: {ex.Message}");
            }
        }
        else if (spEl.ValueKind != JsonValueKind.Array)
        {
            throw new ContractValidationException("AI review record 'sellingPointsJson' must be a JSON array string or array.");
        }

        if (!TryGetCamelOrPascal(item, "aiSummary", "AiSummary", out var sumEl) ||
            sumEl.ValueKind != JsonValueKind.String)
        {
            throw new ContractValidationException("AI review record missing string 'aiSummary'.");
        }

        var reviewedAt = ReadCamelOrPascalString(item, "aiReviewedAt", "AiReviewedAt");
        if (string.IsNullOrWhiteSpace(reviewedAt) ||
            !DateTimeOffset.TryParse(reviewedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
        {
            throw new ContractValidationException($"AI review record has invalid 'aiReviewedAt': '{reviewedAt}'.");
        }
    }

    public static ExpectedMarginResult ComputeExpectedMargin(
        IReadOnlyList<int> marketSalePriceCents,
        int candidateSuggestedCents,
        SupplierQuoteSpec? selectedSupplier,
        PricingAssumptionsSpec? assumptions = null)
    {
        var opts = assumptions ?? new PricingAssumptionsSpec();
        var validMarket = marketSalePriceCents
            .Where(p => p > 0)
            .OrderBy(p => p)
            .ToList();

        var median = 0;
        var avg = 0;
        if (validMarket.Count > 0)
        {
            var n = validMarket.Count;
            median = n % 2 == 1
                ? validMarket[n / 2]
                : (int)Math.Round((validMarket[n / 2 - 1] + validMarket[n / 2]) / 2.0, MidpointRounding.ToEven);
            avg = (int)Math.Round(validMarket.Average(), MidpointRounding.ToEven);
        }

        var recommended = median > 0 ? median : Math.Max(0, candidateSuggestedCents);
        var appliedRetail = opts.TargetRetailCents > 0 ? opts.TargetRetailCents : recommended;

        var unitPrice = selectedSupplier is not null ? Math.Max(0, selectedSupplier.UnitPriceCents) : 0;
        var supplierShipping = selectedSupplier is not null ? Math.Max(0, selectedSupplier.ShippingFeeCents) : 0;
        var fulfillmentShipping = Math.Max(0, opts.FulfillmentShippingCents);

        var commissionRate = Math.Clamp(opts.PlatformCommissionRate, 0, 0.9);
        var returnRate = Math.Clamp(opts.ReturnLossRate, 0, 0.9);
        var adRate = Math.Clamp(opts.AdRate, 0, 0.9);
        var targetMargin = Math.Clamp(opts.TargetMarginRate, 0, 0.9);

        var platformFee = (int)Math.Round(appliedRetail * commissionRate, MidpointRounding.ToEven);
        var returnLoss = (int)Math.Round(appliedRetail * returnRate, MidpointRounding.ToEven);
        var adCost = (int)Math.Round(appliedRetail * adRate, MidpointRounding.ToEven);

        var totalCost = unitPrice + supplierShipping + fulfillmentShipping + platformFee + returnLoss + adCost;
        var grossProfit = appliedRetail - totalCost;
        var grossMargin = appliedRetail > 0 ? Math.Round((double)grossProfit / appliedRetail, 4, MidpointRounding.ToEven) : 0d;

        var maxRateBudget = Math.Max(0, 1.0 - targetMargin - commissionRate - returnRate - adRate);
        var maxPurchase = Math.Max(
            0,
            appliedRetail > 0
                ? (int)Math.Floor(appliedRetail * maxRateBudget) - fulfillmentShipping - supplierShipping
                : 0);

        var meetsTarget = appliedRetail > 0 && selectedSupplier is not null && grossMargin >= targetMargin;

        return new ExpectedMarginResult(
            median,
            avg,
            recommended,
            appliedRetail,
            unitPrice,
            supplierShipping,
            fulfillmentShipping,
            platformFee,
            returnLoss,
            adCost,
            totalCost,
            grossProfit,
            grossMargin,
            maxPurchase,
            meetsTarget);
    }

    public static void ValidateGrossMarginInvariant(
        JsonElement actual,
        IReadOnlyList<int> marketSalePriceCents,
        int candidateSuggestedCents,
        SupplierQuoteSpec? selectedSupplier,
        PricingAssumptionsSpec? assumptions = null)
    {
        var expected = ComputeExpectedMargin(marketSalePriceCents, candidateSuggestedCents, selectedSupplier, assumptions);

        AssertIntField(actual, "appliedRetailCents", expected.AppliedRetailCents);
        AssertIntField(actual, "totalCostCents", expected.TotalCostCents);
        AssertIntField(actual, "grossProfitCents", expected.GrossProfitCents);
        AssertIntField(actual, "maxAcceptablePurchaseCents", expected.MaxAcceptablePurchaseCents);

        if (!TryGetCamelOrPascal(actual, "grossMarginRate", "GrossMarginRate", out var marginEl) ||
            marginEl.ValueKind != JsonValueKind.Number)
        {
            throw new ContractValidationException("Missing numeric 'grossMarginRate'.");
        }

        var actualMargin = marginEl.GetDouble();
        if (Math.Abs(actualMargin - expected.GrossMarginRate) > 1e-6)
        {
            throw new ContractValidationException($"grossMarginRate mismatch: expected {expected.GrossMarginRate:F4}, got {actualMargin:F4}.");
        }

        if (!TryGetCamelOrPascal(actual, "meetsTargetMargin", "MeetsTargetMargin", out var meetsEl) ||
            meetsEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new ContractValidationException("Missing boolean 'meetsTargetMargin'.");
        }

        if (meetsEl.GetBoolean() != expected.MeetsTargetMargin)
        {
            throw new ContractValidationException($"meetsTargetMargin mismatch: expected {expected.MeetsTargetMargin}, got {meetsEl.GetBoolean()}.");
        }
    }

    public static int NormalizeMaxResultChars(int? configured) =>
        configured is > 0 ? configured.Value : 16000;

    public static void ValidateQueryResultPayload(JsonElement data, string expectedFormat = "json")
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("query_result payload must be a JSON object.");
        }

        var resultRef = ReadCamelOrPascalString(data, "resultRef", "ResultRef");
        if (string.IsNullOrWhiteSpace(resultRef) || !resultRef.StartsWith("res_", StringComparison.Ordinal))
        {
            throw new ContractValidationException("query_result payload missing valid 'resultRef'.");
        }

        var totalItems = AssertNonNegativeInt(data, "totalItems");
        var totalMatched = AssertNonNegativeInt(data, "totalMatched");
        if (totalMatched > totalItems)
        {
            throw new ContractValidationException($"query_result.totalMatched ({totalMatched}) cannot exceed totalItems ({totalItems}).");
        }
        var offset = AssertNonNegativeInt(data, "offset");
        var limit = AssertNonNegativeInt(data, "limit");
        if (limit <= 0)
        {
            throw new ContractValidationException("query_result.limit must be >= 1.");
        }

        var hasMore = AssertBoolField(data, "hasMore");
        var truncatedAtBoundary = TryGetCamelOrPascal(data, "truncatedAtArrayBoundary", "TruncatedAtArrayBoundary", out var truncEl) &&
                                  truncEl.ValueKind == JsonValueKind.True;

        var normExpected = expectedFormat.Equals("md", StringComparison.OrdinalIgnoreCase)
            ? "markdown"
            : expectedFormat.ToLowerInvariant();
        var actualFormat = ReadCamelOrPascalString(data, "format", "Format")?.ToLowerInvariant();
        if (!string.Equals(actualFormat, normExpected, StringComparison.Ordinal))
        {
            throw new ContractValidationException($"query_result.format mismatch: expected '{normExpected}', got '{actualFormat}'.");
        }

        if (normExpected == "json")
        {
            if (!TryGetCamelOrPascal(data, "items", "Items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
            {
                throw new ContractValidationException("query_result json payload missing 'items' array.");
            }

            var count = itemsEl.GetArrayLength();
            if (count > limit)
            {
                throw new ContractValidationException($"query_result items count ({count}) exceeds limit ({limit}).");
            }

            if (offset >= totalMatched)
            {
                if (count != 0 || hasMore)
                {
                    throw new ContractValidationException("query_result with offset >= totalMatched must have 0 items and hasMore=false.");
                }
            }
            else if (truncatedAtBoundary)
            {
                if (count >= totalMatched - offset || !hasMore)
                {
                    throw new ContractValidationException("query_result truncatedAtArrayBoundary=true requires count < remaining and hasMore=true.");
                }
            }
            else
            {
                var expectedCount = Math.Min(limit, totalMatched - offset);
                var expectedHasMore = offset + count < totalMatched;
                if (count != expectedCount || hasMore != expectedHasMore)
                {
                    throw new ContractValidationException($"query_result pagination mismatch: count={count} (expected {expectedCount}), hasMore={hasMore} (expected {expectedHasMore}).");
                }
            }

            foreach (var item in itemsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.EnumerateObject().Any())
                {
                    throw new ContractValidationException("query_result json items[] elements must be non-empty JSON objects.");
                }
            }
        }
        else
        {
            if (!TryGetCamelOrPascal(data, "columns", "Columns", out var colsEl) || colsEl.ValueKind != JsonValueKind.Array)
            {
                throw new ContractValidationException("query_result tabular payload missing 'columns' array.");
            }
            if (!TryGetCamelOrPascal(data, "table", "Table", out var tableEl) || tableEl.ValueKind != JsonValueKind.String)
            {
                throw new ContractValidationException("query_result tabular payload missing string 'table'.");
            }

            var tableText = tableEl.GetString() ?? string.Empty;
            if (totalMatched > 0 && offset < totalMatched && colsEl.GetArrayLength() > 0 &&
                tableText != "_（无匹配结果）_" && !string.IsNullOrEmpty(tableText))
            {
                if (normExpected == "markdown")
                {
                    ValidateMarkdownTable(tableText, expectedMinColumns: 1, expectedMinDataRows: 1);
                }
                else
                {
                    ValidateTsvTable(tableText, expectedMinColumns: 1, expectedMinDataRows: 1);
                }
            }
        }
    }

    public static void ValidateCandidatePoolPayload(JsonElement data, string expectedFormat = "markdown")
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("CandidatePool payload must be a JSON object.");
        }

        var totalMatched = AssertNonNegativeInt(data, "totalMatched");
        var offset = AssertNonNegativeInt(data, "offset");
        var limit = AssertNonNegativeInt(data, "limit");
        if (limit <= 0)
        {
            throw new ContractValidationException("CandidatePool.limit must be >= 1.");
        }
        var hasMore = AssertBoolField(data, "hasMore");

        var normExpected = expectedFormat.Equals("md", StringComparison.OrdinalIgnoreCase)
            ? "markdown"
            : expectedFormat.ToLowerInvariant();
        var actualFormat = ReadCamelOrPascalString(data, "format", "Format")?.ToLowerInvariant();
        if (!string.Equals(actualFormat, normExpected, StringComparison.Ordinal))
        {
            throw new ContractValidationException($"CandidatePool.format mismatch: expected '{normExpected}', got '{actualFormat}'.");
        }

        if (!TryGetCamelOrPascal(data, "summary", "Summary", out var summary) || summary.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("CandidatePool payload missing 'summary' object.");
        }

        var withSupplier = AssertNonNegativeInt(summary, "withSupplierCount");
        var meetsMargin = AssertNonNegativeInt(summary, "meetsMarginCount");
        if (withSupplier > totalMatched)
        {
            throw new ContractValidationException($"CandidatePool.summary.withSupplierCount ({withSupplier}) cannot exceed totalMatched ({totalMatched}).");
        }
        if (meetsMargin > withSupplier)
        {
            throw new ContractValidationException($"CandidatePool.summary.meetsMarginCount ({meetsMargin}) cannot exceed withSupplierCount ({withSupplier}).");
        }
        if (!TryGetCamelOrPascal(summary, "avgMarginRate", "AvgMarginRate", out var avgEl) ||
            avgEl.ValueKind != JsonValueKind.Number ||
            double.IsNaN(avgEl.GetDouble()) ||
            double.IsInfinity(avgEl.GetDouble()))
        {
            throw new ContractValidationException("CandidatePool.summary missing finite numeric 'avgMarginRate'.");
        }
        if (!TryGetCamelOrPascal(summary, "statusCounts", "StatusCounts", out var scEl) || scEl.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("CandidatePool.summary missing object 'statusCounts'.");
        }

        if (normExpected == "json")
        {
            if (!TryGetCamelOrPascal(data, "items", "Items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
            {
                throw new ContractValidationException("CandidatePool json payload missing 'items' array.");
            }

            var count = itemsEl.GetArrayLength();
            if (count > limit)
            {
                throw new ContractValidationException($"CandidatePool items count ({count}) exceeds limit ({limit}).");
            }
            if (offset >= totalMatched)
            {
                if (count != 0 || hasMore)
                {
                    throw new ContractValidationException("CandidatePool with offset >= totalMatched must have 0 items and hasMore=false.");
                }
            }
            else
            {
                var expectedCount = Math.Min(limit, totalMatched - offset);
                var expectedHasMore = offset + count < totalMatched;
                if (count != expectedCount || hasMore != expectedHasMore)
                {
                    throw new ContractValidationException($"CandidatePool pagination mismatch: count={count} (expected {expectedCount}), hasMore={hasMore} (expected {expectedHasMore}).");
                }
            }

            foreach (var item in itemsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new ContractValidationException("CandidatePool items[] element must be a JSON object.");
                }
                if (!TryGetCamelOrPascal(item, "id", "Id", out var idEl) ||
                    idEl.ValueKind != JsonValueKind.Number ||
                    !idEl.TryGetInt64(out var idVal) ||
                    idVal <= 0)
                {
                    throw new ContractValidationException("CandidatePool items[] element missing positive integer 'id'.");
                }
                if (string.IsNullOrWhiteSpace(ReadCamelOrPascalString(item, "taskId", "TaskId")))
                {
                    throw new ContractValidationException("CandidatePool items[] element missing non-empty 'taskId'.");
                }
                if (string.IsNullOrWhiteSpace(ReadCamelOrPascalString(item, "title", "Title")))
                {
                    throw new ContractValidationException("CandidatePool items[] element missing non-empty 'title'.");
                }
                if (string.IsNullOrWhiteSpace(ReadCamelOrPascalString(item, "status", "Status")))
                {
                    throw new ContractValidationException("CandidatePool items[] element missing non-empty 'status'.");
                }
                AssertNonNegativeInt(item, "bestRank");
            }
        }
        else
        {
            if (!TryGetCamelOrPascal(data, "table", "Table", out var tableEl) || tableEl.ValueKind != JsonValueKind.String)
            {
                throw new ContractValidationException("CandidatePool tabular payload missing string 'table'.");
            }
            var tableText = tableEl.GetString() ?? string.Empty;
            if (totalMatched > 0 && offset < totalMatched)
            {
                if (string.IsNullOrWhiteSpace(tableText) || tableText == "_（无匹配结果）_")
                {
                    throw new ContractValidationException("CandidatePool tabular payload must not be empty when totalMatched > offset.");
                }
                if (normExpected == "markdown")
                {
                    ValidateMarkdownTable(tableText, expectedMinColumns: 10, expectedMinDataRows: 1);
                }
                else
                {
                    ValidateTsvTable(tableText, expectedMinColumns: 10, expectedMinDataRows: 1);
                }
            }
        }
    }

    public static void ValidateBatchSourcingPayload(JsonElement data, string expectedFormat = "markdown")
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("BatchSourcing payload must be a JSON object.");
        }

        var normExpected = expectedFormat.Equals("md", StringComparison.OrdinalIgnoreCase)
            ? "markdown"
            : expectedFormat.ToLowerInvariant();
        var actualFormat = ReadCamelOrPascalString(data, "format", "Format")?.ToLowerInvariant();
        if (!string.Equals(actualFormat, normExpected, StringComparison.Ordinal))
        {
            throw new ContractValidationException($"BatchSourcing.format mismatch: expected '{normExpected}', got '{actualFormat}'.");
        }

        if (!TryGetCamelOrPascal(data, "summary", "Summary", out var summary) || summary.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("BatchSourcing payload missing 'summary' object.");
        }

        var totalProcessed = AssertNonNegativeInt(summary, "totalProcessed");
        var sourced = AssertNonNegativeInt(summary, "sourcedFrom1688");
        var reused = AssertNonNegativeInt(summary, "reusedExisting");
        var failed = AssertNonNegativeInt(summary, "failedCount");
        var meetsTarget = AssertNonNegativeInt(summary, "meetsTargetCount");
        if (sourced + reused + failed != totalProcessed)
        {
            throw new ContractValidationException($"BatchSourcing.summary count mismatch: sourced({sourced}) + reused({reused}) + failed({failed}) != totalProcessed({totalProcessed}).");
        }
        if (meetsTarget > totalProcessed)
        {
            throw new ContractValidationException($"BatchSourcing.summary.meetsTargetCount ({meetsTarget}) cannot exceed totalProcessed ({totalProcessed}).");
        }
        if (!TryGetCamelOrPascal(summary, "errors", "Errors", out var errorsEl) || errorsEl.ValueKind != JsonValueKind.Array)
        {
            throw new ContractValidationException("BatchSourcing.summary missing 'errors' array.");
        }
        if (errorsEl.GetArrayLength() != failed)
        {
            throw new ContractValidationException($"BatchSourcing.summary.errors length ({errorsEl.GetArrayLength()}) must equal failedCount ({failed}).");
        }

        if (normExpected == "json")
        {
            if (!TryGetCamelOrPascal(data, "items", "Items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
            {
                throw new ContractValidationException("BatchSourcing json payload missing 'items' array.");
            }
            if (itemsEl.GetArrayLength() != totalProcessed)
            {
                throw new ContractValidationException($"BatchSourcing items length ({itemsEl.GetArrayLength()}) must equal totalProcessed ({totalProcessed}).");
            }
            foreach (var item in itemsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new ContractValidationException("BatchSourcing items[] element must be a JSON object.");
                }
                if (!TryGetCamelOrPascal(item, "candidateId", "CandidateId", out var cidEl) ||
                    cidEl.ValueKind != JsonValueKind.Number ||
                    !cidEl.TryGetInt64(out var cidVal) ||
                    cidVal <= 0)
                {
                    throw new ContractValidationException("BatchSourcing items[] element missing positive integer 'candidateId'.");
                }
                if (string.IsNullOrWhiteSpace(ReadCamelOrPascalString(item, "title", "Title")))
                {
                    throw new ContractValidationException("BatchSourcing items[] element missing non-empty 'title'.");
                }
                if ((!TryGetCamelOrPascal(item, "meetsTarget", "MeetsTarget", out var mtEl) &&
                     !TryGetCamelOrPascal(item, "meetsTargetMargin", "MeetsTargetMargin", out mtEl)) ||
                    mtEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw new ContractValidationException("BatchSourcing items[] element missing boolean 'meetsTarget'/'meetsTargetMargin'.");
                }
                if ((!TryGetCamelOrPascal(item, "retailCents", "RetailCents", out var rcEl) &&
                     !TryGetCamelOrPascal(item, "appliedRetailCents", "AppliedRetailCents", out rcEl)) ||
                    rcEl.ValueKind != JsonValueKind.Number ||
                    !rcEl.TryGetInt32(out var rcVal) ||
                    rcVal < 0)
                {
                    throw new ContractValidationException("BatchSourcing items[] element missing non-negative integer 'retailCents'/'appliedRetailCents'.");
                }
            }
        }
        else
        {
            if (!TryGetCamelOrPascal(data, "table", "Table", out var tableEl) || tableEl.ValueKind != JsonValueKind.String)
            {
                throw new ContractValidationException("BatchSourcing tabular payload missing string 'table'.");
            }
            var tableText = tableEl.GetString() ?? string.Empty;
            if (totalProcessed > 0)
            {
                if (string.IsNullOrWhiteSpace(tableText) || tableText == "_（无匹配结果）_")
                {
                    throw new ContractValidationException("BatchSourcing tabular payload must not be empty when totalProcessed > 0.");
                }
                if (normExpected == "markdown")
                {
                    ValidateMarkdownTable(tableText, expectedMinColumns: 7, expectedMinDataRows: 1);
                }
                else
                {
                    ValidateTsvTable(tableText, expectedMinColumns: 7, expectedMinDataRows: 1);
                }
            }
        }
    }

    public static void ValidateBatchAiReviewPayload(JsonElement data, string expectedFormat = "markdown")
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("BatchAiReview payload must be a JSON object.");
        }

        var normExpected = expectedFormat.Equals("md", StringComparison.OrdinalIgnoreCase)
            ? "markdown"
            : expectedFormat.ToLowerInvariant();
        var actualFormat = ReadCamelOrPascalString(data, "format", "Format")?.ToLowerInvariant();
        if (!string.Equals(actualFormat, normExpected, StringComparison.Ordinal))
        {
            throw new ContractValidationException($"BatchAiReview.format mismatch: expected '{normExpected}', got '{actualFormat}'.");
        }

        if (!TryGetCamelOrPascal(data, "summary", "Summary", out var summary) || summary.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("BatchAiReview payload missing 'summary' object.");
        }

        var totalProcessed = AssertNonNegativeInt(summary, "totalProcessed");
        var reviewedCount = AssertNonNegativeInt(summary, "reviewedCount");
        var passedCount = AssertNonNegativeInt(summary, "passedCount");
        var flaggedCount = AssertNonNegativeInt(summary, "flaggedCount");
        var rejectedCount = AssertNonNegativeInt(summary, "rejectedCount");
        var failedCount = AssertNonNegativeInt(summary, "failedCount");
        var batchesTotal = AssertNonNegativeInt(summary, "batchesTotal");
        var batchesSucceeded = AssertNonNegativeInt(summary, "batchesSucceeded");
        var batchesFailed = AssertNonNegativeInt(summary, "batchesFailed");
        AssertBoolField(summary, "offline");

        if (!TryGetCamelOrPascal(summary, "errors", "Errors", out var errorsEl) || errorsEl.ValueKind != JsonValueKind.Array)
        {
            throw new ContractValidationException("BatchAiReview.summary missing 'errors' array.");
        }
        if (reviewedCount + failedCount != totalProcessed)
        {
            throw new ContractValidationException($"BatchAiReview.summary count mismatch: reviewedCount({reviewedCount}) + failedCount({failedCount}) != totalProcessed({totalProcessed}).");
        }
        if (passedCount + flaggedCount + rejectedCount != reviewedCount)
        {
            throw new ContractValidationException($"BatchAiReview.summary count mismatch: passed({passedCount}) + flagged({flaggedCount}) + rejected({rejectedCount}) != reviewedCount({reviewedCount}).");
        }
        if (batchesSucceeded + batchesFailed != batchesTotal)
        {
            throw new ContractValidationException($"BatchAiReview.summary batch mismatch: batchesSucceeded({batchesSucceeded}) + batchesFailed({batchesFailed}) != batchesTotal({batchesTotal}).");
        }
        if (totalProcessed > 0 && batchesTotal < 1)
        {
            throw new ContractValidationException("BatchAiReview.summary.batchesTotal must be >= 1 when totalProcessed > 0.");
        }
        if (batchesFailed > 0 && errorsEl.GetArrayLength() < 1)
        {
            throw new ContractValidationException("BatchAiReview.summary.errors must be non-empty when batchesFailed > 0.");
        }

        if (normExpected == "json")
        {
            if (!TryGetCamelOrPascal(data, "items", "Items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
            {
                throw new ContractValidationException("BatchAiReview json payload missing 'items' array.");
            }
            if (itemsEl.GetArrayLength() != totalProcessed)
            {
                throw new ContractValidationException($"BatchAiReview items length ({itemsEl.GetArrayLength()}) must equal totalProcessed ({totalProcessed}).");
            }

            foreach (var item in itemsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new ContractValidationException("BatchAiReview items[] element must be a JSON object.");
                }
                if (!TryGetCamelOrPascal(item, "candidateId", "CandidateId", out var cidEl) ||
                    cidEl.ValueKind != JsonValueKind.Number ||
                    !cidEl.TryGetInt64(out var cidVal) ||
                    cidVal <= 0)
                {
                    throw new ContractValidationException("BatchAiReview items[] element missing positive integer 'candidateId'.");
                }
                if (string.IsNullOrWhiteSpace(ReadCamelOrPascalString(item, "title", "Title")))
                {
                    throw new ContractValidationException("BatchAiReview items[] element missing non-empty 'title'.");
                }

                var status = ReadCamelOrPascalString(item, "aiReviewStatus", "AiReviewStatus");
                if (string.IsNullOrWhiteSpace(status) ||
                    !AllowedBatchAiReviewItemStatuses.Contains(status.Trim(), StringComparer.OrdinalIgnoreCase))
                {
                    throw new ContractValidationException($"BatchAiReview items[] element has invalid 'aiReviewStatus': '{status}'.");
                }

                if (!string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase))
                {
                    var risk = ReadCamelOrPascalString(item, "infringeRiskLevel", "InfringeRiskLevel");
                    if (string.IsNullOrWhiteSpace(risk) ||
                        !AllowedRiskLevels.Contains(risk.Trim().ToLowerInvariant(), StringComparer.Ordinal))
                    {
                        throw new ContractValidationException($"BatchAiReview items[] element has invalid 'infringeRiskLevel': '{risk}'.");
                    }
                    if (!TryGetCamelOrPascal(item, "infringeReason", "InfringeReason", out var reasonEl) ||
                        reasonEl.ValueKind != JsonValueKind.String)
                    {
                        throw new ContractValidationException("BatchAiReview items[] element missing string 'infringeReason'.");
                    }
                    if (!TryGetCamelOrPascal(item, "sellingPoints", "SellingPoints", out var spEl) ||
                        spEl.ValueKind != JsonValueKind.Array ||
                        spEl.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String))
                    {
                        throw new ContractValidationException("BatchAiReview items[] element missing string[] 'sellingPoints'.");
                    }
                    if (!TryGetCamelOrPascal(item, "aiSummary", "AiSummary", out var sumEl) ||
                        sumEl.ValueKind != JsonValueKind.String)
                    {
                        throw new ContractValidationException("BatchAiReview items[] element missing string 'aiSummary'.");
                    }
                }
            }
        }
        else
        {
            if (!TryGetCamelOrPascal(data, "table", "Table", out var tableEl) || tableEl.ValueKind != JsonValueKind.String)
            {
                throw new ContractValidationException("BatchAiReview tabular payload missing string 'table'.");
            }
            var tableText = tableEl.GetString() ?? string.Empty;
            if (totalProcessed > 0)
            {
                if (string.IsNullOrWhiteSpace(tableText) || tableText == "_（无匹配结果）_")
                {
                    throw new ContractValidationException("BatchAiReview tabular payload must not be empty when totalProcessed > 0.");
                }
                if (normExpected == "markdown")
                {
                    ValidateMarkdownTable(tableText, expectedMinColumns: 6, expectedMinDataRows: 1);
                }
                else
                {
                    ValidateTsvTable(tableText, expectedMinColumns: 6, expectedMinDataRows: 1);
                }
            }
        }
    }

    public static void ValidateAgentRunResult(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("AgentRunResult must be a JSON object.");
        }

        if (string.IsNullOrWhiteSpace(ReadCamelOrPascalString(data, "agentKey", "AgentKey")))
        {
            throw new ContractValidationException("AgentRunResult missing 'agentKey'.");
        }
        if (string.IsNullOrWhiteSpace(ReadCamelOrPascalString(data, "conversationId", "ConversationId")))
        {
            throw new ContractValidationException("AgentRunResult missing 'conversationId'.");
        }
        var mode = ReadCamelOrPascalString(data, "mode", "Mode");
        if (mode is not ("live" or "offline"))
        {
            throw new ContractValidationException($"AgentRunResult has unexpected mode '{mode}'.");
        }
        var status = ReadCamelOrPascalString(data, "status", "Status");
        if (status is not ("completed" or "max_steps" or "failed"))
        {
            throw new ContractValidationException($"AgentRunResult has unexpected status '{status}'.");
        }
        if (!TryGetCamelOrPascal(data, "output", "Output", out var outEl) || outEl.ValueKind != JsonValueKind.String)
        {
            throw new ContractValidationException("AgentRunResult missing string 'output'.");
        }
        if (string.Equals(status, "completed", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(outEl.GetString()))
        {
            throw new ContractValidationException("AgentRunResult with status='completed' must have non-empty 'output'.");
        }
        if (!TryGetCamelOrPascal(data, "trace", "Trace", out var traceEl) || traceEl.ValueKind != JsonValueKind.Array)
        {
            throw new ContractValidationException("AgentRunResult missing array 'trace'.");
        }
        if (!TryGetCamelOrPascal(data, "pendingApprovalIds", "PendingApprovalIds", out var pendingEl) || pendingEl.ValueKind != JsonValueKind.Array)
        {
            throw new ContractValidationException("AgentRunResult missing array 'pendingApprovalIds'.");
        }
        AssertNonNegativeInt(data, "assembledTools");
        AssertNonNegativeInt(data, "elapsedMs");
    }

    public static IReadOnlyList<SseEventFrame> ParseSseEvents(string rawSse)
    {
        ArgumentNullException.ThrowIfNull(rawSse);
        var events = new List<SseEventFrame>();
        var currentEvent = "message";
        var dataLines = new StringBuilder();

        void Flush()
        {
            if (dataLines.Length == 0)
            {
                currentEvent = "message";
                return;
            }
            var dataText = dataLines.ToString();
            JsonElement? parsed = null;
            try
            {
                using var doc = JsonDocument.Parse(dataText);
                parsed = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                parsed = null;
            }
            events.Add(new SseEventFrame(currentEvent, dataText, parsed));
            currentEvent = "message";
            dataLines.Clear();
        }

        foreach (var rawLine in rawSse.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0)
            {
                Flush();
                continue;
            }
            if (line.StartsWith(':'))
            {
                continue;
            }
            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                currentEvent = line[6..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var piece = line[5..].TrimStart();
                if (dataLines.Length > 0)
                {
                    dataLines.Append('\n');
                }
                dataLines.Append(piece);
            }
        }
        Flush();
        return events;
    }

    public static void ValidateMcpToolDescriptor(
        McpToolDescriptor tool,
        string expectedRisk,
        IEnumerable<string>? requiredInputProps = null,
        IEnumerable<string>? expectedSchemaProps = null)
    {
        ArgumentNullException.ThrowIfNull(tool);
        if (!string.Equals(tool.XRisk, expectedRisk, StringComparison.Ordinal))
        {
            throw new ContractValidationException($"Tool '{tool.Name}' expected x-risk '{expectedRisk}', got '{tool.XRisk}'.");
        }

        if (tool.InputSchema is not { ValueKind: JsonValueKind.Object } schema)
        {
            throw new ContractValidationException($"Tool '{tool.Name}' is missing object inputSchema.");
        }

        if (!schema.TryGetProperty("type", out var typeEl) ||
            !string.Equals(typeEl.GetString(), "object", StringComparison.Ordinal))
        {
            throw new ContractValidationException($"Tool '{tool.Name}' inputSchema.type must be 'object'.");
        }

        if (!schema.TryGetProperty("properties", out var propsEl) || propsEl.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException($"Tool '{tool.Name}' inputSchema.properties must be an object.");
        }

        if (expectedSchemaProps is not null)
        {
            foreach (var prop in expectedSchemaProps)
            {
                if (!propsEl.TryGetProperty(prop, out _))
                {
                    throw new ContractValidationException($"Tool '{tool.Name}' inputSchema.properties missing '{prop}'.");
                }
            }
        }

        if (requiredInputProps is not null)
        {
            var reqSet = new HashSet<string>(StringComparer.Ordinal);
            if (schema.TryGetProperty("required", out var reqEl) && reqEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in reqEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                    {
                        reqSet.Add(s);
                    }
                }
            }

            foreach (var req in requiredInputProps)
            {
                if (!reqSet.Contains(req))
                {
                    throw new ContractValidationException($"Tool '{tool.Name}' inputSchema.required missing '{req}'.");
                }
            }
        }
    }

    public static void ValidateCompassProductRankData(
        JsonElement data,
        int maxTopLimit,
        bool requireNonEmptyTop = false)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("Compass product rank data must be a JSON object.");
        }

        AssertNonNegativeInt(data, "total");
        var topLimit = AssertNonNegativeInt(data, "topLimit");
        if (topLimit <= 0)
        {
            throw new ContractValidationException("Compass topLimit must be >= 1.");
        }
        AssertBoolField(data, "truncated");
        AssertNonNegativeInt(data, "capturedRows");

        if (!data.TryGetProperty("rankType", out var rtEl) || rtEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(rtEl.GetString()))
        {
            throw new ContractValidationException("Compass data missing non-empty 'rankType'.");
        }

        if (!data.TryGetProperty("top", out var topEl) || topEl.ValueKind != JsonValueKind.Array)
        {
            throw new ContractValidationException("Compass data missing 'top' array.");
        }

        var count = topEl.GetArrayLength();
        if (count > maxTopLimit)
        {
            throw new ContractValidationException($"Compass top count ({count}) exceeds maxTopLimit ({maxTopLimit}).");
        }
        if (requireNonEmptyTop && count == 0)
        {
            throw new ContractValidationException("Compass top array is unexpectedly empty.");
        }

        var expectedRank = 1;
        foreach (var item in topEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw new ContractValidationException("Compass top item must be an object.");
            }
            if (!item.TryGetProperty("rank", out var rankEl) || !rankEl.TryGetInt32(out var rank) || rank != expectedRank)
            {
                throw new ContractValidationException($"Compass item rank mismatch: expected {expectedRank}.");
            }
            expectedRank++;

            if (!item.TryGetProperty("productId", out var pidEl) || pidEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(pidEl.GetString()))
            {
                throw new ContractValidationException("Compass item missing non-empty 'productId'.");
            }
            if (!item.TryGetProperty("title", out var titleEl) || titleEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(titleEl.GetString()))
            {
                throw new ContractValidationException("Compass item missing non-empty 'title'.");
            }
            if (!item.TryGetProperty("priceMinCents", out var pMinEl))
            {
                throw new ContractValidationException("Compass item missing 'priceMinCents'.");
            }
            if (pMinEl.ValueKind != JsonValueKind.Null && (pMinEl.ValueKind != JsonValueKind.Number || pMinEl.GetInt32() < 0))
            {
                throw new ContractValidationException("Compass item missing non-negative 'priceMinCents'.");
            }
        }
    }

    public static void ValidateOffer1688DetailData(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("1688 get_offer data must be a JSON object.");
        }

        if (!data.TryGetProperty("offerId", out var oidEl) || oidEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(oidEl.GetString()))
        {
            throw new ContractValidationException("1688 get_offer missing non-empty 'offerId'.");
        }
        if (!data.TryGetProperty("title", out var titleEl) || titleEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(titleEl.GetString()))
        {
            throw new ContractValidationException("1688 get_offer missing non-empty 'title'.");
        }
        if (!data.TryGetProperty("mainImages", out var mainEl) || mainEl.ValueKind != JsonValueKind.Array)
        {
            throw new ContractValidationException("1688 get_offer missing 'mainImages' array.");
        }
        if (!data.TryGetProperty("detailImages", out var detailEl) || detailEl.ValueKind != JsonValueKind.Array)
        {
            throw new ContractValidationException("1688 get_offer missing 'detailImages' array.");
        }
        if (!data.TryGetProperty("description", out _))
        {
            throw new ContractValidationException("1688 get_offer missing 'description' property.");
        }
        if (!data.TryGetProperty("videoUrl", out _))
        {
            throw new ContractValidationException("1688 get_offer missing 'videoUrl' property.");
        }
        if (!data.TryGetProperty("moq", out var moqEl))
        {
            throw new ContractValidationException("1688 get_offer missing 'moq' property.");
        }
        if (moqEl.ValueKind != JsonValueKind.Null &&
            (moqEl.ValueKind != JsonValueKind.Number || !moqEl.TryGetInt32(out var moqVal) || moqVal < 1))
        {
            throw new ContractValidationException("1688 get_offer 'moq' must be null or integer >= 1.");
        }
        if (!data.TryGetProperty("freight", out _))
        {
            throw new ContractValidationException("1688 get_offer missing 'freight' property.");
        }
        if (!data.TryGetProperty("location", out var locEl) || locEl.ValueKind != JsonValueKind.Object ||
            !locEl.TryGetProperty("province", out _) || !locEl.TryGetProperty("city", out _))
        {
            throw new ContractValidationException("1688 get_offer missing 'location.{province,city}'.");
        }
        if (!data.TryGetProperty("supplier", out var supEl) || supEl.ValueKind != JsonValueKind.Object ||
            !supEl.TryGetProperty("name", out _) || !supEl.TryGetProperty("shopUrl", out _) ||
            !supEl.TryGetProperty("tags", out var supTags) || supTags.ValueKind != JsonValueKind.Array)
        {
            throw new ContractValidationException("1688 get_offer missing 'supplier.{name,shopUrl,tags[]}'.");
        }
        if (!data.TryGetProperty("sku", out _))
        {
            throw new ContractValidationException("1688 get_offer missing 'sku' property.");
        }
        if (!data.TryGetProperty("skus", out var skusEl) || skusEl.ValueKind != JsonValueKind.Array)
        {
            throw new ContractValidationException("1688 get_offer missing 'skus' array.");
        }
        foreach (var skuItem in skusEl.EnumerateArray())
        {
            if (skuItem.ValueKind != JsonValueKind.Object ||
                !skuItem.TryGetProperty("skuId", out _) ||
                !skuItem.TryGetProperty("specText", out _) ||
                !skuItem.TryGetProperty("price", out _) ||
                !skuItem.TryGetProperty("stock", out _) ||
                !skuItem.TryGetProperty("imageUrl", out _))
            {
                throw new ContractValidationException("1688 get_offer skus[] item missing required skuId/specText/price/stock/imageUrl fields.");
            }
        }
    }

    public static void ValidateWeChatDraftSaveData(JsonElement data, bool expectListed = false)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("WeChat draft/publish data must be a JSON object.");
        }

        if (!data.TryGetProperty("productId", out var pidEl) || pidEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(pidEl.GetString()))
        {
            throw new ContractValidationException("WeChat draft/publish missing non-empty 'productId'.");
        }
        var action = data.TryGetProperty("action", out var actEl) ? actEl.GetString() : null;
        if (action is not ("created" or "updated"))
        {
            throw new ContractValidationException($"WeChat draft/publish unexpected action '{action}'.");
        }
        if (!data.TryGetProperty("listed", out var listedEl) || listedEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            listedEl.GetBoolean() != expectListed)
        {
            throw new ContractValidationException($"WeChat draft/publish expected listed={expectListed}.");
        }
        if (!data.TryGetProperty("draft", out var draftEl) || draftEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            draftEl.GetBoolean() != !expectListed)
        {
            throw new ContractValidationException($"WeChat draft/publish expected draft={!expectListed}.");
        }
    }

    public static void ValidateWeChatProductDetailData(JsonElement data, bool expectHasDraft = true)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("WeChat product detail data must be a JSON object.");
        }

        if (!data.TryGetProperty("productId", out var pidEl) || pidEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(pidEl.GetString()))
        {
            throw new ContractValidationException("WeChat product detail missing non-empty 'productId'.");
        }
        if (!data.TryGetProperty("title", out var titleEl) || titleEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(titleEl.GetString()))
        {
            throw new ContractValidationException("WeChat product detail missing non-empty 'title'.");
        }
        if (!data.TryGetProperty("headImgs", out var imgsEl) || imgsEl.ValueKind != JsonValueKind.Array)
        {
            throw new ContractValidationException("WeChat product detail missing 'headImgs' array.");
        }
        if (!data.TryGetProperty("skus", out var skusEl) || skusEl.ValueKind != JsonValueKind.Array)
        {
            throw new ContractValidationException("WeChat product detail missing 'skus' array.");
        }
        if (!data.TryGetProperty("online", out var onlineEl) || onlineEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new ContractValidationException("WeChat product detail missing boolean 'online'.");
        }
        if (!data.TryGetProperty("hasDraft", out var hdEl) || hdEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            hdEl.GetBoolean() != expectHasDraft)
        {
            throw new ContractValidationException($"WeChat product detail expected hasDraft={expectHasDraft}.");
        }
    }

    public static string ComputeAppIdHint(string appId)
    {
        if (string.IsNullOrEmpty(appId))
        {
            return string.Empty;
        }

        return appId.Length <= 8
            ? "****"
            : $"{appId[..4]}****{appId[^4..]}";
    }

    public static void ValidateStoreView(JsonElement store, string? forbidPlainSecret = null)
    {
        if (store.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("StoreView must be a JSON object.");
        }

        if (store.TryGetProperty("appSecret", out _) || store.TryGetProperty("AppSecret", out _) ||
            store.TryGetProperty("appSecretCipher", out _) || store.TryGetProperty("AppSecretCipher", out _))
        {
            throw new ContractValidationException("StoreView must NEVER expose appSecret or appSecretCipher.");
        }

        if (!string.IsNullOrWhiteSpace(forbidPlainSecret) &&
            store.GetRawText().Contains(forbidPlainSecret, StringComparison.Ordinal))
        {
            throw new ContractValidationException("StoreView raw JSON contains forbidden plaintext secret.");
        }

        var shopId = ReadCamelOrPascalString(store, "shopId", "ShopId");
        if (string.IsNullOrWhiteSpace(shopId))
        {
            throw new ContractValidationException("StoreView missing non-empty 'shopId'.");
        }

        var shopName = ReadCamelOrPascalString(store, "shopName", "ShopName");
        if (string.IsNullOrWhiteSpace(shopName))
        {
            throw new ContractValidationException("StoreView missing non-empty 'shopName'.");
        }

        var platform = ReadCamelOrPascalString(store, "rawPlatform", "RawPlatform")
            ?? ReadCamelOrPascalString(store, "platform", "Platform");
        if (string.IsNullOrWhiteSpace(platform))
        {
            throw new ContractValidationException("StoreView missing non-empty 'rawPlatform'/'platform'.");
        }

        var authStatus = ReadCamelOrPascalString(store, "authStatus", "AuthStatus");
        if (string.IsNullOrWhiteSpace(authStatus) ||
            !AllowedStoreAuthStatuses.Contains(authStatus, StringComparer.OrdinalIgnoreCase))
        {
            throw new ContractValidationException($"StoreView invalid 'authStatus': '{authStatus}'.");
        }

        var appIdMasked = ReadCamelOrPascalString(store, "appIdMasked", "AppIdMasked");
        if (string.IsNullOrWhiteSpace(appIdMasked) ||
            !appIdMasked.Contains("****", StringComparison.Ordinal))
        {
            throw new ContractValidationException("StoreView 'appIdMasked' must be non-empty and masked with '****'.");
        }

        AssertBoolField(store, "hasAppSecret");

        if (!TryGetCamelOrPascal(store, "dailyListingLimit", "DailyListingLimit", out var limitEl) ||
            limitEl.ValueKind != JsonValueKind.Number ||
            !limitEl.TryGetInt32(out var dailyLimit) ||
            dailyLimit is < 1 or > 500)
        {
            throw new ContractValidationException("StoreView 'dailyListingLimit' must be in [1, 500].");
        }

        if (!TryGetCamelOrPascal(store, "dsrScore", "DsrScore", out var dsrEl) ||
            dsrEl.ValueKind != JsonValueKind.Number ||
            !dsrEl.TryGetDecimal(out var dsrScore) ||
            dsrScore is < 0m or > 5m)
        {
            throw new ContractValidationException("StoreView 'dsrScore' must be in [0, 5].");
        }
    }

    public static void ValidateStoreListData(JsonElement data, string? forbidPlainSecret = null)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("Store list data must be a JSON object.");
        }

        if (!string.IsNullOrWhiteSpace(forbidPlainSecret) &&
            data.GetRawText().Contains(forbidPlainSecret, StringComparison.Ordinal))
        {
            throw new ContractValidationException("Store list response contains forbidden plaintext secret.");
        }

        if (!data.TryGetProperty("stats", out var statsEl) ||
            statsEl.ValueKind != JsonValueKind.Array ||
            statsEl.GetArrayLength() != 4)
        {
            throw new ContractValidationException("Store list data requires 'stats' array of 4 KPI items.");
        }

        if (!data.TryGetProperty("rows", out var rowsEl) || rowsEl.ValueKind != JsonValueKind.Array)
        {
            throw new ContractValidationException("Store list data missing 'rows' array.");
        }

        if (!data.TryGetProperty("total", out var totalEl) ||
            totalEl.ValueKind != JsonValueKind.Number ||
            !totalEl.TryGetInt32(out var total) ||
            total != rowsEl.GetArrayLength())
        {
            throw new ContractValidationException("Store list data 'total' must match 'rows.length'.");
        }

        foreach (var row in rowsEl.EnumerateArray())
        {
            ValidateStoreView(row, forbidPlainSecret);
        }
    }

    public static void ValidateStoreVerifyData(JsonElement data, string expectedShopId)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("Store verify data must be a JSON object.");
        }

        var shopId = ReadCamelOrPascalString(data, "shopId", "ShopId");
        if (!string.Equals(shopId, expectedShopId, StringComparison.Ordinal))
        {
            throw new ContractValidationException($"Store verify shopId mismatch: expected '{expectedShopId}', got '{shopId}'.");
        }

        if (!AssertBoolField(data, "verified"))
        {
            throw new ContractValidationException("Store verify expected verified=true.");
        }

        var authStatus = ReadCamelOrPascalString(data, "authStatus", "AuthStatus");
        if (!string.Equals(authStatus, "valid", StringComparison.OrdinalIgnoreCase))
        {
            throw new ContractValidationException($"Store verify expected authStatus='valid', got '{authStatus}'.");
        }

        var lastSyncAt = ReadCamelOrPascalString(data, "lastSyncAt", "LastSyncAt");
        if (string.IsNullOrWhiteSpace(lastSyncAt))
        {
            throw new ContractValidationException("Store verify missing non-empty 'lastSyncAt'.");
        }

        AssertNonNegativeInt(data, "totalOnlineProducts");
    }

    public static void ValidatePromoteCandidateData(JsonElement data, long expectedCandidateId)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("Promote candidate data must be a JSON object.");
        }

        AssertBoolField(data, "alreadyPromoted");

        if (!TryGetCamelOrPascal(data, "candidateId", "CandidateId", out var cidEl) ||
            cidEl.ValueKind != JsonValueKind.Number ||
            !cidEl.TryGetInt64(out var candidateId) ||
            candidateId != expectedCandidateId)
        {
            throw new ContractValidationException($"Promote candidateId mismatch: expected {expectedCandidateId}.");
        }

        if (!TryGetCamelOrPascal(data, "project", "Project", out var projEl) ||
            projEl.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("Promote candidate data missing 'project' object.");
        }

        if (!TryGetCamelOrPascal(projEl, "id", "Id", out var pidEl) ||
            pidEl.ValueKind != JsonValueKind.Number ||
            !pidEl.TryGetInt64(out var projectId) ||
            projectId <= 0)
        {
            throw new ContractValidationException("Promote candidate data missing positive 'project.id'.");
        }

        var projectNo = ReadCamelOrPascalString(projEl, "projectNo", "ProjectNo");
        if (string.IsNullOrWhiteSpace(projectNo))
        {
            throw new ContractValidationException("Promote candidate data missing non-empty 'project.projectNo'.");
        }

        var title = ReadCamelOrPascalString(projEl, "title", "Title");
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ContractValidationException("Promote candidate data missing non-empty 'project.title'.");
        }

        var status = ReadCamelOrPascalString(projEl, "status", "Status");
        if (string.IsNullOrWhiteSpace(status) ||
            !AllowedPromoteStatuses.Contains(status, StringComparer.OrdinalIgnoreCase))
        {
            throw new ContractValidationException($"Promote candidate unexpected project.status '{status}'.");
        }
    }

    public static void ValidateStudioProjectItem(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("StudioProjectItem must be a JSON object.");
        }

        if (!TryGetCamelOrPascal(item, "id", "Id", out var idEl) ||
            idEl.ValueKind != JsonValueKind.Number ||
            !idEl.TryGetInt64(out var id) ||
            id <= 0)
        {
            throw new ContractValidationException("StudioProjectItem missing positive 'id'.");
        }

        var projectNo = ReadCamelOrPascalString(item, "projectNo", "ProjectNo");
        if (string.IsNullOrWhiteSpace(projectNo))
        {
            throw new ContractValidationException("StudioProjectItem missing non-empty 'projectNo'.");
        }

        var title = ReadCamelOrPascalString(item, "title", "Title");
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ContractValidationException("StudioProjectItem missing non-empty 'title'.");
        }

        var status = ReadCamelOrPascalString(item, "status", "Status");
        if (string.IsNullOrWhiteSpace(status))
        {
            throw new ContractValidationException("StudioProjectItem missing non-empty 'status'.");
        }

        if (!TryGetCamelOrPascal(item, "mediaCounts", "MediaCounts", out var mcEl) ||
            mcEl.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("StudioProjectItem missing 'mediaCounts' object.");
        }

        AssertNonNegativeInt(mcEl, "totalMediaCount");
        AssertNonNegativeInt(mcEl, "mainImageCount");
        AssertNonNegativeInt(mcEl, "detailImageCount");
        AssertNonNegativeInt(mcEl, "videoCount");
        AssertNonNegativeInt(mcEl, "raw1688Count");
        AssertNonNegativeInt(mcEl, "aiGeneratedCount");
        AssertNonNegativeInt(mcEl, "manualCount");
    }

    public static void ValidateStudioMediaItem(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("StudioMediaItem must be a JSON object.");
        }

        if (!TryGetCamelOrPascal(item, "id", "Id", out var idEl) ||
            idEl.ValueKind != JsonValueKind.Number ||
            !idEl.TryGetInt64(out var id) ||
            id <= 0)
        {
            throw new ContractValidationException("StudioMediaItem missing positive 'id'.");
        }

        if (!TryGetCamelOrPascal(item, "projectId", "ProjectId", out var pidEl) ||
            pidEl.ValueKind != JsonValueKind.Number ||
            !pidEl.TryGetInt64(out var projectId) ||
            projectId <= 0)
        {
            throw new ContractValidationException("StudioMediaItem missing positive 'projectId'.");
        }

        var mediaType = ReadCamelOrPascalString(item, "mediaType", "MediaType");
        if (string.IsNullOrWhiteSpace(mediaType) ||
            !AllowedStudioMediaTypes.Contains(mediaType, StringComparer.OrdinalIgnoreCase))
        {
            throw new ContractValidationException($"StudioMediaItem invalid 'mediaType': '{mediaType}'.");
        }

        var sourceType = ReadCamelOrPascalString(item, "sourceType", "SourceType");
        if (string.IsNullOrWhiteSpace(sourceType) ||
            !AllowedStudioSourceTypes.Contains(sourceType, StringComparer.OrdinalIgnoreCase))
        {
            throw new ContractValidationException($"StudioMediaItem invalid 'sourceType': '{sourceType}'.");
        }

        var url = ReadCamelOrPascalString(item, "url", "Url");
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ContractValidationException("StudioMediaItem missing non-empty 'url'.");
        }

        AssertNonNegativeInt(item, "sortOrder");
        AssertBoolField(item, "isCover");
    }

    public static void ValidateListingItem(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("ListingItem must be a JSON object.");
        }

        if (!TryGetCamelOrPascal(item, "id", "Id", out var idEl) ||
            idEl.ValueKind != JsonValueKind.Number ||
            !idEl.TryGetInt64(out var id) ||
            id <= 0)
        {
            throw new ContractValidationException("ListingItem missing positive 'id'.");
        }

        if (!TryGetCamelOrPascal(item, "projectId", "ProjectId", out var pidEl) ||
            pidEl.ValueKind != JsonValueKind.Number ||
            !pidEl.TryGetInt64(out var projectId) ||
            projectId <= 0)
        {
            throw new ContractValidationException("ListingItem missing positive 'projectId'.");
        }

        var shopId = ReadCamelOrPascalString(item, "shopId", "ShopId");
        if (string.IsNullOrWhiteSpace(shopId))
        {
            throw new ContractValidationException("ListingItem missing non-empty 'shopId'.");
        }

        var platform = ReadCamelOrPascalString(item, "platform", "Platform");
        if (string.IsNullOrWhiteSpace(platform))
        {
            throw new ContractValidationException("ListingItem missing non-empty 'platform'.");
        }

        var channelStatus = ReadCamelOrPascalString(item, "channelStatus", "ChannelStatus");
        if (string.IsNullOrWhiteSpace(channelStatus) ||
            !AllowedListingChannelStatuses.Contains(channelStatus, StringComparer.OrdinalIgnoreCase))
        {
            throw new ContractValidationException($"ListingItem invalid 'channelStatus': '{channelStatus}'.");
        }
    }

    public static void ValidateDraftListingResultData(JsonElement data, string expectedShopId)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("DraftListingResultData must be a JSON object.");
        }

        if (!TryGetCamelOrPascal(data, "listing", "Listing", out var listingEl) ||
            listingEl.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("DraftListingResultData missing 'listing' object.");
        }

        ValidateListingItem(listingEl);

        var shopId = ReadCamelOrPascalString(listingEl, "shopId", "ShopId");
        if (!string.Equals(shopId, expectedShopId, StringComparison.Ordinal))
        {
            throw new ContractValidationException($"DraftListingResultData listing.shopId mismatch: expected '{expectedShopId}', got '{shopId}'.");
        }

        var onlineProductId = ReadCamelOrPascalString(listingEl, "onlineProductId", "OnlineProductId");
        if (string.IsNullOrWhiteSpace(onlineProductId))
        {
            throw new ContractValidationException("DraftListingResultData missing non-empty 'listing.onlineProductId'.");
        }

        var channelStatus = ReadCamelOrPascalString(listingEl, "channelStatus", "ChannelStatus");
        if (!string.Equals(channelStatus, "draft", StringComparison.OrdinalIgnoreCase))
        {
            throw new ContractValidationException($"DraftListingResultData expected listing.channelStatus='draft', got '{channelStatus}'.");
        }

        if (!TryGetCamelOrPascal(data, "store", "Store", out var storeEl) ||
            storeEl.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("DraftListingResultData missing 'store' object.");
        }

        var storeShopId = ReadCamelOrPascalString(storeEl, "shopId", "ShopId");
        if (!string.Equals(storeShopId, expectedShopId, StringComparison.Ordinal))
        {
            throw new ContractValidationException($"DraftListingResultData store.shopId mismatch: expected '{expectedShopId}', got '{storeShopId}'.");
        }

        if (!TryGetCamelOrPascal(data, "uploadedMedia", "UploadedMedia", out var upEl) ||
            upEl.ValueKind != JsonValueKind.Object ||
            !TryGetCamelOrPascal(upEl, "uploadedCount", "UploadedCount", out var upCntEl) ||
            upCntEl.ValueKind != JsonValueKind.Number ||
            upCntEl.GetInt32() < 1)
        {
            throw new ContractValidationException("DraftListingResultData expected uploadedMedia.uploadedCount >= 1.");
        }

        if (!TryGetCamelOrPascal(data, "mcpResult", "McpResult", out var mcpEl) ||
            mcpEl.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("DraftListingResultData missing 'mcpResult' object.");
        }

        if (AssertBoolField(mcpEl, "listed"))
        {
            throw new ContractValidationException("DraftListingResultData expected mcpResult.listed=false.");
        }
    }

    public static void ValidateListingSyncResultData(JsonElement data, string expectedOnlineProductId)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("ListingSyncResultData must be a JSON object.");
        }

        if (!TryGetCamelOrPascal(data, "listing", "Listing", out var listingEl) ||
            listingEl.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("ListingSyncResultData missing 'listing' object.");
        }

        ValidateListingItem(listingEl);

        var onlineProductId = ReadCamelOrPascalString(listingEl, "onlineProductId", "OnlineProductId");
        if (!string.Equals(onlineProductId, expectedOnlineProductId, StringComparison.Ordinal))
        {
            throw new ContractValidationException($"ListingSyncResultData listing.onlineProductId mismatch: expected '{expectedOnlineProductId}', got '{onlineProductId}'.");
        }

        var lastSyncAt = ReadCamelOrPascalString(listingEl, "lastSyncAt", "LastSyncAt");
        if (string.IsNullOrWhiteSpace(lastSyncAt))
        {
            throw new ContractValidationException("ListingSyncResultData missing non-empty 'listing.lastSyncAt'.");
        }

        if (!TryGetCamelOrPascal(data, "detail", "Detail", out var detailEl) ||
            detailEl.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("ListingSyncResultData missing 'detail' object.");
        }

        AssertBoolField(detailEl, "online");
        AssertBoolField(detailEl, "hasDraft");

        if (!TryGetCamelOrPascal(data, "publishStatus", "PublishStatus", out var pubEl) ||
            pubEl.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("ListingSyncResultData missing 'publishStatus' object.");
        }
    }

    public static void ValidateAgentMcpSlicesData(JsonElement data, string expectedAgentKey)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("AgentMcpSlicesData must be a JSON object.");
        }

        var agentKey = ReadCamelOrPascalString(data, "agentKey", "AgentKey");
        if (!string.Equals(agentKey, expectedAgentKey, StringComparison.OrdinalIgnoreCase))
        {
            throw new ContractValidationException($"AgentMcpSlicesData agentKey mismatch: expected '{expectedAgentKey}', got '{agentKey}'.");
        }

        if (!TryGetCamelOrPascal(data, "slices", "Slices", out var slicesEl) ||
            slicesEl.ValueKind != JsonValueKind.Object)
        {
            throw new ContractValidationException("AgentMcpSlicesData missing 'slices' object.");
        }

        foreach (var prop in slicesEl.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Array)
            {
                throw new ContractValidationException($"AgentMcpSlicesData slice '{prop.Name}' must be an array of strings.");
            }
            foreach (var item in prop.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    throw new ContractValidationException($"AgentMcpSlicesData slice '{prop.Name}' contains non-string element.");
                }
            }
        }
    }

    private static int AssertNonNegativeInt(JsonElement obj, string camelName)
    {
        var pascalName = char.ToUpperInvariant(camelName[0]) + camelName[1..];
        if (!TryGetCamelOrPascal(obj, camelName, pascalName, out var el) ||
            el.ValueKind != JsonValueKind.Number ||
            !el.TryGetInt32(out var actual) ||
            actual < 0)
        {
            throw new ContractValidationException($"Missing or negative integer '{camelName}'.");
        }
        return actual;
    }

    private static bool AssertBoolField(JsonElement obj, string camelName)
    {
        var pascalName = char.ToUpperInvariant(camelName[0]) + camelName[1..];
        if (!TryGetCamelOrPascal(obj, camelName, pascalName, out var el) ||
            el.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new ContractValidationException($"Missing boolean '{camelName}'.");
        }
        return el.GetBoolean();
    }

    private static void AssertIntField(JsonElement obj, string camelName, int expected)
    {
        var pascalName = char.ToUpperInvariant(camelName[0]) + camelName[1..];
        if (!TryGetCamelOrPascal(obj, camelName, pascalName, out var el) ||
            el.ValueKind != JsonValueKind.Number ||
            !el.TryGetInt32(out var actual))
        {
            throw new ContractValidationException($"Missing integer '{camelName}'.");
        }

        if (actual != expected)
        {
            throw new ContractValidationException($"{camelName} mismatch: expected {expected}, got {actual}.");
        }
    }

    private static bool IsValidMarkdownSeparatorCell(string cell)
    {
        if (string.IsNullOrEmpty(cell))
        {
            return false;
        }

        var start = cell[0] == ':' ? 1 : 0;
        var end = cell.Length - (cell[^1] == ':' ? 1 : 0);
        if (end <= start)
        {
            return false;
        }

        for (var i = start; i < end; i++)
        {
            if (cell[i] != '-')
            {
                return false;
            }
        }

        return true;
    }

    private static string[] SplitPipeCells(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.StartsWith('|')) trimmed = trimmed[1..];
        if (trimmed.EndsWith('|'))
        {
            var trailingBackslashes = 0;
            for (var k = trimmed.Length - 2; k >= 0 && trimmed[k] == '\\'; k--)
            {
                trailingBackslashes++;
            }
            if (trailingBackslashes % 2 == 0)
            {
                trimmed = trimmed[..^1];
            }
        }

        var cells = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            if (ch == '\\' && i + 1 < trimmed.Length && trimmed[i + 1] is '\\' or '|')
            {
                current.Append(trimmed[i + 1]);
                i++;
            }
            else if (ch == '|')
            {
                cells.Add(current.ToString().Trim());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }
        cells.Add(current.ToString().Trim());
        return cells.ToArray();
    }

    private static bool TryGetCamelOrPascal(JsonElement obj, string camel, string pascal, out JsonElement el) =>
        obj.TryGetProperty(camel, out el) || obj.TryGetProperty(pascal, out el);

    private static string? ReadCamelOrPascalString(JsonElement obj, string camel, string pascal) =>
        TryGetCamelOrPascal(obj, camel, pascal, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
}

public sealed class ContractValidationException : Exception
{
    public ContractValidationException(string message)
        : base(message)
    {
    }
}
