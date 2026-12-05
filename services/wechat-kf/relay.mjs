import { createHash, randomBytes, randomUUID, timingSafeEqual } from 'node:crypto';
import { closeSync, constants, createReadStream, fsyncSync, fstatSync, mkdirSync, openSync,
    readFileSync, readdirSync, renameSync, unlinkSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const minute = 60_000;
const day = 24 * 60 * minute;
const receiptLifetime = day;
const seenLifetime = 3 * day + 60 * minute;
const maximumReceipts = 200;
const maximumFileBytes = 20 * 1_024 * 1_024;
const maximumCallbackBytes = 64 * 1_024;
const maximumFeedBytes = 1_024 * 1_024;
const uuidPattern = '[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}';
const receiptID = new RegExp(`^${uuidPattern}$`);
const receiptPath = new RegExp(`^/v1/receipts/(${uuidPattern})/(file|ack)$`);
const tempFile = new RegExp(`^\\.(?:state\\.json|${uuidPattern})\\.${uuidPattern}\\.tmp$`);
const pairingPattern = /^FUTOOLS-[\w-]{22}$/;
const bearerPattern = /^[A-Za-z0-9_-]{43,128}$/;

function hash(value) {
    return createHash('sha256').update(value).digest();
}

function removeFile(path) {
    try {
        unlinkSync(path);
    } catch (error) {
        if (error.code !== 'ENOENT') throw error;
    }
}

function atomicWrite(directory, name, data) {
    const temporary = join(directory, `.${name}.${randomUUID()}.tmp`);
    const fd = openSync(temporary, 'wx', 0o600);
    try {
        try {
            writeFileSync(fd, data);
            fsyncSync(fd);
        } finally {
            closeSync(fd);
        }
        renameSync(temporary, join(directory, name));
        const directoryFD = openSync(directory, 'r');
        try {
            fsyncSync(directoryFD);
        } finally {
            closeSync(directoryFD);
        }
    } finally {
        removeFile(temporary);
    }
}

function validContactURL(value) {
    try {
        const url = new URL(value);
        return url.origin === 'https://work.weixin.qq.com' && !url.username && !url.password && !url.hash
            && /^\/(?:kf|kfid)\/[\w-]+\/?$/.test(url.pathname);
    } catch {
        return false;
    }
}

function validState(state, scope) {
    return state?.version === 1 && state.scope === scope && typeof state.cursor === 'string'
        && (state.ownerID === null ? pairingPattern.test(state.pairingCode) && state.pairedAt === null
            : typeof state.ownerID === 'string' && state.ownerID.length > 0 && state.pairingCode === null
                && Number.isInteger(state.pairedAt))
        && Number.isFinite(state.createdAt)
        && (state.pending === null || (typeof state.pending?.token === 'string' && Number.isFinite(state.pending.receivedAt)))
        && (state.lastCallback === null || /^[a-f0-9]{64}$/.test(state.lastCallback))
        && Array.isArray(state.seen) && state.seen.every(entry => Array.isArray(entry)
            && /^[a-f0-9]{64}$/.test(entry[0]) && Number.isFinite(entry[1]))
        && Array.isArray(state.receipts) && state.receipts.every(item => receiptID.test(item?.id)
            && Number.isFinite(item.acceptedAt) && (item.type === 'text' ? typeof item.text === 'string'
                : item.type === 'file' && typeof item.filename === 'string'
                    && Number.isInteger(item.byte_count) && item.byte_count >= 0 && item.byte_count <= maximumFileBytes));
}

function createStore(dataDir, scope, now) {
    const files = join(dataDir, 'files');
    mkdirSync(files, { recursive: true, mode: 0o700 });
    let state;
    try {
        state = JSON.parse(readFileSync(join(dataDir, 'state.json'), 'utf8'));
    } catch (error) {
        if (error.code !== 'ENOENT') throw new Error('Relay state is unreadable');
        state = {
            version: 1, scope, ownerID: null, pairingCode: `FUTOOLS-${randomBytes(16).toString('base64url')}`,
            createdAt: now(), pairedAt: null, cursor: '', pending: null, lastCallback: null, seen: [], receipts: []
        };
        atomicWrite(dataDir, 'state.json', JSON.stringify(state));
    }
    if (!validState(state, scope)) throw new Error('Relay state is invalid or belongs to another account');
    const activeFiles = new Set(state.receipts.filter(item => item.type === 'file').map(item => item.id));
    for (const name of readdirSync(files)) {
        if (tempFile.test(name) || (receiptID.test(name) && !activeFiles.has(name))) removeFile(join(files, name));
    }
    for (const name of readdirSync(dataDir)) {
        if (tempFile.test(name)) removeFile(join(dataDir, name));
    }

    return {
        get state() { return state; },
        save(changes) {
            const next = { ...state, ...changes };
            atomicWrite(dataDir, 'state.json', JSON.stringify(next));
            state = next;
        },
        putFile(id, data) { atomicWrite(files, id, data); },
        filePath(id) { return join(files, id); }
    };
}

function safeFilename(raw) {
    const base = typeof raw === 'string' ? raw.split(/[\\/]/).at(-1) : '';
    const name = base.normalize('NFC').replace(/[\p{Cc}\u202a-\u202e\u2066-\u2069:]/gu, '').trim();
    return name && name !== '.' && name !== '..' && Buffer.byteLength(name) <= 240 ? name : '微信文件';
}

function send(response, status, body, type = 'application/json; charset=utf-8') {
    response.writeHead(status, {
        'Content-Type': type,
        'Cache-Control': 'no-store',
        'X-Content-Type-Options': 'nosniff'
    });
    response.end(body);
}

function json(response, status, body) {
    send(response, status, JSON.stringify(body));
}

async function callbackBody(request) {
    const chunks = [];
    let size = 0;
    for await (const chunk of request.iterator({ destroyOnReturn: false })) {
        size += chunk.length;
        if (size > maximumCallbackBytes) {
            request.resume();
            return null;
        }
        chunks.push(chunk);
    }
    return new TextDecoder('utf-8', { fatal: true }).decode(Buffer.concat(chunks));
}

/** Runs one fixed customer account per data directory. Use a single process for each directory. */
export function createRelay({ wecom, bearerToken, openKfID, contactURL, dataDir, corpID = '',
    now = Date.now, retryDelay = 2_000, pollInterval = 5 * minute, onError = () => {} }) {
    if (!bearerPattern.test(bearerToken ?? '')) throw new Error('Invalid FUTOOLS_RELAY_BEARER_TOKEN');
    if (!validContactURL(contactURL)) throw new Error('Invalid WECOM_CONTACT_URL');
    if (!openKfID) throw new Error('Missing WECOM_OPEN_KFID');
    const deviceDigest = hash(bearerToken);
    const store = createStore(dataDir, hash(`${corpID}\0${openKfID}`).toString('hex'), now);
    const shutdown = new AbortController();
    let wakeTimer;
    let wakeAt = Infinity;
    let retryAt = 0;
    let consecutiveFailures = 0;
    let running;
    let closing;

    function report(error) {
        const code = String(error?.code ?? 'unavailable');
        onError(/^[\w-]{1,40}$/.test(code) ? code : 'unavailable');
    }

    function removeReceiptFile(item) {
        if (item.type !== 'file') return;
        try {
            removeFile(store.filePath(item.id));
        } catch (error) {
            report(error);
        }
    }

    function prune() {
        const state = store.state;
        const time = now();
        const cutoff = time - receiptLifetime;
        const receipts = state.receipts.filter(item => item.acceptedAt > cutoff);
        const seen = state.seen.filter(([, timestamp]) => timestamp > time - seenLifetime);
        if (receipts.length !== state.receipts.length || seen.length !== state.seen.length) store.save({ receipts, seen });
        for (const item of state.receipts) {
            if (item.acceptedAt <= cutoff) removeReceiptFile(item);
        }
    }

    async function accept(message) {
        const state = store.state;
        if (message.openKfID !== openKfID || message.origin !== 3 || typeof message.ownerID !== 'string'
            || !message.ownerID || typeof message.id !== 'string' || !message.id
            || !Number.isInteger(message.sentAt) || message.sentAt < Math.floor(state.createdAt / 1_000)) return;
        const text = typeof message.text === 'string' ? message.text : '';
        if (state.ownerID === null) {
            if (message.type === 'text' && timingSafeEqual(hash(text.trim()), hash(state.pairingCode))) {
                store.save({ ownerID: message.ownerID, pairingCode: null, pairedAt: message.sentAt });
            }
            return;
        }
        if (message.ownerID !== state.ownerID || message.sentAt < state.pairedAt) return;
        const key = hash(message.id).toString('hex');
        if (state.seen.some(([id]) => id === key)) return;

        let item;
        const id = randomUUID();
        if (message.type === 'text' && text.trim() && !pairingPattern.test(text.trim()) && Buffer.byteLength(text) <= 64 * 1_024) {
            item = { id, type: 'text', text, acceptedAt: now() };
        } else if (message.type === 'file' && message.mediaID) {
            let download;
            try {
                download = await wecom.downloadFile(message.mediaID, { signal: shutdown.signal });
            } catch (error) {
                shutdown.signal.throwIfAborted();
                if (error?.retryable !== false) throw error;
                report(error);
            }
            shutdown.signal.throwIfAborted();
            if (Buffer.isBuffer(download?.data) && download.data.length > 0 && download.data.length <= maximumFileBytes) {
                item = { id, type: 'file', filename: safeFilename(download.filename), byte_count: download.data.length, acceptedAt: now() };
                store.putFile(id, download.data);
            }
        }

        // Device reads and acknowledgements can run while a file is downloading.
        const latest = store.state;
        const seen = [...latest.seen, [key, now()]];
        const receipts = item ? [...latest.receipts, item] : latest.receipts;
        const extra = Math.max(0, receipts.length - maximumReceipts);
        // Startup will remove an orphan if the process stops before the metadata commits.
        store.save({ seen, receipts: receipts.slice(extra) });
        for (const evicted of receipts.slice(0, extra)) removeReceiptFile(evicted);
    }

    async function pull() {
        prune();
        // Yield between long bursts while keeping the last acknowledged page cursor.
        for (let page = 0; page < 20; page++) {
            shutdown.signal.throwIfAborted();
            const { pending, cursor } = store.state;
            const token = pending && now() - pending.receivedAt < 9 * minute ? pending.token : undefined;
            const signal = shutdown.signal;
            let next;
            try {
                next = await wecom.sync({ cursor, token, signal });
            } catch (error) {
                if (!token || error?.wecomCode !== 95007) throw error;
                signal.throwIfAborted();
                // A callback token is optional. Resume once without the rejected token.
                if (store.state.pending?.token === token) {
                    store.save({ pending: { token, receivedAt: now() - 10 * minute } });
                }
                next = await wecom.sync({ cursor, signal });
            }
            shutdown.signal.throwIfAborted();
            if (typeof next.cursor !== 'string' || (next.hasMore && next.cursor === cursor)) {
                throw new Error('Invalid WeCom sync cursor');
            }
            const messages = [...next.messages].sort((first, second) => first.sentAt - second.sentAt);
            for (const message of messages) await accept(message);
            if (!next.hasMore && pending && store.state.pending?.token === pending.token) {
                store.save({ cursor: next.cursor, pending: null, lastCallback: hash(pending.token).toString('hex') });
            } else if (next.cursor !== cursor) {
                store.save({ cursor: next.cursor });
            }
            if (!next.hasMore) return false;
        }
        return true;
    }

    function schedule(delay) {
        if (shutdown.signal.aborted || running) return;
        const at = Math.max(Date.now() + delay, retryAt);
        if (at >= wakeAt) return;
        clearTimeout(wakeTimer);
        wakeAt = at;
        wakeTimer = setTimeout(() => {
            wakeAt = Infinity;
            let more = false;
            running = pull().then(result => {
                more = result;
                consecutiveFailures = 0;
                retryAt = 0;
            }).catch(error => {
                if (shutdown.signal.aborted) return;
                report(error);
                const retry = Math.min(retryDelay * (2 ** Math.min(consecutiveFailures++, 10)), pollInterval);
                retryAt = Date.now() + retry;
                more = true;
            }).finally(() => {
                running = undefined;
                schedule(more || store.state.pending ? 0 : pollInterval);
            });
        }, Math.max(0, at - Date.now()));
        wakeTimer.unref();
    }

    async function callback(request, response, query) {
        if (request.method === 'GET') {
            let echo;
            try { echo = wecom.verifyURL(query); } catch { return send(response, 403); }
            return send(response, 200, echo, 'text/plain; charset=utf-8');
        }
        if (request.method !== 'POST') return send(response, 405);
        if (Number(request.headers['content-length']) > maximumCallbackBytes) {
            request.resume();
            return send(response, 413);
        }
        let xml;
        try { xml = await callbackBody(request); } catch { return send(response, 400); }
        if (xml === null) return send(response, 413);
        let event;
        try { event = wecom.extractCallback(query, xml); } catch { return send(response, 403); }
        if (event?.openKfID === openKfID && typeof event.token === 'string' && event.token) {
            const { pending, lastCallback } = store.state;
            if (pending?.token !== event.token && hash(event.token).toString('hex') !== lastCallback) {
                store.save({ pending: { token: event.token, receivedAt: now() } });
                schedule(0);
            }
        }
        return send(response, 200, 'success', 'text/plain; charset=utf-8');
    }

    function deliverFile(response, item) {
        let fd;
        try {
            fd = openSync(store.filePath(item.id), constants.O_RDONLY | constants.O_NOFOLLOW);
            const stat = fstatSync(fd);
            if (!stat.isFile() || stat.size !== item.byte_count) throw new Error('Invalid stored file');
        } catch {
            if (fd !== undefined) closeSync(fd);
            return send(response, 404);
        }
        const stream = createReadStream(null, { fd });
        response.writeHead(200, {
            'Content-Type': 'application/octet-stream',
            'Content-Length': item.byte_count,
            'Cache-Control': 'no-store',
            'X-Content-Type-Options': 'nosniff'
        });
        stream.on('error', () => response.destroy());
        response.on('close', () => stream.destroy());
        stream.pipe(response);
    }

    async function route(request, response) {
        if (!request.url?.startsWith('/')) return send(response, 400);
        const url = new URL(request.url, 'http://relay.local');
        if (url.pathname === '/healthz' && request.method === 'GET') return json(response, 200, { ok: true });
        if (url.pathname === '/wecom/callback') return callback(request, response, url.searchParams);
        if (!url.pathname.startsWith('/v1/')) return send(response, 404);
        const auth = /^Bearer ([A-Za-z0-9_-]{43,128})$/i.exec(request.headers.authorization ?? '');
        if (!auth || !timingSafeEqual(hash(auth[1]), deviceDigest)) return send(response, 401);
        if (url.pathname === '/v1/status' && request.method === 'GET') {
            const paired = store.state.ownerID !== null;
            const status = { paired, contact_url: contactURL };
            if (!paired) status.pairing_code = store.state.pairingCode;
            return json(response, 200, status);
        }
        prune();
        if (url.pathname === '/v1/receipts' && request.method === 'GET') {
            const items = [];
            let size = Buffer.byteLength('{"items":[]}');
            for (const item of store.state.receipts) {
                const receipt = item.type === 'text'
                    ? { id: item.id, type: item.type, text: item.text }
                    : { id: item.id, type: item.type, filename: item.filename, byte_count: item.byte_count };
                size += Buffer.byteLength(JSON.stringify(receipt)) + 1;
                if (size > maximumFeedBytes) break;
                items.push(receipt);
            }
            return json(response, 200, { items });
        }
        const match = receiptPath.exec(url.pathname);
        if (!match) return send(response, 404);
        const [, id, action] = match;
        const item = store.state.receipts.find(receipt => receipt.id === id);
        if (action === 'file' && request.method === 'GET' && item?.type === 'file') return deliverFile(response, item);
        if (action === 'ack' && request.method === 'POST') {
            if (item) {
                store.save({ receipts: store.state.receipts.filter(receipt => receipt.id !== id) });
                removeReceiptFile(item);
            }
            return send(response, 204);
        }
        return send(response, 404);
    }

    const server = createServer({ headersTimeout: 10_000, requestTimeout: 15_000, connectionsCheckingInterval: 5_000 },
        (request, response) => {
            route(request, response).catch(error => {
                report(error);
                if (response.headersSent) response.destroy();
                else send(response, 503);
            });
        });
    server.once('listening', () => schedule(0));
    return {
        server,
        close() {
            if (closing) return closing;
            shutdown.abort();
            clearTimeout(wakeTimer);
            const serverClosed = server.listening ? new Promise(resolve => server.close(resolve)) : Promise.resolve();
            closing = Promise.all([running, serverClosed]);
            return closing;
        }
    };
}

function requiredEnvironment(name) {
    const value = process.env[name]?.trim();
    if (!value) throw new Error(`Missing ${name}`);
    return value;
}

async function launch() {
    const { createWeCom } = await import('./wecom.mjs');
    const corpID = requiredEnvironment('WECOM_CORP_ID');
    const openKfID = requiredEnvironment('WECOM_OPEN_KFID');
    const wecom = createWeCom({ corpID, openKfID, secret: requiredEnvironment('WECOM_SECRET'),
        callbackToken: requiredEnvironment('WECOM_CALLBACK_TOKEN'), encodingAESKey: requiredEnvironment('WECOM_ENCODING_AES_KEY') });
    const host = process.env.FUTOOLS_RELAY_HOST || '127.0.0.1';
    const port = Number(process.env.FUTOOLS_RELAY_PORT || 8788);
    if (!Number.isInteger(port) || port < 1 || port > 65_535) throw new Error('Invalid FUTOOLS_RELAY_PORT');
    const relay = createRelay({ wecom, corpID, openKfID, bearerToken: requiredEnvironment('FUTOOLS_RELAY_BEARER_TOKEN'),
        contactURL: requiredEnvironment('WECOM_CONTACT_URL'),
        dataDir: process.env.FUTOOLS_RELAY_DATA_DIR || fileURLToPath(new URL('./data', import.meta.url)),
        onError: code => console.error(`futools relay operation failed (${code})`) });
    relay.server.on('error', error => {
        const code = ['EADDRNOTAVAIL', 'EADDRINUSE', 'EACCES'].includes(error.code) ? error.code : 'unavailable';
        console.error(`futools relay listen failed (${code})`);
        process.exitCode = 1;
    });
    relay.server.listen(port, host, () => console.log('futools relay listening'));
    for (const signal of ['SIGINT', 'SIGTERM']) process.once(signal, () => { void relay.close(); });
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
    launch().catch(error => {
        const message = /^(?:(?:Missing|Invalid) [A-Z_]+|Relay state is [a-z ]+)$/.test(error?.message)
            ? error.message : 'Relay configuration or data directory could not be loaded';
        console.error(message);
        process.exitCode = 1;
    });
}
