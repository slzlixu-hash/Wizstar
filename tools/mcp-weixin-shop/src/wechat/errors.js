/**
 * 微信错误码 → 契约错误码（B.2.3）归一化。
 *
 * 只把"平台能据此决策"的几类挑出来（限流/配额/凭证/权限/参数），
 * 其余 1002xxxx 业务码统一 43010，原始 errcode/errmsg 与文档给的处理建议放 details/hint。
 */

import { CODES, McpError } from '../errors.js';

const RATE_LIMITED = new Set([45011]);
const DAILY_QUOTA = new Set([45009]);
const TOKEN_INVALID = new Set([40001, 41001, 42001]);
const IP_NOT_WHITELISTED = new Set([40164, 45035, 61004, 61005]);
const BAD_CREDENTIAL = new Set([40013, 40125]);
const NO_PERMISSION = new Set([48001, 48004, 61007, 50001, 50002]);
const BAD_PARAM = new Set([40003, 40066, 40097, 41018, 44002, 47001, 43002, 43003]);
const ACCOUNT_CLOSED = new Set([10080000, 10080001]);
const ACCOUNT_RESTRICTED = new Set([43119, 43120, 10080002]);

/**
 * @param {number} errcode
 * @param {string} errmsg
 * @param {object} [operation] Catalog 里的接口定义，用于补充文档给出的处理建议
 * @returns {McpError}
 */
export function mapWeChatError(errcode, errmsg, operation) {
  const message = errmsg && String(errmsg).trim() ? String(errmsg) : '微信接口返回错误';
  const details = { errcode, errmsg: message };

  if (operation) {
    details.operation = operation.englishName;
    details.path = operation.path;
    const documented = (operation.errors || []).find((item) => String(item.code) === String(errcode));
    if (documented?.message) {
      details.docMessage = documented.message;
      if (documented.solution) details.docSolution = documented.solution;
    }
  }

  if (RATE_LIMITED.has(errcode)) {
    return new McpError(CODES.RATE_LIMITED, true, '微信接口触发每分钟频率限制', {
      hint: '按 30s/2m/10m 退避重试',
      details,
    });
  }
  if (DAILY_QUOTA.has(errcode)) {
    return new McpError(CODES.DAILY_QUOTA_EXHAUSTED, true, '微信接口日调用配额耗尽', {
      hint: '可用 clear_quota 重置；长期应扩容或拆分店铺',
      details,
    });
  }
  if (TOKEN_INVALID.has(errcode)) {
    return new McpError(CODES.UPSTREAM_CREDENTIAL, false, 'access_token 无效或已过期（刷新后仍失败）', {
      hint: '检查 AppSecret 是否正确、是否被其他实例强制刷新顶掉',
      details,
    });
  }
  if (IP_NOT_WHITELISTED.has(errcode)) {
    return new McpError(CODES.UPSTREAM_CREDENTIAL, false, '调用方 IP 不在微信小店 IP 白名单', {
      hint: '在「小店后台 - 服务市场 - 自研 - IP 白名单」加入本服务出口 IP（上限 200 条，仅支持 /8 /16 /24）',
      details,
    });
  }
  if (BAD_CREDENTIAL.has(errcode)) {
    return new McpError(CODES.UPSTREAM_CREDENTIAL, false, 'AppID / AppSecret 不合法', {
      hint: '核对小店后台自研应用凭证；注意大小写与异常字符',
      details,
    });
  }
  if (NO_PERMISSION.has(errcode)) {
    return new McpError(CODES.UNSUPPORTED_OPERATION, false, `当前店铺无该接口权限（errcode=${errcode}）`, {
      hint: '确认店铺已开通对应类目/权限集；第三方模式需申请权限集 129/192 等',
      details,
    });
  }
  if (BAD_PARAM.has(errcode)) {
    return new McpError(CODES.VALIDATION, false, `请求参数/格式不合法（errcode=${errcode}）`, {
      hint: '按 operation 文档核对字段名与类型',
      details,
    });
  }
  if (ACCOUNT_CLOSED.has(errcode)) {
    return new McpError(CODES.REJECTED, false, '小店账号已注销或处于注销公示期', {
      hint: '换绑店铺后再调用',
      details,
    });
  }
  if (ACCOUNT_RESTRICTED.has(errcode)) {
    return new McpError(CODES.REJECTED, false, message, {
      hint: '查看小店后台站内信 / 带货身份设置',
      details,
    });
  }
  if (errcode === -1) {
    return new McpError(CODES.UPSTREAM_UNAVAILABLE, true, '微信系统繁忙', {
      hint: '稍后重试',
      details,
    });
  }

  return new McpError(CODES.UPSTREAM_BUSINESS, false, message, { details });
}
