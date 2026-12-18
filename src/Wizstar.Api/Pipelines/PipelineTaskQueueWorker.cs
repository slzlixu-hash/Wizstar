using System.Text.Json;
using SqlSugar;
using Wizstar.Agents.Audit;
using Wizstar.Data.Entities.Business;

namespace Wizstar.Api.Pipelines;

/// <summary>
/// 流水线后台 FIFO 串行调度器：
/// 1) 启动时扫描重启遗留的未完成任务，重置 running 状态为 pending 并挂到恢复确认清单，等操作者决定是否继续；
/// 2) 消费 FIFO 队列逐个调用 <see cref="PipelineOrchestrator.AdvanceAsync"/>，遇人工闸口/HITL 自动挂起并让出通道跑下一条。
/// </summary>
public sealed class PipelineTaskQueueWorker(
    PipelineTaskQueue queue,
    PipelineOrchestrator orchestrator,
    ISqlSugarClient db,
    PipelineCatalog pipelines,
    IAuditTrail audit,
    ILogger<PipelineTaskQueueWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await ScanInterruptedTasksAsync(stoppingToken).ConfigureAwait(false);

        while (!stoppingToken.IsCancellationRequested)
        {
            string projectNo;
            try
            {
                projectNo = await queue.DequeueNextAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                var row = await db.Queryable<SkuProject>()
                    .FirstAsync(p => p.ProjectNo == projectNo, stoppingToken)
                    .ConfigureAwait(false);

                if (row is null
                    || string.Equals(row.Status, "archived", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(row.TaskOrigin, "personal", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var currentStatus = (row.StageStatus ?? PipelineStageStatus.Pending).Trim().ToLowerInvariant();
                if (currentStatus is PipelineStageStatus.Paused
                    or PipelineStageStatus.Cancelled
                    or PipelineStageStatus.Completed
                    or PipelineStageStatus.WaitingHuman)
                {
                    continue;
                }

                logger.LogInformation("队列开始推进流水线任务: {Project} stage={Stage}", projectNo, row.CurrentStage);
                var state = await orchestrator.AdvanceAsync(projectNo, stoppingToken).ConfigureAwait(false);
                logger.LogInformation("队列推进结束: {Project} stage={Stage} status={Status}",
                    projectNo, state.CurrentStage, state.StageStatus);

                try
                {
                    await audit.RecordAsync(new AuditTrailEntry(
                        "commander",
                        "pipeline:" + projectNo,
                        "queue:" + projectNo,
                        "pipeline",
                        "pipeline_queue_run",
                        "read",
                        JsonSerializer.Serialize(new { projectNo }),
                        JsonSerializer.Serialize(new { state.PipelineId, state.CurrentStage, state.StageStatus, state.StageNote }),
                        state.StageStatus == PipelineStageStatus.Failed ? "failed" : "executed",
                        null,
                        state.StageStatus == PipelineStageStatus.Failed ? state.StageNote : null,
                        0,
                        null,
                        null,
                        null), CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "队列执行写审计轨迹失败（不影响主流程）: {Project}", projectNo);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "队列推进任务异常: {Project}", projectNo);
            }
            finally
            {
                queue.MarkFinished(projectNo);
            }
        }
    }

    private async Task ScanInterruptedTasksAsync(CancellationToken ct)
    {
        try
        {
            var rows = await db.Queryable<SkuProject>()
                .Where(p => p.PipelineId != null && p.PipelineId != ""
                    && (p.TaskOrigin == null || p.TaskOrigin != "personal")
                    && p.Status != "archived"
                    && (p.StageStatus == PipelineStageStatus.Pending || p.StageStatus == PipelineStageStatus.Running))
                .OrderBy(p => p.UpdatedAt, OrderByType.Desc)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            if (rows.Count == 0)
            {
                return;
            }

            var runningNos = rows
                .Where(r => string.Equals(r.StageStatus, PipelineStageStatus.Running, StringComparison.OrdinalIgnoreCase))
                .Select(r => r.ProjectNo)
                .ToList();

            if (runningNos.Count > 0)
            {
                await db.Updateable<SkuProject>()
                    .SetColumns(p => p.StageStatus == PipelineStageStatus.Pending)
                    .SetColumns(p => p.StageNote == "服务重启中断，待操作者确认是否恢复执行")
                    .SetColumns(p => p.UpdatedAt == DateTime.Now)
                    .Where(p => runningNos.Contains(p.ProjectNo))
                    .ExecuteCommandAsync(ct)
                    .ConfigureAwait(false);
            }

            var items = rows.Select(r =>
            {
                var baseRecipe = pipelines.Get(r.PipelineId);
                var recipe = baseRecipe is null ? null : PipelineOrchestrator.ApplyStageSlice(baseRecipe, r.SelectedStagesJson);
                var stage = recipe?.FindStage(r.CurrentStage) ?? recipe?.FirstStage;
                var wasRunning = string.Equals(r.StageStatus, PipelineStageStatus.Running, StringComparison.OrdinalIgnoreCase);

                return new RecoveryTaskItem(
                    r.ProjectNo,
                    r.Title,
                    r.PipelineId,
                    recipe?.Name ?? r.PipelineId,
                    r.CurrentStage ?? stage?.Code,
                    stage?.Name ?? r.CurrentStage,
                    wasRunning ? PipelineStageStatus.Pending : (r.StageStatus ?? PipelineStageStatus.Pending),
                    r.CategoryName,
                    r.UpdatedAt);
            }).ToList();

            queue.RegisterPendingRecovery(items);
            logger.LogInformation("重启扫描到 {Count} 个未完成流水线任务，已挂起等待操作者确认", items.Count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // host stopping
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "启动扫描未完成流水线任务失败（不阻塞服务启动）");
        }
    }
}
