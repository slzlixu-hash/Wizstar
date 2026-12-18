using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;
using Wizstar.Agents.Governance;
using Wizstar.Api.Pipelines;
using Wizstar.Api.Tools;
using Wizstar.Contracts;
using Wizstar.Data.Entities.Business;

namespace Wizstar.Api.Endpoints;

/// <summary>
/// 业务域只读端点：商品 / 订单 / 店铺 / 工作台聚合。
///
/// 数据源全部是真实业务表（sku_project / sku_variant / sku_channel_listing /
/// ecom_order / ecom_order_item / store_instance），空表即返回空清单与全 0 统计——
/// 不做任何演示兜底，前端据此渲染真实空态。
/// </summary>
public static class BusinessEndpoints
{
    private static readonly Dictionary<string, (string Label, string Tone)> ProductStatus = new(StringComparer.OrdinalIgnoreCase)
    {
        ["scouted"] = ("待评估", "slate"),
        ["sourced"] = ("已寻源", "cyan"),
        ["creative_ready"] = ("素材就绪", "violet"),
        ["pending_review"] = ("待审核", "amber"),
        ["published"] = ("在售", "green"),
        ["error"] = ("异常", "rose"),
        ["archived"] = ("已归档", "slate"),
    };

    private static readonly Dictionary<string, (string Label, string Tone)> FulfillmentStatus = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pending_purchase"] = ("待采购", "amber"),
        ["purchasing"] = ("采购中", "cyan"),
        ["awaiting_tracking"] = ("待发货", "amber"),
        ["shipped"] = ("已发货", "green"),
        ["refund_intercepted"] = ("退款拦截", "rose"),
        ["error"] = ("异常", "rose"),
    };

    private static readonly Dictionary<string, string> PlatformLabel = new(StringComparer.OrdinalIgnoreCase)
    {
        ["weixin_shop"] = "微信小店",
        ["douyin"] = "抖音小店",
        ["pinduoduo"] = "拼多多",
        ["taobao"] = "淘宝",
        ["jd"] = "京东",
        ["manual"] = "手工录入",
    };

    private static string Platform(string? code) =>
        code is not null && PlatformLabel.TryGetValue(code, out var label) ? label : (code ?? "—");

    /// <summary>金额按人民币两位小数展示（前端直接渲染字符串，避免二次格式化误差）。</summary>
    private static string Money(decimal amount) => "¥" + amount.ToString("N2", CultureInfo.InvariantCulture);

    /// <summary>计数固定走 InvariantCulture，避免服务器区域设置影响输出（CA1305）。</summary>
    private static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Stamp(DateTime value) => value.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static JsonElement? TryParseTaskParams(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static void MapBusinessEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/business").WithTags("Business");

        /* ------------------------------ 商品管理 ------------------------------ */
        group.MapGet("/products", (
            ISqlSugarClient db,
            PipelineCatalog pipelines,
            [FromQuery] string? keyword,
            [FromQuery] string? status) =>
        {
            var projects = db.Queryable<SkuProject>().ToList();
            var variants = db.Queryable<SkuVariant>().ToList();
            var listings = db.Queryable<SkuChannelListing>().ToList();

            var stockByProject = variants
                .GroupBy(v => v.ProjectId)
                .ToDictionary(g => g.Key, g => g.Sum(v => v.StockQuantity));
            var priceByProject = variants
                .GroupBy(v => v.ProjectId)
                .ToDictionary(g => g.Key, g => g.Min(v => v.SellingPrice));
            var listingByProject = listings
                .GroupBy(l => l.ProjectId)
                .ToDictionary(g => g.Key, g => g.First());

            var rows = projects
                .OrderByDescending(p => p.UpdatedAt)
                .Select(p =>
                {
                    var meta = ProductStatus.TryGetValue(p.Status ?? string.Empty, out var m) ? m : ("未知状态", "slate");
                    var listing = listingByProject.GetValueOrDefault(p.Id);
                    var price = p.SuggestedPrice > 0
                        ? p.SuggestedPrice
                        : priceByProject.GetValueOrDefault(p.Id);

                    // 流程进度：个人任务不挂工作流（历史数据里的 pipeline_id 一律忽略），
                    // 其余已绑定配方优先，否则按选品来源映射（映射来自 YAML，不写死来源分支），再应用自定义工序切片
                    var taskOrigin = string.IsNullOrWhiteSpace(p.TaskOrigin) ? "assigned" : p.TaskOrigin;
                    var isPersonal = string.Equals(taskOrigin, "personal", StringComparison.OrdinalIgnoreCase);
                    var baseRecipe = isPersonal
                        ? null
                        : pipelines.Get(p.PipelineId) ?? pipelines.ResolveBySource(p.SelectionSource);
                    var recipe = baseRecipe is null
                        ? null
                        : PipelineOrchestrator.ApplyStageSlice(baseRecipe, p.SelectedStagesJson);
                    var stage = recipe?.FindStage(p.CurrentStage) ?? recipe?.FirstStage;
                    var selectedStages = PipelineOrchestrator.ParseSelectedStages(p.SelectedStagesJson);
                    string? stageStatus = isPersonal
                        ? null
                        : string.IsNullOrWhiteSpace(p.StageStatus)
                            ? PipelineStageStatus.Pending
                            : p.StageStatus;

                    return new
                    {
                        id = p.ProjectNo,
                        name = p.Title,
                        price = Money(price),
                        stock = stockByProject.GetValueOrDefault(p.Id),
                        channel = listing is null || string.IsNullOrEmpty(listing.Platform)
                            ? "未上架"
                            : Platform(listing.Platform),
                        status = meta.Item1,
                        tone = meta.Item2,
                        rawStatus = p.Status,
                        category = p.CategoryName ?? string.Empty,
                        marginRate = p.AvgMarginRate,
                        createdAt = p.CreatedAt,
                        updatedAt = p.UpdatedAt,
                        taskOrigin,
                        parentProjectNo = string.IsNullOrWhiteSpace(p.ParentProjectNo) ? null : p.ParentProjectNo,
                        selectedStages = selectedStages.Count > 0 ? selectedStages : null,
                        taskParams = TryParseTaskParams(p.TaskParamsJson),
                        taskPrompt = string.IsNullOrWhiteSpace(p.TaskPrompt) ? null : p.TaskPrompt,
                        // 工作流进度（个人任务：无配方、无工序、无状态）
                        pipelineId = recipe?.PipelineId,
                        pipelineName = recipe?.Name,
                        selectionSource = p.SelectionSource,
                        triggerSource = recipe?.TriggerSource ?? p.SelectionSource,
                        currentStage = stage?.Code,
                        currentStageName = stage?.Name ?? stage?.Code,
                        stageStatus,
                        stageNote = p.StageNote,
                        stageIndex = recipe is not null && stage is not null ? recipe.IndexOf(stage.Code) + 1 : 0,
                        stageTotal = recipe?.Stages.Count ?? 0,
                    };
                })
                .ToList();

            if (!string.IsNullOrWhiteSpace(keyword))
            {
                var kw = keyword.Trim();
                rows = rows.Where(r =>
                        r.name.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                        r.id.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            if (!string.IsNullOrWhiteSpace(status) && !string.Equals(status, "all", StringComparison.OrdinalIgnoreCase))
            {
                rows = rows.Where(r => string.Equals(r.rawStatus, status, StringComparison.OrdinalIgnoreCase)).ToList();
            }

            var today = DateTime.Today;
            var stats = new object[]
            {
                new { label = "在售商品", value = Num(projects.Count(p => p.Status == "published")), unit = "个" },
                new { label = "待上架", value = Num(projects.Count(p => p.Status is "pending_review" or "creative_ready")), unit = "个" },
                new { label = "今日新增", value = Num(projects.Count(p => p.CreatedAt >= today)), unit = "个" },
                new { label = "缺货预警", value = Num(projects.Count(p => stockByProject.GetValueOrDefault(p.Id) <= 0)), unit = "个" },
            };

            return Results.Ok(ApiEnvelope<object>.Ok(new { stats, rows, total = rows.Count }, string.Empty));
        });

        /* 新建任务：按工作流配方（可选单步/多步切片）落一条 sku_project，默认自动入队排单。 */
        group.MapPost("/products", (
            CreateProductTaskRequest? request,
            ISqlSugarClient db,
            PipelineCatalog pipelines,
            PipelineTaskQueue queue,
            HttpContext context) =>
        {
            if (request is null || string.IsNullOrWhiteSpace(request.Title))
            {
                return Results.BadRequest(ApiEnvelope<object>.Fail(
                    ErrorCodes.ValidationError, "任务名称不能为空", context.TraceIdentifier));
            }

            // 个人任务（选品 Agent 自建）不走系统工作流：不校验配方、不写 pipeline_id / 首工序，
            // 任务只是候选池的采集容器（sku_project 一行），推进/审批对它无意义。
            var isPersonal = string.Equals(request.TaskOrigin?.Trim(), "personal", StringComparison.OrdinalIgnoreCase);

            PipelineRecipe? recipe = null;
            PipelineStage? first = null;
            IReadOnlyList<string> selectedStageCodes = [];
            string? selectedStagesJson = null;

            if (!isPersonal)
            {
                var baseRecipe = pipelines.Get(request.PipelineId);
                if (baseRecipe is null)
                {
                    return Results.BadRequest(ApiEnvelope<object>.Fail(
                        ErrorCodes.ValidationError, $"工作流配方不存在: {request.PipelineId}", context.TraceIdentifier));
                }

                if (request.SelectedStages is { Count: > 0 })
                {
                    var normalized = new List<string>();
                    foreach (var rawCode in request.SelectedStages)
                    {
                        var code = (rawCode ?? string.Empty).Trim();
                        if (code.Length == 0) continue;
                        var match = baseRecipe.FindStage(code);
                        if (match is null)
                        {
                            return Results.BadRequest(ApiEnvelope<object>.Fail(
                                ErrorCodes.ValidationError, $"配方 {baseRecipe.PipelineId} 不包含工序: {code}", context.TraceIdentifier));
                        }
                        if (!normalized.Contains(match.Code, StringComparer.Ordinal))
                        {
                            normalized.Add(match.Code);
                        }
                    }

                    if (normalized.Count > 0)
                    {
                        selectedStageCodes = normalized;
                        selectedStagesJson = JsonSerializer.Serialize(normalized);
                    }
                }

                recipe = PipelineOrchestrator.ApplyStageSlice(baseRecipe, selectedStagesJson);
                first = recipe.FirstStage;
                if (first is null)
                {
                    return Results.BadRequest(ApiEnvelope<object>.Fail(
                        ErrorCodes.ValidationError, $"配方 {baseRecipe.PipelineId} 没有可执行工序", context.TraceIdentifier));
                }
            }

            string? taskParamsJson = null;
            string? fallbackCategory = null;
            if (request.TaskParams is { ValueKind: JsonValueKind.Object } paramObj)
            {
                taskParamsJson = paramObj.GetRawText();
                if (taskParamsJson.Length > 2000)
                {
                    return Results.BadRequest(ApiEnvelope<object>.Fail(
                        ErrorCodes.ValidationError, "taskParams 长度超出 2000 字符上限", context.TraceIdentifier));
                }
                if (paramObj.TryGetProperty("categoryPath", out var cp) && cp.ValueKind == JsonValueKind.String)
                {
                    fallbackCategory = cp.GetString()?.Trim();
                }
                else if (paramObj.TryGetProperty("categoryName", out var cn) && cn.ValueKind == JsonValueKind.String)
                {
                    fallbackCategory = cn.GetString()?.Trim();
                }
            }

            var categoryName = string.IsNullOrWhiteSpace(request.Category)
                ? (fallbackCategory ?? string.Empty)
                : request.Category.Trim();

            var projectNo = NextProjectNo(db);
            var now = DateTime.Now;
            var autoEnqueue = !isPersonal && request.AutoEnqueue;
            var entity = new SkuProject
            {
                ProjectNo = projectNo,
                BatchId = string.IsNullOrWhiteSpace(request.BatchId) ? string.Empty : request.BatchId.Trim(),
                Title = request.Title.Trim(),
                CategoryName = categoryName,
                SelectionSource = isPersonal ? "manual" : recipe!.TriggerSource,
                PipelineId = recipe?.PipelineId,
                CurrentStage = first?.Code,
                StageStatus = isPersonal ? null : PipelineStageStatus.Pending,
                StageNote = isPersonal
                    ? "个人任务：仅做选品采集，不走系统工作流"
                    : autoEnqueue ? "任务已创建并进入自动队列，等待排单执行" : "任务已创建，等待推进",
                Status = "scouted",
                TaskOrigin = string.IsNullOrWhiteSpace(request.TaskOrigin) ? "assigned" : request.TaskOrigin.Trim(),
                SelectedStagesJson = selectedStagesJson,
                ParentProjectNo = string.IsNullOrWhiteSpace(request.ParentProjectNo) ? null : request.ParentProjectNo.Trim(),
                TaskParamsJson = taskParamsJson,
                TaskPrompt = string.IsNullOrWhiteSpace(request.TaskPrompt) ? null : request.TaskPrompt.Trim(),
                CoverImageUrl = string.Empty,
                MinCost = 0,
                SuggestedPrice = 0,
                AvgMarginRate = 0,
                CreatedAt = now,
                UpdatedAt = now,
            };

            db.Insertable(entity).ExecuteCommand();
            var queued = autoEnqueue && queue.Enqueue(projectNo);

            return Results.Ok(ApiEnvelope<object>.Ok(new
            {
                id = projectNo,
                title = entity.Title,
                taskOrigin = isPersonal ? "personal" : "assigned",
                workflowBound = !isPersonal,
                pipelineId = recipe?.PipelineId,
                pipelineName = recipe?.Name,
                selectedStages = selectedStageCodes.Count > 0 ? selectedStageCodes : null,
                parentProjectNo = entity.ParentProjectNo,
                currentStage = first?.Code,
                currentStageName = first?.Name ?? first?.Code,
                queued,
            }, context.TraceIdentifier));
        });

        /* 抖店罗盘类目实时同步（零长存储，每次强制向探针拉取最新类目树） */
        group.MapPost("/compass/categories/sync", async (
            CompassCategoryService categoryService,
            HttpContext context,
            CancellationToken ct) =>
        {
            var result = await categoryService.FetchTreeAsync(forceRefresh: true, ct).ConfigureAwait(false);
            return Results.Ok(ApiEnvelope<object>.Ok(new
            {
                roots = result.Roots,
                totalNodes = result.TotalNodes,
                leafCount = result.LeafCount,
                syncedAt = result.SyncedAt,
            }, context.TraceIdentifier));
        });

        /// 任务编号：T-yyyyMMdd-NN（按当天已有任务顺延，最多 99）
        static string NextProjectNo(ISqlSugarClient db)
        {
            var prefix = "T-" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "-";
            var existing = db.Queryable<SkuProject>()
                .Where(p => p.ProjectNo.StartsWith(prefix))
                .Select(p => p.ProjectNo)
                .ToList();
            var next = existing
                .Select(no => int.TryParse(no[prefix.Length..], out var n) ? n : 0)
                .DefaultIfEmpty(0)
                .Max() + 1;
            return prefix + next.ToString("00", CultureInfo.InvariantCulture);
        }

        /* ------------------------------ 订单履约 ------------------------------ */
        group.MapGet("/orders", (
            ISqlSugarClient db,
            [FromQuery] string? keyword,
            [FromQuery] string? status) =>
        {
            var orders = db.Queryable<EcomOrder>().ToList();
            var items = db.Queryable<EcomOrderItem>().ToList();
            var shops = db.Queryable<StoreInstance>().ToList().ToDictionary(s => s.ShopId, s => s.ShopName);

            var itemsByOrder = items.GroupBy(i => i.OrderId).ToDictionary(g => g.Key, g => g.ToList());

            var rows = orders
                .OrderByDescending(o => o.PaidAt ?? o.CreatedAt)
                .Select(o =>
                {
                    var meta = FulfillmentStatus.TryGetValue(o.FulfillmentStatus ?? string.Empty, out var m) ? m : ("未知状态", "slate");
                    var aftersale = !string.IsNullOrEmpty(o.AftersaleStatus) && o.AftersaleStatus != "none";
                    var own = itemsByOrder.GetValueOrDefault(o.Id) ?? [];
                    var itemsText = own.Count == 0
                        ? "—"
                        : string.Join(" + ", own.Select(i =>
                            string.IsNullOrEmpty(i.SpecName)
                                ? $"{i.Title} ×{i.Quantity}"
                                : $"{i.Title}({i.SpecName}) ×{i.Quantity}"));

                    return new
                    {
                        id = o.PlatformOrderId,
                        shop = shops.GetValueOrDefault(o.ShopId) ?? o.ShopId,
                        amount = Money(o.OrderAmount),
                        items = itemsText,
                        status = aftersale ? "售后中" : meta.Item1,
                        tone = aftersale ? "rose" : meta.Item2,
                        rawStatus = o.FulfillmentStatus,
                        aftersale,
                        eta = Stamp(o.PaidAt ?? o.CreatedAt),
                        profit = Money(o.EstimatedProfit),
                    };
                })
                .ToList();

            if (!string.IsNullOrWhiteSpace(keyword))
            {
                var kw = keyword.Trim();
                rows = rows.Where(r =>
                        r.id.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                        r.shop.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                        r.items.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            if (!string.IsNullOrWhiteSpace(status) && !string.Equals(status, "all", StringComparison.OrdinalIgnoreCase))
            {
                rows = string.Equals(status, "aftersale", StringComparison.OrdinalIgnoreCase)
                    ? rows.Where(r => r.aftersale).ToList()
                    : rows.Where(r => string.Equals(r.rawStatus, status, StringComparison.OrdinalIgnoreCase)).ToList();
            }

            var today = DateTime.Today;
            var todayOrders = orders.Where(o => (o.PaidAt ?? o.CreatedAt) >= today).ToList();
            var stats = new object[]
            {
                new { label = "今日订单", value = Num(todayOrders.Count), unit = "单" },
                new
                {
                    label = "已发货",
                    value = Num(orders.Count(o => o.FulfillmentStatus == "shipped")),
                    unit = "单"
                },
                new
                {
                    label = "待发货",
                    value = Num(orders.Count(o => o.FulfillmentStatus is "pending_purchase" or "purchasing" or "awaiting_tracking")),
                    unit = "单"
                },
                new
                {
                    label = "售后中",
                    value = Num(orders.Count(o => !string.IsNullOrEmpty(o.AftersaleStatus) && o.AftersaleStatus != "none")),
                    unit = "单"
                },
            };

            return Results.Ok(ApiEnvelope<object>.Ok(new { stats, rows, total = rows.Count }, string.Empty));
        });

        /* ------------------------------ 工作台聚合 ------------------------------ */
        group.MapGet("/dashboard", (ISqlSugarClient db, IApprovalStore approvals) =>
        {
            var today = DateTime.Today;
            var orders = db.Queryable<EcomOrder>().ToList();
            var todayOrders = orders.Where(o => (o.PaidAt ?? o.CreatedAt) >= today).ToList();
            var projects = db.Queryable<SkuProject>().ToList();
            var pending = approvals.List(ApprovalStatus.Pending, 100);

            var sales = todayOrders.Sum(o => o.OrderAmount);
            var profit = todayOrders.Sum(o => o.EstimatedProfit);
            var margin = sales > 0 ? profit / sales * 100m : 0m;

            var kpis = new object[]
            {
                new
                {
                    id = "sales",
                    label = "今日总销售额",
                    prefix = "¥",
                    value = sales.ToString("N2", CultureInfo.InvariantCulture),
                    unit = "",
                    delta = "",
                    deltaTone = "up",
                    meta = $"来自 {todayOrders.Count} 笔已付款订单（真实业务表）",
                    warn = false,
                },
                new
                {
                    id = "orders",
                    label = "今日订单量",
                    prefix = "",
                    value = Num(todayOrders.Count),
                    unit = "单",
                    delta = "",
                    deltaTone = "up",
                    meta = $"待发货 {orders.Count(o => o.FulfillmentStatus is "pending_purchase" or "purchasing" or "awaiting_tracking")} 单 · 已发货 {orders.Count(o => o.FulfillmentStatus == "shipped")} 单",
                    warn = false,
                },
                new
                {
                    id = "profit",
                    label = "今日预估毛利",
                    prefix = "¥",
                    value = profit.ToString("N2", CultureInfo.InvariantCulture),
                    unit = "",
                    delta = "",
                    deltaTone = "up",
                    meta = $"毛利率 {margin.ToString("N1", CultureInfo.InvariantCulture)}%",
                    warn = false,
                },
                new
                {
                    id = "hitl",
                    label = "待我审批（HITL）",
                    prefix = "",
                    value = Num(pending.Count),
                    unit = "项",
                    warn = pending.Count > 0,
                    delta = "",
                    deltaTone = "up",
                    meta = pending.Count > 0
                        ? $"最早 {pending.Min(p => p.CreatedAt).ToLocalTime():HH:mm} 提交"
                        : "暂无待审批事项",
                },
            };

            var pipeline = new object[]
            {
                new { label = "选品中", count = projects.Count(p => p.Status == "scouted"), tone = "amber" },
                new { label = "寻源比价", count = projects.Count(p => p.Status == "sourced"), tone = "cyan" },
                new { label = "素材制作", count = projects.Count(p => p.Status == "creative_ready"), tone = "green" },
                new { label = "待质检审核", count = projects.Count(p => p.Status == "pending_review"), tone = "violet" },
                new { label = "今日已上架", count = projects.Count(p => p.Status == "published" && p.UpdatedAt >= today), tone = "slate" },
            };

            return Results.Ok(ApiEnvelope<object>.Ok(new { kpis, pipeline }, string.Empty));
        });
    }
}
