import assert from 'node:assert/strict';
import { once } from 'node:events';
import { mkdtemp, readFile, readdir, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { setTimeout as delay } from 'node:timers/promises';
import { createRelay } from './relay.mjs';

const bearerToken = 's'.repeat(64);
const openKfID = 'kf-fixture';
const contactURL = 'https://work.weixin.qq.com/kfid/fixture';

function message(id, { ownerID = 'owner', type = 'text', text = id, mediaID, origin = 3, account = openKfID } = {}) {
    return { id, openKfID: account, ownerID, origin, type, text, mediaID, sentAt: Math.floor(Date.now() / 1_000) };
}

async function fixture(t, options = {}) {
    const dataDir = await mkdtemp(join(tmpdir(), 'futools-relay-test-'));
    const pages = new Map();
    const calls = [];
    let active;
    t.after(async () => {
        await active?.close();
        await rm(dataDir, { recursive: true, force: true });
    });

    const wecom = {
        verifyURL(query) {
            assert.equal(query.get('fixture'), 'valid');
            return 'echo plaintext';
        },
        extractCallback(query, xml) {
            if (query.get('fixture') !== 'valid') throw new Error('signature');
            return xml === 'other-account' ? null : { openKfID, token: xml };
        },
        async sync({ cursor, token }) {
            calls.push({ cursor, token });
            const page = pages.get(cursor);
            if (typeof page === 'function') return page({ cursor, token });
            return page ?? { cursor, hasMore: false, messages: [] };
        },
        async downloadFile(mediaID) {
            return options.download(mediaID);
        }
    };

    async function start() {
        active = createRelay({ wecom, bearerToken, openKfID, contactURL, dataDir,
            retryDelay: 15, pollInterval: 50_000, ...options });
        active.server.listen(0, '127.0.0.1');
        await once(active.server, 'listening');
        const base = `http://127.0.0.1:${active.server.address().port}`;
        const request = (path, { authorized = true, ...init } = {}) => fetch(`${base}${path}`, {
            ...init, headers: authorized ? { authorization: `Bearer ${bearerToken}` } : {}
        });
        return {
            request,
            notify: body => request('/wecom/callback?fixture=valid', { authorized: false, method: 'POST', body }),
            status: async () => (await request('/v1/status')).json(),
            items: async () => (await (await request('/v1/receipts')).json()).items,
            close: () => active.close()
        };
    }

    return { dataDir, pages, calls, start };
}

async function until(read, ready) {
    for (let retry = 0; retry < 120; retry++) {
        const value = await read();
        if (ready(value)) return value;
        await delay(15);
    }
    assert.fail('Relay did not reach the expected state');
}

test('binds only the sender of the private code and serves authorized device routes', async t => {
    const f = await fixture(t);
    const device = await f.start();
    assert.equal((await device.request('/v1/status', { authorized: false })).status, 401);
    assert.equal((await device.request('/v1/receipts', { authorized: false })).status, 401);
    assert.equal(await (await device.request('/wecom/callback?fixture=valid', { authorized: false })).text(), 'echo plaintext');
    assert.equal((await device.request('/wecom/callback?fixture=forged', { authorized: false, method: 'POST', body: 'token' })).status, 403);
    const status = await device.status();
    assert.equal(status.paired, false);
    assert.equal(status.contact_url, contactURL);
    assert.match(status.pairing_code, /^FUTOOLS-[\w-]{22}$/);
    f.pages.set('', { cursor: 'after-pair', hasMore: false, messages: [
        message('wrong-account-code', { account: 'different', text: status.pairing_code }),
        message('system-code', { origin: 4, text: status.pairing_code }),
        message('before-pairing'),
        message('owner-code', { text: status.pairing_code }),
        message('other-sender', { ownerID: 'stranger', text: status.pairing_code }),
        message('other-content', { ownerID: 'stranger' }),
        message('wrong-account', { account: 'different' }),
        message('staff-content', { origin: 5 }),
        message('hello', { text: '合成消息\nkeep formatting' })
    ] });
    assert.equal((await device.notify('first callback')).status, 200);
    const items = await until(device.items, items => items.length === 1);
    assert.deepEqual(items, [{ id: items[0].id, type: 'text', text: '合成消息\nkeep formatting' }]);
    assert.deepEqual(await device.status(), { paired: true, contact_url: contactURL });
    assert.equal((await device.request(`/v1/receipts/${items[0].id}/ack`, { authorized: false, method: 'POST' })).status, 401);
    assert.equal((await device.request(`/v1/receipts/${items[0].id}/ack`, { method: 'POST' })).status, 204);
    assert.equal((await device.request(`/v1/receipts/${items[0].id}/ack`, { method: 'POST' })).status, 204);
    f.pages.set('after-pair', { cursor: 'after-replay', hasMore: false, messages: [message('hello')] });
    await device.notify('second callback');
    await until(async () => f.calls, calls => calls.some(call => call.cursor === 'after-pair'));
    assert.deepEqual(await device.items(), []);
});

test('keeps an accepted callback and original private file across restarts', async t => {
    let serviceAvailable = false;
    const original = Buffer.from([0, 32, 13, 255, 128]);
    const f = await fixture(t, { download: mediaID => {
        if (mediaID === 'oversize') return { data: Buffer.alloc(20 * 1_024 * 1_024 + 1), filename: 'over.bin' };
        assert.equal(mediaID, 'media');
        return { data: original, filename: '../合成文件.bin', contentType: 'application/octet-stream' };
    } });
    let device = await f.start();
    const { pairing_code: code } = await device.status();
    f.pages.set('', () => {
        if (!serviceAvailable) throw Object.assign(new Error('fixture unavailable'), { retryable: true });
        return { cursor: 'more', hasMore: true, messages: [message('pair', { text: code })] };
    });
    f.pages.set('more', { cursor: 'done', hasMore: false, messages: [
        message('file', { type: 'file', mediaID: 'media' }),
        message('large', { type: 'file', mediaID: 'oversize' })
    ] });
    assert.equal((await device.notify('durable callback')).status, 200);
    const state = JSON.parse(await readFile(join(f.dataDir, 'state.json'), 'utf8'));
    assert.equal(state.pending.token, 'durable callback');
    await device.close();
    serviceAvailable = true;
    device = await f.start();
    const [item] = await until(device.items, items => items.length === 1);
    assert.deepEqual(item, { id: item.id, type: 'file', filename: '合成文件.bin', byte_count: original.length });
    assert(f.calls.some(call => call.cursor === 'more' && call.token === 'durable callback'));
    const path = `/v1/receipts/${item.id}/file`;
    assert.equal((await device.request(path, { authorized: false })).status, 401);
    const download = await device.request(path);
    assert.equal(download.headers.get('content-type'), 'application/octet-stream');
    assert.deepEqual(Buffer.from(await download.arrayBuffer()), original);
    await device.close();
    device = await f.start();
    assert.deepEqual(await device.items(), [item]);
    assert.equal((await device.request(`/v1/receipts/${item.id}/ack`, { method: 'POST' })).status, 204);
    assert.equal((await device.request(path)).status, 404);
    assert.deepEqual(await readdir(join(f.dataDir, 'files')), []);
});

test('recovers from an expired callback token without waiting for another message', async t => {
    const f = await fixture(t);
    const device = await f.start();
    const { pairing_code: code } = await device.status();
    await until(async () => f.calls, calls => calls.length > 0);
    let rejectedToken = false;
    f.pages.set('', ({ token }) => {
        if (token) {
            rejectedToken = true;
            throw Object.assign(new Error('expired fixture token'), { wecomCode: 95007 });
        }
        return { cursor: 'done', hasMore: false, messages: [message('pair', { text: code }), message('after-expiry')] };
    });
    await device.notify('expired token');
    await until(device.items, items => items.some(item => item.text === 'after-expiry'));
    assert.equal(rejectedToken, true);
});

test('evicts the oldest receipts above 200 and removes expired data', async t => {
    let time = Date.now();
    const original = Buffer.from([7, 19]);
    const f = await fixture(t, { now: () => time, download: () => ({ data: original, filename: 'sample.bin' }) });
    const device = await f.start();
    const { pairing_code: code } = await device.status();
    f.pages.set('', { cursor: 'done', hasMore: false, messages: [
        message('pair', { text: code }), message('evicted-file', { type: 'file', mediaID: 'old' }),
        ...Array.from({ length: 200 }, (_, index) => message(`kept text ${index}`))
    ] });
    await device.notify('batch');
    const items = await until(device.items, items => items.at(-1)?.text === 'kept text 199');
    assert.equal(items.length, 200);
    assert.equal(items[0].text, 'kept text 0');
    assert.deepEqual(await readdir(join(f.dataDir, 'files')), []);
    time += 24 * 60 * 60 * 1_000 + 1;
    assert.deepEqual(await device.items(), []);
    assert.equal((await device.status()).paired, true);
});

test('pages a large text backlog without exceeding the Mac feed budget', async t => {
    const f = await fixture(t);
    const device = await f.start();
    const { pairing_code: code } = await device.status();
    const content = '测'.repeat(16_384);
    f.pages.set('', { cursor: 'done', hasMore: false, messages: [
        message('pair', { text: code }),
        ...Array.from({ length: 25 }, (_, index) => message(`text-${index}`, { text: `${index} ${content}` }))
    ] });
    await device.notify('large backlog');
    const firstPage = await until(device.items, items => items.length >= 21);
    assert(firstPage.length < 25);
    assert(Buffer.byteLength(JSON.stringify({ items: firstPage })) <= 1_024 * 1_024);
    assert.equal(firstPage[0].text, `0 ${content}`);
    for (const item of firstPage) {
        assert.equal((await device.request(`/v1/receipts/${item.id}/ack`, { method: 'POST' })).status, 204);
    }
    const nextPage = await until(device.items, items => items.length === 25 - firstPage.length);
    assert.equal(nextPage.at(-1).text, `24 ${content}`);
});
