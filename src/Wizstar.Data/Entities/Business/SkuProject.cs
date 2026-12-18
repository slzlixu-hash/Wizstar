#nullable disable
using System;
using System.Linq;
using System.Text;
using SqlSugar;

namespace Wizstar.Data.Entities.Business
{
    ///<summary>
    ///商品立项主表
    ///</summary>
    [SugarTable("sku_project")]
    public partial class SkuProject
    {
           public SkuProject(){


           }
           /// <summary>
           /// Desc:
           /// Default:
           /// Nullable:False
           /// </summary>           
           [SugarColumn(IsPrimaryKey=true,IsIdentity=true,ColumnName="id")]
           public long Id {get;set;}

           /// <summary>
           /// Desc:业务流水号 (如 SP20261111-0001)
           /// Default:
           /// Nullable:False
           /// </summary>
           [SugarColumn(ColumnName="project_no")]           
           public string ProjectNo {get;set;}

           /// <summary>
           /// Desc:所属测款批次号
           /// Default:
           /// Nullable:True
           /// </summary>
           [SugarColumn(ColumnName="batch_id")]           
           public string BatchId {get;set;}

           /// <summary>
           /// Desc:商品基准标题
           /// Default:
           /// Nullable:False
           /// </summary>
           [SugarColumn(ColumnName="title")]           
           public string Title {get;set;}

           /// <summary>
           /// Desc:标准类目名称
           /// Default:
           /// Nullable:True
           /// </summary>
           [SugarColumn(ColumnName="category_name")]           
           public string CategoryName {get;set;}

           /// <summary>
           /// Desc:选品来源: douyin_compass|jushuitan|ai_autonomous|manual
           /// Default:ai_autonomous
           /// Nullable:False
           /// </summary>
           [SugarColumn(ColumnName="selection_source")]           
           public string SelectionSource {get;set;}

           /// <summary>
           /// Desc:绑定的工作流配方 ID（pipelines/*.yaml 的 pipeline_id）
           /// Default:
           /// Nullable:True
           /// </summary>
           [SugarColumn(ColumnName="pipeline_id", IsNullable = true, Length = 64)]
           public string PipelineId {get;set;}

           /// <summary>
           /// Desc:当前所处工序节点编码
           /// Default:
           /// Nullable:True
           /// </summary>
           [SugarColumn(ColumnName="current_stage", IsNullable = true, Length = 64)]
           public string CurrentStage {get;set;}

           /// <summary>
           /// Desc:当前工序状态: pending|running|waiting_human|completed|failed|blocked
           /// Default:
           /// Nullable:True
           /// </summary>
           [SugarColumn(ColumnName="stage_status", IsNullable = true, Length = 32)]
           public string StageStatus {get;set;}

           /// <summary>
           /// Desc:当前工序备注（审核意见 / 阻塞原因）
           /// Default:
           /// Nullable:True
           /// </summary>
           [SugarColumn(ColumnName="stage_note", IsNullable = true, Length = 512)]
           public string StageNote {get;set;}

           /// <summary>
           /// Desc:scouted|sourced|creative_ready|pending_review|published|error|archived
           /// Default:scouted
           /// Nullable:False
           /// </summary>
           [SugarColumn(ColumnName="status")]
           public string Status {get;set;}

           /// <summary>
           /// Desc:任务来源: assigned（指挥官指派）| personal（选品 Agent 自建）
           /// Default:assigned
           /// Nullable:True
           /// </summary>
           [SugarColumn(ColumnName="task_origin", IsNullable = true, Length = 16)]
           public string TaskOrigin {get;set;}

           /// <summary>
           /// Desc:本次任务勾选执行的工序 code 列表 JSON（可拆可合；为空时跑配方全部工序）
           /// Default:
           /// Nullable:True
           /// </summary>
           [SugarColumn(ColumnName="selected_stages_json", IsNullable = true, Length = 1024)]
           public string SelectedStagesJson {get;set;}

           /// <summary>
           /// Desc:派生后续任务时关联的前置任务编号
           /// Default:
           /// Nullable:True
           /// </summary>
           [SugarColumn(ColumnName="parent_project_no", IsNullable = true, Length = 64)]
           public string ParentProjectNo {get;set;}

           /// <summary>
           /// Desc:按选品来源与工序适配的结构化任务参数 JSON（如罗盘 categoryId / 聚水潭筛选项）
           /// Default:
           /// Nullable:True
           /// </summary>
           [SugarColumn(ColumnName="task_params_json", IsNullable = true, Length = 2000)]
           public string TaskParamsJson {get;set;}

           /// <summary>
           /// Desc:本次任务的附加执行说明
           /// Default:
           /// Nullable:True
           /// </summary>
           [SugarColumn(ColumnName="task_prompt", IsNullable = true, Length = 1000)]
           public string TaskPrompt {get;set;}

           /// <summary>
           /// Desc:最低 1688 采购成本
           /// Default:0.00
           /// Nullable:False
           /// </summary>
           [SugarColumn(ColumnName="min_cost")]           
           public decimal MinCost {get;set;}

           /// <summary>
           /// Desc:建议零售基准价
           /// Default:0.00
           /// Nullable:False
           /// </summary>
           [SugarColumn(ColumnName="suggested_price")]           
           public decimal SuggestedPrice {get;set;}

           /// <summary>
           /// Desc:预估平均毛利率 (%)
           /// Default:0.00
           /// Nullable:False
           /// </summary>
           [SugarColumn(ColumnName="avg_margin_rate")]           
           public decimal AvgMarginRate {get;set;}

           /// <summary>
           /// Desc:封面主图缩略图 URL
           /// Default:
           /// Nullable:True
           /// </summary>
           [SugarColumn(ColumnName="cover_image_url")]           
           public string CoverImageUrl {get;set;}

           /// <summary>
           /// Desc:
           /// Default:CURRENT_TIMESTAMP
           /// Nullable:False
           /// </summary>
           [SugarColumn(ColumnName="created_at")]           
           public DateTime CreatedAt {get;set;}

           /// <summary>
           /// Desc:
           /// Default:CURRENT_TIMESTAMP
           /// Nullable:False
           /// </summary>
           [SugarColumn(ColumnName="updated_at")]           
           public DateTime UpdatedAt {get;set;}

    }
}
