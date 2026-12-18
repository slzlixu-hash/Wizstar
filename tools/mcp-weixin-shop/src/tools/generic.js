/**
 * 通用操作工具：一个微信小店 OpenAPI → 一个 MCP 工具（shop.{module}.{englishName}）。
 * 288 个接口全部由 Catalog 驱动生成，新增/变更接口只需重跑文档生成脚本。
 */

import { usageOf } from '../envelope.js';
import { validation } from '../errors.js';
import { parseImageDimensions, readValidatedLocalFile } from '../wechat/media.js';

const TYPE_MAP = {
  string: 'string',
  number: 'number',
  boolean: 'boolean',
  array: 'array',
  numarray: 'array',
  objarray: 'array',
  object: 'object',
};

export function classifyGenericRisk(operation) {
  if (!operation?.mutating) return 'read';
  const name = String(operation.englishName || '').toLowerCase();
  if (/^(delete|cancel|withdraw|refund|reject|close|clear|stop|listingproduct|refuse|approve)/.test(name)) {
    return 'irreversible';
  }
  const mod = String(operation.module || '').toLowerCase();
  if ((mod.includes('funds') || mod.includes('aftersale')) && /(refund|withdraw|reject|cancel|close)/.test(name)) {
    return 'irreversible';
  }
  return 'write';
}

export function createOperationTool(operation, client) {
  const isImgUpload = operation.englishName === 'img_upload';
  return {
    name: `shop.${operation.module}.${operation.englishName}`,
    version: '1.0',
    title: operation.cnName,
    description: buildDescription(operation),
    inputSchema: buildInputSchema(operation),
    timeoutMs: operation.timeoutMs || 15000,
    mutating: Boolean(operation.mutating),
    tier: 'generic',
    xRisk: classifyGenericRisk(operation),
    docUrl: operation.docUrl,
    category: `wechat.${operation.module}`,
    moduleCn: operation.moduleCn,
    async invoke(args, ctx) {
      const query = args?.query && typeof args.query === 'object' ? { ...args.query } : undefined;
      const hasFilePath = typeof args?.filePath === 'string' && args.filePath.trim().length > 0;
      const hasFileUrl = typeof args?.fileUrl === 'string' && args.fileUrl.trim().length > 0;
      const isMultipartUpload =
        operation.multipart || (isImgUpload && (hasFilePath || hasFileUrl || Number(query?.upload_type) === 0));

      let result;
      if (isMultipartUpload) {
        const field = typeof args?.fileField === 'string' ? args.fileField : 'media';
        if (hasFilePath) {
          if (isImgUpload) {
            const local = readValidatedLocalFile(args.filePath, {
              maxBytes: client.config?.maxImageBytes ?? 10 * 1024 * 1024,
              allowedDirs: client.config?.uploadDirs ?? [],
              allowedKinds: ['image'],
            });
            const dims = parseImageDimensions(local.buffer);
            const effectiveQuery = {
              upload_type: 0,
              resp_type: 1,
              ...(query || {}),
            };
            if (!effectiveQuery.width) effectiveQuery.width = dims.width;
            if (!effectiveQuery.height) effectiveQuery.height = dims.height;
            result = await client.uploadBuffer(
              operation,
              {
                buffer: local.buffer,
                contentType: local.contentType,
                fileName: local.fileName,
                fileField: field,
                extraQuery: effectiveQuery,
              },
              ctx,
            );
          } else {
            result = await client.uploadLocal(
              operation,
              args.filePath,
              { fileField: field, extraQuery: query },
              ctx,
            );
          }
        } else if (hasFileUrl) {
          result = await client.upload(operation, args.fileUrl, field, query, ctx);
        } else {
          throw validation(
            `${operation.cnName} 需要上传文件，请提供 filePath（本地绝对路径）或 fileUrl（https 地址）`,
            { hint: '外部服务不接收 base64；fileUrl 必须是 https 预签名地址（TTL ≤15min）' },
          );
        }
      } else {
        const body = args?.body && typeof args.body === 'object' ? args.body : {};
        result = await client.call(operation, body, query, ctx);
      }

      return {
        data: {
          operation: operation.englishName,
          path: operation.path,
          result: result.payload,
        },
        usage: usageOf(result.requests),
      };
    },
  };
}

function buildDescription(op) {
  const parts = [`${op.cnName}（${op.moduleCn}）/ 微信接口 ${op.englishName}；POST ${op.path}`];
  if (op.permissionSets?.length) parts.push(`权限集 ${op.permissionSets.join('/')}`);
  if (op.mutating) parts.push('【写操作】必须带 operationId，同 ID 同内容只会执行一次');
  if (op.multipart) parts.push('【文件上传】通过 fileUrl 传入 https 预签名地址');
  if (op.notes) {
    const note = String(op.notes).replace(/\s+/g, ' ').trim();
    parts.push(`注意：${note.length > 240 ? `${note.slice(0, 240)}…` : note}`);
  }
  parts.push(`文档：${op.docUrl}`);
  return parts.join('；');
}

function buildInputSchema(op) {
  const properties = {
    operationId: {
      type: 'string',
      maxLength: 96,
      description: '平台生成的幂等键：op-{taskId}-{stepCode}-{contentHash16}，服务端只接收不生成',
    },
    schemaVersion: { type: 'string', description: '调用方依据的工具 schema 版本，如 1.0' },
    traceId: {
      type: 'string',
      description: '32 位十六进制，与 traceparent 一致；可缺省，服务端从 traceparent 解析',
    },
    taskRef: {
      type: 'object',
      description: '仅日志关联：{taskId, stepCode, shopId}，服务端不得据此访问平台系统',
      additionalProperties: true,
    },
    body: {
      type: 'object',
      description: '微信接口请求体（Request Payload），字段含义见接口文档',
      properties: buildParamProperties(op.body || []),
      // 文档的嵌套结构只写在文字说明里，无法可靠还原 → 放开 additionalProperties，
      // 必填校验交给微信服务端（返回 1002xxxx，本服务归一化为 43010）
      additionalProperties: true,
    },
  };

  if (op.query?.length) {
    properties.query = {
      type: 'object',
      description: '额外查询参数（access_token 由服务端注入，不要自行传入）',
      properties: buildParamProperties(op.query),
      additionalProperties: true,
    };
  }

  if (op.multipart || op.englishName === 'img_upload') {
    properties.filePath = { type: 'string', description: '待上传本地文件绝对路径（支持 upload_type=0 multipart 上传）' };
    properties.fileUrl = { type: 'string', description: '待上传文件的 https 预签名地址（禁止 base64）' };
    properties.fileField = { type: 'string', description: 'multipart 字段名，默认 media' };
  }

  return {
    type: 'object',
    properties,
    required: op.mutating ? ['operationId'] : [],
    additionalProperties: false,
  };
}

function buildParamProperties(params) {
  const properties = {};
  for (const param of params) {
    properties[param.name] = paramSchema(param);
  }
  return properties;
}

function paramSchema(param) {
  let description = param.description || '';
  if (param.enum?.length) {
    description = `${description.trimEnd()}；可选值：${param.enum.join('，')}`;
  }
  const schema = {
    type: TYPE_MAP[String(param.type || '').trim().toLowerCase()] || 'string',
    description: description.length > 1200 ? `${description.slice(0, 1200)}…` : description,
  };
  if (param.required) schema['x-required'] = true;
  return schema;
}
