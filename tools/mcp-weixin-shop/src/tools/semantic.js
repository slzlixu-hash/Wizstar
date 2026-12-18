/**
 * 平台强类型 Facade 语义工具（契约 B.3 + M2.4 扩展）。
 *
 * 收敛微信小店的**多步 / 异步 / 非幂等**语义为原子工具：
 *   save_product_draft = 上传本地/远程媒体 + 自动匹配类目/属性/运费/售后 + 建品/更新草稿（强制 listing=0，x-risk: write）
 *   publish_product    = 建品/更新 + 可选上架（默认 autoList=false 即 listing=0，x-risk: irreversible）
 *   upload_media       = 本地/远程图片（upload_type=0/1）或 4 步分片视频上传到微信 CDN
 *   list_drafts        = 结合账本与商品列表拉取草稿详情（支持从未上架草稿 data_type=2/3）
 *   search_products / get_product_detail / get_publish_status / unpublish_product / update_price_stock
 */

import { usageOf } from '../envelope.js';
import { McpError, validation } from '../errors.js';
import { inferMediaType, resolveImageMedia, resolveVideoMedia } from '../wechat/media.js';

const DETAIL_CONCURRENCY = 4;

const idSchema = () => ({
  type: 'string',
  maxLength: 96,
  description: '平台生成的幂等键：op-{taskId}-{stepCode}-{contentHash16}',
});
const traceIdSchema = () => ({
  type: 'string',
  description: '32 位十六进制 traceId；可缺省，服务端从 traceparent 解析',
});

export function createSemanticTools({ catalog, client, ledger = null, config = {}, logger = console }) {
  return [
    searchProducts(catalog, client, ledger, logger),
    getProductDetail(catalog, client),
    listDrafts(catalog, client, ledger, logger),
    uploadMedia(catalog, client, config),
    saveProductDraft(catalog, client, config, logger),
    publishProduct(catalog, client, config, logger),
    getPublishStatus(catalog, client),
    unpublishProduct(catalog, client, logger),
    updatePriceStock(catalog, client),
  ];
}

// ---------------------------------------------------------------- 选品 / 详情 / 草稿回查

function searchProducts(catalog, client, ledger, logger) {
  return {
    name: 'search_products',
    version: '1.0',
    title: '搜索商品',
    description:
      '按关键词、状态分页搜索本店商品。底层是 product/list/get + product/get：微信只返回 product_id 列表，' +
      '标题/价格/库存必须逐个 get，因此有 scan 成本（maxScan 控制上限，默认 90）。' +
      '传入 dataType=2/3 或 includeDrafts=true 时可同时回查草稿字段（edit_product）。',
    category: 'semantic',
    tier: 'semantic',
    xRisk: 'read',
    mutating: false,
    timeoutMs: 60000,
    inputSchema: {
      type: 'object',
      properties: {
        operationId: idSchema(),
        traceId: traceIdSchema(),
        keyword: { type: 'string', description: '关键词，匹配标题/短标题/商品编码；为空表示不过滤' },
        status: {
          type: 'integer',
          enum: [0, 5, 6, 11],
          description: '商品状态：5=上架（默认），11=下架，6=回收站，0=全部（不含从未上架草稿与回收站）',
        },
        dataType: {
          type: 'integer',
          enum: [1, 2, 3],
          description: '1=线上（默认），2=草稿，3=同时返回（商品未上架时自动回退 data_type=2）',
        },
        includeDrafts: {
          type: 'boolean',
          description: '是否包含草稿（开启后按 data_type=3 拉取并从 edit_product 读取未上架草稿），默认 false',
        },
        page: { type: 'integer', minimum: 1, description: '页码，从 1 开始，默认 1' },
        pageSize: { type: 'integer', minimum: 1, maximum: 30, description: '每页条数，默认 20，上限 30' },
        maxScan: {
          type: 'integer',
          minimum: 1,
          maximum: 300,
          description: '最多拉取多少个商品详情，默认 90',
        },
        sort: {
          type: 'string',
          enum: ['relevance', 'price_asc', 'price_desc', 'sales_desc', 'stock_desc'],
          description: '排序方式，默认 relevance（保持微信返回顺序）',
        },
      },
      required: [],
      additionalProperties: false,
    },
    async invoke(args, ctx) {
      const keyword = str(args?.keyword)?.trim();
      const includeDrafts = args?.includeDrafts === true;
      const explicitStatus = lng(args?.status);
      const status = explicitStatus ?? (includeDrafts ? 0 : 5);
      const effectiveDataType = includeDrafts ? (lng(args?.dataType) ?? 3) : (lng(args?.dataType) ?? 1);
      const page = Math.max(1, lng(args?.page) ?? 1);
      const pageSize = clamp(lng(args?.pageSize) ?? 20, 1, 30);
      const maxScan = clamp(lng(args?.maxScan) ?? 90, pageSize, 300);
      const sort = str(args?.sort) ?? 'relevance';

      const listOp = catalog.require('getproductlist');
      const getOp = catalog.require('getproduct');

      const ids = [];
      const seenIds = new Set();
      let nextKey = null;
      let requests = 0;
      let truncated = false;

      const pushId = (raw) => {
        const val = str(raw);
        if (val && !seenIds.has(val)) {
          seenIds.add(val);
          ids.push(val);
        }
      };

      while (ids.length < maxScan) {
        const body = { page_size: 30 };
        if (status > 0) body.status = status;
        if (nextKey) body.next_key = nextKey;

        const listed = await client.call(listOp, body, undefined, ctx);
        requests += listed.requests;
        const batch = Array.isArray(listed.payload.product_ids) ? listed.payload.product_ids : [];
        if (batch.length === 0) break;
        for (const id of batch) pushId(id);

        nextKey = str(listed.payload.next_key);
        if (!nextKey) break;
      }

      // 微信 getproductlist 不含从未上架草稿；开启 includeDrafts 或 status=0 且 dataType!=1 时补充账本记录的 productId
      if ((includeDrafts || effectiveDataType !== 1) && status === 0 && ledger && ctx?.tenant?.shopKey) {
        for (const id of collectProductIdsFromLedger(ledger, ctx.tenant.shopKey)) {
          if (ids.length >= maxScan) break;
          pushId(id);
        }
      }

      if (ids.length > maxScan) {
        ids.length = maxScan;
        truncated = true;
      }

      const details = new Array(ids.length).fill(null);
      let cursor = 0;
      const worker = async () => {
        while (cursor < ids.length) {
          const index = cursor++;
          const id = ids[index];
          try {
            const detail = await fetchProductWithDraftFallback(getOp, client, id, effectiveDataType, ctx);
            requests += detail.requests;
            const product =
              detail.payload.product ??
              (effectiveDataType !== 1 || includeDrafts ? detail.payload.edit_product : null) ??
              null;
            details[index] = product;
          } catch (error) {
            if (error instanceof McpError) {
              logger.warn?.(`搜索时读取商品失败 productId=${id} code=${error.code}`);
            } else {
              throw error;
            }
          }
        }
      };
      await Promise.all(Array.from({ length: Math.min(DETAIL_CONCURRENCY, ids.length) }, worker));

      let items = [];
      for (let i = 0; i < ids.length; i += 1) {
        const product = details[i];
        if (!product) continue;
        if (keyword && !matches(product, keyword)) continue;
        items.push(toSearchItem(ids[i], product));
      }

      items = sortItems(items, sort);
      const total = items.length;
      const paged = items.slice((page - 1) * pageSize, page * pageSize);

      return {
        data: {
          items: paged,
          total,
          page,
          pageSize,
          scanned: ids.length,
          hasMore: truncated || page * pageSize < total,
          query: keyword ?? null,
          status,
          dataType: effectiveDataType,
        },
        usage: usageOf(requests),
      };
    },
  };
}

function getProductDetail(catalog, client) {
  return {
    name: 'get_product_detail',
    version: '1.0',
    title: '获取商品详情',
    description: '读取单个商品的线上数据、草稿数据或两者，并归一化出 sku / 类目 / 审核状态。',
    category: 'semantic',
    tier: 'semantic',
    xRisk: 'read',
    mutating: false,
    timeoutMs: 15000,
    inputSchema: {
      type: 'object',
      properties: {
        operationId: idSchema(),
        traceId: traceIdSchema(),
        productId: { type: 'string', description: '小店内部商品 ID' },
        dataType: {
          type: 'integer',
          enum: [1, 2, 3],
          description: '1=线上，2=草稿，3=同时返回（默认；从未上架商品自动回退 2）',
        },
        includeRaw: { type: 'boolean', description: '是否附带微信原始报文，默认 false' },
      },
      required: ['productId'],
      additionalProperties: false,
    },
    async invoke(args, ctx) {
      const productId = requireStr(args, 'productId');
      const dataType = lng(args?.dataType) ?? 3;
      const includeRaw = args?.includeRaw === true;

      const result = await fetchProductWithDraftFallback(
        catalog.require('getproduct'),
        client,
        productId,
        dataType,
        ctx,
      );

      const data = describeProduct(
        productId,
        result.payload.product,
        result.payload.edit_product,
        result.payload.audit_info,
      );
      if (includeRaw) data.raw = result.payload;

      return { data, usage: usageOf(result.requests) };
    },
  };
}

function listDrafts(catalog, client, ledger, logger) {
  return {
    name: 'list_drafts',
    version: '1.0',
    title: '查询草稿箱商品',
    description:
      '汇总当前店铺的草稿商品（包括微信 product/list/get 返回不到的从未上架草稿）。' +
      '从显式 productIds、当前租户操作账本及全量商品列表收集候选 ID 后逐个调用 product/get(data_type=3/2) 归一化返回。',
    category: 'semantic',
    tier: 'semantic',
    xRisk: 'read',
    mutating: false,
    timeoutMs: 60000,
    inputSchema: {
      type: 'object',
      properties: {
        operationId: idSchema(),
        traceId: traceIdSchema(),
        productIds: {
          type: 'array',
          items: { type: 'string' },
          description: '显式指定的草稿 productId 列表',
        },
        keyword: { type: 'string', description: '按标题/短标题/编码/productId 过滤' },
        onlyUnlisted: {
          type: 'boolean',
          description: '是否仅返回从未上架（online=false）的草稿，默认 false',
        },
        page: { type: 'integer', minimum: 1, description: '页码，从 1 开始，默认 1' },
        pageSize: { type: 'integer', minimum: 1, maximum: 50, description: '每页条数，默认 20，上限 50' },
        limit: { type: 'integer', minimum: 1, maximum: 50, description: 'pageSize 别名，默认 20，上限 50' },
        includeRaw: { type: 'boolean', description: '是否附带微信原始报文，默认 false' },
      },
      required: [],
      additionalProperties: false,
    },
    async invoke(args, ctx) {
      const keyword = str(args?.keyword)?.trim();
      const onlyUnlisted = args?.onlyUnlisted === true;
      const page = Math.max(1, lng(args?.page) ?? 1);
      const effectivePageSize = clamp(lng(args?.pageSize) ?? lng(args?.limit) ?? 20, 1, 50);
      const includeRaw = args?.includeRaw === true;

      const listOp = catalog.require('getproductlist');
      const getOp = catalog.require('getproduct');

      const candidates = [];
      const seen = new Set();
      let explicitCount = 0;
      let ledgerCount = 0;
      let listCount = 0;

      const addCandidate = (rawId, bucket) => {
        const id = str(rawId)?.trim();
        if (!id || seen.has(id)) return false;
        seen.add(id);
        candidates.push(id);
        if (bucket === 'explicit') explicitCount += 1;
        else if (bucket === 'ledger') ledgerCount += 1;
        else if (bucket === 'list') listCount += 1;
        return true;
      };

      if (Array.isArray(args?.productIds)) {
        for (const item of args.productIds) addCandidate(item, 'explicit');
      }

      if (ledger && ctx?.tenant?.shopKey) {
        for (const id of collectProductIdsFromLedger(ledger, ctx.tenant.shopKey)) {
          addCandidate(id, 'ledger');
        }
      }

      let requests = 0;
      const maxListScan = Math.max(effectivePageSize * 2, 50);
      let nextKey = null;
      while (listCount < maxListScan) {
        const body = { page_size: 30 };
        if (nextKey) body.next_key = nextKey;
        const listed = await client.call(listOp, body, undefined, ctx);
        requests += listed.requests;
        const batch = Array.isArray(listed.payload.product_ids) ? listed.payload.product_ids : [];
        if (batch.length === 0) break;
        for (const id of batch) addCandidate(id, 'list');
        nextKey = str(listed.payload.next_key);
        if (!nextKey) break;
      }

      const fetched = new Array(candidates.length).fill(null);
      let cursor = 0;
      const worker = async () => {
        while (cursor < candidates.length) {
          const index = cursor++;
          const id = candidates[index];
          try {
            const detail = await fetchProductWithDraftFallback(getOp, client, id, 3, ctx);
            requests += detail.requests;
            const described = describeProduct(
              id,
              detail.payload.product,
              detail.payload.edit_product,
              detail.payload.audit_info,
            );
            if (includeRaw) described.raw = detail.payload;
            fetched[index] = described;
          } catch (error) {
            if (error instanceof McpError) {
              logger.warn?.(`list_drafts 读取商品失败 productId=${id} code=${error.code}`);
            } else {
              throw error;
            }
          }
        }
      };
      await Promise.all(Array.from({ length: Math.min(DETAIL_CONCURRENCY, candidates.length) }, worker));

      const items = [];
      for (const item of fetched) {
        if (!item) continue;
        if (!item.hasDraft && item.online) continue;
        if (onlyUnlisted && item.online) continue;
        if (keyword && !matchesDescribed(item, keyword)) continue;
        items.push(item);
      }

      const total = items.length;
      const paged = items.slice((page - 1) * effectivePageSize, page * effectivePageSize);

      return {
        data: {
          items: paged,
          total,
          page,
          pageSize: effectivePageSize,
          hasMore: page * effectivePageSize < total,
          sourceSummary: {
            explicit: explicitCount,
            ledger: ledgerCount,
            productList: listCount,
            uniqueCandidates: candidates.length,
          },
        },
        usage: usageOf(requests),
      };
    },
  };
}

// ---------------------------------------------------------------- 媒体上传

function uploadMedia(catalog, client, config) {
  return {
    name: 'upload_media',
    version: '1.0',
    title: '上传图片或视频到微信 CDN',
    description:
      '支持本地文件绝对路径（image 走 upload_type=0 multipart，video 走 4 步分片上传 + getplayinfo 轮询）' +
      '或远程 https URL（经 SSRF 校验后上传），已为微信 CDN 的地址直接透传。',
    category: 'semantic',
    tier: 'semantic',
    xRisk: 'write',
    mutating: true,
    timeoutMs: 180000,
    inputSchema: {
      type: 'object',
      properties: {
        operationId: idSchema(),
        traceId: traceIdSchema(),
        source: { type: 'string', description: '本地文件绝对路径、远程 https URL 或微信 CDN URL' },
        mediaType: {
          type: 'string',
          enum: ['auto', 'image', 'video'],
          description: '媒体类型；默认 auto（根据扩展名自动识别）',
        },
        width: { type: 'integer', minimum: 1, description: '可选图片宽度（像素），缺省时自动解析文件头' },
        height: { type: 'integer', minimum: 1, description: '可选图片高度（像素），缺省时自动解析文件头' },
      },
      required: ['operationId', 'source'],
      additionalProperties: false,
    },
    async invoke(args, ctx) {
      const source = requireStr(args, 'source');
      const mediaType = inferMediaType(source, args?.mediaType);
      const res =
        mediaType === 'video'
          ? await resolveVideoMedia(source, { client, catalog, config }, ctx)
          : await resolveImageMedia(
              source,
              {
                client,
                catalog,
                config,
                width: lng(args?.width),
                height: lng(args?.height),
              },
              ctx,
            );

      return {
        data: {
          mediaType: res.mediaType,
          url: res.url,
          uploaded: res.uploaded,
          mode: res.mode,
          ...(res.width ? { width: res.width } : {}),
          ...(res.height ? { height: res.height } : {}),
          ...(res.videoUploadKey ? { videoUploadKey: res.videoUploadKey } : {}),
          ...(res.parts ? { parts: res.parts } : {}),
        },
        usage: usageOf(res.requests),
      };
    },
  };
}

// ---------------------------------------------------------------- 草稿 / 发布 / 状态 / 下架

const PRODUCT_COMMON_PROPERTIES = {
  operationId: idSchema(),
  traceId: traceIdSchema(),
  productId: { type: 'string', description: '已有商品 ID；传了就是更新草稿，不传就是新建' },
  payload: {
    type: 'object',
    description: '微信 addproduct/updateproduct 原始请求体；给了它就不再用下面的扁平字段',
    additionalProperties: true,
  },
  title: { type: 'string', description: '商品标题' },
  shortTitle: { type: 'string', description: '短标题，最多 20 字符' },
  headImgs: {
    type: 'array',
    items: { type: 'string' },
    description: '主图列表（支持微信 CDN URL、远程 https URL 或本地绝对路径；微信要求至少 3 张，食品/生鲜 4 张）',
  },
  headVideos: {
    description: '主图视频：支持 string（URL 或本地路径，空串表示清空）、{videoUrl}、{video_url} 或单元素数组',
    oneOf: [
      { type: 'string' },
      {
        type: 'object',
        properties: {
          videoUrl: { type: 'string' },
          video_url: { type: 'string' },
        },
        additionalProperties: true,
      },
      { type: 'array', items: { type: 'string' } },
    ],
  },
  detailImgs: {
    type: 'array',
    items: { type: 'string' },
    description: '详情图列表（支持微信 CDN URL、远程 https URL 或本地绝对路径）',
  },
  desc: { type: 'string', description: '详情文字' },
  cats: {
    type: 'array',
    items: { type: 'string' },
    description: '类目 ID 链（一级→末级）；也接受 [{cat_id:...},{cat_id:...}] 形式；开启 autoMatch 时可缺省',
  },
  skus: {
    type: 'array',
    description: 'SKU 列表：{outSkuId?, salePrice(分), stock, skuCode?, thumbImg?, attrs?:[{key,value}]}',
    items: { type: 'object', additionalProperties: true },
  },
  attrs: {
    type: 'array',
    description: '商品参数：[{attrKey, attrValue}] 或 [{attr_key, attr_value}]',
    items: { type: 'object', additionalProperties: true },
  },
  productQuaInfos: {
    type: 'array',
    description: '商品资质：[{quaId, quaUrl: string[]}] 或 [{qua_id, qua_url: string[]}]',
    items: { type: 'object', additionalProperties: true },
  },
  expressTemplateId: { type: 'string', description: '运费模板 ID；开启 autoMatch 时可缺省' },
  expressWeight: { type: 'integer', description: '商品重量（克），按重量计价的模板必填（autoMatch 默认 500）' },
  afterSaleAddressId: { type: 'string', description: '售后/退货地址 ID；开启 autoMatch 时可缺省' },
  brandId: { type: 'string', description: '品牌 ID，缺省默认为 2100000000（无品牌）' },
  deliverMethod: {
    type: 'integer',
    description: '发货方式：0=快递（默认），1=无需快递手机号，3=无需快递可选发货账号',
  },
  extraService: {
    type: 'object',
    description: '额外服务，默认 {seven_day_return:1, freight_insurance:0}，支持 camelCase 与 snake_case',
    additionalProperties: true,
  },
  autoMatch: {
    type: 'boolean',
    description: '缺省类目/必填属性/运费模板/售后地址时自动调用微信接口匹配，默认 false',
  },
};

function saveProductDraft(catalog, client, config, logger) {
  return {
    name: 'save_product_draft',
    version: '1.0',
    title: '保存商品草稿（草稿箱 listing=0）',
    description:
      '创建或更新商品草稿到微信小店草稿箱（强制 listing=0，绝不直接上架）。' +
      '自动将本地路径或外部 https 图片/视频上传至微信 CDN；开启 autoMatch=true 时自动补全类目、必填属性、运费模板与售后地址。',
    category: 'semantic',
    tier: 'semantic',
    xRisk: 'write',
    mutating: true,
    timeoutMs: 180000,
    inputSchema: {
      type: 'object',
      properties: { ...PRODUCT_COMMON_PROPERTIES },
      required: ['operationId'],
      additionalProperties: false,
    },
    async invoke(args, ctx) {
      const isCreate = !str(args?.productId);
      let productId = str(args?.productId);

      const prepared = await prepareProductBody({ args: args ?? {}, catalog, client, config, logger }, ctx);
      const body = prepared.body;
      body.listing = 0;

      let requests = prepared.requests;
      const callerSetFi =
        args?.extraService?.freightInsurance !== undefined ||
        args?.extraService?.freight_insurance !== undefined;

      const mutateProductWithFallback = async (opName) => {
        const op = catalog.require(opName);
        for (let attempt = 0; attempt < 4; attempt++) {
          try {
            const res = await client.call(op, body, undefined, ctx);
            requests += res.requests;
            return res;
          } catch (err) {
            const msg = `${err?.message || ''} ${err?.details?.errmsg || ''}`;
            if (!callerSetFi && (msg.includes('6600144') || msg.includes('freight_insurance')) && body.extra_service && body.extra_service.freight_insurance !== 1) {
              body.extra_service.freight_insurance = 1;
              continue;
            }
            if (msg.includes('expecting an array for field: head_videos') && body.head_videos && !Array.isArray(body.head_videos)) {
              const vurl = body.head_videos.video_url;
              body.head_videos = typeof vurl === 'string' && vurl ? [{ video_url: vurl }] : [];
              continue;
            }
            throw err;
          }
        }
        throw new Error('Unexpected retry exhaustion');
      };

      if (isCreate) {
        const created = await mutateProductWithFallback('addproduct');
        productId = str(created.payload?.data?.product_id) ?? str(created.payload?.product_id) ?? null;
      } else {
        body.product_id = productId;
        await mutateProductWithFallback('updateproduct');
      }

      return {
        data: {
          productId,
          action: isCreate ? 'created' : 'updated',
          listed: false,
          draft: true,
          autoMatched: prepared.autoMatched,
          uploadedMedia: prepared.uploadedMedia,
          warnings: prepared.warnings,
          note: isCreate ? '商品草稿已创建（listing=0，草稿箱）' : '商品草稿已更新（listing=0，草稿箱）',
        },
        usage: usageOf(requests),
      };
    },
  };
}

function publishProduct(catalog, client, config, logger) {
  return {
    name: 'publish_product',
    version: '1.0',
    title: '发布商品（建品 + 提审 + 可选上架）',
    description:
      '创建或更新商品。可直接给 payload（微信 addproduct 原始体），' +
      '也可用扁平字段（title/headImgs/cats/skus…）由服务端组装。默认 autoList=false（listing=0，保存草稿箱）；' +
      '传 autoList=true 时用 listing=1 一并提交上架。写操作，受 operationId 幂等保护。',
    category: 'semantic',
    tier: 'semantic',
    xRisk: 'irreversible',
    mutating: true,
    timeoutMs: 180000,
    inputSchema: {
      type: 'object',
      properties: {
        ...PRODUCT_COMMON_PROPERTIES,
        autoList: { type: 'boolean', description: '是否随提审一并上架（listing=1），默认 false（仅保存草稿箱）' },
      },
      required: ['operationId'],
      additionalProperties: false,
    },
    async invoke(args, ctx) {
      const isCreate = !str(args?.productId);
      let productId = str(args?.productId);
      const autoList = args?.autoList === true;

      const prepared = await prepareProductBody({ args: args ?? {}, catalog, client, config, logger }, ctx);
      const body = prepared.body;

      let requests = prepared.requests;
      let listed = false;
      let note = null;
      const callerSetFi =
        args?.extraService?.freightInsurance !== undefined ||
        args?.extraService?.freight_insurance !== undefined;

      const mutateProductWithFallback = async (opName) => {
        const op = catalog.require(opName);
        for (let attempt = 0; attempt < 4; attempt++) {
          try {
            const res = await client.call(op, body, undefined, ctx);
            requests += res.requests;
            return res;
          } catch (err) {
            const msg = `${err?.message || ''} ${err?.details?.errmsg || ''}`;
            if (!callerSetFi && (msg.includes('6600144') || msg.includes('freight_insurance')) && body.extra_service && body.extra_service.freight_insurance !== 1) {
              body.extra_service.freight_insurance = 1;
              continue;
            }
            if (msg.includes('expecting an array for field: head_videos') && body.head_videos && !Array.isArray(body.head_videos)) {
              const vurl = body.head_videos.video_url;
              body.head_videos = typeof vurl === 'string' && vurl ? [{ video_url: vurl }] : [];
              continue;
            }
            throw err;
          }
        }
        throw new Error('Unexpected retry exhaustion');
      };

      if (isCreate) {
        body.listing = autoList ? 1 : 0;
        const created = await mutateProductWithFallback('addproduct');
        productId =
          str(created.payload?.data?.product_id) ?? str(created.payload?.product_id) ?? null;
        listed = autoList;
        note = listed
          ? '已提交审核并申请上架；审核结果通过 product_spu_audit 事件或 get_publish_status 获取'
          : '已保存到草稿箱（listing=0，未申请上架）；审核通过后需再调用上架相关工具';
      } else {
        body.product_id = productId;
        if (!autoList) body.listing = 0;
        await mutateProductWithFallback('updateproduct');
        note = autoList ? '草稿已更新并重新提审' : '草稿已更新（listing=0，未申请上架）';

        if (autoList) {
          try {
            const listedResult = await client.call(
              catalog.require('listingproduct'),
              { product_id: productId },
              undefined,
              ctx,
            );
            requests += listedResult.requests;
            listed = true;
          } catch (error) {
            if (!isAuditPending(error)) throw error;
            listed = false;
            note = '草稿已更新；当前处于审核中/上传中，暂不能上架，审核通过后再上架（或改用 listing=1 一次提交）';
            logger.info?.(`上架因审核中跳过 productId=${productId} code=${error.code}`);
          }
        }
      }

      return {
        data: {
          productId,
          action: isCreate ? 'created' : 'updated',
          autoList,
          listed,
          draft: !listed,
          autoMatched: prepared.autoMatched,
          uploadedMedia: prepared.uploadedMedia,
          warnings: prepared.warnings,
          note,
        },
        usage: usageOf(requests),
      };
    },
  };
}

function getPublishStatus(catalog, client) {
  return {
    name: 'get_publish_status',
    version: '1.0',
    title: '查询发布/审核状态',
    description:
      '返回商品线上状态、草稿状态（edit_status）与归一化审核态（draft/auditing/rejected/approved/online）。',
    category: 'semantic',
    tier: 'semantic',
    xRisk: 'read',
    mutating: false,
    timeoutMs: 15000,
    inputSchema: {
      type: 'object',
      properties: {
        operationId: idSchema(),
        traceId: traceIdSchema(),
        productId: { type: 'string', description: '小店内部商品 ID' },
      },
      required: ['productId'],
      additionalProperties: false,
    },
    async invoke(args, ctx) {
      const productId = requireStr(args, 'productId');
      const result = await fetchProductWithDraftFallback(
        catalog.require('getproduct'),
        client,
        productId,
        3,
        ctx,
      );

      const product = result.payload.product ?? null;
      const draft = result.payload.edit_product ?? null;
      const auditInfo = result.payload.audit_info ?? draft?.audit_info ?? null;
      const editStatus = lng(draft?.edit_status) ?? lng(product?.edit_status) ?? null;
      const status = lng(product?.status) ?? lng(draft?.status) ?? null;

      return {
        data: {
          productId,
          status,
          editStatus,
          auditState: mapAuditState(editStatus, Boolean(product)),
          rejectReason: extractRejectReason(draft) ?? extractRejectReason(auditInfo),
          auditInfo,
          updatedAt: str(draft?.edit_time) ?? str(product?.edit_time) ?? null,
        },
        usage: usageOf(result.requests),
      };
    },
  };
}

function unpublishProduct(catalog, client, logger) {
  return {
    name: 'unpublish_product',
    version: '1.0',
    title: '下架商品',
    description:
      '把商品从货架下架；若商品正在审核中，会先撤回审核再下架（错码 10020047/10020049 自动处理一次）。',
    category: 'semantic',
    tier: 'semantic',
    xRisk: 'write',
    mutating: true,
    timeoutMs: 60000,
    inputSchema: {
      type: 'object',
      properties: {
        operationId: idSchema(),
        traceId: traceIdSchema(),
        productId: { type: 'string', description: '小店内部商品 ID' },
        reason: { type: 'string', description: '下架原因，仅记录在返回里，不传给微信' },
      },
      required: ['operationId', 'productId'],
      additionalProperties: false,
    },
    async invoke(args, ctx) {
      const productId = requireStr(args, 'productId');
      const reason = str(args?.reason) ?? null;
      const delistOp = catalog.require('delistingproduct');

      let requests = 0;
      let canceledAudit = false;

      try {
        const result = await client.call(delistOp, { product_id: productId }, undefined, ctx);
        requests += result.requests;
      } catch (error) {
        if (!isAuditPending(error)) throw error;
        logger.info?.(`下架前撤审 productId=${productId} code=${error.code}`);
        const canceled = await client.call(
          catalog.require('cancelauditproduct'),
          { product_id: productId },
          undefined,
          ctx,
        );
        requests += canceled.requests;
        canceledAudit = true;
        const retry = await client.call(delistOp, { product_id: productId }, undefined, ctx);
        requests += retry.requests;
      }

      return {
        data: { productId, unpublished: true, canceledAudit, reason },
        usage: usageOf(requests),
      };
    },
  };
}

// ---------------------------------------------------------------- 改价 / 改库存

function updatePriceStock(catalog, client) {
  return {
    name: 'update_price_stock',
    version: '1.0',
    title: '更新价格与库存',
    description:
      '改价走免审更新接口（auditfree，仅已上架商品、立即生效），改库存走快速更新库存接口。' +
      '库存默认是「设置」语义（diff_type=3），要增减请用 stockMode=delta。',
    category: 'semantic',
    tier: 'semantic',
    xRisk: 'write',
    mutating: true,
    timeoutMs: 60000,
    inputSchema: {
      type: 'object',
      properties: {
        operationId: idSchema(),
        traceId: traceIdSchema(),
        productId: { type: 'string', description: '小店内部商品 ID' },
        skuId: { type: 'string', description: '单个 SKU ID' },
        skuIds: {
          type: 'array',
          items: { type: 'string' },
          description: '多个 SKU ID（与 skuId 二选一）',
        },
        price: { type: 'integer', description: '售卖价（分）。对所有指定 SKU 生效' },
        stock: { type: 'integer', description: '库存数量；配合 stockMode 解释' },
        stockMode: {
          type: 'string',
          enum: ['set', 'delta'],
          description: 'set=设置为该值（diff_type=3，默认）；delta=按正负增减（diff_type=1/2）',
        },
      },
      required: ['operationId', 'productId'],
      additionalProperties: false,
    },
    async invoke(args, ctx) {
      const productId = requireStr(args, 'productId');
      const price = lng(args?.price);
      const stock = lng(args?.stock);
      const stockMode = str(args?.stockMode) ?? 'set';

      if (price === null && stock === null) {
        throw validation('price 与 stock 至少提供一个');
      }

      const skuIds = [];
      const single = str(args?.skuId);
      if (single) skuIds.push(single);
      if (Array.isArray(args?.skuIds)) {
        for (const item of args.skuIds) {
          const value = str(item);
          if (value) skuIds.push(value);
        }
      }
      const uniqueSkuIds = [...new Set(skuIds)];

      if (uniqueSkuIds.length === 0) {
        throw validation('改价/改库存必须指定 skuId 或 skuIds', {
          hint: '微信按 SKU 维度改价改库存；整店批量请先取 SKU 列表',
        });
      }
      if (uniqueSkuIds.length > 50) {
        throw validation('单次最多处理 50 个 SKU', { hint: '请分批调用' });
      }

      let requests = 0;
      let priceUpdated = false;
      let stockUpdated = false;

      if (price !== null) {
        const skus = uniqueSkuIds.map((skuId) => ({ sku_id: skuId, sale_price: price }));
        const result = await client.call(
          catalog.require('updateproductauditfree'),
          { product_id: productId, skus },
          undefined,
          ctx,
        );
        requests += result.requests;
        priceUpdated = true;
      }

      if (stock !== null) {
        const delta = stockMode === 'delta';
        const diffType = delta ? (stock >= 0 ? 1 : 2) : 3;
        const num = delta ? Math.abs(stock) : stock;

        for (const skuId of uniqueSkuIds) {
          const result = await client.call(
            catalog.require('updatestock'),
            { product_id: productId, sku_id: skuId, diff_type: diffType, num },
            undefined,
            ctx,
          );
          requests += result.requests;
        }
        stockUpdated = true;
      }

      return {
        data: {
          productId,
          skuIds: uniqueSkuIds,
          priceUpdated,
          stockUpdated,
          requests,
        },
        usage: usageOf(requests),
      };
    },
  };
}

// ---------------------------------------------------------------- 商品装配、媒体上传与自动匹配

async function prepareProductBody({ args, catalog, client, config, logger }, ctx) {
  if (args?.payload && typeof args.payload === 'object') {
    return {
      body: structuredClone(args.payload),
      requests: 0,
      autoMatched: null,
      uploadedMedia: { images: 0, videos: 0 },
      warnings: [],
    };
  }

  let requests = 0;
  let uploadedImages = 0;
  let uploadedVideos = 0;
  const workingArgs = structuredClone(args ?? {});

  // 1) 自动上传主图、详情图、SKU 缩略图与主图视频中的本地文件 / 非微信 CDN 远程地址
  if (Array.isArray(workingArgs.headImgs)) {
    const resolvedHead = [];
    for (const src of workingArgs.headImgs) {
      if (typeof src !== 'string' || !src.trim()) continue;
      const res = await resolveImageMedia(src, { client, catalog, config }, ctx);
      requests += res.requests;
      if (res.uploaded) uploadedImages += 1;
      resolvedHead.push(res.url);
    }
    workingArgs.headImgs = resolvedHead;
  }

  if (Array.isArray(workingArgs.detailImgs)) {
    const resolvedDetail = [];
    for (const src of workingArgs.detailImgs) {
      if (typeof src !== 'string' || !src.trim()) continue;
      const res = await resolveImageMedia(src, { client, catalog, config }, ctx);
      requests += res.requests;
      if (res.uploaded) uploadedImages += 1;
      resolvedDetail.push(res.url);
    }
    workingArgs.detailImgs = resolvedDetail;
  }

  if (Array.isArray(workingArgs.skus)) {
    for (const sku of workingArgs.skus) {
      if (!sku || typeof sku !== 'object') continue;
      const thumb = str(sku.thumbImg) ?? str(sku.thumb_img);
      if (thumb) {
        const res = await resolveImageMedia(thumb, { client, catalog, config }, ctx);
        requests += res.requests;
        if (res.uploaded) uploadedImages += 1;
        if (sku.thumbImg !== undefined) sku.thumbImg = res.url;
        else sku.thumb_img = res.url;
      }
    }
  }

  const rawVideoUrl = extractVideoSource(workingArgs.headVideos);
  if (rawVideoUrl !== null && rawVideoUrl !== '') {
    const res = await resolveVideoMedia(rawVideoUrl, { client, catalog, config }, ctx);
    requests += res.requests;
    if (res.uploaded) uploadedVideos += 1;
    workingArgs.headVideos = { video_url: res.url };
  }

  // 2) 基础必填校验（autoMatch=true 时 cats 可由自动匹配补齐）
  const autoMatch = workingArgs.autoMatch === true;
  const missing = [];
  if (!str(workingArgs.title)) missing.push('title');
  if (!Array.isArray(workingArgs.headImgs) || workingArgs.headImgs.length === 0) missing.push('headImgs');
  if (!Array.isArray(workingArgs.skus) || workingArgs.skus.length === 0) missing.push('skus');
  if (!autoMatch && (!Array.isArray(workingArgs.cats) || workingArgs.cats.length === 0)) {
    missing.push('cats');
  }
  if (missing.length > 0) {
    throw validation(`缺少发品必需字段：${missing.join('、')}`, {
      hint: '也可以直接传 payload（微信 addproduct 原始请求体）或开启 autoMatch=true 自动匹配类目',
    });
  }

  const body = buildProductBody(workingArgs, { allowEmptyCats: autoMatch });

  let autoMatched = null;
  const warnings = [];
  if (autoMatch) {
    const matched = await resolveAutoMatchedArgs(
      { args: workingArgs, body, catalog, client, logger },
      ctx,
    );
    requests += matched.requests;
    autoMatched = matched.summary;
    warnings.push(...matched.warnings);
  }

  return {
    body,
    requests,
    autoMatched,
    uploadedMedia: { images: uploadedImages, videos: uploadedVideos },
    warnings,
  };
}

async function resolveAutoMatchedArgs({ args, body, catalog, client, logger }, ctx) {
  let requests = 0;
  const warnings = [];
  const summary = {};

  // 1) 自动匹配类目（product_classify → getcategoryrelationlist(+getallcategory) → categoryprecheck）
  if (!Array.isArray(body.cats_v2) || body.cats_v2.length === 0) {
    const candidateChains = [];
    const seenLeaves = new Set();

    const addChain = (chain, source) => {
      if (!Array.isArray(chain) || chain.length === 0) return;
      const normalized = chain
        .map((c) => str(c?.cat_id ?? c?.catId ?? c?.cat_info?.cat_id ?? c))
        .filter(Boolean)
        .map((id) => ({ cat_id: toNumberOrString(id) }));
      if (normalized.length === 0) return;
      const leafKey = String(normalized[normalized.length - 1].cat_id);
      if (seenLeaves.has(leafKey)) return;
      seenLeaves.add(leafKey);
      candidateChains.push({ chain: normalized, source });
    };

    // 1a) product_classify
    try {
      const classifyRes = await client.call(
        catalog.require('product_classify'),
        { req_type: 1, title: body.title, head_imgs: body.head_imgs.slice(0, 9) },
        undefined,
        ctx,
      );
      requests += classifyRes.requests;
      const categories = Array.isArray(classifyRes.payload?.categories) ? classifyRes.payload.categories : [];
      for (const group of categories) {
        const cats = Array.isArray(group?.cats) ? group.cats : [];
        if (cats.length === 0) continue;
        const leaf = cats[cats.length - 1];
        const allPermitted = cats.every((c) => c?.has_permission !== false);
        if (leaf?.has_permission === true && allPermitted) {
          addChain(cats, 'product_classify');
        }
      }
    } catch (error) {
      logger.warn?.(`autoMatch product_classify 调用异常，尝试店铺已开通类目回退：${error?.message ?? error}`);
    }

    // 1b) 若分类接口无可用授权类目，回退 getcategoryrelationlist (+ getallcategory 拼祖辈链)
    if (candidateChains.length === 0) {
      const relRes = await client.call(
        catalog.require('getcategoryrelationlist'),
        { is_filter_status: true, status: 1 },
        undefined,
        ctx,
      );
      requests += relRes.requests;
      const relList = Array.isArray(relRes.payload?.list) ? relRes.payload.list : [];

      let parentMap = null;
      let nameMap = null;
      if (relList.length > 0 && catalog.get('getallcategory')) {
        try {
          const allRes = await client.call(catalog.require('getallcategory'), {}, undefined, ctx);
          requests += allRes.requests;
          const meta = buildCategoryMeta(allRes.payload);
          parentMap = meta.parentMap;
          nameMap = meta.nameMap;
        } catch (error) {
          logger.warn?.(`autoMatch getallcategory 回退失败（将仅用末级类目）：${error?.message ?? error}`);
        }
      }

      const relCandidates = [];
      for (const item of relList) {
        const leafId = str(item?.id ?? item?.cat_id);
        if (!leafId) continue;
        const catName = nameMap?.get(leafId) || '';
        const score = scoreTitleCategoryMatch(body.title, catName);
        relCandidates.push({ leafId, score });
      }
      if (nameMap && body.title) {
        relCandidates.sort((a, b) => b.score - a.score);
      }

      for (const { leafId } of relCandidates) {
        const chain = parentMap ? reconstructCategoryChain(leafId, parentMap) : [leafId];
        addChain(chain, 'getcategoryrelationlist');
      }
    }

    if (candidateChains.length === 0) {
      throw validation('自动匹配类目失败：未找到店铺有权限的商品类目，请显式传入 cats');
    }

    // 1c) categoryprecheck 校验通过，且当未传资质时优先挑无必填资质的类目
    const precheckOp = catalog.require('categoryprecheck');
    const detailOp = catalog.require('getcategorydetail');
    const hasCallerQua = Array.isArray(body.product_qua_infos) && body.product_qua_infos.length > 0;
    const precheckFailures = [];
    let selected = null;
    let selectedDetailRes = null;
    let firstPassedFallback = null;
    let firstPassedDetail = null;

    const maxProbe = Math.min(candidateChains.length, 20);
    for (let i = 0; i < maxProbe; i++) {
      const candidate = candidateChains[i];
      const leafCatId = candidate.chain[candidate.chain.length - 1].cat_id;
      const precheckRes = await client.call(precheckOp, { cat_id: leafCatId }, undefined, ctx);
      requests += precheckRes.requests;
      if (precheckRes.payload?.all_pass === false) {
        const reasons = Array.isArray(precheckRes.payload?.fail_reasons)
          ? precheckRes.payload.fail_reasons.filter(Boolean)
          : [];
        precheckFailures.push(`cat_id=${leafCatId}: ${reasons.join('；') || '预检未通过'}`);
        continue;
      }

      const detRes = await client.call(detailOp, { cat_id: leafCatId }, undefined, ctx);
      requests += detRes.requests;
      const quaList = Array.isArray(detRes.payload?.product_qua_list) ? detRes.payload.product_qua_list : [];
      const hasMandatoryQua = !hasCallerQua && quaList.some((q) => q?.mandatory === true);

      if (!firstPassedFallback) {
        firstPassedFallback = candidate;
        firstPassedDetail = detRes;
      }

      if (!hasMandatoryQua) {
        selected = candidate;
        selectedDetailRes = detRes;
        break;
      }
    }

    if (!selected && firstPassedFallback) {
      selected = firstPassedFallback;
      selectedDetailRes = firstPassedDetail;
    }

    if (!selected) {
      throw validation(`类目预检未通过：${precheckFailures.join(' | ')}`, {
        details: { failReasons: precheckFailures },
      });
    }

    body.cats_v2 = selected.chain;
    summary.catsSource = selected.source;
    summary.catsV2 = selected.chain;
    summary._cachedDetailRes = selectedDetailRes;
  }

  const leafCatId = body.cats_v2[body.cats_v2.length - 1].cat_id;

  // 若未传详情图且开启 autoMatch，默认用首张主图兜底详情图（避免微信 6600071 报错）
  if ((!body.desc_info || !Array.isArray(body.desc_info.imgs) || body.desc_info.imgs.length === 0) && Array.isArray(body.head_imgs) && body.head_imgs.length > 0) {
    body.desc_info = {
      ...(body.desc_info || {}),
      imgs: [body.head_imgs[0]],
    };
  }

  // 2) 类目详情：7天无理由、限品牌、必填属性、必填资质
  const detailRes = summary._cachedDetailRes ?? await client.call(
    catalog.require('getcategorydetail'),
    { cat_id: leafCatId },
    undefined,
    ctx,
  );
  if (summary._cachedDetailRes) {
    delete summary._cachedDetailRes;
  } else {
    requests += detailRes.requests;
  }

  const attrMeta = detailRes.payload?.attr ?? {};
  const callerSevenDay =
    args?.extraService?.sevenDayReturn ?? args?.extraService?.seven_day_return;
  if (attrMeta.seven_day_return === true && ![1, 2].includes(Number(callerSevenDay))) {
    body.extra_service = {
      ...(body.extra_service || {}),
      seven_day_return: 1,
    };
    summary.sevenDayReturnEnforced = true;
  }

  if (!str(args?.brandId) && attrMeta.is_limit_brand === true) {
    const brandList = Array.isArray(attrMeta.brand_list) ? attrMeta.brand_list : [];
    const hasNoBrand = brandList.some((b) => str(b?.brand_id ?? b?.id) === '2100000000');
    if (!hasNoBrand && brandList.length > 0) {
      const picked = str(brandList[0]?.brand_id ?? brandList[0]?.id);
      if (picked) {
        body.brand_id = picked;
        summary.brandId = body.brand_id;
      }
    }
  }

  // 2a) 自动填充缺失的必填商品属性
  const productAttrList = Array.isArray(attrMeta.product_attr_list) ? attrMeta.product_attr_list : [];
  const existingAttrKeys = new Set((body.attrs || []).map((a) => a.attr_key));
  const autoFilledAttrs = [];
  for (const spec of productAttrList) {
    if (spec?.is_required !== true || !str(spec?.name)) continue;
    if (existingAttrKeys.has(spec.name)) continue;
    const defaultValue = pickDefaultAttrValue(spec);
    if (!body.attrs) body.attrs = [];
    body.attrs.push({ attr_key: spec.name, attr_value: defaultValue });
    existingAttrKeys.add(spec.name);
    autoFilledAttrs.push({ attr_key: spec.name, attr_value: defaultValue });
  }
  if (autoFilledAttrs.length > 0) summary.autoFilledAttrs = autoFilledAttrs;

  // 2b) 自动填充缺失的必填 SKU 销售属性
  const saleAttrList = Array.isArray(attrMeta.sale_attr_list) ? attrMeta.sale_attr_list : [];
  const requiredSaleSpecs = saleAttrList.filter((s) => s?.is_required === true && str(s?.name));
  if (requiredSaleSpecs.length > 0 && Array.isArray(body.skus)) {
    body.skus.forEach((sku, idx) => {
      const existingSkuKeys = new Set((sku.sku_attrs || []).map((a) => a.attr_key));
      for (const spec of requiredSaleSpecs) {
        if (existingSkuKeys.has(spec.name)) continue;
        if (!sku.sku_attrs) sku.sku_attrs = [];
        sku.sku_attrs.push({
          attr_key: spec.name,
          attr_value: pickDefaultAttrValue(spec, idx),
        });
      }
    });
  }

  // 2c) 检查必填资质告警
  const quaList = Array.isArray(detailRes.payload?.product_qua_list) ? detailRes.payload.product_qua_list : [];
  if (!Array.isArray(body.product_qua_infos) || body.product_qua_infos.length === 0) {
    for (const qua of quaList) {
      if (qua?.mandatory === true) {
        warnings.push(`类目要求必填资质：${qua.name || qua.qua_id}（qua_id=${qua.qua_id}）`);
      }
    }
  }

  // 3) 快递发货且缺省运费模板时自动匹配
  if ((body.deliver_method ?? 0) === 0 && !body.express_info?.template_id) {
    const tplListRes = await client.call(
      catalog.require('getfreighttemplatelist'),
      { offset: 0, limit: 20 },
      undefined,
      ctx,
    );
    requests += tplListRes.requests;
    const templateIds = Array.isArray(tplListRes.payload?.template_id_list)
      ? tplListRes.payload.template_id_list
      : [];
    if (templateIds.length === 0) {
      throw validation('自动匹配运费模板失败：店铺未配置运费模板，请先创建或显式传入 expressTemplateId');
    }

    const pickedTplId = str(templateIds[0]);
    const expressInfo = {
      ...(body.express_info || {}),
      template_id: str(pickedTplId),
    };

    if (expressInfo.weight === undefined && catalog.get('getfreighttemplatedetail')) {
      const tplDetailRes = await client.call(
        catalog.require('getfreighttemplatedetail'),
        { template_id: str(pickedTplId) },
        undefined,
        ctx,
      );
      requests += tplDetailRes.requests;
      const valuationType = str(tplDetailRes.payload?.freight_template?.valuation_type);
      if (valuationType === 'WEIGHT') {
        expressInfo.weight = 500;
      }
    }

    body.express_info = expressInfo;
    summary.expressInfo = expressInfo;
  }

  // 4) 缺省售后地址时自动匹配
  if (!body.after_sale_info?.after_sale_address_id) {
    const addrRes = await client.call(
      catalog.require('getaddresslist'),
      { offset: 0, limit: 20 },
      undefined,
      ctx,
    );
    requests += addrRes.requests;
    const addressIds = Array.isArray(addrRes.payload?.address_id_list)
      ? addrRes.payload.address_id_list
      : [];
    if (addressIds.length === 0) {
      throw validation('自动匹配售后地址失败：店铺未配置退货地址，请先创建或显式传入 afterSaleAddressId');
    }
    const pickedAddrId = str(addressIds[0]);
    body.after_sale_info = { after_sale_address_id: toNumberOrString(pickedAddrId) };
    summary.afterSaleAddressId = body.after_sale_info.after_sale_address_id;
  }

  return { requests, summary, warnings };
}

function buildProductBody(args, { allowEmptyCats = false } = {}) {
  const missing = [];
  const title = str(args.title);
  if (!title) missing.push('title');

  const headImgs = Array.isArray(args.headImgs) ? args.headImgs : [];
  if (headImgs.length === 0) missing.push('headImgs');

  const skus = Array.isArray(args.skus) ? args.skus : [];
  if (skus.length === 0) missing.push('skus');

  const cats = Array.isArray(args.cats) ? args.cats : [];
  if (!allowEmptyCats && cats.length === 0) missing.push('cats');

  if (missing.length > 0) {
    throw validation(`缺少发品必需字段：${missing.join('、')}`, {
      hint: '也可以直接传 payload（微信 addproduct 原始请求体）由平台自行组装',
    });
  }

  const body = {
    title,
    head_imgs: structuredClone(headImgs),
    skus: buildSkus(skus),
    deliver_method: lng(args.deliverMethod) ?? 0,
    brand_id: str(args.brandId) || '2100000000',
    extra_service: normalizeExtraService(args.extraService),
  };

  if (cats.length > 0) {
    body.cats_v2 = buildCats(cats);
  }

  const videoUrl = extractVideoSource(args.headVideos);
  if (videoUrl !== null) {
    body.head_videos = { video_url: videoUrl };
  }

  const shortTitle = str(args.shortTitle);
  if (shortTitle) body.short_title = shortTitle;

  const desc = str(args.desc);
  const detailImgs = Array.isArray(args.detailImgs) ? args.detailImgs : [];
  if (desc || detailImgs.length > 0) {
    const descInfo = {};
    if (detailImgs.length > 0) descInfo.imgs = structuredClone(detailImgs);
    if (desc) descInfo.desc = desc;
    body.desc_info = descInfo;
  }

  if (Array.isArray(args.attrs) && args.attrs.length > 0) {
    const normalized = [];
    for (const item of args.attrs) {
      if (!item || typeof item !== 'object') continue;
      const key = str(item.attrKey) ?? str(item.attr_key);
      const value = str(item.attrValue) ?? str(item.attr_value);
      if (key) normalized.push({ attr_key: key, attr_value: value ?? '' });
    }
    body.attrs = normalized;
  }

  if (Array.isArray(args.productQuaInfos) && args.productQuaInfos.length > 0) {
    const normalizedQua = [];
    for (const item of args.productQuaInfos) {
      if (!item || typeof item !== 'object') continue;
      const quaId = str(item.quaId) ?? str(item.qua_id);
      const quaUrl = Array.isArray(item.quaUrl)
        ? item.quaUrl
        : Array.isArray(item.qua_url)
          ? item.qua_url
          : [];
      if (quaId) {
        normalizedQua.push({
          qua_id: toNumberOrString(quaId),
          qua_url: quaUrl.map((u) => str(u)).filter(Boolean),
        });
      }
    }
    if (normalizedQua.length > 0) body.product_qua_infos = normalizedQua;
  }

  const templateId = str(args.expressTemplateId);
  const weight = lng(args.expressWeight);
  if (templateId || weight !== null) {
    const express = {};
    if (templateId) express.template_id = templateId;
    if (weight !== null) express.weight = weight;
    body.express_info = express;
  }

  const addressId = str(args.afterSaleAddressId);
  if (addressId) body.after_sale_info = { after_sale_address_id: toNumberOrString(addressId) };

  return body;
}

function extractVideoSource(headVideos) {
  if (headVideos === undefined || headVideos === null) return null;
  if (typeof headVideos === 'string') return headVideos.trim();
  if (Array.isArray(headVideos)) {
    if (headVideos.length === 0) return null;
    return extractVideoSource(headVideos[0]);
  }
  if (typeof headVideos === 'object') {
    const val = headVideos.video_url ?? headVideos.videoUrl;
    if (typeof val === 'string') return val.trim();
  }
  return null;
}

const EXTRA_SERVICE_KEY_MAP = new Map([
  ['sevenDayReturn', 'seven_day_return'],
  ['seven_day_return', 'seven_day_return'],
  ['freightInsurance', 'freight_insurance'],
  ['freight_insurance', 'freight_insurance'],
  ['damageGuarantee', 'damage_guarantee'],
  ['damage_guarantee', 'damage_guarantee'],
  ['fakeOnePayThree', 'fake_one_pay_three'],
  ['fake_one_pay_three', 'fake_one_pay_three'],
  ['exchangeSupport', 'exchange_support'],
  ['exchange_support', 'exchange_support'],
  ['onsiteInstallation', 'onsite_installation'],
  ['onsite_installation', 'onsite_installation'],
]);

function normalizeExtraService(extraService) {
  const result = { seven_day_return: 1, freight_insurance: 0 };
  if (!extraService || typeof extraService !== 'object') return result;
  for (const [k, v] of Object.entries(extraService)) {
    if (v === undefined || v === null) continue;
    const mapped = EXTRA_SERVICE_KEY_MAP.get(k) ?? k;
    result[mapped] = v;
  }
  return result;
}

function buildCategoryMeta(payload) {
  const parentMap = new Map();
  const nameMap = new Map();
  const groups = Array.isArray(payload?.cats_v2) ? payload.cats_v2 : [];
  for (const group of groups) {
    const items = Array.isArray(group?.cat_and_qua) ? group.cat_and_qua : [];
    for (const entry of items) {
      const cat = entry?.cat;
      const id = str(cat?.cat_id);
      const parentId = str(cat?.f_cat_id);
      const name = str(cat?.name);
      if (id) {
        parentMap.set(id, parentId && parentId !== '0' ? parentId : null);
        if (name) nameMap.set(id, name);
      }
    }
  }
  return {
    parentMap: parentMap.size > 0 ? parentMap : null,
    nameMap: nameMap.size > 0 ? nameMap : null,
  };
}

function scoreTitleCategoryMatch(title, categoryName) {
  if (!title || !categoryName) return 0;
  const t = title.toLowerCase();
  const cleanCat = categoryName.toLowerCase().replace(/^其他/, '');
  let score = 0;
  if (t.includes(cleanCat) && cleanCat.length >= 2) score += 100;
  for (const part of cleanCat.split(/[/、\s]+/)) {
    if (part.length >= 2 && t.includes(part)) score += 30;
  }
  for (let i = 0; i <= cleanCat.length - 2; i++) {
    const bg = cleanCat.slice(i, i + 2);
    if (!/^[/、\s]+$/.test(bg) && t.includes(bg)) score += 10;
  }
  return score;
}

function reconstructCategoryChain(leafId, parentMap) {
  const chain = [];
  const visited = new Set();
  let cur = str(leafId);
  while (cur && !visited.has(cur)) {
    visited.add(cur);
    chain.unshift(cur);
    cur = parentMap.get(cur) ?? null;
  }
  return chain;
}

function pickDefaultAttrValue(spec, variantIndex = 0) {
  const type = String(spec?.type_v2 || spec?.type || '').toLowerCase();
  const rawOptions = String(spec?.value || '')
    .split(';')
    .map((s) => s.trim())
    .filter(Boolean);

  if (type === 'select_one' || type === 'select_many') {
    if (rawOptions.length > 0) {
      return rawOptions[variantIndex % rawOptions.length];
    }
    return variantIndex > 0 ? `常规-${variantIndex + 1}` : '常规';
  }
  if (type === 'integer' || type === 'decimal4') {
    return '1';
  }
  if (type === 'integer_unit' || type === 'decimal4_unit') {
    const unit = rawOptions[0] || '';
    return unit ? `1 ${unit}` : '1';
  }
  if (rawOptions.length > 0) {
    return rawOptions[variantIndex % rawOptions.length];
  }
  return variantIndex > 0 ? `常规-${variantIndex + 1}` : '常规';
}

function buildCats(cats) {
  const result = [];
  for (const item of cats) {
    if (item && typeof item === 'object') {
      const catId = str(item.cat_id) ?? str(item.catId);
      if (catId) result.push({ cat_id: toNumberOrString(catId) });
      continue;
    }
    const scalar = str(item);
    if (scalar) result.push({ cat_id: toNumberOrString(scalar) });
  }
  return result;
}

function buildSkus(skus) {
  const result = [];
  for (const item of skus) {
    if (!item || typeof item !== 'object') continue;

    const node = { stock_num: lng(item.stock) ?? lng(item.stockNum) ?? 0 };
    const outSkuId = str(item.outSkuId) ?? str(item.out_sku_id);
    if (outSkuId) node.out_sku_id = outSkuId;

    const salePrice = lng(item.salePrice) ?? lng(item.sale_price);
    if (salePrice !== null) node.sale_price = salePrice;

    const skuCode = str(item.skuCode) ?? str(item.sku_code);
    if (skuCode) node.sku_code = skuCode;

    const thumb = str(item.thumbImg) ?? str(item.thumb_img);
    if (thumb) node.thumb_img = thumb;

    if (Array.isArray(item.attrs)) {
      node.sku_attrs = item.attrs
        .map((attr) => {
          if (!attr || typeof attr !== 'object') return null;
          const key =
            str(attr.key) ?? str(attr.attrKey) ?? str(attr.attr_key) ?? str(attr.name);
          const value =
            str(attr.value) ?? str(attr.attrValue) ?? str(attr.attr_value) ?? str(attr.val);
          return key ? { attr_key: key, attr_value: value ?? '' } : null;
        })
        .filter(Boolean);
    }

    result.push(node);
  }
  return result;
}

// ---------------------------------------------------------------- 草稿回查辅助与归一化

async function fetchProductWithDraftFallback(getOp, client, productId, requestedDataType, ctx) {
  try {
    return await client.call(
      getOp,
      { product_id: productId, data_type: requestedDataType },
      undefined,
      ctx,
    );
  } catch (error) {
    if (
      requestedDataType === 3 &&
      error instanceof McpError &&
      Number(error.details?.errcode) === 10020065
    ) {
      const retry = await client.call(
        getOp,
        { product_id: productId, data_type: 2 },
        undefined,
        ctx,
      );
      return {
        payload: retry.payload,
        requests: 1 + retry.requests,
      };
    }
    throw error;
  }
}

const PRODUCT_WRITE_TOOLS = [
  'save_product_draft',
  'publish_product',
  'shop.product.addproduct',
  'shop.product.updateproduct',
];

function collectProductIdsFromLedger(ledger, shopKey) {
  const result = [];
  const seen = new Set();
  const entries = ledger.list({
    shopKeys: [shopKey],
    tools: PRODUCT_WRITE_TOOLS,
    limit: 200,
  });
  const targetTools = new Set(PRODUCT_WRITE_TOOLS);
  for (const entry of entries) {
    if (!targetTools.has(entry.tool) || entry.status !== 'succeeded' || !entry.response) continue;
    let parsed;
    try {
      parsed = JSON.parse(entry.response);
    } catch {
      continue;
    }
    if (!parsed?.success) continue;
    const data = parsed.data ?? {};
    const productId =
      str(data.productId) ??
      str(data.result?.data?.product_id) ??
      str(data.result?.product_id);
    if (productId && !seen.has(productId)) {
      seen.add(productId);
      result.push(productId);
    }
  }
  return result;
}

function describeProduct(productId, product, draft, auditInfo) {
  const source = product ?? draft ?? {};
  const skus = [];
  let totalStock = 0;
  for (const sku of Array.isArray(source.skus) ? source.skus : []) {
    const stock = lng(sku?.stock_num) ?? 0;
    totalStock += stock;
    skus.push({
      skuId: str(sku?.sku_id) ?? null,
      outSkuId: str(sku?.out_sku_id) ?? null,
      salePrice: lng(sku?.sale_price),
      stock,
      skuCode: str(sku?.sku_code) ?? null,
      thumbImg: str(sku?.thumb_img) ?? null,
      status: lng(sku?.status),
      attrs: sku?.sku_attrs ?? null,
    });
  }

  const minPriceCents = lng(source.min_price) ?? minSkuSalePrice(skus);

  return {
    productId,
    title: str(source.title) ?? null,
    shortTitle: str(source.short_title) ?? null,
    status: lng(source.status),
    editStatus: lng(draft?.edit_status) ?? lng(product?.edit_status),
    auditState: mapAuditState(lng(draft?.edit_status), Boolean(product)),
    minPriceCents,
    totalStock,
    totalSold: lng(source.total_sold_num),
    headImgs: source.head_imgs ?? null,
    headVideos: source.head_videos ?? null,
    detailImgs: source.desc_info?.imgs ?? null,
    desc: str(source.desc_info?.desc) ?? null,
    cats: source.cats ?? null,
    catsV2: source.cats_v2 ?? null,
    attrs: source.attrs ?? null,
    brandId: str(source.brand_id) ?? null,
    deliverMethod: lng(source.deliver_method),
    expressInfo: source.express_info ?? null,
    afterSaleInfo: source.after_sale_info ?? null,
    extraService: source.extra_service ?? null,
    skus,
    auditInfo: auditInfo ?? null,
    online: Boolean(product),
    hasDraft: Boolean(draft),
  };
}

function minSkuSalePrice(skus) {
  let min = null;
  for (const sku of skus) {
    const price = lng(sku?.salePrice ?? sku?.sale_price);
    if (price !== null && (min === null || price < min)) min = price;
  }
  return min;
}

function toSearchItem(productId, product) {
  let totalStock = 0;
  for (const sku of Array.isArray(product.skus) ? product.skus : []) {
    totalStock += lng(sku?.stock_num) ?? 0;
  }

  const headImg = Array.isArray(product.head_imgs) ? str(product.head_imgs[0]) : null;
  const minPrice = lng(product.min_price) ?? minSkuSalePrice(Array.isArray(product.skus) ? product.skus : []);

  return {
    productId,
    title: str(product.title) ?? null,
    shortTitle: str(product.short_title) ?? null,
    status: lng(product.status),
    editStatus: lng(product.edit_status),
    minPriceCents: minPrice,
    priceYuan: minPrice === null ? null : Math.round(minPrice) / 100,
    totalStock,
    totalSold: lng(product.total_sold_num),
    headImg,
    catIds: catIds(product),
    updatedAt: str(product.edit_time) ?? null,
  };
}

function catIds(product) {
  const result = [];
  for (const key of ['cats_v2', 'cats']) {
    for (const cat of Array.isArray(product[key]) ? product[key] : []) {
      const id = str(cat?.cat_id) ?? str(cat?.cat_id_v2);
      if (id) result.push(toNumberOrString(id));
    }
  }
  return result;
}

function mapAuditState(editStatus, hasOnline) {
  switch (editStatus) {
    case 2:
      return 'auditing';
    case 3:
      return 'rejected';
    case 4:
      return 'approved';
    case 7:
      return 'uploading';
    case 8:
      return 'upload_failed';
    default:
      return hasOnline ? 'online' : 'draft';
  }
}

function extractRejectReason(node) {
  const audit = node?.audit_info;
  if (!audit || typeof audit !== 'object') return null;
  for (const key of ['reason', 'reject_reason', 'audit_reason', 'reject_msg', 'desc', 'msg']) {
    const value = str(audit[key]);
    if (value) return value;
  }
  return null;
}

function matches(product, keyword) {
  const haystack = [
    str(product.title),
    str(product.short_title),
    str(product.spu_code),
    str(product.out_product_id),
  ];
  const needle = keyword.toLowerCase();
  return haystack.some((value) => value && value.toLowerCase().includes(needle));
}

function matchesDescribed(item, keyword) {
  const haystack = [item.productId, item.title, item.shortTitle];
  for (const sku of item.skus || []) {
    if (sku.skuCode) haystack.push(sku.skuCode);
    if (sku.outSkuId) haystack.push(sku.outSkuId);
  }
  const needle = keyword.toLowerCase();
  return haystack.some((value) => value && String(value).toLowerCase().includes(needle));
}

function sortItems(items, sort) {
  const copy = [...items];
  switch (sort) {
    case 'price_asc':
      return copy.sort((a, b) => (a.minPriceCents ?? Infinity) - (b.minPriceCents ?? Infinity));
    case 'price_desc':
      return copy.sort((a, b) => (b.minPriceCents ?? -Infinity) - (a.minPriceCents ?? -Infinity));
    case 'sales_desc':
      return copy.sort((a, b) => (b.totalSold ?? 0) - (a.totalSold ?? 0));
    case 'stock_desc':
      return copy.sort((a, b) => (b.totalStock ?? 0) - (a.totalStock ?? 0));
    default:
      return copy;
  }
}

function isAuditPending(error) {
  if (!(error instanceof McpError)) return false;
  const code = Number(error.details?.errcode);
  return [10020047, 10020049, 10020067, 1002002, 10020111, 10020066].includes(code);
}

export function toNumberOrString(value) {
  const text = String(value);
  if (!/^-?\d+$/.test(text)) return text;
  const parsed = Number(text);
  return Number.isSafeInteger(parsed) ? parsed : text;
}

function clamp(value, min, max) {
  return Math.min(Math.max(value, min), max);
}

function str(value) {
  if (value === undefined || value === null) return null;
  if (typeof value === 'string') return value;
  if (typeof value === 'number' || typeof value === 'boolean') return String(value);
  return null;
}

function lng(value) {
  if (value === undefined || value === null || value === '') return null;
  const parsed = Number(value);
  return Number.isFinite(parsed) ? parsed : null;
}

function requireStr(args, key) {
  const value = str(args?.[key]);
  if (!value) throw validation(`缺少必填字段 ${key}`);
  return value;
}
