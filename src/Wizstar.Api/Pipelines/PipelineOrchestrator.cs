using System.Text.Json;
using SqlSugar;
using Wizstar.Contracts;
using Wizstar.Data.Entities.Business;

namespace Wizstar.Api.Pipelines;

/// <summary>商品在流水线上的持久化快照（只含状态机需要的字段）。</summary>
public sealed record PipelineProjectSnapshot(
    string ProjectNo,
    string? SelectionSource,
    string? PipelineId,
    string? CurrentStage,
    string? StageStatus,
    string? StageNote,
    string? TaskOrigin = null,
    string? SelectedStagesJson = null);

/// <summary>工序执行结果：成功带备注，阻塞（如触发 HITL 审批）置 blocked，失败带可展示原因。</summary>
public sealed record StageExecutionResult(bool Success, string? Note, string? Message, bool Blocked = false)
{
    public static StageExecutionResult Ok(string? note = null) => new(true, note, null, false);

    public static StageExecutionResult Pending(string note) => new(false, note, note, true);

    public static StageExecutionResult Fail(string message) => new(false, null, message, false);
}

/// <summary>执行器上下文。</summary>
public sealed record PipelineStageContext(
    string ProjectNo,
    PipelineProjectSnapshot Project,
    PipelineRecipe Recipe,
    PipelineStage Stage);

/// <summary>
/// 工序执行器：按 <see cref="Code"/> 与 YAML 的 stage.code 对应注册。
/// 未注册执行器的自动工序会检查 <see cref="IAgentStageExecutor"/>；仍无处理者才置 blocked。
/// </summary>
public interface IPipelineStageExecutor
{
    string Code { get; }

    Task<StageExecutionResult> ExecuteAsync(PipelineStageContext context, CancellationToken cancellationToken);
}

/// <summary>通用 Agent 工序兜底执行器：当配方工序配置了 agent 且无专用代码执行器时接管执行。</summary>
public interface IAgentStageExecutor
{
    Task<StageExecutionResult> ExecuteAsync(PipelineStageContext context, CancellationToken cancellationToken);
}

/// <summary>流水线工程存储抽象（生产走 MySQL，测试可注入内存实现）。</summary>
public interface IPipelineProjectStore
{
    PipelineProjectSnapshot? Find(string projectNo);

    void Save(PipelineProjectSnapshot snapshot);
}

/// <summary>sku_project 的 SqlSugar 实现。</summary>
public sealed class SqlPipelineProjectStore(ISqlSugarClient db) : IPipelineProjectStore
{
    public PipelineProjectSnapshot? Find(string projectNo)
    {
        var row = db.Queryable<SkuProject>().First(p => p.ProjectNo == projectNo);
        return row is null
            ? null
            : new PipelineProjectSnapshot(
                row.ProjectNo, row.SelectionSource, row.PipelineId,
                row.CurrentStage, row.StageStatus, row.StageNote, row.TaskOrigin, row.SelectedStagesJson);
    }

    public void Save(PipelineProjectSnapshot snapshot)
    {
        db.Updateable<SkuProject>()
            .SetColumns(p => p.PipelineId == snapshot.PipelineId)
            .SetColumns(p => p.CurrentStage == snapshot.CurrentStage)
            .SetColumns(p => p.StageStatus == snapshot.StageStatus)
            .SetColumns(p => p.StageNote == snapshot.StageNote)
            .SetColumns(p => p.UpdatedAt == DateTime.Now)
            .Where(p => p.ProjectNo == snapshot.ProjectNo)
            .ExecuteCommand();
    }
}

/// <summary>前端渲染色板：工序视图。</summary>
public sealed record PipelineStageView(
    string Code,
    string? Name,
    string Type,
    string? Agent,
    string? Skill,
    string? Mode,
    string? Panel,
    string? AutoRule,
    string? Next,
    string Status);

/// <summary>前端渲染：整条流水线状态。</summary>
public sealed record PipelineStateView(
    string ProjectNo,
    string? PipelineId,
    string? PipelineName,
    string? TriggerSource,
    string? CurrentStage,
    string? CurrentStageName,
    string StageStatus,
    string? StageNote,
    string? StagePanel,
    int StageIndex,
    int StageTotal,
    bool Completed,
    bool CanAdvance,
    bool CanApprove,
    bool CanCompleteManually,
    string? Error,
    IReadOnlyList<PipelineStageView> Stages);

/// <summary>
/// 流水线推进引擎（指挥官）。
///
/// 红线：这里没有任何 `if (source == "douyin") ...` 的来源分支——
/// 来源只用于「按 YAML 的 trigger_source 找配方」，之后一律按配方 next 指针推进。
/// 新增选品渠道 = 新增一个 YAML +（可选）注册工序执行器，本文件不需要改。
/// </summary>
public sealed class PipelineOrchestrator(
    IPipelineProjectStore store,
    PipelineCatalog catalog,
    IEnumerable<IPipelineStageExecutor> executors,
    ILogger<PipelineOrchestrator> logger,
    PipelineRunControl? runControl = null,
    IAgentStageExecutor? agentExecutor = null)
{
    private const string DoneNote = "流水线已完成";
    private readonly PipelineRunControl _runControl = runControl ?? new PipelineRunControl();

    public PipelineStateView GetState(string projectNo)
    {
        var project = RequireProject(projectNo);
        if (IsPersonal(project))
        {
            return Personal(project);
        }
        var recipe = ResolveRecipe(project);
        if (recipe is null)
        {
            return Unconfigured(project);
        }

        var stage = recipe.FindStage(project.CurrentStage) ?? recipe.FirstStage;
        var status = Normalize(project.StageStatus);
        return BuildState(project, recipe, stage, status);
    }

    /// <summary>推进：自动节点找执行器跑，闸口挂起等待人工，完成后自动跳下一站直到停下。</summary>
    public async Task<PipelineStateView> AdvanceAsync(string projectNo, CancellationToken cancellationToken = default)
    {
        var project = RequireProject(projectNo);
        RejectWorkflowAction(project, "推进");
        var recipe = ResolveRecipe(project)
            ?? throw ApiException.Validation($"选品来源「{project.SelectionSource}」未配置工作流配方（pipelines/*.yaml）");

        var stage = recipe.FindStage(project.CurrentStage) ?? recipe.FirstStage;
        if (stage is null)
        {
            throw ApiException.Validation($"配方 {recipe.PipelineId} 没有可执行工序");
        }

        var status = Normalize(project.StageStatus);
        if (status == PipelineStageStatus.Cancelled)
        {
            throw ApiException.Validation("任务已终止，无法继续推进；请新建任务后重试");
        }
        if (status == PipelineStageStatus.Paused)
        {
            throw ApiException.Validation("任务已暂停，请先恢复后再推进");
        }
        var projectNow = project with { PipelineId = recipe.PipelineId };
        using var runLease = _runControl.Begin(projectNo, cancellationToken);
        var runToken = runLease.Token;

        // 已完成的上一站：先进入下一站
        if (status == PipelineStageStatus.Completed)
        {
            if (string.IsNullOrWhiteSpace(stage.Next))
            {
                return BuildState(projectNow, recipe, stage, PipelineStageStatus.Completed);
            }
            stage = recipe.FindStage(stage.Next)!;
            status = PipelineStageStatus.Pending;
            projectNow = Persist(projectNow, recipe, stage, status, null);
        }

        for (var guard = 0; guard <= recipe.Stages.Count + 1; guard++)
        {
            if (_runControl.Reason(projectNo) is not null)
            {
                return BuildStoppedState(projectNo, recipe, stage);
            }
            runToken.ThrowIfCancellationRequested();

            if (stage.IsHumanGate)
            {
                if (!stage.RequireHuman)
                {
                    // 闸口关闭「需人工确认」：自动放行，继续下一站
                    projectNow = Persist(projectNow, recipe, stage, PipelineStageStatus.Completed,
                        "闸口未开启人工确认，已自动放行");
                    if (string.IsNullOrWhiteSpace(stage.Next))
                    {
                        return BuildState(projectNow, recipe, stage, PipelineStageStatus.Completed);
                    }
                    stage = recipe.FindStage(stage.Next)!;
                    projectNow = Persist(projectNow, recipe, stage, PipelineStageStatus.Pending, null);
                    continue;
                }

                // 闸口开启人工确认：重置为待审提示并挂起（驳回后重新推进不残留旧意见）
                projectNow = Persist(projectNow, recipe, stage, PipelineStageStatus.WaitingHuman, "等待人工审核");
                return BuildState(projectNow, recipe, stage, PipelineStageStatus.WaitingHuman);
            }

            var executor = FindExecutor(stage.Code);
            var hasAgentFallback = executor is null
                && agentExecutor is not null
                && !string.IsNullOrWhiteSpace(stage.Agent);
            if (executor is null && !hasAgentFallback)
            {
                var reason = $"工序 {stage.Code} 未接入执行器（agent={stage.Agent ?? "-"}, skill={stage.Skill ?? "-"}），需人工完成后继续";
                projectNow = Persist(projectNow, recipe, stage, PipelineStageStatus.Blocked, reason);
                logger.LogInformation("流水线阻塞: {Project} stage={Stage} 原因={Reason}", projectNo, stage.Code, reason);
                return BuildState(projectNow, recipe, stage, PipelineStageStatus.Blocked);
            }

            projectNow = Persist(projectNow, recipe, stage, PipelineStageStatus.Running, null);
            StageExecutionResult result;
            try
            {
                var stageContext = new PipelineStageContext(projectNo, projectNow, recipe, stage);
                result = executor is not null
                    ? await executor.ExecuteAsync(stageContext, runToken).ConfigureAwait(false)
                    : await agentExecutor!.ExecuteAsync(stageContext, runToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // 暂停 / 终止：数据库状态已由控制端点落盘，按最新状态收口。
                return BuildStoppedState(projectNo, recipe, stage);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "流水线工序执行异常: {Project} stage={Stage}", projectNo, stage.Code);
                projectNow = Persist(projectNow, recipe, stage, PipelineStageStatus.Failed, ex.Message);
                return BuildState(projectNow, recipe, stage, PipelineStageStatus.Failed);
            }

            if (_runControl.Reason(projectNo) is not null)
            {
                return BuildStoppedState(projectNo, recipe, stage);
            }

            if (result.Blocked)
            {
                var blockReason = result.Note ?? result.Message ?? "等待外部或人工审批";
                projectNow = Persist(projectNow, recipe, stage, PipelineStageStatus.Blocked, blockReason);
                logger.LogInformation("流水线挂起等待审批: {Project} stage={Stage} note={Note}", projectNo, stage.Code, blockReason);
                return BuildState(projectNow, recipe, stage, PipelineStageStatus.Blocked);
            }

            if (!result.Success)
            {
                projectNow = Persist(projectNow, recipe, stage, PipelineStageStatus.Failed, result.Message ?? "执行失败");
                return BuildState(projectNow, recipe, stage, PipelineStageStatus.Failed);
            }

            projectNow = Persist(projectNow, recipe, stage, PipelineStageStatus.Completed, result.Note);

            if (string.IsNullOrWhiteSpace(stage.Next))
            {
                logger.LogInformation("流水线完成: {Project} pipeline={Pipeline}", projectNo, recipe.PipelineId);
                return BuildState(projectNow, recipe, stage, PipelineStageStatus.Completed);
            }

            stage = recipe.FindStage(stage.Next)!;
            projectNow = Persist(projectNow, recipe, stage, PipelineStageStatus.Pending, null);
        }

        throw ApiException.Internal($"流水线推进超过最大步数（{recipe.Stages.Count}），疑似配方存在环");
    }

    /// <summary>人工闸口审批：通过则标记完成并继续推进；驳回置 failed（可再次审批）。</summary>
    public async Task<PipelineStateView> ApproveAsync(
        string projectNo, bool approved, string? note, CancellationToken cancellationToken = default)
    {
        var project = RequireProject(projectNo);
        RejectWorkflowAction(project, "审批");
        var recipe = ResolveRecipe(project)
            ?? throw ApiException.Validation($"选品来源「{project.SelectionSource}」未配置工作流配方（pipelines/*.yaml）");

        var stage = recipe.FindStage(project.CurrentStage) ?? recipe.FirstStage;
        if (stage is null)
        {
            throw ApiException.Validation($"配方 {recipe.PipelineId} 没有可执行工序");
        }
        if (Normalize(project.StageStatus) == PipelineStageStatus.Cancelled)
        {
            throw ApiException.Validation("任务已终止，无法审批；请新建任务后重试");
        }
        if (Normalize(project.StageStatus) == PipelineStageStatus.Paused)
        {
            throw ApiException.Validation("任务已暂停，请先恢复后再审批");
        }
        if (!stage.IsHumanGate)
        {
            throw ApiException.Validation("当前工序不是人工审核闸口，无需审批");
        }
        if (Normalize(project.StageStatus) != PipelineStageStatus.WaitingHuman)
        {
            throw ApiException.Validation("当前工序不在待审核状态");
        }

        var projectNow = project with { PipelineId = recipe.PipelineId };
        if (!approved)
        {
            var reason = string.IsNullOrWhiteSpace(note) ? "人工驳回" : note!.Trim();
            projectNow = Persist(projectNow, recipe, stage, PipelineStageStatus.Failed, reason);
            logger.LogInformation("人工驳回: {Project} stage={Stage} 原因={Reason}", projectNo, stage.Code, reason);
            return BuildState(projectNow, recipe, stage, PipelineStageStatus.Failed);
        }

        projectNow = Persist(projectNow, recipe, stage, PipelineStageStatus.Completed,
            string.IsNullOrWhiteSpace(note) ? "人工审核通过" : note!.Trim());

        // 闸口通过后自动进入下一站（下一站的自动/闸口语义由配方决定）
        return await AdvanceAsync(projectNo, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>人工完成当前自动工序（执行器未接线 / 线下已处理），完成后自动推进。</summary>
    public async Task<PipelineStateView> CompleteCurrentAsync(
        string projectNo, string? note, CancellationToken cancellationToken = default)
    {
        var project = RequireProject(projectNo);
        RejectWorkflowAction(project, "标记完成");
        var recipe = ResolveRecipe(project)
            ?? throw ApiException.Validation($"选品来源「{project.SelectionSource}」未配置工作流配方（pipelines/*.yaml）");

        var stage = recipe.FindStage(project.CurrentStage) ?? recipe.FirstStage;
        if (stage is null)
        {
            throw ApiException.Validation($"配方 {recipe.PipelineId} 没有可执行工序");
        }
        if (Normalize(project.StageStatus) == PipelineStageStatus.Cancelled)
        {
            throw ApiException.Validation("任务已终止，无法标记完成；请新建任务后重试");
        }
        if (Normalize(project.StageStatus) == PipelineStageStatus.Paused)
        {
            throw ApiException.Validation("任务已暂停，请先恢复后再标记完成");
        }
        if (stage.IsHumanGate)
        {
            throw ApiException.Validation("人工闸口请使用审批接口（通过/驳回），不能直接标记完成");
        }

        var projectNow = project with { PipelineId = recipe.PipelineId };
        projectNow = Persist(projectNow, recipe, stage, PipelineStageStatus.Completed,
            string.IsNullOrWhiteSpace(note) ? "人工标记完成" : note!.Trim());

        return await AdvanceAsync(projectNo, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>人工暂停：保留现场并中断当前运行；恢复后从当前工序继续。</summary>
    public PipelineStateView Pause(string projectNo, string? note)
    {
        var project = RequireProject(projectNo);
        RejectWorkflowAction(project, "暂停");
        var recipe = ResolveRecipe(project)
            ?? throw ApiException.Validation($"选品来源「{project.SelectionSource}」未配置工作流配方（pipelines/*.yaml）");

        var stage = recipe.FindStage(project.CurrentStage) ?? recipe.FirstStage;
        if (stage is null)
        {
            throw ApiException.Validation($"配方 {recipe.PipelineId} 没有可执行工序");
        }
        var status = Normalize(project.StageStatus);
        if (status == PipelineStageStatus.Completed)
        {
            throw ApiException.Validation("任务已完成，无需暂停");
        }
        if (status == PipelineStageStatus.Cancelled)
        {
            throw ApiException.Validation("任务已终止，不能暂停");
        }
        if (status == PipelineStageStatus.Paused)
        {
            return BuildState(project, recipe, stage, PipelineStageStatus.Paused);
        }

        _runControl.Stop(projectNo, "pause");
        var projectNow = Persist(project with { PipelineId = recipe.PipelineId }, recipe, stage,
            PipelineStageStatus.Paused,
            string.IsNullOrWhiteSpace(note) ? "人工暂停：已中断后续工序分派" : note!.Trim());
        logger.LogInformation("任务已暂停: {Project} stage={Stage}", projectNo, stage.Code);
        return BuildState(projectNow, recipe, stage, PipelineStageStatus.Paused);
    }

    /// <summary>恢复暂停任务：回到 pending 后按配方继续推进当前工序。</summary>
    public async Task<PipelineStateView> ResumeAsync(
        string projectNo, string? note, CancellationToken cancellationToken = default)
    {
        var project = RequireProject(projectNo);
        RejectWorkflowAction(project, "恢复");
        var recipe = ResolveRecipe(project)
            ?? throw ApiException.Validation($"选品来源「{project.SelectionSource}」未配置工作流配方（pipelines/*.yaml）");

        var stage = recipe.FindStage(project.CurrentStage) ?? recipe.FirstStage;
        if (stage is null)
        {
            throw ApiException.Validation($"配方 {recipe.PipelineId} 没有可执行工序");
        }
        var status = Normalize(project.StageStatus);
        if (status == PipelineStageStatus.Completed)
        {
            throw ApiException.Validation("任务已完成，无需恢复");
        }
        if (status == PipelineStageStatus.Cancelled)
        {
            throw ApiException.Validation("任务已终止，不能恢复");
        }
        if (status != PipelineStageStatus.Paused)
        {
            throw ApiException.Validation("任务当前未暂停");
        }

        Persist(project with { PipelineId = recipe.PipelineId }, recipe, stage,
            PipelineStageStatus.Pending,
            string.IsNullOrWhiteSpace(note) ? "人工恢复，继续推进" : note!.Trim());
        logger.LogInformation("任务已恢复: {Project} stage={Stage}", projectNo, stage.Code);
        return await AdvanceAsync(projectNo, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>人工终止任务：当前工序置 cancelled，后续推进/审批一律拒绝。</summary>
    public PipelineStateView Cancel(string projectNo, string? note)
    {
        var project = RequireProject(projectNo);
        // 个人任务没有工作流工序：终止 = 关闭任务单，候选池数据保留可追溯
        if (IsPersonal(project))
        {
            var closed = project with
            {
                StageStatus = PipelineStageStatus.Cancelled,
                StageNote = string.IsNullOrWhiteSpace(note) ? "个人任务已终止" : note!.Trim(),
            };
            store.Save(closed);
            logger.LogInformation("个人任务已终止: {Project}", projectNo);
            return Personal(closed);
        }
        var recipe = ResolveRecipe(project)
            ?? throw ApiException.Validation($"选品来源「{project.SelectionSource}」未配置工作流配方（pipelines/*.yaml）");

        var stage = recipe.FindStage(project.CurrentStage) ?? recipe.FirstStage;
        if (stage is null)
        {
            throw ApiException.Validation($"配方 {recipe.PipelineId} 没有可执行工序");
        }
        var status = Normalize(project.StageStatus);
        if (status == PipelineStageStatus.Completed)
        {
            throw ApiException.Validation("任务已完成，无需终止");
        }
        if (status == PipelineStageStatus.Cancelled)
        {
            throw ApiException.Validation("任务已终止");
        }

        _runControl.Stop(projectNo, "cancel");
        var projectNow = Persist(project with { PipelineId = recipe.PipelineId }, recipe, stage,
            PipelineStageStatus.Cancelled, string.IsNullOrWhiteSpace(note) ? "人工终止" : note!.Trim());
        logger.LogInformation("任务已终止: {Project} stage={Stage} note={Note}", projectNo, stage.Code, projectNow.StageNote);
        return BuildState(projectNow, recipe, stage, PipelineStageStatus.Cancelled);
    }

    // ---------------------------------------------------------------- 内部

    private PipelineProjectSnapshot RequireProject(string projectNo)
    {
        if (string.IsNullOrWhiteSpace(projectNo))
        {
            throw ApiException.Validation("projectNo 不能为空");
        }
        return store.Find(projectNo.Trim())
            ?? throw ApiException.Validation($"商品不存在: {projectNo}");
    }

    /// <summary>先按已绑定配方，再按来源映射（都由 YAML 声明），再应用「可拆可合」自定义工序切片。</summary>
    private PipelineRecipe? ResolveRecipe(PipelineProjectSnapshot project)
    {
        var recipe = catalog.Get(project.PipelineId) ?? catalog.ResolveBySource(project.SelectionSource);
        return recipe is null ? null : ApplyStageSlice(recipe, project.SelectedStagesJson);
    }

    /// <summary>
    /// 可拆可合切片：按任务选择的工序 code 集合裁剪配方并按顺序重连 Next 指针；
    /// 未指定或解析为空时返回完整配方，保证向后兼容。
    /// </summary>
    public static PipelineRecipe ApplyStageSlice(PipelineRecipe recipe, string? selectedStagesJson)
    {
        var codes = ParseSelectedStages(selectedStagesJson);
        if (codes.Count == 0)
        {
            return recipe;
        }

        var selected = new List<PipelineStage>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var code in codes)
        {
            var stage = recipe.FindStage(code);
            if (stage is null || !seen.Add(stage.Code))
            {
                continue;
            }
            selected.Add(new PipelineStage
            {
                Code = stage.Code,
                Name = stage.Name,
                Type = stage.Type,
                Agent = stage.Agent,
                Skill = stage.Skill,
                Mode = stage.Mode,
                Panel = stage.Panel,
                AutoRule = stage.AutoRule,
                RequireHuman = stage.RequireHuman,
                Next = null,
            });
        }

        if (selected.Count == 0)
        {
            return recipe;
        }

        for (var i = 0; i < selected.Count - 1; i++)
        {
            selected[i].Next = selected[i + 1].Code;
        }
        selected[^1].Next = null;

        return new PipelineRecipe
        {
            PipelineId = recipe.PipelineId,
            Name = recipe.Name,
            TriggerSource = recipe.TriggerSource,
            Description = recipe.Description,
            Enabled = recipe.Enabled,
            Stages = selected,
        };
    }

    public static IReadOnlyList<string> ParseSelectedStages(string? selectedStagesJson)
    {
        if (string.IsNullOrWhiteSpace(selectedStagesJson))
        {
            return [];
        }
        try
        {
            var parsed = JsonSerializer.Deserialize<List<string>>(selectedStagesJson);
            return parsed?
                .Select(s => (s ?? string.Empty).Trim())
                .Where(s => s.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>个人任务（选品 Agent 自建）不挂工作流：只做候选池采集，推进/审批/暂停对它无意义。</summary>
    private static bool IsPersonal(PipelineProjectSnapshot project) =>
        string.Equals(project.TaskOrigin?.Trim(), "personal", StringComparison.OrdinalIgnoreCase);

    /// <summary>个人任务里不属于工作流的操作，统一给出可读拒绝，而不是「未匹配配方」。</summary>
    private static void RejectWorkflowAction(PipelineProjectSnapshot project, string action)
    {
        if (IsPersonal(project))
        {
            throw ApiException.Validation($"个人任务不走系统工作流，无需{action}");
        }
    }

    private IPipelineStageExecutor? FindExecutor(string code) =>
        executors.FirstOrDefault(e => string.Equals(e.Code, code, StringComparison.OrdinalIgnoreCase));

    /// <summary>写库并返回最新快照：状态视图必须用返回值，不能再用旧快照，否则 note/status 会滞后。</summary>
    private PipelineProjectSnapshot Persist(
        PipelineProjectSnapshot project, PipelineRecipe recipe, PipelineStage stage, string status, string? note)
    {
        var updated = project with
        {
            PipelineId = recipe.PipelineId,
            CurrentStage = stage.Code,
            StageStatus = status,
            StageNote = note,
        };
        store.Save(updated);
        return updated;
    }

    private static string Normalize(string? status) =>
        string.IsNullOrWhiteSpace(status) ? PipelineStageStatus.Pending : status!.Trim();

    /// <summary>个人任务的「无工作流」状态：没有工序、没有推进/审批能力，也不伪造 Error。</summary>
    private static PipelineStateView Personal(PipelineProjectSnapshot project) => new(
        project.ProjectNo,
        null,
        null,
        project.SelectionSource,
        null,
        null,
        Normalize(project.StageStatus),
        project.StageNote,
        null,
        0,
        0,
        false,
        false,
        false,
        false,
        null,
        []);

    private static PipelineStateView Unconfigured(PipelineProjectSnapshot project) => new(
        project.ProjectNo,
        project.PipelineId,
        null,
        project.SelectionSource,
        project.CurrentStage,
        null,
        Normalize(project.StageStatus),
        project.StageNote,
        null,
        0,
        0,
        false,
        false,
        false,
        false,
        $"选品来源「{project.SelectionSource ?? "未设置"}」未匹配到工作流配方：请在 pipelines/ 下新增 YAML 并声明 trigger_source",
        []);

    /// <summary>被暂停/终止信号打断后，以数据库最新状态收口，绝不覆盖人工操作。</summary>
    private PipelineStateView BuildStoppedState(string projectNo, PipelineRecipe recipe, PipelineStage fallbackStage)
    {
        var latest = RequireProject(projectNo);
        var status = Normalize(latest.StageStatus);
        var stage = recipe.FindStage(latest.CurrentStage) ?? fallbackStage;
        var reason = _runControl.Reason(projectNo);

        // 终态优先，避免「暂停」信号把并发落库的「终止 / 完成」覆盖掉。
        if (status is PipelineStageStatus.Cancelled or PipelineStageStatus.Completed)
        {
            return BuildState(latest with { PipelineId = recipe.PipelineId }, recipe, stage, status);
        }

        // 控制端点先发信号再落库时，执行循环可能先读到旧 status；这里按信号补齐终态，
        // 确保取消/暂停不会被后续 Persist(running/pending) 覆盖。
        if (string.Equals(reason, "pause", StringComparison.Ordinal)
            && status != PipelineStageStatus.Paused)
        {
            latest = Persist(latest with { PipelineId = recipe.PipelineId }, recipe, stage,
                PipelineStageStatus.Paused, "人工暂停：已中断后续工序分派");
            status = PipelineStageStatus.Paused;
        }
        else if (string.Equals(reason, "cancel", StringComparison.Ordinal)
                 && status != PipelineStageStatus.Cancelled)
        {
            latest = Persist(latest with { PipelineId = recipe.PipelineId }, recipe, stage,
                PipelineStageStatus.Cancelled, "人工终止");
            status = PipelineStageStatus.Cancelled;
        }

        return BuildState(latest with { PipelineId = recipe.PipelineId }, recipe, stage, status);
    }

    private static PipelineStateView BuildState(
        PipelineProjectSnapshot project, PipelineRecipe recipe, PipelineStage stage, string status)
    {
        var index = recipe.IndexOf(stage.Code);
        var completed = string.Equals(status, PipelineStageStatus.Completed)
                        && string.IsNullOrWhiteSpace(stage.Next);
        var stopped = string.Equals(status, PipelineStageStatus.Cancelled)
                      || string.Equals(status, PipelineStageStatus.Paused);

        var stages = recipe.Stages
            .Select((s, i) => new PipelineStageView(
                s.Code, s.Name, s.Type, s.Agent, s.Skill, s.Mode, s.Panel, s.AutoRule, s.Next,
                i < index ? PipelineStageStatus.Completed
                    : i == index ? status
                    : PipelineStageStatus.Pending))
            .ToList();

        return new PipelineStateView(
            project.ProjectNo,
            recipe.PipelineId,
            recipe.Name,
            recipe.TriggerSource,
            stage.Code,
            stage.Name ?? stage.Code,
            status,
            project.StageNote,
            stage.Panel,
            index + 1,
            recipe.Stages.Count,
            completed,
            !completed && !stopped,
            stage.IsHumanGate && string.Equals(status, PipelineStageStatus.WaitingHuman),
            !stage.IsHumanGate && !stopped
                && status is PipelineStageStatus.Pending or PipelineStageStatus.Blocked or PipelineStageStatus.Failed,
            null,
            stages);
    }
}
