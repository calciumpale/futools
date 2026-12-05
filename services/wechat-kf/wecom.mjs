import { createDecipheriv, createHash, timingSafeEqual } from 'node:crypto';

const apiOrigin = 'https://qyapi.weixin.qq.com';
const callbackLimit = 64 * 1024;
const callbackClockSkew = 10 * 60;
const jsonLimit = 2 * 1024 * 1024;
const fileLimit = 20 * 1024 * 1024;
const customerOrigin = 3;
const expiredAccessTokenCodes = new Set([40014, 42001]);
const transientWeComCodes = new Set([-1, 45009, 45011]);
const utf8 = new TextDecoder('utf-8', { fatal: true, ignoreBOM: true });

class WeComError extends Error {
  constructor(code, message, { retryable = false, wecomCode } = {}) {
    super(message);
    this.name = 'WeComError';
    this.code = code;
    this.retryable = retryable;
    if (wecomCode !== undefined) this.wecomCode = wecomCode;
  }
}

const invalidCallback = () => new WeComError('INVALID_CALLBACK', '企业微信回调校验失败。');
const invalidResponse = () => new WeComError('INVALID_RESPONSE', '企业微信返回了无法处理的数据。');
const aborted = () => new WeComError('ABORTED', '已取消企业微信请求。');

function opaque(value, limit) {
  return typeof value === 'string' && value.length > 0 && value.length <= limit && !/[^!-~]/.test(value);
}

function queryValue(query, name) {
  if (query instanceof URLSearchParams) {
    const values = query.getAll(name);
    if (values.length !== 1) throw invalidCallback();
    return values[0];
  }
  if (query && Object.hasOwn(query, name) && typeof query[name] === 'string') return query[name];
  throw invalidCallback();
}

// Tencent's callback envelope and the kf_msg_or_event payload are flat XML.
// Restrict parsing to that format, without resolving declarations or entities.
function readCallbackFields(input) {
  let xml;
  try {
    if (Buffer.isBuffer(input) && input.length <= callbackLimit) xml = utf8.decode(input);
    if (typeof input === 'string' && input.length <= callbackLimit && Buffer.byteLength(input) <= callbackLimit) xml = input;
  } catch {
    throw invalidCallback();
  }
  const root = /^\s*(?:<\?xml[ \t]+[^<>?]*\?>\s*)?<xml\s*>([\s\S]*)<\/xml\s*>\s*$/.exec(xml ?? '');
  if (!root) throw invalidCallback();

  const fields = new Map();
  const contents = root[1].trim();
  const field = /\s*<([A-Za-z][A-Za-z0-9_]*)\s*>(?:<!\[CDATA\[([\s\S]*?)\]\]>|([^<&]*))<\/\1\s*>/y;
  while (field.lastIndex < contents.length) {
    const match = field.exec(contents);
    if (!match || fields.has(match[1])) throw invalidCallback();
    fields.set(match[1], match[2] ?? match[3].trim());
  }
  return fields;
}

function decryptCallback(query, encrypted, callbackToken, aesKey, corpID) {
  const signature = queryValue(query, 'msg_signature');
  const timestamp = queryValue(query, 'timestamp');
  const nonce = queryValue(query, 'nonce');
  if (signature.length !== 40 || /[^\da-f]/i.test(signature) || !opaque(timestamp, 12) || /[^\d]/.test(timestamp) || !opaque(nonce, 128)
      || Math.abs(Date.now() / 1000 - Number(timestamp)) > callbackClockSkew
      || !opaque(encrypted, callbackLimit) || !/^[A-Za-z0-9+/]+={0,2}$/.test(encrypted)) {
    throw invalidCallback();
  }
  const expected = createHash('sha1').update([callbackToken, timestamp, nonce, encrypted].sort().join('')).digest();
  if (!timingSafeEqual(expected, Buffer.from(signature, 'hex'))) throw invalidCallback();

  try {
    const ciphertext = Buffer.from(encrypted, 'base64');
    if (ciphertext.length === 0 || ciphertext.length % 32 || ciphertext.toString('base64') !== encrypted) throw invalidCallback();
    const decoder = createDecipheriv('aes-256-cbc', aesKey, aesKey.subarray(0, 16));
    decoder.setAutoPadding(false);
    const framed = Buffer.concat([decoder.update(ciphertext), decoder.final()]);
    const padding = framed.at(-1);
    if (padding < 1 || padding > 32 || !framed.subarray(-padding).every(byte => byte === padding)) throw invalidCallback();
    const message = framed.subarray(0, -padding);
    if (message.length <= 20) throw invalidCallback();
    const end = 20 + message.readUInt32BE(16);
    if (end <= 20 || end > message.length || !message.subarray(end).equals(Buffer.from(corpID))) throw invalidCallback();
    return utf8.decode(message.subarray(20, end));
  } catch {
    throw invalidCallback();
  }
}

async function readBytes(response, limit, tooLarge = invalidResponse) {
  const length = response.headers.get('content-length');
  if (length !== null && !/^\d+$/.test(length)) throw invalidResponse();
  if (length !== null && Number(length) > limit) throw tooLarge();
  if (!response.body) throw invalidResponse();
  const reader = response.body.getReader();
  const chunks = [];
  let size = 0;
  try {
    for (;;) {
      const { value, done } = await reader.read();
      if (done) return Buffer.concat(chunks, size);
      size += value.byteLength;
      if (size > limit) throw tooLarge();
      chunks.push(value);
    }
  } finally {
    reader.releaseLock();
  }
}

function parseJSON(bytes) {
  let result;
  try {
    result = JSON.parse(utf8.decode(bytes));
  } catch {
    throw invalidResponse();
  }
  if (result === null || typeof result !== 'object' || Array.isArray(result)) throw invalidResponse();
  return result;
}

function checkWeComCode(result) {
  const code = result.errcode;
  if (!Number.isInteger(code) || code < -2147483648 || code > 2147483647) throw invalidResponse();
  if (code) {
    throw new WeComError('WECOM_API', `企业微信接口返回错误（${code}）。`, {
      wecomCode: code,
      retryable: transientWeComCodes.has(code),
    });
  }
  return result;
}

async function parseAPIResponse(response) {
  return checkWeComCode(parseJSON(await readBytes(response, jsonLimit)));
}

function externalMessage(raw, configuredAccount) {
  if (raw?.origin !== customerOrigin || raw.open_kfid !== configuredAccount
      || !opaque(raw.msgid, 512) || !opaque(raw.external_userid, 512)
      || !Number.isSafeInteger(raw.send_time) || raw.send_time <= 0) return null;
  const common = {
    id: raw.msgid,
    openKfID: raw.open_kfid,
    ownerID: raw.external_userid,
    origin: customerOrigin,
    sentAt: raw.send_time,
  };
  if (raw.msgtype === 'text' && typeof raw.text?.content === 'string' && raw.text.content.trim()) {
    return { ...common, type: 'text', text: raw.text.content, mediaID: null };
  }
  if (raw.msgtype === 'file' && opaque(raw.file?.media_id, 1024)) {
    return { ...common, type: 'file', text: null, mediaID: raw.file.media_id };
  }
  return null;
}

function mediaFilename(disposition) {
  const unicode = /;\s*filename\*\s*=\s*UTF-8'[^']*'([^;\s]+)/i.exec(disposition)?.[1];
  const fallback = /;\s*filename\s*=\s*(?:"((?:[^"\\]|\\.)*)"|([^;]+))/i.exec(disposition);
  let filename = fallback?.[1]?.replace(/\\(["\\])/g, '$1') ?? fallback?.[2];
  if (unicode) {
    try { filename = decodeURIComponent(unicode); } catch { /* Use the older filename parameter. */ }
  }
  filename = filename?.normalize('NFC').trim();
  if (!filename || filename === '.' || filename === '..' || /[\/\\\p{Cc}\p{Cf}]/u.test(filename) || Buffer.byteLength(filename) > 255) return null;
  return filename;
}

async function parseMediaResponse(response) {
  if (response.status !== 200 || response.headers.has('content-range')) throw invalidResponse();
  const disposition = response.headers.get('content-disposition') ?? '';
  const attached = /^attachment(?:\s*;|\s*$)/i.test(disposition);
  const mime = response.headers.get('content-type')?.split(';', 1)[0].trim().toLowerCase();
  const contentType = mime && /^[\w.+-]+\/[\w.+-]+$/.test(mime) ? mime : 'application/octet-stream';
  if (contentType === 'application/json' && !attached) {
    checkWeComCode(parseJSON(await readBytes(response, jsonLimit)));
    throw invalidResponse();
  }
  if ((!mime || contentType === 'text/html') && !attached) throw invalidResponse();
  const data = await readBytes(response, fileLimit, () => new WeComError('FILE_TOO_LARGE', '企业微信文件超过 20 MB。'));
  if (data.length === 0) throw invalidResponse();
  return { data, filename: attached ? mediaFilename(disposition) : null, contentType };
}

// https://developer.work.weixin.qq.com/document/path/94670
export function createWeCom({ corpID, secret, callbackToken, encodingAESKey, openKfID, fetchImpl = globalThis.fetch }) {
  if (!opaque(corpID, 512) || !opaque(secret, 512) || !opaque(callbackToken, 128) || !opaque(openKfID, 512)
      || typeof encodingAESKey !== 'string' || !/^[A-Za-z0-9+/]{43}$/.test(encodingAESKey) || typeof fetchImpl !== 'function') {
    throw new WeComError('INVALID_CONFIG', '企业微信客服配置无效。');
  }
  const aesKey = Buffer.from(`${encodingAESKey}=`, 'base64');
  if (aesKey.toString('base64') !== `${encodingAESKey}=`) throw new WeComError('INVALID_CONFIG', '企业微信回调 AES 密钥无效。');

  let accessToken;
  let refreshAt = 0;

  async function request(path, query, parse, { body, signal, wait = 15000 } = {}) {
    const deadline = AbortSignal.timeout(wait);
    const requestSignal = signal ? AbortSignal.any([signal, deadline]) : deadline;
    const url = new URL(path, apiOrigin);
    url.search = new URLSearchParams(query).toString();
    let response;
    try {
      requestSignal.throwIfAborted();
      response = await fetchImpl(url, {
        ...(body ? { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body) } : { method: 'GET' }),
        redirect: 'error',
        cache: 'no-store',
        signal: requestSignal,
      });
      if (response.redirected || (response.status >= 300 && response.status < 400)) {
        throw new WeComError('UPSTREAM_REDIRECT', '企业微信接口返回了意外的跳转。');
      }
      if (!response.ok) {
        throw new WeComError('UPSTREAM_HTTP', '企业微信接口暂时无法访问。', {
          retryable: response.status === 429 || response.status >= 500,
        });
      }
      const result = await parse(response);
      requestSignal.throwIfAborted();
      return result;
    } catch (error) {
      if (response?.body && !response.body.locked) void response.body.cancel().catch(() => {});
      if (signal?.aborted) throw aborted();
      if (deadline.aborted) throw new WeComError('UPSTREAM_TIMEOUT', '企业微信请求超时。', { retryable: true });
      if (error instanceof WeComError) throw error;
      throw new WeComError('UPSTREAM_NETWORK', '无法连接企业微信。', { retryable: true });
    }
  }

  async function getAccessToken(signal) {
    if (signal?.aborted) throw aborted();
    if (accessToken && Date.now() < refreshAt) return accessToken;
    const result = await request('/cgi-bin/gettoken', { corpid: corpID, corpsecret: secret }, parseAPIResponse, { signal });
    if (!opaque(result.access_token, 2048) || !Number.isSafeInteger(result.expires_in) || result.expires_in <= 0) throw invalidResponse();
    const lifetime = Math.min(result.expires_in, 7200) * 1000;
    accessToken = result.access_token;
    refreshAt = Date.now() + lifetime - Math.min(120000, lifetime / 10);
    return accessToken;
  }

  async function authorized(operation, signal) {
    const token = await getAccessToken(signal);
    try {
      return await operation(token);
    } catch (error) {
      if (!expiredAccessTokenCodes.has(error.wecomCode)) throw error;
      if (accessToken === token) refreshAt = 0;
      return operation(await getAccessToken(signal));
    }
  }

  return {
    verifyURL(query) {
      return decryptCallback(query, queryValue(query, 'echostr'), callbackToken, aesKey, corpID);
    },

    extractCallback(query, xml) {
      const envelope = readCallbackFields(xml);
      if (envelope.has('ToUserName') && envelope.get('ToUserName') !== corpID) throw invalidCallback();
      const message = decryptCallback(query, envelope.get('Encrypt'), callbackToken, aesKey, corpID);
      const fields = readCallbackFields(message);
      if (fields.get('ToUserName') !== corpID) throw invalidCallback();
      if (fields.get('MsgType') !== 'event' || fields.get('Event') !== 'kf_msg_or_event') return null;
      const account = fields.get('OpenKfId');
      if (!opaque(account, 512)) throw invalidCallback();
      if (account !== openKfID) return null;
      const token = fields.get('Token');
      if (!opaque(token, 128)) throw invalidCallback();
      return { openKfID, token };
    },

    async sync({ cursor, token, signal } = {}) {
      if ((cursor && !opaque(cursor, 64)) || (token && !opaque(token, 128))) {
        throw new WeComError('INVALID_SYNC', '企业微信消息同步参数无效。');
      }
      const body = { open_kfid: openKfID, limit: 100 };
      if (cursor) body.cursor = cursor;
      if (token) body.token = token;
      const result = await authorized(access => request('/cgi-bin/kf/sync_msg', { access_token: access }, parseAPIResponse, { body, signal }), signal);
      if ((result.next_cursor !== '' && !opaque(result.next_cursor, 64))
          || ![0, 1].includes(result.has_more) || !Array.isArray(result.msg_list)
          || (result.has_more === 1 && !result.next_cursor)) throw invalidResponse();
      return {
        cursor: result.next_cursor || cursor || '',
        hasMore: result.has_more === 1,
        messages: result.msg_list.map(message => externalMessage(message, openKfID)).filter(Boolean),
      };
    },

    async downloadFile(mediaID, { signal } = {}) {
      if (!opaque(mediaID, 1024)) throw new WeComError('INVALID_MEDIA', '企业微信文件标识无效。');
      return authorized(token => request('/cgi-bin/media/get', { access_token: token, media_id: mediaID }, parseMediaResponse, { signal, wait: 45000 }), signal);
    },
  };
}
