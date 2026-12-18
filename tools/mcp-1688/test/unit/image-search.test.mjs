'use strict';

import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { test } from 'node:test';

import { ContractError, ERROR_CODES } from '../../src/core/errors.js';
import { readSafeLocalImage } from '../../src/security/image-guard.js';
import { resolveImage, searchByImage, UPLOAD_PAGE } from '../../src/tools/image-search.js';

test('T5-11: image-search.js 使用新版 air.1688.com、拦截 SSRF、且在 finally 清理 z1688-* 临时文件', async (t) => {
  assert.equal(UPLOAD_PAGE, 'https://air.1688.com/kapp/1688-search/pc-image-search/?tab=imageSearch');

  let ssrfHits = 0;
  const secretServer = http.createServer((_req, res) => {
    ssrfHits += 1;
    res.writeHead(200, { 'content-type': 'image/png' });
    res.end(Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]));
  });
  await new Promise((resolve) => secretServer.listen(0, '127.0.0.1', resolve));
  const secretPort = secretServer.address().port;

  const allowedDir = await fs.mkdtemp(path.join(os.tmpdir(), 'mcp1688-t511-allow-'));
  const outsideDir = await fs.mkdtemp(path.join(os.tmpdir(), 'mcp1688-t511-out-'));
  const outsideTxt = path.join(outsideDir, 'secret.txt');
  await fs.writeFile(outsideTxt, 'SECRET');

  t.after(async () => {
    await new Promise((resolve) => secretServer.close(resolve));
    await fs.rm(allowedDir, { recursive: true, force: true }).catch(() => {});
    await fs.rm(outsideDir, { recursive: true, force: true }).catch(() => {});
  });

  // 1) 回环 / 私网 URL 与越权本地文件均被拒绝
  await assert.rejects(
    () => resolveImage(`http://127.0.0.1:${secretPort}/secret.png`),
    (err) => err instanceof ContractError && err.code === ERROR_CODES.INVALID_PARAMS,
  );
  await assert.rejects(
    () => resolveImage('http://169.254.169.254/latest/meta-data'),
    (err) => err instanceof ContractError && err.code === ERROR_CODES.INVALID_PARAMS,
  );
  await assert.rejects(
    () => resolveImage(outsideTxt, { allowedImageDirs: [allowedDir] }),
    (err) => err instanceof ContractError && err.code === ERROR_CODES.INVALID_PARAMS,
  );
  assert.equal(ssrfHits, 0);

  // 2) 远程合法图片下载写入 z1688-* 后，即使 withPage 抛错也必须在 finally 中删除临时文件
  const beforeTmp = new Set(await fs.readdir(os.tmpdir()));
  const pngBytes = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);
  const visitedUrls = [];

  await assert.rejects(
    () =>
      searchByImage(
        { image: 'https://img.example.test/sample.png', max: 5 },
        {
          dnsLookup: async () => [{ address: '93.184.216.34', family: 4 }],
          fetchFn: async () =>
            new Response(pngBytes, {
              status: 200,
              headers: { 'content-type': 'image/png' },
            }),
          withPageFn: async (fn) =>
            fn({
              on() {},
              off() {},
              url: () => UPLOAD_PAGE,
              locator: () => ({ first: () => ({ async count() { return 0; } }) }),
              waitForURL: async () => {},
              async goto(url) {
                visitedUrls.push(url);
                throw new Error('simulated_playwright_error');
              },
            }),
        },
      ),
    /simulated_playwright_error/,
  );

  assert.equal(visitedUrls[0], UPLOAD_PAGE);
  const afterTmp = await fs.readdir(os.tmpdir());
  const leaked = afterTmp.filter((name) => name.startsWith('z1688-') && !beforeTmp.has(name));
  assert.deepEqual(leaked, [], 'z1688-* 临时文件必须在 finally 中清理');
});

test('GAP-03: readSafeLocalImage 在任何 fs 调用前拦截 UNC/越权路径，消除存在性/大小探测侧信道并兼容 8.3 短路径与长路径', async (t) => {
  const allowedShort = await fs.mkdtemp(path.join(os.tmpdir(), 'mcp1688-gap03-allow-'));
  const allowedLong = await fs.realpath(allowedShort);
  const outsideDir = await fs.mkdtemp(path.join(os.tmpdir(), 'mcp1688-gap03-out-'));
  const pngBytes = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x00, 0x00, 0x00, 0x0d]);

  const validImgShort = path.join(allowedShort, 'ok.png');
  const validImgLong = path.join(allowedLong, 'ok.png');
  await fs.writeFile(validImgShort, pngBytes);

  const outsideExisting = path.join(outsideDir, 'exists.png');
  const outsideMissing = path.join(outsideDir, 'missing.png');
  const outsideEmpty = path.join(outsideDir, 'empty.png');
  await fs.writeFile(outsideExisting, pngBytes);
  await fs.writeFile(outsideEmpty, Buffer.alloc(0));

  t.after(async () => {
    await fs.rm(allowedShort, { recursive: true, force: true }).catch(() => {});
    await fs.rm(outsideDir, { recursive: true, force: true }).catch(() => {});
  });

  // 1) 追踪所有 fsObj 调用：UNC 与越权路径（存在/缺失/空文件）均不得触发任何 fs 调用，且返回完全一致的白名单错误
  const fsCalls = [];
  const spyFs = {
    async realpath(p) {
      fsCalls.push({ op: 'realpath', p });
      return fs.realpath(p);
    },
    async stat(p) {
      fsCalls.push({ op: 'stat', p });
      return fs.stat(p);
    },
    async readFile(p) {
      fsCalls.push({ op: 'readFile', p });
      return fs.readFile(p);
    },
  };

  for (const unc of ['\\\\127.0.0.1\\share\\evil.png', '//127.0.0.1/share/evil.png']) {
    await assert.rejects(
      () => readSafeLocalImage(unc, { allowedDirs: [allowedShort], fsObj: spyFs }),
      (err) => err instanceof ContractError && err.code === ERROR_CODES.INVALID_PARAMS && /Z1688_UPLOAD_DIRS/.test(err.message),
    );
  }

  const outsideErrors = [];
  for (const target of [outsideExisting, outsideMissing, outsideEmpty]) {
    try {
      await readSafeLocalImage(target, { allowedDirs: [allowedShort], fsObj: spyFs });
      assert.fail(`expected rejection for ${target}`);
    } catch (err) {
      assert.ok(err instanceof ContractError);
      outsideErrors.push({ code: err.code, message: err.message });
    }
  }
  assert.equal(fsCalls.length, 0, `UNC 与越权路径不得触发任何 fs 调用，实际=${JSON.stringify(fsCalls)}`);
  assert.deepEqual(outsideErrors[0], outsideErrors[1]);
  assert.deepEqual(outsideErrors[1], outsideErrors[2]);
  assert.match(outsideErrors[0].message, /Z1688_UPLOAD_DIRS/);

  // 2) 双向兼容 8.3 短路径 (os.tmpdir()) 与长路径 (realpathSync -> Administrator)
  const r1 = await readSafeLocalImage(validImgLong, { allowedDirs: [allowedShort] });
  assert.equal(r1.mimeType, 'image/png');
  const r2 = await readSafeLocalImage(validImgShort, { allowedDirs: [allowedLong] });
  assert.equal(r2.mimeType, 'image/png');

  // 3) 即使目录内存在指向目录外的符号链接/联接点，realpath 后二次校验仍必须拦截且不触发 stat/readFile
  const postCalls = [];
  const escapeFs = {
    async realpath(p) {
      postCalls.push({ op: 'realpath', p });
      return outsideExisting;
    },
    async stat(p) {
      postCalls.push({ op: 'stat', p });
      return fs.stat(p);
    },
    async readFile(p) {
      postCalls.push({ op: 'readFile', p });
      return fs.readFile(p);
    },
  };
  await assert.rejects(
    () => readSafeLocalImage(path.join(allowedShort, 'junction_escape.png'), { allowedDirs: [allowedShort], fsObj: escapeFs }),
    (err) => err instanceof ContractError && err.code === ERROR_CODES.INVALID_PARAMS && /Z1688_UPLOAD_DIRS/.test(err.message),
  );
  assert.deepEqual(postCalls.map((c) => c.op), ['realpath']);
});
