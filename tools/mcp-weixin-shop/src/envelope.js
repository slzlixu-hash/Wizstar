/**
 * 出参统一信封（契约 B.2.2）。
 *
 * { success, data, usage, error, server, traceId }
 * 失败时 data=null；幂等回放额外带 replayed=true。
 */

export function usageOf(requests = 1) {
  return { costCents: 0, unit: 'call', quantity: requests };
}

function build({ ok, data, usage, error, traceId, service, toolVersion, elapsedMs, replayed }) {
  const envelope = {
    success: ok,
    data: ok ? (data ?? {}) : null,
    usage,
    error: error ? error.toJSON() : null,
    server: {
      name: service.name,
      version: service.version,
      toolVersion,
      elapsedMs,
    },
    traceId,
  };
  if (replayed) envelope.replayed = true;
  return envelope;
}

export function success({ data, usage, traceId, service, toolVersion, elapsedMs, replayed }) {
  return build({ ok: true, data, usage, error: null, traceId, service, toolVersion, elapsedMs, replayed });
}

export function failure({ error, traceId, service, toolVersion, elapsedMs }) {
  return build({
    ok: false,
    data: null,
    usage: usageOf(0),
    error,
    traceId,
    service,
    toolVersion,
    elapsedMs,
    replayed: false,
  });
}

export const isSuccess = (envelope) => envelope?.success === true;
