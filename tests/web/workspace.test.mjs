import assert from 'node:assert/strict';
import workspaceSource from './helpers/workspace-source.cjs';
import test from 'node:test';
import vm from 'node:vm';

const source = workspaceSource();

function browser(response) {
    const listeners = new Map(), timers = new Map(), downloads = [], created = [], revoked = [], requests = [];
    let sequence = 0;
    const document = {
        baseURI: 'http://localhost/', activeElement: null,
        addEventListener(name, handler) { const group = listeners.get(name) || []; group.push(handler); listeners.set(name, group); },
        querySelectorAll: () => [],
        body: { appendChild(link) { link.connected = true; } },
        createElement() {
            return {
                connected: false,
                click() { downloads.push({ href: this.href, name: this.download }); },
                remove() { this.connected = false; }
            };
        }
    };
    class DownloadUrl extends URL {
        static createObjectURL(blob) { const url = 'blob:test/' + created.length; created.push({ url, blob }); return url; }
        static revokeObjectURL(url) { revoked.push(url); }
    }
    const window = { addEventListener() {}, matchMedia: () => ({ matches: false, addEventListener() {} }) };
    vm.runInNewContext(source, {
        window, document, location: { origin: 'http://localhost' }, URL: DownloadUrl, Blob, AbortController, Event,
        setTimeout(callback, delay) { const id = ++sequence; timers.set(id, { callback, delay }); return id; },
        clearTimeout(id) { timers.delete(id); },
        async fetch(url, options) { requests.push({ url: String(url), options }); return response(); }
    });
    return {
        window, timers, downloads, created, revoked, requests,
        dispatch(name, target, values = {}) {
            const event = { target, key: 'Enter', keyCode: 13, prevented: false, stopped: false, preventDefault() { this.prevented = true; }, stopImmediatePropagation() { this.stopped = true; }, ...values };
            for (const handler of listeners.get(name) || []) { handler(event); if (event.stopped) break; }
            return event;
        }
    };
}

test('closing the account menu dismisses its expanded WeChat panel', () => {
    const app = browser(), events = [];
    let expanded = false;
    const menu = {
        open: true,
        matches: selector => selector === '.account-menu',
        querySelector: selector => expanded && selector === '.weixin-menu-panel' ? {} : null,
        dispatchEvent: event => events.push(event)
    };
    app.dispatch('toggle', menu);
    menu.open = false;
    app.dispatch('toggle', menu);
    expanded = true;
    menu.open = true;
    app.dispatch('toggle', menu);
    assert.equal(events.length, 0);
    menu.open = false;
    app.dispatch('toggle', menu);
    assert.deepEqual(events.map(event => [event.type, event.bubbles]), [['menudismissed', true]]);
});

function entry(kind, { disabled = false, missing = false, category = false, suggestion = false, mention = false, value = '', inputDisabled = false } = {}) {
    let clicks = 0, parentClicks = 0, accepts = 0, mentions = 0;
    const button = { disabled, click() { clicks++; } };
    const parent = { disabled, click() { parentClicks++; } };
    const accept = { disabled, click() { accepts++; } };
    const candidate = { disabled, hasAttribute: () => false, click() { mentions++; } };
    const host = { querySelector: selector => selector.includes('[data-conversation-mention]') ? mention && !missing ? candidate : null : selector === '[data-conversation-accept]' ? suggestion && !missing ? accept : null : missing ? null : button };
    const editor = { closest: () => ({ querySelector: () => missing ? null : parent }) };
    const target = {
        tagName: kind === 'chat' ? 'TEXTAREA' : 'INPUT', value, disabled: inputDisabled,
        matches(selector) {
            return selector.split(',').some(s =>
                s === 'textarea[data-conversation-input]' && kind === 'chat' ||
                s === '[data-product-tag-input]' && kind === 'tag' ||
                s === '.quick-master-create input' && kind === 'quick');
        },
        closest(selector) {
            if ((selector === '.composer' || selector === '.composer,.assistant-compose') && kind === 'chat' || selector === '.product-tag-editor' && kind === 'tag') return host;
            if (selector === '.quick-master-create' && kind === 'quick') return editor;
            if (selector === '.quick-category-entry' && kind === 'quick' && category) return host;
            return null;
        }
    };
    return { target, count: () => clicks + parentClicks, clicks: () => clicks, parentClicks: () => parentClicks, accepts: () => accepts, mentions: () => mentions };
}

for (const kind of ['chat', 'tag', 'quick']) {
    test(`${kind}: Enter activates its existing button and prevents an outer submit`, () => {
        const b = browser(), e = entry(kind);
        assert.equal(b.dispatch('keydown', e.target).prevented, true);
        assert.equal(e.count(), 1);
    });
    test(`${kind}: IME composition, key 229 and repeat never trigger an action`, () => {
        const b = browser(), e = entry(kind);
        b.dispatch('compositionstart', e.target);
        b.dispatch('keydown', e.target);
        b.dispatch('compositionend', e.target);
        b.dispatch('input', e.target);
        for (const values of [{ isComposing: true }, { keyCode: 229 }, { repeat: true }, { key: 'a' }]) b.dispatch('keydown', e.target, values);
        assert.equal(e.count(), 0);
        b.dispatch('keydown', e.target);
        assert.equal(e.count(), 1);
    });
    test(`${kind}: disabled or absent buttons cannot bypass guards`, () => {
        for (const options of [{ disabled: true }, { missing: true }]) {
            const b = browser(), e = entry(kind, options);
            assert.equal(b.dispatch('keydown', e.target).prevented, true);
            assert.equal(e.count(), 0);
        }
    });
}

test('chat modifiers keep native textarea behavior', () => {
    const b = browser(), e = entry('chat');
    for (const key of ['shiftKey', 'ctrlKey', 'altKey', 'metaKey']) assert.equal(b.dispatch('keydown', e.target, { [key]: true }).prevented, false);
    assert.equal(e.count(), 0);
});

test('chat selects the visible mention candidate before sending, with IME protection', () => {
    for (const key of ['Enter', 'Tab']) {
        const b = browser(), e = entry('chat', { mention: true, value: '@xia' });
        b.dispatch('compositionstart', e.target);
        b.dispatch('keydown', e.target, { key });
        assert.equal(e.mentions(), 0);
        b.dispatch('compositionend', e.target);
        b.dispatch('input', e.target);
        assert.equal(b.dispatch('keydown', e.target, { key }).prevented, true);
        assert.equal(e.mentions(), 1);
        assert.equal(e.count(), 0);
    }
    const b = browser(), pasted = entry('chat', { value: '@小易' });
    b.dispatch('keydown', pasted.target);
    assert.equal(pasted.mentions(), 0);
    assert.equal(pasted.count(), 1);
});

test('quick category entry chooses its own save button', () => {
    const b = browser(), e = entry('quick', { category: true });
    b.dispatch('keydown', e.target);
    assert.equal(e.clicks(), 1);
    assert.equal(e.parentClicks(), 0);
});

test('ordinary form inputs retain their Enter behavior', () => {
    const b = browser(), e = entry('ordinary');
    assert.equal(b.dispatch('keydown', e.target).prevented, false);
    assert.equal(e.count(), 0);
});

function response({ status = 200, redirected = false, contentType = 'application/pdf', disposition = '' } = {}) {
    return { status, redirected, ok: status >= 200 && status < 300,
        headers: new Map([['content-type', contentType], ['content-disposition', disposition]]),
        blob: async () => new Blob(['fixture']) };
}

test('audit export uses a temporary download URL and releases it', async () => {
    const b = browser();
    b.window.monoAuditExport('{"fixture":true}');
    assert.equal(b.downloads[0].name, 'monoflow-audit-page.json');
    assert.equal(await b.created[0].blob.text(), '{"fixture":true}');
    assert.equal(b.created[0].blob.type, 'application/json;charset=utf-8');
    const timer = [...b.timers.values()][0];
    assert.equal(timer.delay, 1000);
    timer.callback();
    assert.deepEqual(b.revoked, [b.created[0].url]);
});

test('file downloads reject external origins and non-file routes without fetching', async () => {
    const b = browser(() => { throw Error('must not fetch'); });
    for (const path of ['https://example.org/files/a', '/auth/login', '/files/../settings']) assert.equal(await b.window.monoFiles.download(path), 'access');
    assert.equal(b.requests.length, 0);
    assert.equal(b.downloads.length, 0);
});

for (const options of [{ status: 401 }, { status: 403 }, { redirected: true }, { contentType: 'text/html; charset=utf-8' }]) {
    test(`file download preserves access guards: ${JSON.stringify(options)}`, async () => {
        const b = browser(() => response(options));
        assert.equal(await b.window.monoFiles.download('/files/a'), 'access');
        assert.equal(b.downloads.length, 0);
        assert.equal(b.timers.size, 0);
    });
}

for (const [disposition, name] of [["attachment; filename*=UTF-8''%E6%96%87%E4%BB%B6.pdf", '文件.pdf'], ['attachment; filename="report.pdf"', 'report.pdf'], ['', 'fallback.pdf']]) {
    test(`file download keeps the filename: ${name}`, async () => {
        const b = browser(() => response({ disposition }));
        assert.equal(await b.window.monoFiles.download('/files/fallback.pdf'), 'ok');
        assert.equal(b.downloads[0].name, name);
        assert.equal(b.requests[0].options.credentials, 'same-origin');
        assert.ok(b.requests[0].options.signal instanceof AbortSignal);
        const timer = [...b.timers.values()][0];
        assert.equal(timer.delay, 60000);
        timer.callback();
        assert.deepEqual(b.revoked, [b.created[0].url]);
    });
}

test('failed file requests release their timeout and do not save a file', async () => {
    for (const reply of [() => response({ status: 500 }), () => { throw Error('network'); }]) {
        const b = browser(reply);
        assert.equal(await b.window.monoFiles.download('/files/a'), 'error');
        assert.equal(b.timers.size, 0);
        assert.equal(b.downloads.length, 0);
    }
});

test('Tab accepts a visible suggestion without clicking Send', () => {
    const b = browser(), e = entry('chat', { suggestion: true });
    assert.equal(b.dispatch('keydown', e.target, { key: 'Tab' }).prevented, true);
    assert.equal(e.accepts(), 1);
    assert.equal(e.count(), 0);
});

test('Tab keeps native focus navigation without a usable suggestion or with a draft', () => {
    for (const options of [{}, { suggestion: true, missing: true }, { suggestion: true, disabled: true }, { suggestion: true, value: '已有草稿' }, { suggestion: true, value: ' ' }, { suggestion: true, inputDisabled: true }]) {
        const b = browser(), e = entry('chat', options);
        assert.equal(b.dispatch('keydown', e.target, { key: 'Tab' }).prevented, false);
        assert.equal(e.accepts(), 0);
        assert.equal(e.count(), 0);
    }
});

test('Shift+Tab and modified Tab never accept a suggestion', () => {
    const b = browser(), e = entry('chat', { suggestion: true });
    for (const key of ['shiftKey', 'ctrlKey', 'altKey', 'metaKey']) assert.equal(b.dispatch('keydown', e.target, { key: 'Tab', [key]: true }).prevented, false);
    assert.equal(e.accepts(), 0);
});

test('Tab respects composition and never repeats acceptance on a held key', () => {
    const b = browser(), e = entry('chat', { suggestion: true });
    b.dispatch('compositionstart', e.target);
    assert.equal(b.dispatch('keydown', e.target, { key: 'Tab' }).prevented, false);
    b.dispatch('compositionend', e.target);
    b.dispatch('input', e.target);
    for (const flags of [{ isComposing: true }, { keyCode: 229 }]) assert.equal(b.dispatch('keydown', e.target, { key: 'Tab', ...flags }).prevented, false);
    assert.equal(e.accepts(), 0);
    assert.equal(b.dispatch('keydown', e.target, { key: 'Tab', repeat: true }).prevented, true);
    assert.equal(e.accepts(), 0);
});
