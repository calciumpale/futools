import assert from 'node:assert/strict';
import { createCipheriv, createHash } from 'node:crypto';
import test from 'node:test';
import { createWeCom } from './wecom.mjs';

const key = Buffer.alloc(32, 11);
const config = {
  corpID: 'ww_synthetic_corp',
  secret: 'synthetic-app-secret',
  callbackToken: 'synthetic-callback-token',
  encodingAESKey: key.toString('base64').slice(0, -1),
  openKfID: 'wk_synthetic_service',
};

function signed(message, { recipient = config.corpID, timestamp = Date.now() / 1000 | 0 } = {}) {
  const value = Buffer.from(message);
  const prefix = Buffer.alloc(20, 7);
  prefix.writeUInt32BE(value.length, 16);
  const body = Buffer.concat([prefix, value, Buffer.from(recipient)]);
  const padding = 32 - body.length % 32;
  const cipher = createCipheriv('aes-256-cbc', key, key.subarray(0, 16));
  cipher.setAutoPadding(false);
  const ciphertext = Buffer.concat([cipher.update(Buffer.concat([body, Buffer.alloc(padding, padding)])), cipher.final()]).toString('base64');
  const nonce = 'sdk-fixture';
  const stamp = String(timestamp);
  const signature = createHash('sha1').update([config.callbackToken, stamp, nonce, ciphertext].sort().join('')).digest('hex');
  return {
    query: new URLSearchParams({ timestamp: stamp, nonce, msg_signature: signature, echostr: ciphertext }),
    xml: `<xml><ToUserName>${config.corpID}</ToUserName><Encrypt><![CDATA[${ciphertext}]]></Encrypt></xml>`,
  };
}

function callback(service = config.openKfID, token = 'push-token') {
  return `<xml><ToUserName><![CDATA[${config.corpID}]]></ToUserName><CreateTime>1760000000</CreateTime><MsgType><![CDATA[event]]></MsgType><Event>kf_msg_or_event</Event><Token><![CDATA[${token}]]></Token><OpenKfId><![CDATA[${service}]]></OpenKfId></xml>`;
}

test('valid handshake returns exact UTF-8 echo, signed customer-service event yields only requested fields', () => {
  const client = createWeCom(config);
  const echo = signed('企微回声\n');
  assert.equal(client.verifyURL(echo.query), '企微回声\n');
  const event = signed(callback());
  assert.deepEqual(client.extractCallback(event.query, event.xml), { openKfID: config.openKfID, token: 'push-token' });
  const other = signed(callback('wk_other_service'));
  assert.equal(client.extractCallback(other.query, other.xml), null);
  const unrelated = signed(callback().replace('kf_msg_or_event', 'change_contact'));
  assert.equal(client.extractCallback(unrelated.query, unrelated.xml), null);
});

test('invalid signature, incorrect recipient, duplicate data, and stale callback are rejected', () => {
  const client = createWeCom(config);
  const tampered = signed('hello');
  tampered.query.set('msg_signature', '0'.repeat(40));
  assert.throws(() => client.verifyURL(tampered.query), { code: 'INVALID_CALLBACK' });
  const wrongRecipient = signed('hello', { recipient: 'ww_another_corp' });
  assert.throws(() => client.verifyURL(wrongRecipient.query), { code: 'INVALID_CALLBACK' });
  const stale = signed('hello', { timestamp: Math.floor(Date.now() / 1000) - 601 });
  assert.throws(() => client.verifyURL(stale.query), { code: 'INVALID_CALLBACK' });
  const event = signed(callback().replace('</xml>', '<Token>second-token</Token></xml>'));
  assert.throws(() => client.extractCallback(event.query, event.xml), { code: 'INVALID_CALLBACK' });
  const ambiguous = signed('hello');
  ambiguous.query.append('nonce', 'second-value');
  assert.throws(() => client.verifyURL(ambiguous.query), { code: 'INVALID_CALLBACK' });
  const padded = signed('hello');
  padded.query.set('msg_signature', `${padded.query.get('msg_signature')}\n`);
  assert.throws(() => client.verifyURL(padded.query), { code: 'INVALID_CALLBACK' });
});

const accessResponse = (token = 'stub-access-token') => Response.json({ errcode: 0, access_token: token, expires_in: 7200 });
const page = (messages, hasMore = 0) => Response.json({ errcode: 0, next_cursor: 'next-page', has_more: hasMore, msg_list: messages });

test('sync sends narrowly scoped queries, preserves empty pagination, and returns only customer text and ordinary files', async () => {
  const calls = [];
  const text = { msgid: 'msg-1', open_kfid: config.openKfID, external_userid: 'wm_allowed', send_time: 1760000000, origin: 3, msgtype: 'text', text: { content: ' 测试\n内容 ' } };
  const file = { ...text, msgid: 'msg-2', msgtype: 'file', file: { media_id: 'stub-media' } };
  const client = createWeCom({ ...config, async fetchImpl(url, options) {
    calls.push({ url, options });
    if (url.pathname === '/cgi-bin/gettoken') return accessResponse();
    if (calls.length === 3) return page([], 1);
    return page([text, file, { ...text, origin: 5 }, { ...text, open_kfid: 'wk_unrelated' }, { ...text, msgtype: 'image' }]);
  } });

  assert.deepEqual(await client.sync({ cursor: 'prior-page', token: 'push-token' }), {
    cursor: 'next-page', hasMore: false, messages: [
      { id: 'msg-1', openKfID: config.openKfID, ownerID: 'wm_allowed', origin: 3, type: 'text', text: ' 测试\n内容 ', mediaID: null, sentAt: 1760000000 },
      { id: 'msg-2', openKfID: config.openKfID, ownerID: 'wm_allowed', origin: 3, type: 'file', text: null, mediaID: 'stub-media', sentAt: 1760000000 },
    ],
  });
  assert.deepEqual(await client.sync({ cursor: 'next-page' }), { cursor: 'next-page', hasMore: true, messages: [] });
  assert.equal(calls.length, 3);
  assert.ok(calls.every(({ url, options }) => url.origin === 'https://qyapi.weixin.qq.com' && options.redirect === 'error'));
  assert.equal(calls[0].url.searchParams.get('corpid'), config.corpID);
  assert.equal(calls[0].url.searchParams.get('corpsecret'), config.secret);
  assert.equal(calls[1].url.pathname, '/cgi-bin/kf/sync_msg');
  assert.equal(calls[1].url.searchParams.get('access_token'), 'stub-access-token');
  assert.equal(calls[1].options.method, 'POST');
  assert.deepEqual(JSON.parse(calls[1].options.body), { cursor: 'prior-page', token: 'push-token', open_kfid: config.openKfID, limit: 100 });
  assert.deepEqual(JSON.parse(calls[2].options.body), { cursor: 'next-page', open_kfid: config.openKfID, limit: 100 });
});

test('refreshes an expired access token once and keeps upstream details out of reported errors', async () => {
  const tokens = [];
  let tokenRequests = 0;
  const client = createWeCom({ ...config, async fetchImpl(url) {
    if (url.pathname === '/cgi-bin/gettoken') return accessResponse(`stub-token-${++tokenRequests}`);
    tokens.push(url.searchParams.get('access_token'));
    return Response.json({ errcode: 42001, errmsg: 'upstream-secret-and-message-content' });
  } });
  await assert.rejects(client.sync({}), error => {
    assert.equal(error.wecomCode, 42001);
    assert.doesNotMatch(String(error), /upstream-secret|stub-token/);
    return true;
  });
  assert.deepEqual(tokens, ['stub-token-1', 'stub-token-2']);
});

test('leaves an expired callback token to the sync driver while retaining the independent access token', async () => {
  let tokenRequests = 0;
  const client = createWeCom({ ...config, async fetchImpl(url, options) {
    if (url.pathname === '/cgi-bin/gettoken') {
      tokenRequests++;
      return accessResponse();
    }
    if (JSON.parse(options.body).token) return Response.json({ errcode: 95007, errmsg: 'invalid msgtoken' });
    return page([]);
  } });
  await assert.rejects(client.sync({ token: 'expired-callback-token' }), error => error.wecomCode === 95007);
  assert.deepEqual(await client.sync({}), { cursor: 'next-page', hasMore: false, messages: [] });
  assert.equal(tokenRequests, 1);
});

test('file response honors Unicode attachment name and preserves original bytes', async () => {
  const bytes = Buffer.from([0, 9, 233, 255]);
  const client = createWeCom({ ...config, async fetchImpl(url) {
    if (url.pathname === '/cgi-bin/gettoken') return accessResponse();
    assert.equal(url.pathname, '/cgi-bin/media/get');
    assert.equal(url.searchParams.get('media_id'), 'stub-file');
    return new Response(bytes, { headers: {
      'content-type': 'application/octet-stream; charset=utf-8',
      'content-disposition': `attachment; filename="fallback.bin"; filename*=UTF-8''${encodeURIComponent('合同草稿.zip')}`,
    } });
  } });
  assert.deepEqual(await client.downloadFile('stub-file'), {
    data: bytes, filename: '合同草稿.zip', contentType: 'application/octet-stream',
  });
});

test('rejects oversize streams and untrusted redirects, and disarms path-like file names', async () => {
  const bytes = Buffer.alloc(20 * 1024 * 1024);
  const responses = [
    () => Response.redirect('https://unrelated.invalid/steal'),
    () => new Response(new ReadableStream({ start(stream) { stream.enqueue(bytes); stream.enqueue(Uint8Array.of(1)); stream.close(); } }), { headers: { 'content-type': 'application/octet-stream' } }),
    () => new Response(Uint8Array.of(7), { headers: { 'content-type': 'application/octet-stream', 'content-disposition': 'attachment; filename="../../target.pdf"' } }),
  ];
  const client = createWeCom({ ...config, async fetchImpl(url) {
    if (url.pathname === '/cgi-bin/gettoken') return accessResponse();
    return responses.shift()();
  } });
  await assert.rejects(client.downloadFile('stub-file'), { code: 'UPSTREAM_REDIRECT' });
  await assert.rejects(client.downloadFile('stub-file'), { code: 'FILE_TOO_LARGE' });
  assert.equal((await client.downloadFile('stub-file')).filename, null);
});

test('JSON API errors cannot be mistaken for files, while attached JSON files are preserved', async () => {
  const attachment = '{"errcode":40007,"note":"user file"}';
  const client = createWeCom({ ...config, async fetchImpl(url) {
    if (url.pathname === '/cgi-bin/gettoken') return accessResponse();
    if (url.searchParams.get('media_id') === 'expired') return Response.json({ errcode: 40007, errmsg: 'internal error text' });
    return new Response(attachment, { headers: {
      'content-type': 'application/json',
      'content-disposition': 'attachment; filename="real-file.json"',
    } });
  } });
  await assert.rejects(client.downloadFile('expired'), error => error.wecomCode === 40007 && !String(error).includes('internal error text'));
  assert.equal((await client.downloadFile('good-file')).data.toString(), attachment);
});

test('honors a pre-aborted operation without doing network work', async () => {
  const client = createWeCom({ ...config, fetchImpl() { assert.fail('aborted operation must not fetch'); } });
  await assert.rejects(client.sync({ signal: AbortSignal.abort() }), { code: 'ABORTED' });
});

test('propagates cancellation to an active API request and suppresses the raw abort reason', async () => {
  const controller = new AbortController();
  const requestStarted = Promise.withResolvers();
  const client = createWeCom({ ...config, async fetchImpl(url, { signal }) {
    if (url.pathname === '/cgi-bin/gettoken') return accessResponse();
    requestStarted.resolve();
    return new Promise((_, reject) => signal.addEventListener('abort', () => reject(signal.reason), { once: true }));
  } });
  const operation = client.sync({ signal: controller.signal });
  await requestStarted.promise;
  controller.abort(new Error('fixture-private-reason'));
  await assert.rejects(operation, error => error.code === 'ABORTED' && !String(error).includes('fixture-private-reason'));
});
