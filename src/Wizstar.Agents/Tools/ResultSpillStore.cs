using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Wizstar.Contracts;

namespace Wizstar.Agents.Tools;

public enum SpillLookupStatus
{
    Found,
    NotFound,
    Expired
}

public sealed record SpillEntry(
    string RefId,
    string ToolName,
    string RawContent,
    int TotalChars,
    int TotalItems,
    string? ItemsKey,
    IReadOnlyList<JsonElement> Items,
    bool IsJson,
    bool? EnvelopeSuccess,
    IReadOnlyDictionary<string, JsonElement> SummaryMetadata,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    int TtlSeconds);

public sealed record SpillLookupResult(SpillLookupStatus Status, SpillEntry? Entry);

public sealed record SpillQueryRequest(
    string Ref,
    string? Keyword = null,
    JsonElement? Filter = null,
    string? SortBy = null,
    string SortDir = "asc",
    int Offset = 0,
    int Limit = 20,
    string Format = "json");

public sealed record SpillQueryResult(
    SpillLookupStatus Status,
    string? ErrorMessage,
    string? RefId,
    int TotalItems,
    int TotalMatched,
    int Offset,
    int Limit,
    bool HasMore,
    string Format,
    string? ItemsKey,
    IReadOnlyList<JsonElement> Items,
    IReadOnlyList<string>? Columns = null,
    string? Table = null);

/// <summary>
/// 超长工具结果暂存区（F1/F2）：
///  - 内存热缓存（ConcurrentDictionary）+ 可选 SQLite WAL 持久化，支持 TTL 过期清理；
///  - 自动解包 ToolEnvelope 并从数组或常见容器键（items/rows/top/offers/data 等）抽取条目；
///  - 支持按 keyword / filter / sortBy / sortDir / offset / limit / format(json|markdown|tsv) 查询。
/// </summary>
public sealed class ResultSpillStore : IDisposable
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(30);

    internal static ResultSpillStore SharedFallback { get; } = new();

    private static readonly string[] PriorityArrayKeys =
    [
        "items",
        "rows",
        "top",
        "offers",
        "products",
        "results",
        "list",
        "records",
        "entries",
        "matches",
        "specialists",
        "rankResults",
        "data"
    ];

    private static readonly string[] FilterSeparators = ["&&", ";", ","];

    private readonly string? _dbPath;
    private readonly TimeSpan _defaultTtl;
    private readonly int _maxMemoryEntries;
    private readonly ILogger<ResultSpillStore>? _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, SpillEntry> _cache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);

    private SqliteConnection? _connection;
    private bool _initialized;
    private bool _disposed;
    private int _writeCounter;

    public ResultSpillStore(
        string? dbPath = null,
        TimeSpan? defaultTtl = null,
        int maxMemoryEntries = 256,
        ILogger<ResultSpillStore>? logger = null,
        TimeProvider? timeProvider = null)
    {
        _dbPath = string.IsNullOrWhiteSpace(dbPath) ? null : dbPath.Trim();
        _defaultTtl = defaultTtl is { TotalMilliseconds: > 0 } ? defaultTtl.Value : DefaultTtl;
        _maxMemoryEntries = Math.Max(1, maxMemoryEntries);
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public int TtlSeconds => Math.Max(1, (int)Math.Ceiling(_defaultTtl.TotalSeconds));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _gate.Wait();
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_connection is not null)
            {
                var conn = _connection;
                _connection = null;
                conn.Close();
                conn.Dispose();
                SqliteConnection.ClearPool(conn);
            }
            _cache.Clear();
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    /// <summary>将超长工具输出暂存并返回 SpillEntry（含 resultRef 与解析后的条目列表）。</summary>
    public async Task<SpillEntry> SpillAsync(
        string toolName,
        string rawContent,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var safeContent = rawContent ?? string.Empty;
        var effectiveTtl = ttl is { TotalMilliseconds: > 0 } ? ttl.Value : _defaultTtl;
        var now = _timeProvider.GetUtcNow();
        var expiresAt = now + effectiveTtl;
        var ttlSeconds = Math.Max(1, (int)Math.Ceiling(effectiveTtl.TotalSeconds));
        var refId = $"res_{Guid.NewGuid().ToString("N")[..12]}";

        var parsed = ExtractPayload(safeContent);
        var entry = new SpillEntry(
            refId,
            string.IsNullOrWhiteSpace(toolName) ? "unknown" : toolName,
            safeContent,
            safeContent.Length,
            parsed.Items.Count,
            parsed.ItemsKey,
            parsed.Items,
            parsed.IsJson,
            parsed.EnvelopeSuccess,
            parsed.SummaryMetadata,
            now,
            expiresAt,
            ttlSeconds);

        EvictCacheIfNeeded(now);
        _cache[refId] = entry;

        if (_dbPath is not null)
        {
            await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                using (var cmd = _connection!.CreateCommand())
                {
                    cmd.CommandText =
                        "INSERT OR REPLACE INTO result_spills " +
                        "(ref_id, tool_name, raw_json, total_chars, total_items, items_key, created_at, expires_at) " +
                        "VALUES ($ref_id, $tool_name, $raw_json, $total_chars, $total_items, $items_key, $created_at, $expires_at)";
                    cmd.Parameters.AddWithValue("$ref_id", entry.RefId);
                    cmd.Parameters.AddWithValue("$tool_name", entry.ToolName);
                    cmd.Parameters.AddWithValue("$raw_json", entry.RawContent);
                    cmd.Parameters.AddWithValue("$total_chars", entry.TotalChars);
                    cmd.Parameters.AddWithValue("$total_items", entry.TotalItems);
                    cmd.Parameters.AddWithValue("$items_key", (object?)entry.ItemsKey ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$created_at", entry.CreatedAtUtc.ToUnixTimeMilliseconds());
                    cmd.Parameters.AddWithValue("$expires_at", entry.ExpiresAtUtc.ToUnixTimeMilliseconds());
                    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                // 周期性清理已过期 SQLite 行（也可显式调用 PurgeExpiredAsync）
                if (Interlocked.Increment(ref _writeCounter) % 8 == 0)
                {
                    await DeleteExpiredRowsAsync(now.ToUnixTimeMilliseconds(), cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        return entry;
    }

    /// <summary>按 resultRef 读取暂存结果，自动检查内存缓存与 SQLite TTL 过期状态。</summary>
    public async Task<SpillLookupResult> TryGetAsync(string? refId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var key = refId?.Trim() ?? string.Empty;
        if (key.Length == 0)
        {
            return new SpillLookupResult(SpillLookupStatus.NotFound, null);
        }

        var now = _timeProvider.GetUtcNow();

        if (_cache.TryGetValue(key, out var cached))
        {
            if (cached.ExpiresAtUtc <= now)
            {
                _cache.TryRemove(key, out _);
                if (_dbPath is not null)
                {
                    await DeleteRowAsync(key, cancellationToken).ConfigureAwait(false);
                }
                return new SpillLookupResult(SpillLookupStatus.Expired, null);
            }

            return new SpillLookupResult(SpillLookupStatus.Found, cached);
        }

        if (_dbPath is null)
        {
            return new SpillLookupResult(SpillLookupStatus.NotFound, null);
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            using var cmd = _connection!.CreateCommand();
            cmd.CommandText =
                "SELECT tool_name, raw_json, created_at, expires_at " +
                "FROM result_spills WHERE ref_id = $ref_id";
            cmd.Parameters.AddWithValue("$ref_id", key);

            using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return new SpillLookupResult(SpillLookupStatus.NotFound, null);
            }

            var toolName = reader.GetString(0);
            var rawJson = reader.GetString(1);
            var createdAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2));
            var expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3));
            await reader.CloseAsync().ConfigureAwait(false);

            if (expiresAt <= now)
            {
                using var del = _connection.CreateCommand();
                del.CommandText = "DELETE FROM result_spills WHERE ref_id = $ref_id";
                del.Parameters.AddWithValue("$ref_id", key);
                await del.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return new SpillLookupResult(SpillLookupStatus.Expired, null);
            }

            var parsed = ExtractPayload(rawJson);
            var ttlSeconds = Math.Max(1, (int)Math.Ceiling((expiresAt - createdAt).TotalSeconds));
            var loaded = new SpillEntry(
                key,
                toolName,
                rawJson,
                rawJson.Length,
                parsed.Items.Count,
                parsed.ItemsKey,
                parsed.Items,
                parsed.IsJson,
                parsed.EnvelopeSuccess,
                parsed.SummaryMetadata,
                createdAt,
                expiresAt,
                ttlSeconds);

            EvictCacheIfNeeded(now);
            _cache[key] = loaded;
            return new SpillLookupResult(SpillLookupStatus.Found, loaded);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>主动清理所有已过期条目（内存 + SQLite），返回清理数量。</summary>
    public async Task<int> PurgeExpiredAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var now = _timeProvider.GetUtcNow();
        var removedMemory = 0;
        foreach (var pair in _cache)
        {
            if (pair.Value.ExpiresAtUtc <= now && _cache.TryRemove(pair.Key, out _))
            {
                removedMemory++;
            }
        }

        if (_dbPath is null)
        {
            return removedMemory;
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var removedDb = await DeleteExpiredRowsAsync(now.ToUnixTimeMilliseconds(), cancellationToken).ConfigureAwait(false);
            return Math.Max(removedMemory, removedDb);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>按 keyword / filter / sortBy / offset / limit / format 检索暂存结果。</summary>
    public async Task<SpillQueryResult> QueryAsync(
        SpillQueryRequest request,
        CancellationToken cancellationToken = default)
    {
        var refId = request.Ref?.Trim() ?? string.Empty;
        if (refId.Length == 0)
        {
            return new SpillQueryResult(
                SpillLookupStatus.NotFound, "参数 ref 不能为空", null, 0, 0, 0, 20, false, "json", null, []);
        }

        var lookup = await TryGetAsync(refId, cancellationToken).ConfigureAwait(false);
        if (lookup.Status == SpillLookupStatus.NotFound || lookup.Entry is null)
        {
            var msg = lookup.Status == SpillLookupStatus.Expired
                ? $"引用 {refId} 已过期（TTL 已到期），请重新调用原工具获取数据"
                : $"未找到引用 {refId}（可能已过期或不存在）";
            return new SpillQueryResult(
                lookup.Status, msg, refId, 0, 0, 0, 20, false, "json", null, []);
        }

        var entry = lookup.Entry;
        IEnumerable<JsonElement> filtered = entry.Items;

        if (!string.IsNullOrWhiteSpace(request.Keyword))
        {
            var kw = request.Keyword.Trim();
            filtered = filtered.Where(item => MatchesKeyword(item, kw));
        }

        if (request.Filter is { } filterEl && filterEl.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            filtered = filtered.Where(item => MatchesFilter(item, filterEl));
        }

        var matched = filtered.ToList();

        if (!string.IsNullOrWhiteSpace(request.SortBy))
        {
            var sortBy = request.SortBy.Trim();
            var descending = string.Equals(request.SortDir, "desc", StringComparison.OrdinalIgnoreCase);
            matched = SortItems(matched, sortBy, descending);
        }

        var totalMatched = matched.Count;
        var offset = Math.Max(0, request.Offset);
        var limit = Math.Clamp(request.Limit <= 0 ? 20 : request.Limit, 1, 200);
        var page = matched.Skip(offset).Take(limit).ToList();
        var hasMore = offset + page.Count < totalMatched;
        var format = NormalizeFormat(request.Format);

        if (format is "markdown" or "tsv")
        {
            var (columns, table) = FormatAsTable(page, format == "markdown");
            return new SpillQueryResult(
                SpillLookupStatus.Found,
                null,
                entry.RefId,
                entry.TotalItems,
                totalMatched,
                offset,
                limit,
                hasMore,
                format,
                entry.ItemsKey,
                [],
                columns,
                table);
        }

        return new SpillQueryResult(
            SpillLookupStatus.Found,
            null,
            entry.RefId,
            entry.TotalItems,
            totalMatched,
            offset,
            limit,
            hasMore,
            "json",
            entry.ItemsKey,
            page);
    }

    // ---------------------------------------------------------------- Payload 解析与数组抽取

    internal static ExtractedPayload ExtractPayload(string rawContent)
    {
        if (string.IsNullOrWhiteSpace(rawContent))
        {
            return ExtractedPayload.EmptyNonJson;
        }

        try
        {
            using var doc = JsonDocument.Parse(rawContent);
            var root = doc.RootElement;
            bool? envelopeSuccess = null;
            var target = root;

            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("success", out var successProp)
                && successProp.ValueKind is JsonValueKind.True or JsonValueKind.False
                && root.TryGetProperty("data", out var dataProp))
            {
                envelopeSuccess = successProp.GetBoolean();
                if (dataProp.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                {
                    return new ExtractedPayload(
                        true,
                        envelopeSuccess,
                        null,
                        [],
                        new Dictionary<string, JsonElement>(StringComparer.Ordinal));
                }
                target = dataProp;
            }

            var (itemsKey, items, topLevelArrayProp) = ExtractItems(target);
            var summaryMeta = ExtractSummaryMetadata(target, topLevelArrayProp);
            return new ExtractedPayload(true, envelopeSuccess, itemsKey, items, summaryMeta);
        }
        catch (JsonException)
        {
            return ExtractedPayload.EmptyNonJson;
        }
    }

    private static (string? ItemsKey, List<JsonElement> Items, string? TopLevelArrayProp) ExtractItems(JsonElement target)
    {
        if (target.ValueKind == JsonValueKind.Array)
        {
            return ("$root", target.EnumerateArray().Select(e => e.Clone()).ToList(), null);
        }

        if (target.ValueKind != JsonValueKind.Object)
        {
            return (null, [], null);
        }

        // 1. 直接属性按优先级匹配
        foreach (var key in PriorityArrayKeys)
        {
            if (TryGetPropertyIgnoreCase(target, key, out var prop) && prop.Value.ValueKind == JsonValueKind.Array)
            {
                return (prop.Name, prop.Value.EnumerateArray().Select(e => e.Clone()).ToList(), prop.Name);
            }
        }

        // 2. 尝试 1 层嵌套容器（data / result）
        foreach (var containerKey in new[] { "data", "result" })
        {
            if (TryGetPropertyIgnoreCase(target, containerKey, out var container) && container.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in PriorityArrayKeys)
                {
                    if (TryGetPropertyIgnoreCase(container.Value, key, out var inner) && inner.Value.ValueKind == JsonValueKind.Array)
                    {
                        return ($"{container.Name}.{inner.Name}", inner.Value.EnumerateArray().Select(e => e.Clone()).ToList(), null);
                    }
                }
            }
        }

        // 3. 回退：选择直接属性中元素最多的数组
        JsonProperty? largest = null;
        var maxCount = -1;
        foreach (var prop in target.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Array)
            {
                var count = prop.Value.GetArrayLength();
                if (count > maxCount)
                {
                    maxCount = count;
                    largest = prop;
                }
            }
        }

        if (largest is { } found)
        {
            return (found.Name, found.Value.EnumerateArray().Select(e => e.Clone()).ToList(), found.Name);
        }

        return (null, [], null);
    }

    private static Dictionary<string, JsonElement> ExtractSummaryMetadata(JsonElement target, string? excludedArrayProp)
    {
        var meta = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (target.ValueKind != JsonValueKind.Object)
        {
            return meta;
        }

        foreach (var prop in target.EnumerateObject())
        {
            if (meta.Count >= 10)
            {
                break;
            }
            if (excludedArrayProp is not null && string.Equals(prop.Name, excludedArrayProp, StringComparison.Ordinal))
            {
                continue;
            }

            switch (prop.Value.ValueKind)
            {
                case JsonValueKind.Number:
                case JsonValueKind.True:
                case JsonValueKind.False:
                    meta[prop.Name] = prop.Value.Clone();
                    break;
                case JsonValueKind.String:
                    if ((prop.Value.GetString()?.Length ?? 0) <= 200)
                    {
                        meta[prop.Name] = prop.Value.Clone();
                    }
                    break;
                case JsonValueKind.Object:
                case JsonValueKind.Array:
                    if (prop.Value.GetRawText().Length <= 300)
                    {
                        meta[prop.Name] = prop.Value.Clone();
                    }
                    break;
            }
        }

        return meta;
    }

    // ---------------------------------------------------------------- 查询过滤 / 排序 / 格式化

    private static bool MatchesKeyword(JsonElement element, string keyword)
    {
        if (element.GetRawText().Contains(keyword, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return ContainsUnescapedKeyword(element, keyword);
    }

    private static bool ContainsUnescapedKeyword(JsonElement element, string keyword)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return element.GetString()?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true;
            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
                return element.GetRawText().Contains(keyword, StringComparison.OrdinalIgnoreCase);
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (ContainsUnescapedKeyword(item, keyword))
                    {
                        return true;
                    }
                }
                return false;
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    if (prop.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                        || ContainsUnescapedKeyword(prop.Value, keyword))
                    {
                        return true;
                    }
                }
                return false;
            default:
                return false;
        }
    }

    private static bool MatchesFilter(JsonElement item, JsonElement filter)
    {
        if (filter.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in filter.EnumerateObject())
            {
                var hasField = TryResolveField(item, prop.Name, out var actual);
                if (!MatchesCondition(hasField, actual, prop.Value))
                {
                    return false;
                }
            }
            return true;
        }

        if (filter.ValueKind == JsonValueKind.String)
        {
            var expr = filter.GetString();
            if (string.IsNullOrWhiteSpace(expr))
            {
                return true;
            }

            var clauses = expr.Split(FilterSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var clause in clauses)
            {
                if (!MatchesExpressionClause(item, clause))
                {
                    return false;
                }
            }
            return true;
        }

        return true;
    }

    private static bool MatchesExpressionClause(JsonElement item, string clause)
    {
        string[] operators = [">=", "<=", "!=", "=", ">", "<", "~"];
        foreach (var op in operators)
        {
            var idx = clause.IndexOf(op, StringComparison.Ordinal);
            if (idx <= 0)
            {
                continue;
            }

            var field = clause[..idx].Trim();
            var rawVal = clause[(idx + op.Length)..].Trim();
            if (rawVal.Length >= 2
                && ((rawVal[0] == '\'' && rawVal[^1] == '\'') || (rawVal[0] == '"' && rawVal[^1] == '"')))
            {
                rawVal = rawVal[1..^1];
            }

            var hasField = TryResolveField(item, field, out var actual);
            return op switch
            {
                "=" => EvaluateOperator(hasField, actual, "eq", rawVal),
                "!=" => EvaluateOperator(hasField, actual, "neq", rawVal),
                ">" => EvaluateOperator(hasField, actual, "gt", rawVal),
                ">=" => EvaluateOperator(hasField, actual, "gte", rawVal),
                "<" => EvaluateOperator(hasField, actual, "lt", rawVal),
                "<=" => EvaluateOperator(hasField, actual, "lte", rawVal),
                "~" => EvaluateOperator(hasField, actual, "contains", rawVal),
                _ => false
            };
        }

        return MatchesKeyword(item, clause);
    }

    private static bool MatchesCondition(bool hasField, JsonElement actual, JsonElement condition)
    {
        if (condition.ValueKind == JsonValueKind.Object)
        {
            var hasOperator = false;
            foreach (var op in condition.EnumerateObject())
            {
                var name = op.Name.ToLowerInvariant();
                if (name is "eq" or "neq" or "gt" or "gte" or "lt" or "lte" or "contains")
                {
                    hasOperator = true;
                    if (!EvaluateOperator(hasField, actual, name, op.Value))
                    {
                        return false;
                    }
                }
            }

            if (hasOperator)
            {
                return true;
            }

            return hasField && JsonElement.DeepEquals(actual, condition);
        }

        if (!hasField)
        {
            return condition.ValueKind == JsonValueKind.Null;
        }

        return condition.ValueKind switch
        {
            JsonValueKind.Null => actual.ValueKind == JsonValueKind.Null,
            JsonValueKind.True or JsonValueKind.False =>
                actual.ValueKind == condition.ValueKind
                || (actual.ValueKind == JsonValueKind.String
                    && bool.TryParse(actual.GetString(), out var b)
                    && b == condition.GetBoolean()),
            JsonValueKind.Number => CompareNumbers(actual, condition) == 0,
            JsonValueKind.String => EvaluateContains(actual, condition.GetString() ?? string.Empty),
            _ => JsonElement.DeepEquals(actual, condition)
        };
    }

    private static bool EvaluateOperator(bool hasField, JsonElement actual, string op, JsonElement expected)
    {
        var expectedStr = expected.ValueKind == JsonValueKind.String
            ? expected.GetString() ?? string.Empty
            : expected.GetRawText();

        if (!hasField || actual.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return op switch
            {
                "eq" => expected.ValueKind == JsonValueKind.Null,
                "neq" => expected.ValueKind != JsonValueKind.Null,
                _ => false
            };
        }

        return op switch
        {
            "eq" => CompareEqual(actual, expected, expectedStr),
            "neq" => !CompareEqual(actual, expected, expectedStr),
            "contains" => EvaluateContains(actual, expectedStr),
            "gt" => CompareOrdering(actual, expected, expectedStr, out var cmpGt) && cmpGt > 0,
            "gte" => CompareOrdering(actual, expected, expectedStr, out var cmpGte) && cmpGte >= 0,
            "lt" => CompareOrdering(actual, expected, expectedStr, out var cmpLt) && cmpLt < 0,
            "lte" => CompareOrdering(actual, expected, expectedStr, out var cmpLte) && cmpLte <= 0,
            _ => false
        };
    }

    private static bool EvaluateOperator(bool hasField, JsonElement actual, string op, string expectedRaw)
    {
        if (!hasField || actual.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return op == "neq" && !string.Equals(expectedRaw, "null", StringComparison.OrdinalIgnoreCase);
        }

        return op switch
        {
            "eq" => CompareEqualString(actual, expectedRaw),
            "neq" => !CompareEqualString(actual, expectedRaw),
            "contains" => EvaluateContains(actual, expectedRaw),
            "gt" => CompareOrderingString(actual, expectedRaw, out var cmpGt) && cmpGt > 0,
            "gte" => CompareOrderingString(actual, expectedRaw, out var cmpGte) && cmpGte >= 0,
            "lt" => CompareOrderingString(actual, expectedRaw, out var cmpLt) && cmpLt < 0,
            "lte" => CompareOrderingString(actual, expectedRaw, out var cmpLte) && cmpLte <= 0,
            _ => false
        };
    }

    private static bool CompareEqual(JsonElement actual, JsonElement expected, string expectedStr)
    {
        if (expected.ValueKind == JsonValueKind.Number || actual.ValueKind == JsonValueKind.Number)
        {
            var cmp = CompareNumbers(actual, expected);
            if (cmp.HasValue)
            {
                return cmp.Value == 0;
            }
        }

        if (expected.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return actual.ValueKind == expected.ValueKind
                || (actual.ValueKind == JsonValueKind.String
                    && bool.TryParse(actual.GetString(), out var b)
                    && b == expected.GetBoolean());
        }

        return CompareEqualString(actual, expectedStr);
    }

    private static bool CompareEqualString(JsonElement actual, string expectedRaw)
    {
        if (actual.ValueKind == JsonValueKind.Number && TryParseDecimal(expectedRaw, out var expectedDec) && TryGetDecimal(actual, out var actualDec))
        {
            return actualDec == expectedDec;
        }
        if (actual.ValueKind is JsonValueKind.True or JsonValueKind.False && bool.TryParse(expectedRaw, out var expectedBool))
        {
            return actual.GetBoolean() == expectedBool;
        }
        var actualStr = actual.ValueKind == JsonValueKind.String ? actual.GetString() ?? string.Empty : actual.GetRawText();
        return string.Equals(actualStr, expectedRaw, StringComparison.OrdinalIgnoreCase);
    }

    private static bool EvaluateContains(JsonElement actual, string expected)
    {
        if (expected.Length == 0)
        {
            return true;
        }

        if (actual.ValueKind == JsonValueKind.String)
        {
            return actual.GetString()?.Contains(expected, StringComparison.OrdinalIgnoreCase) == true;
        }

        return ContainsUnescapedKeyword(actual, expected)
            || actual.GetRawText().Contains(expected, StringComparison.OrdinalIgnoreCase);
    }

    private static bool CompareOrdering(JsonElement actual, JsonElement expected, string expectedStr, out int comparison)
    {
        var numCmp = CompareNumbers(actual, expected);
        if (numCmp.HasValue)
        {
            comparison = numCmp.Value;
            return true;
        }

        return CompareOrderingString(actual, expectedStr, out comparison);
    }

    private static bool CompareOrderingString(JsonElement actual, string expectedRaw, out int comparison)
    {
        if (TryGetDecimal(actual, out var actualDec) && TryParseDecimal(expectedRaw, out var expectedDec))
        {
            comparison = actualDec.CompareTo(expectedDec);
            return true;
        }

        if (TryGetDouble(actual, out var actualDbl) && TryParseDouble(expectedRaw, out var expectedDbl))
        {
            comparison = actualDbl.CompareTo(expectedDbl);
            return true;
        }

        var actualStr = actual.ValueKind == JsonValueKind.String ? actual.GetString() ?? string.Empty : actual.GetRawText();
        comparison = StringComparer.OrdinalIgnoreCase.Compare(actualStr, expectedRaw);
        return true;
    }

    private static int? CompareNumbers(JsonElement a, JsonElement b)
    {
        if (TryGetDecimal(a, out var da) && TryGetDecimal(b, out var db))
        {
            return da.CompareTo(db);
        }
        if (TryGetDouble(a, out var fa) && TryGetDouble(b, out var fb))
        {
            return fa.CompareTo(fb);
        }
        return null;
    }

    private static List<JsonElement> SortItems(List<JsonElement> items, string sortBy, bool descending)
    {
        return items
            .Select((item, index) => (Item: item, Index: index, HasVal: TryResolveField(item, sortBy, out var val), Val: val))
            .OrderBy(x => !x.HasVal || x.Val.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? 1 : 0)
            .ThenBy(x => x, Comparer<(JsonElement Item, int Index, bool HasVal, JsonElement Val)>.Create((a, b) =>
            {
                var aMissing = !a.HasVal || a.Val.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
                var bMissing = !b.HasVal || b.Val.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
                if (aMissing && bMissing)
                {
                    return a.Index.CompareTo(b.Index);
                }
                if (aMissing || bMissing)
                {
                    return aMissing ? 1 : -1;
                }

                var cmp = CompareSortValues(a.Val, b.Val);
                if (descending)
                {
                    cmp = -cmp;
                }
                return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
            }))
            .Select(x => x.Item)
            .ToList();
    }

    private static int CompareSortValues(JsonElement a, JsonElement b)
    {
        if (a.ValueKind == JsonValueKind.Number && b.ValueKind == JsonValueKind.Number)
        {
            return CompareNumbers(a, b) ?? 0;
        }

        if (TryGetDecimal(a, out var da) && TryGetDecimal(b, out var db))
        {
            return da.CompareTo(db);
        }

        if (a.ValueKind is JsonValueKind.True or JsonValueKind.False
            && b.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return a.GetBoolean().CompareTo(b.GetBoolean());
        }

        var sa = a.ValueKind == JsonValueKind.String ? a.GetString() ?? string.Empty : a.GetRawText();
        var sb = b.ValueKind == JsonValueKind.String ? b.GetString() ?? string.Empty : b.GetRawText();
        return StringComparer.OrdinalIgnoreCase.Compare(sa, sb);
    }

    private static bool TryResolveField(JsonElement item, string path, out JsonElement value)
    {
        value = item;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var seg in segments)
        {
            if (value.ValueKind != JsonValueKind.Object)
            {
                value = default;
                return false;
            }

            if (!TryGetPropertyIgnoreCase(value, seg, out var prop))
            {
                value = default;
                return false;
            }

            value = prop.Value;
        }

        return true;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonProperty matched)
    {
        if (obj.TryGetProperty(name, out var exact))
        {
            matched = new JsonProperty();
            foreach (var prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.Ordinal))
                {
                    matched = prop;
                    return true;
                }
            }
            // fallback if escaped
            foreach (var prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    matched = prop;
                    return true;
                }
            }
            _ = exact;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                matched = prop;
                return true;
            }
        }

        matched = default;
        return false;
    }

    private static bool TryGetDecimal(JsonElement el, out decimal value)
    {
        if (el.ValueKind == JsonValueKind.Number)
        {
            return el.TryGetDecimal(out value);
        }
        if (el.ValueKind == JsonValueKind.String)
        {
            return TryParseDecimal(el.GetString(), out value);
        }
        value = default;
        return false;
    }

    private static bool TryGetDouble(JsonElement el, out double value)
    {
        if (el.ValueKind == JsonValueKind.Number)
        {
            return el.TryGetDouble(out value);
        }
        if (el.ValueKind == JsonValueKind.String)
        {
            return TryParseDouble(el.GetString(), out value);
        }
        value = default;
        return false;
    }

    private static bool TryParseDecimal(string? raw, out decimal value) =>
        decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out value);

    private static bool TryParseDouble(string? raw, out double value) =>
        double.TryParse(raw, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out value)
        && !double.IsNaN(value) && !double.IsInfinity(value);

    private static string NormalizeFormat(string? format)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            return "json";
        }
        return format.Trim().ToLowerInvariant() switch
        {
            "markdown" or "md" => "markdown",
            "tsv" => "tsv",
            _ => "json"
        };
    }

    private static (IReadOnlyList<string> Columns, string Table) FormatAsTable(
        List<JsonElement> page, bool markdown) =>
        TabularProjection.FormatJsonElements(page, markdown ? "markdown" : "tsv");

    // ---------------------------------------------------------------- SQLite & 缓存管理

    private void EvictCacheIfNeeded(DateTimeOffset now)
    {
        foreach (var pair in _cache)
        {
            if (pair.Value.ExpiresAtUtc <= now)
            {
                _cache.TryRemove(pair.Key, out _);
            }
        }

        if (_cache.Count < _maxMemoryEntries)
        {
            return;
        }

        var overflow = _cache.Count - _maxMemoryEntries + 1;
        foreach (var oldest in _cache.OrderBy(p => p.Value.CreatedAtUtc).Take(overflow))
        {
            _cache.TryRemove(oldest.Key, out _);
        }
    }

    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        if (_initialized)
        {
            return;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }
            ObjectDisposedException.ThrowIf(_disposed, this);

            var directory = Path.GetDirectoryName(Path.GetFullPath(_dbPath!));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var connection = new SqliteConnection($"Data Source={_dbPath}");
            await connection.OpenAsync(ct).ConfigureAwait(false);

            using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=3000; PRAGMA synchronous=NORMAL;";
                await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            using (var ddl = connection.CreateCommand())
            {
                ddl.CommandText =
                    """
                    CREATE TABLE IF NOT EXISTS result_spills (
                        ref_id TEXT PRIMARY KEY,
                        tool_name TEXT NOT NULL,
                        raw_json TEXT NOT NULL,
                        total_chars INTEGER NOT NULL,
                        total_items INTEGER NOT NULL,
                        items_key TEXT,
                        created_at INTEGER NOT NULL,
                        expires_at INTEGER NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS idx_result_spills_expires ON result_spills (expires_at);
                    """;
                await ddl.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            _connection = connection;
            _initialized = true;
            _logger?.LogInformation("超长结果暂存区就绪: path={Path} ttl={TtlSeconds}s (SQLite WAL)", _dbPath, TtlSeconds);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task DeleteRowAsync(string refId, CancellationToken ct)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed || _connection is null)
            {
                return;
            }
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM result_spills WHERE ref_id = $ref_id";
            cmd.Parameters.AddWithValue("$ref_id", refId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<int> DeleteExpiredRowsAsync(long nowMs, CancellationToken ct)
    {
        if (_connection is null)
        {
            return 0;
        }
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "DELETE FROM result_spills WHERE expires_at <= $now";
        cmd.Parameters.AddWithValue("$now", nowMs);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal sealed record ExtractedPayload(
        bool IsJson,
        bool? EnvelopeSuccess,
        string? ItemsKey,
        List<JsonElement> Items,
        Dictionary<string, JsonElement> SummaryMetadata)
    {
        public static ExtractedPayload EmptyNonJson { get; } =
            new(false, null, null, [], new Dictionary<string, JsonElement>(StringComparer.Ordinal));
    }
}
