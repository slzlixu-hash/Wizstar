import test from 'node:test';
import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import http from 'node:http';

function base64Url(buf) {
  return Buffer.from(buf).toString('base64url');
}

function buildHmacAuthHeader({ method, path, rawBody, keyId, secret, ts, nonce }) {
  const timestamp = ts ?? Math.floor(Date.now() / 1000);
  const reqNonce = nonce ?? crypto.randomBytes(16).toString('hex');
  const bodyHash = crypto.createHash('sha256').update(rawBody).digest('hex');
  const canonical = `${method.toUpperCase()}\n${path}\n${timestamp}\n${reqNonce}\n${bodyHash}\n${keyId}`;
  const sig = base64Url(crypto.createHmac('sha256', secret).update(canonical, 'utf8').digest());
  return `MCP-HMAC keyId=${keyId},ts=${timestamp},nonce=${reqNonce},sig=${sig}`;
}

function parseHmacHeader(header) {
  if (!header || !header.startsWith('MCP-HMAC ')) return null;
  const parts = header.slice('MCP-HMAC '.length).split(',').map((s) => s.trim());
  const out = {};
  for (const part of parts) {
    const idx = part.indexOf('=');
    if (idx > 0) out[part.slice(0, idx).trim()] = part.slice(idx + 1).trim();
  }
  return out;
}

async function startNodeContractMcpServer({ requireSessionId = true, keyId = 'wizstar-test', secret = 'super-secret-key' } = {}) {
  const sessions = new Set();
  const nonces = new Set();

  const server = http.createServer(async (req, res) => {
    if (req.method === 'GET' && req.url === '/healthz') {
      res.writeHead(200, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ status: 'ok', version: '1.0.0', uptimeSec: 1 }));
      return;
    }

    if (req.method !== 'POST' || req.url !== '/mcp') {
      res.writeHead(404).end();
      return;
    }

    const accept = req.headers.accept || '';
    if (!accept.includes('application/json') || !accept.includes('text/event-stream')) {
      res.writeHead(406, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ jsonrpc: '2.0', id: null, error: { code: -32000, message: 'Not Acceptable' } }));
      return;
    }

    const chunks = [];
    for await (const c of req) chunks.push(c);
    const rawBody = Buffer.concat(chunks);

    // HMAC check
    const parsedAuth = parseHmacHeader(req.headers.authorization);
    if (!parsedAuth || parsedAuth.keyId !== keyId) {
      res.writeHead(401, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ jsonrpc: '2.0', id: null, error: { code: -32001, message: 'Unauthorized', data: { contractCode: '41001' } } }));
      return;
    }

    const nowSec = Math.floor(Date.now() / 1000);
    const tsNum = Number(parsedAuth.ts);
    if (!Number.isFinite(tsNum) || Math.abs(nowSec - tsNum) > 300) {
      res.writeHead(401, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ jsonrpc: '2.0', id: null, error: { code: -32001, message: 'Expired ts', data: { contractCode: '41004' } } }));
      return;
    }

    const expectedHeader = buildHmacAuthHeader({
      method: 'POST',
      path: '/mcp',
      rawBody,
      keyId,
      secret,
      ts: tsNum,
      nonce: parsedAuth.nonce,
    });
    const expectedSig = parseHmacHeader(expectedHeader).sig;
    if (parsedAuth.sig !== expectedSig) {
      res.writeHead(401, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ jsonrpc: '2.0', id: null, error: { code: -32001, message: 'Invalid HMAC signature', data: { contractCode: '41001' } } }));
      return;
    }

    if (nonces.has(parsedAuth.nonce)) {
      res.writeHead(401, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ jsonrpc: '2.0', id: null, error: { code: -32001, message: 'Replay nonce', data: { contractCode: '41009' } } }));
      return;
    }
    nonces.add(parsedAuth.nonce);

    const rpc = JSON.parse(rawBody.toString('utf8'));
    if (rpc.method === 'notifications/initialized') {
      res.writeHead(202).end();
      return;
    }

    if (rpc.method === 'initialize') {
      const sid = crypto.randomBytes(12).toString('hex');
      sessions.add(sid);
      res.writeHead(200, {
        'Content-Type': 'application/json',
        'Mcp-Session-Id': sid,
        'MCP-Protocol-Version': '2025-06-18',
      });
      res.end(JSON.stringify({
        jsonrpc: '2.0',
        id: rpc.id,
        result: {
          protocolVersion: '2025-06-18',
          capabilities: { tools: {} },
          serverInfo: { name: 'node-contract-mcp', version: '1.0.0' },
        },
      }));
      return;
    }

    const sidHeader = req.headers['mcp-session-id'];
    if (requireSessionId && (!sidHeader || !sessions.has(sidHeader))) {
      res.writeHead(400, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ jsonrpc: '2.0', id: rpc.id, error: { code: -32002, message: 'Missing Mcp-Session-Id' } }));
      return;
    }

    if (rpc.method === 'tools/list') {
      res.writeHead(200, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({
        jsonrpc: '2.0',
        id: rpc.id,
        result: {
          tools: [
            { name: 'save_product_draft', description: 'Save draft', 'x-risk': 'write', inputSchema: { type: 'object', 'x-risk': 'write' } },
          ],
        },
      }));
      return;
    }

    if (rpc.method === 'tools/call') {
      const credHeader = req.headers['x-shop-credential'];
      let cred = null;
      if (credHeader) {
        const json = credHeader.startsWith('{')
          ? credHeader
          : Buffer.from(credHeader, 'base64url').toString('utf8');
        cred = JSON.parse(json);
      }

      const envelope = {
        success: true,
        data: { productId: 'draft-100', listing: 0, appId: cred?.appId || null },
        usage: { unit: 'call', quantity: 1, costCents: 0 },
        error: null,
        server: { name: 'node-contract-mcp', version: '1.0.0', toolVersion: '1.0.0', elapsedMs: 1 },
        traceId: 'tr_node_1',
        replayed: false,
      };

      res.writeHead(200, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({
        jsonrpc: '2.0',
        id: rpc.id,
        result: {
          isError: false,
          content: [{ type: 'text', text: JSON.stringify(envelope) }],
          structuredContent: envelope,
        },
      }));
      return;
    }

    res.writeHead(404).end();
  });

  await new Promise((resolve, reject) => {
    server.once('error', reject);
    server.listen(0, '127.0.0.1', resolve);
  });

  const addr = server.address();
  return {
    baseUrl: `http://127.0.0.1:${addr.port}`,
    close: () => new Promise((r) => server.close(r)),
  };
}

test('MCP Streamable HTTP handshake, HMAC signing, X-Shop-Credential, and ToolEnvelope wire contract', async () => {
  const keyId = 'wizstar-test';
  const secret = 'super-secret-key';
  const mcp = await startNodeContractMcpServer({ requireSessionId: true, keyId, secret });

  try {
    // 1. /healthz
    const healthResp = await fetch(`${mcp.baseUrl}/healthz`);
    assert.equal(healthResp.status, 200);
    const healthJson = await healthResp.json();
    assert.equal(healthJson.status, 'ok');

    // 2. initialize
    const initBody = Buffer.from(JSON.stringify({
      jsonrpc: '2.0',
      id: 1,
      method: 'initialize',
      params: { protocolVersion: '2025-06-18', capabilities: { tools: {} }, clientInfo: { name: 'node-probe', version: '1.0' } },
    }));
    const initResp = await fetch(`${mcp.baseUrl}/mcp`, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        Accept: 'application/json, text/event-stream',
        Authorization: buildHmacAuthHeader({ method: 'POST', path: '/mcp', rawBody: initBody, keyId, secret }),
      },
      body: initBody,
    });
    assert.equal(initResp.status, 200);
    const sessionId = initResp.headers.get('mcp-session-id');
    assert.ok(sessionId);

    // 3. notifications/initialized -> 202
    const notifBody = Buffer.from(JSON.stringify({ jsonrpc: '2.0', method: 'notifications/initialized', params: {} }));
    const notifResp = await fetch(`${mcp.baseUrl}/mcp`, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        Accept: 'application/json, text/event-stream',
        'Mcp-Session-Id': sessionId,
        'MCP-Protocol-Version': '2025-06-18',
        Authorization: buildHmacAuthHeader({ method: 'POST', path: '/mcp', rawBody: notifBody, keyId, secret }),
      },
      body: notifBody,
    });
    assert.equal(notifResp.status, 202);

    // 4. tools/list -> checks x-risk
    const listBody = Buffer.from(JSON.stringify({ jsonrpc: '2.0', id: 2, method: 'tools/list', params: {} }));
    const listResp = await fetch(`${mcp.baseUrl}/mcp`, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        Accept: 'application/json, text/event-stream',
        'Mcp-Session-Id': sessionId,
        'MCP-Protocol-Version': '2025-06-18',
        Authorization: buildHmacAuthHeader({ method: 'POST', path: '/mcp', rawBody: listBody, keyId, secret }),
      },
      body: listBody,
    });
    assert.equal(listResp.status, 200);
    const listJson = await listResp.json();
    assert.equal(listJson.result.tools[0]['x-risk'], 'write');

    // 5. tools/call with X-Shop-Credential base64url
    const shopCred = base64Url(Buffer.from(JSON.stringify({ appId: 'wx123456', appSecret: 'sec999', shopId: 'shop-1' }), 'utf8'));
    const callBody = Buffer.from(JSON.stringify({
      jsonrpc: '2.0',
      id: 3,
      method: 'tools/call',
      params: { name: 'save_product_draft', arguments: { title: '宠物卫衣' } },
    }));
    const callResp = await fetch(`${mcp.baseUrl}/mcp`, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        Accept: 'application/json, text/event-stream',
        'Mcp-Session-Id': sessionId,
        'MCP-Protocol-Version': '2025-06-18',
        'X-Shop-Credential': shopCred,
        Authorization: buildHmacAuthHeader({ method: 'POST', path: '/mcp', rawBody: callBody, keyId, secret }),
      },
      body: callBody,
    });
    assert.equal(callResp.status, 200);
    const callJson = await callResp.json();
    const env = JSON.parse(callJson.result.content[0].text);
    assert.equal(env.success, true);
    assert.equal(env.data.listing, 0);
    assert.equal(env.data.appId, 'wx123456');

    // 6. Negative: tampered body + replay nonce rejection
    const fixedNonce = 'fixednonce12345';
    const fixedAuth = buildHmacAuthHeader({ method: 'POST', path: '/mcp', rawBody: listBody, keyId, secret, nonce: fixedNonce });
    const firstUse = await fetch(`${mcp.baseUrl}/mcp`, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        Accept: 'application/json, text/event-stream',
        'Mcp-Session-Id': sessionId,
        Authorization: fixedAuth,
      },
      body: listBody,
    });
    assert.equal(firstUse.status, 200);

    // Replay same nonce -> 401
    const replayUse = await fetch(`${mcp.baseUrl}/mcp`, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        Accept: 'application/json, text/event-stream',
        'Mcp-Session-Id': sessionId,
        Authorization: fixedAuth,
      },
      body: listBody,
    });
    assert.equal(replayUse.status, 401);

    // Tampered body with fresh valid sig for different body -> 401
    const tamperedResp = await fetch(`${mcp.baseUrl}/mcp`, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        Accept: 'application/json, text/event-stream',
        'Mcp-Session-Id': sessionId,
        Authorization: buildHmacAuthHeader({ method: 'POST', path: '/mcp', rawBody: listBody, keyId, secret }),
      },
      body: Buffer.from(JSON.stringify({ jsonrpc: '2.0', id: 99, method: 'tools/list', params: { tampered: true } })),
    });
    assert.equal(tamperedResp.status, 401);
  } finally {
    await mcp.close();
  }
});
