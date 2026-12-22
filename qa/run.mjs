// Eva QA harness — Phase-2 chat E2E + Blazor screenshots (§13: MockProvider only,
// no second model server; the backend the harness started defaults to `mock`).
//
// Usage: node qa/run.mjs <outDir> [port]
//
// Two responsibilities:
//   1. Chat API E2E against the running backend — POST /api/chat/stream frame
//      order/payloads, persistence (REST + the durable vault file), FTS5 search and
//      client-cancellation semantics. Each check is recorded as {name,pass,detail}
//      in <outDir>/e2e.json ({checks,shots,conversationId}) so qa/run.sh can fold
//      them into its report without parsing stdout.
//   2. Screenshots — the maximized view (screenshot.png) and the Chat tab opened on
//      the conversation the E2E just created (chat-screenshot.png, ?chat=<id> deep
//      link). Shots are reported in e2e.json `shots`; the run never throws on a
//      failed check, it records it.
//   3. Browser-phase diagnostics (C1 regression guard) — console errors, pageerrors,
//      failed requests and HTTP >=400 responses are captured into e2e.json
//      `browserErrors` (folded into report.json by qa/run.sh), and the `blazor-
//      interactive` check proves the Blazor circuit really starts: blazor.web.js
//      must execute (window.Blazor) and a real click on the TODO tab must move the
//      .active/aria-selected state and the panel visibility — SSR alone no longer
//      passes.
//
// Requires: playwright (repo node_modules) with a chromium browser installed.
import { chromium } from 'playwright';
import { readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';

const [,, outDirArg, portArg] = process.argv;
if (!outDirArg) {
    console.error('usage: node qa/run.mjs <outDir> [port]');
    process.exit(2);
}
const port = portArg || '5080';
const base = `http://127.0.0.1:${port}`;
const vaultDir = path.join(outDirArg.replace(/\/+$/, ''), 'runtime', 'vault');
const e2ePath = path.join(outDirArg.replace(/\/+$/, ''), 'e2e.json');

const checks = [];
const shots = { main: false, chat: false, worklog: false };
let conversationId = null;

const record = (name, pass, detail) => {
    checks.push({ name, pass: !!pass, detail: String(detail).replace(/\s+/g, ' ').trim() });
};
const writeE2e = () => writeFileSync(e2ePath, JSON.stringify({ checks, shots, conversationId }, null, 2));

// -- SSE helper -------------------------------------------------------------------
// POSTs /api/chat/stream and consumes the `text/event-stream` body frame by frame.
// `stopAfter(frame, frames)` returning true aborts the read mid-stream (the client
// disconnect the cancellation check needs — §6.7/ChatService: nothing is persisted).
async function streamChat(body, stopAfter) {
    const res = await fetch(`${base}/api/chat/stream`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(body),
    });
    const contentType = res.headers.get('content-type') || '';
    if (!res.ok || !res.body) {
        throw new Error(`POST /api/chat/stream → HTTP ${res.status}`);
    }
    if (!contentType.includes('text/event-stream')) {
        throw new Error(`POST /api/chat/stream → content-type '${contentType}', expected text/event-stream`);
    }

    const reader = res.body.getReader();
    const decoder = new TextDecoder();
    const frames = [];
    let buffer = '';
    try {
        while (true) {
            const { value, done } = await reader.read();
            if (done) break;
            buffer += decoder.decode(value, { stream: true });
            let sep;
            while ((sep = buffer.indexOf('\n\n')) !== -1) {
                const raw = buffer.slice(0, sep);
                buffer = buffer.slice(sep + 2);
                for (const line of raw.split('\n')) {
                    if (!line.startsWith('data: ')) continue;
                    const frame = JSON.parse(line.slice('data: '.length));
                    frames.push(frame);
                    if (stopAfter && stopAfter(frame, frames)) {
                        await reader.cancel(); // client-side disconnect, mid-stream
                        return { frames, cancelled: true };
                    }
                }
            }
        }
    } catch (err) {
        if (!frames.length) throw err; // nothing consumed yet — a real failure
    }
    return { frames, cancelled: false };
}

const getJson = async (url) => {
    const res = await fetch(base + url);
    if (!res.ok) throw new Error(`GET ${url} → HTTP ${res.status}`);
    return res.json();
};

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

// -- 1. chat-stream: full lifecycle over SSE ---------------------------------------
const unique = `qa2e2e${Date.now().toString(36)}${Math.random().toString(36).slice(2, 8)}`;
// Synthetic image payload (PNG magic + filler): travels base64 in the request and
// must NEVER be found in the vault afterwards (RAM-only, §6.1/§9).
const imageBytes = Buffer.from([
    0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a,
    0x00, 0x00, 0x00, 0x0d, 0x49, 0x48, 0x44, 0x52,
    0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
    0x08, 0x06, 0x00, 0x00, 0x00, 0x1f, 0x15, 0xc4,
    0x89, 0x00, 0x00, 0x00, 0x0a, 0x49, 0x44, 0x41,
    0x54, 0x78, 0x9c, 0x63, 0x00, 0x01, 0x00, 0x00, 0x05, 0x00, 0x01, 0x0d, 0x0a,
    0x2d, 0xb4, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4e, 0x44, 0xae, 0x42, 0x60, 0x82,
]);
const imageB64 = imageBytes.toString('base64');

try {
    const { frames } = await streamChat({
        text: `Phase2 E2E probe ${unique}: confirm the attachment contract.`,
        attachments: [
            { kind: 'text', text: `attached note for ${unique}` },
            { kind: 'image', imageBase64: imageB64, mimeType: 'image/png' },
        ],
    });

    const problems = [];
    const first = frames[0];
    if (!first || first.type !== 'chat-conversation' || !first.payload?.conversationId) {
        problems.push(`first frame not chat-conversation with an id (got ${first ? first.type : 'none'})`);
    } else {
        conversationId = first.payload.conversationId;
    }
    const tokens = frames.filter((f) => f.type === 'chat-token' && f.payload?.text);
    if (tokens.length === 0) problems.push('no chat-token frame with non-empty text');
    const last = frames[frames.length - 1];
    if (!last || last.type !== 'chat-done' || !last.payload?.messageId) {
        problems.push(`last frame not chat-done with a message id (got ${last ? last.type : 'none'})`);
    } else if (last.payload.conversationId !== conversationId) {
        problems.push('chat-done conversationId differs from chat-conversation');
    }
    if (frames.some((f) => f.type === 'chat-error')) problems.push('chat-error frame in stream');

    if (problems.length === 0) {
        record('chat-stream', true,
            `${frames.length} frames: conversation → ${tokens.length} token(s) → done (messageId ${last.payload.messageId.slice(0, 8)}…, no error)`);
    } else {
        record('chat-stream', false, problems.join('; '));
    }
} catch (err) {
    record('chat-stream', false, err.message);
}

// -- 2. chat-persist: REST + durable vault file --------------------------------------
try {
    if (!conversationId) throw new Error('no conversation id from the stream check');

    const list = await getJson('/api/conversations');
    const listed = list.find((c) => c.id === conversationId);
    if (!listed) throw new Error('conversation missing from GET /api/conversations');
    if (listed.provider !== 'mock') throw new Error(`provider '${listed.provider}', expected 'mock' (§13)`);

    const detail = await getJson(`/api/conversations/${conversationId}`);
    const messages = detail.messages || [];
    const problems = [];
    if (messages.length !== 2) problems.push(`expected 2 messages (user+assistant), got ${messages.length}`);
    if (messages[0]?.role !== 'user' || !messages[0].content.includes(unique)) {
        problems.push('first message is not the user turn carrying the probe token');
    }
    if (messages[1]?.role !== 'assistant' || !messages[1].content) {
        problems.push('second message is not a non-empty assistant answer');
    }

    // Attachment metadata: kind/mimeType/sizeBytes for the image, quoted text for the
    // text attachment — and the base64 image payload itself must be nowhere.
    let attachmentJson = messages[0]?.attachmentJson;
    let entries = [];
    try {
        entries = JSON.parse(attachmentJson);
    } catch {
        problems.push(`user message attachmentJson is not valid JSON (${attachmentJson})`);
    }
    const textEntry = entries.find((e) => e.kind === 'text');
    const imageEntry = entries.find((e) => e.kind === 'image');
    if (!textEntry || !textEntry.text?.includes(unique)) problems.push('no text attachment entry quoting the attachment text');
    if (!imageEntry) problems.push('no image attachment entry');
    else {
        if (imageEntry.mimeType !== 'image/png') problems.push(`image mimeType '${imageEntry.mimeType}' != 'image/png'`);
        if (imageEntry.sizeBytes !== imageBytes.length) problems.push(`image sizeBytes ${imageEntry.sizeBytes} != ${imageBytes.length}`);
        if (Object.keys(imageEntry).some((k) => /base64|bytes|data/i.test(k) && k !== 'sizeBytes')) {
            problems.push(`image entry carries a bytes-like field: ${Object.keys(imageEntry).join(',')}`);
        }
    }
    if (attachmentJson && attachmentJson.includes(imageB64)) problems.push('attachmentJson contains the base64 image payload');

    // RAM-only check (§6.1/§9): grep the durable vault file for the base64 payload.
    const vaultFile = path.join(vaultDir, 'conversations', `${conversationId}.json`);
    let vaultText = '';
    try {
        vaultText = readFileSync(vaultFile, 'utf8');
    } catch {
        problems.push(`vault file missing: ${vaultFile}`);
    }
    if (vaultText) {
        if (vaultText.includes(imageB64)) problems.push('VAULT FILE CONTAINS THE BASE64 IMAGE PAYLOAD');
        if (!vaultText.includes(unique)) problems.push('vault file does not carry the probe token (wrong conversation file?)');
    }

    if (problems.length === 0) {
        record('chat-persist', true,
            `listed (provider=mock), thread user+assistant (${messages[1].content.length} chars of answer), attachment metadata kind/mimeType/sizeBytes ok, vault file free of image bytes`);
    } else {
        record('chat-persist', false, problems.join('; '));
    }
} catch (err) {
    record('chat-persist', false, err.message);
}

// -- 3. chat-search: FTS5 over message content ---------------------------------------
try {
    if (!conversationId) throw new Error('no conversation id from the stream check');

    const hits = await getJson(`/api/search/messages?q=${encodeURIComponent(unique)}`);
    if (!Array.isArray(hits)) throw new Error('search returned a non-array');
    const hit = hits.find((h) => h.conversationId === conversationId);
    if (!hit) throw new Error(`no search hit for the probe conversation (${hits.length} hits)`);
    if (!hit.conversationTitle) throw new Error('search hit has no conversationTitle');

    const empty = await getJson('/api/search/messages?q=');
    if (!Array.isArray(empty) || empty.length !== 0) throw new Error(`empty q returned ${JSON.stringify(empty)?.slice(0, 80)}`);

    record('chat-search', true,
        `q=${unique} → hit in '${hit.conversationTitle}' (role ${hit.role}); q= → []`);
} catch (err) {
    record('chat-search', false, err.message);
}

// -- 4. chat-cancel: client disconnect mid-stream persists no assistant answer --------
try {
    // Long prompt → many mock chunks → a real mid-stream disconnect window.
    const filler = Array.from({ length: 300 }, (_, i) => `word${i}`).join(' ');
    const { frames, cancelled } = await streamChat(
        { text: `cancel probe ${unique} ${filler}` },
        (frame) => frame.type === 'chat-token', // abort on the first token
    );
    if (!cancelled) throw new Error('stream ended before the client cancelled');
    const convId = frames[0]?.payload?.conversationId;
    if (!convId) throw new Error('cancel stream carried no conversation id');

    const first = await getJson(`/api/conversations/${convId}`);
    if (first.messages.length !== 1 || first.messages[0].role !== 'user') {
        throw new Error(`after cancel: ${first.messages.length} message(s), expected only the persisted user turn`);
    }
    await sleep(2000); // give a wrongly-persisted assistant answer time to land
    const second = await getJson(`/api/conversations/${convId}`);
    if (second.messages.length !== 1) {
        throw new Error(`message count changed after cancel (${second.messages.length}) — assistant answer was persisted`);
    }

    record('chat-cancel', true, 'cancelled after 1 token; only the user turn persisted, count unchanged after 2s');
} catch (err) {
    record('chat-cancel', false, err.message);
}

writeE2e(); // API results are durable even if the browser phase fails below

// -- 5. screenshots + interactivity: maximized view + Chat tab on the live conversation
// The browser phase also captures console/pageerror/request failures (→ browserErrors,
// folded into report.json) and proves the Blazor circuit is really interactive —
// clicking a tab must move the .active state, which SSR-only rendering never does.
const browserErrors = [];
const noteBrowserError = (kind, text) => {
    if (browserErrors.length < 40) { // cap: one noisy component must not flood the report
        browserErrors.push({ kind, text: String(text).replace(/\s+/g, ' ').trim().slice(0, 300) });
    }
};
const writeE2eFull = () => writeFileSync(e2ePath, JSON.stringify({ checks, shots, conversationId, browserErrors }, null, 2));

try {
    const browser = await chromium.launch();
    try {
        const page = await browser.newPage({ viewport: { width: 1280, height: 800 } });
        page.on('console', (msg) => { if (msg.type() === 'error') noteBrowserError('console', msg.text()); });
        page.on('pageerror', (err) => noteBrowserError('pageerror', err.message));
        page.on('requestfailed', (req) => noteBrowserError('requestfailed', `${req.method()} ${req.url()} — ${req.failure()?.errorText ?? 'unknown'}`));
        page.on('response', (res) => { if (res.status() >= 400) noteBrowserError(`http-${res.status()}`, res.url()); });

        await page.goto(`${base}/`, { waitUntil: 'load', timeout: 20000 });
        await page.waitForSelector('text=Eva — Maximized View', { timeout: 10000 });
        // Sanity: the four tab placeholders must be present.
        for (const tab of ['TODO', 'Work Log', 'Chat', 'Wiki']) {
            await page.waitForSelector(`text=${tab}`, { timeout: 5000 });
        }

        // C1 regression guard: blazor.web.js must execute AND a click must switch tabs.
        // (With a 404'd blazor.web.js every assertion above still passes on the SSR
        // DOM — only the circuit-dependent steps below catch an inert page.)
        try {
            await page.waitForFunction(() => !!window.Blazor, undefined, { timeout: 15000 });
            const before = await page.evaluate(() =>
                [...document.querySelectorAll('.eva-tab-btn')].map((b) => ({ text: b.textContent.trim(), active: b.classList.contains('active') })));
            const todoBtn = page.locator('.eva-tab-btn', { hasText: 'TODO' });
            await todoBtn.click();
            // The circuit may still be attaching handlers; retry the click until the
            // active state actually moves (bounded — a dead circuit fails here).
            let moved = false;
            for (let attempt = 0; attempt < 10 && !moved; attempt++) {
                if (attempt > 0) await todoBtn.click({ trial: false }).catch(() => {});
                moved = await page.evaluate(() => {
                    const btn = [...document.querySelectorAll('.eva-tab-btn')].find((b) => b.textContent.includes('TODO'));
                    return !!btn && btn.classList.contains('active') && btn.getAttribute('aria-selected') === 'true';
                });
                if (!moved) await sleep(300);
            }
            if (!moved) throw new Error('TODO tab did not become active after 10 clicks — circuit is inert');
            const panels = await page.evaluate(() =>
                [...document.querySelectorAll('.eva-tabpage')].map((p) => p.style.display));
            const visible = panels.filter((d) => d === 'flex');
            if (visible.length !== 1) throw new Error(`expected exactly one visible panel after tab switch, got ${visible.length} (${panels.join(',')})`);
            const activeBtn = before.find((b) => b.active);
            record('blazor-interactive', true,
                `window.Blazor up; TODO click moved .active/aria-selected (was '${activeBtn?.text ?? '?'}'); one panel visible (${panels.join(',')})`);
        } catch (err) {
            record('blazor-interactive', false, err.message);
        }

        await page.screenshot({ path: path.join(outDirArg, 'screenshot.png'), fullPage: true });
        shots.main = true;
        console.log('screenshot.png captured');

        // §5.5: all four tabs open and switch — Wiki is the one never clicked above.
        try {
            const wikiBtn = page.locator('.eva-tab-btn', { hasText: 'Wiki' });
            await wikiBtn.click();
            let wikiActive = false;
            for (let attempt = 0; attempt < 10 && !wikiActive; attempt++) {
                if (attempt > 0) await wikiBtn.click({ trial: false }).catch(() => {});
                wikiActive = await page.evaluate(() => {
                    const btn = [...document.querySelectorAll('.eva-tab-btn')].find((b) => b.textContent.includes('Wiki'));
                    return !!btn && btn.classList.contains('active');
                });
                if (!wikiActive) await sleep(300);
            }
            record('tab-wiki-switch', wikiActive, wikiActive
                ? 'Wiki tab click moved .active/aria-selected — four-tab navigation works (§5.5)'
                : 'Wiki tab did not become active after 10 clicks');
        } catch (err) {
            record('tab-wiki-switch', false, err.message);
        }

        if (conversationId) {
            // §5.5 deep link — Chat tab with an active conversation (the ?chat= win).
            await page.goto(`${base}/?chat=${encodeURIComponent(conversationId)}`, { waitUntil: 'load', timeout: 20000 });
            await page.waitForSelector('.chat-conversation', { timeout: 15000 }); // sidebar entry
            await page.waitForSelector('.chat-bubble', { timeout: 15000 });       // thread rendered
            await page.screenshot({ path: path.join(outDirArg, 'chat-screenshot.png'), fullPage: true });
            shots.chat = true;
            console.log('chat-screenshot.png captured');
        }

        // -- Phase-4: Work Log tab (§5.5 tab 2) — timeline + degraded banner + shot --------
        try {
            await page.goto(`${base}/`, { waitUntil: 'load', timeout: 20000 });
            const worklogBtn = page.locator('.eva-tab-btn', { hasText: 'Work Log' });
            await worklogBtn.click();
            let active = false;
            for (let attempt = 0; attempt < 10 && !active; attempt++) {
                if (attempt > 0) await worklogBtn.click({ trial: false }).catch(() => {});
                active = await page.evaluate(() => {
                    const btn = [...document.querySelectorAll('.eva-tab-btn')].find((b) => b.textContent.includes('Work Log'));
                    return !!btn && btn.classList.contains('active');
                });
                if (!active) await sleep(300);
            }
            if (!active) throw new Error('Work Log tab did not become active — circuit is inert');
            await page.waitForSelector('.worklog-panel', { timeout: 15000 });
            await page.waitForSelector('.worklog-toolbar', { timeout: 15000 });
            const degradedVisible = await page.isVisible('.worklog-degraded');
            const entryCount = await page.locator('.worklog-entry').count();
            const bandCount = await page.locator('.worklog-band').count();
            const emptyVisible = await page.isVisible('.worklog-empty');
            await page.screenshot({ path: path.join(outDirArg, 'worklog-screenshot.png'), fullPage: true });
            shots.worklog = true;
            console.log('worklog-screenshot.png captured');

            // Diagnostic: the EXACT UI-shaped range request the panel makes (empty
            // to=/activity=/project=). Blazor runs a SERVER circuit — the app's data
            // fetches never traverse the browser network stack, so the page-level
            // response listener cannot see them; this probe pins the server's answer
            // into the check detail when the panel falls into "Backend unreachable".
            let rangeProbe = '';
            try {
                const from = encodeURIComponent(new Date(Date.now() - 7 * 86400000).toISOString());
                const probeRes = await fetch(`${base}/api/worklog?from=${from}&to=&activity=&project=`);
                rangeProbe = `; UI-shaped range probe → HTTP ${probeRes.status}`;
            } catch (probeErr) {
                rangeProbe = `; UI-shaped range probe failed: ${probeErr.message}`;
            }
            const problems = [];
            if (!degradedVisible) problems.push('degraded banner (.worklog-degraded) not visible (captureAvailable=false expected on this box)');
            if (entryCount === 0 && !emptyVisible) problems.push('neither entries (.worklog-entry) nor empty-state microcopy (.worklog-empty) rendered');
            if (bandCount === 0) problems.push('no segment bands (.worklog-band) rendered');
            record('worklog-ui', problems.length === 0,
                (problems.length === 0
                    ? `Work Log tab active: ${entryCount} entry row(s), ${bandCount} band(s), degraded banner visible → worklog-screenshot.png`
                    : problems.join('; ')) + rangeProbe);
        } catch (err) {
            record('worklog-ui', false, err.message);
        }

        // Browser-phase health: any console error / pageerror / failed request / 4xx-5xx
        // during navigation is a real defect signal — fail loudly instead of hiding it.
        if (browserErrors.length === 0) {
            record('browser-errors', true, 'no console errors, pageerrors or failed requests in the browser phase');
        } else {
            record('browser-errors', false,
                `${browserErrors.length} browser problem(s): ` + browserErrors.slice(0, 6).map((e) => `${e.kind}: ${e.text}`).join(' | '));
        }
    } finally {
        await browser.close();
    }
} catch (err) {
    console.error(`screenshot phase failed: ${err.message}`);
    record('blazor-interactive', false, `browser phase crashed: ${err.message}`);
    record('browser-errors', false, `browser phase crashed: ${err.message}`);
}

writeE2eFull();
process.exit(0);
