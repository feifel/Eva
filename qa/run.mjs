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
import { readFileSync, writeFileSync, readdirSync } from 'node:fs';
import { execSync } from 'node:child_process';
import path from 'node:path';

const [,, outDirArg, portArg] = process.argv;
if (!outDirArg) {
    console.error('usage: node qa/run.mjs <outDir> [port]');
    process.exit(2);
}
const port = portArg || '5080';
const base = `http://127.0.0.1:${port}`;
// Phase-5 German spot-check backend (run.sh starts a second instance with
// EVA_LANGUAGE=de and NO E2E env on this port; empty = skip the German check).
const dePort = process.argv[4] || '';
const deBase = dePort ? `http://127.0.0.1:${dePort}` : null;
const vaultDir = path.join(outDirArg.replace(/\/+$/, ''), 'runtime', 'vault');
const e2ePath = path.join(outDirArg.replace(/\/+$/, ''), 'e2e.json');

const checks = [];
const shots = { main: false, chat: false, worklog: false, todo: false, todoBand: false, todoGerman: false };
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

// Generic JSON request (any method; undefined body = no body). Defined up here —
// the todo/requests checks in the API phase consume it too (TDZ: a const used
// before its declaration throws).
const sendJson = async (method, url, body) => {
    const res = await fetch(base + url, {
        method,
        headers: body === undefined ? {} : { 'Content-Type': 'application/json' },
        body: body === undefined ? undefined : JSON.stringify(body),
    });
    let json = null;
    try { json = await res.json(); } catch { /* 204 / empty body */ }
    return { code: res.status, json };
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

// -- 4b. Phase-5 todo CRUD + action execution + chat confirmation (§5.5/§6.8) -------------
const postJson = async (url, body) => {
    const res = await fetch(base + url, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(body ?? {}),
    });
    let parsed = null;
    try { parsed = await res.json(); } catch { /* 204 has no body */ }
    return { code: res.status, body: parsed };
};
const patchJson = async (url, body) => {
    const res = await fetch(base + url, {
        method: 'PATCH',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(body ?? {}),
    });
    let parsed = null;
    try { parsed = await res.json(); } catch { /* no body */ }
    return { code: res.status, body: parsed };
};
const deleteJson = async (url) =>
    (await fetch(base + url, { method: 'DELETE' })).status;

// SSE listener for /api/events — proves todo-updated really broadcasts (§5.5).
const startEventSse = () => {
    const frames = [];
    const ac = new AbortController();
    (async () => {
        try {
            const res = await fetch(`${base}/api/events`, { signal: ac.signal });
            const reader = res.body.getReader();
            const dec = new TextDecoder();
            let buf = '';
            while (true) {
                const { value, done } = await reader.read();
                if (done) break;
                buf += dec.decode(value, { stream: true });
                let sep;
                while ((sep = buf.indexOf('\n\n')) !== -1) {
                    const raw = buf.slice(0, sep);
                    buf = buf.slice(sep + 2);
                    for (const line of raw.split('\n')) {
                        if (!line.startsWith('data: ')) continue;
                        try { frames.push(JSON.parse(line.slice(6))); } catch { /* partial */ }
                    }
                }
            }
        } catch { /* aborted */ }
    })();
    return { frames, stop: () => ac.abort() };
};

// -- request-pipeline helpers (Phase 10D-2b): the ≥1-proposal guarantee and the wiki
//    draft flow live in the request pipeline now — these poll /api/requests with
//    generous budgets so a slow disk (or the accelerated harness scan loops) can
//    never flake a check. -------------------------------------------------------------------
const pollRequestBySourceRef = async (taskType, sourceRef, tries = 24) => {
    for (let i = 0; i < tries; i++) {
        const list = await getJson(`/api/requests?taskType=${taskType}&sourceRef=${encodeURIComponent(sourceRef)}`);
        if (Array.isArray(list) && list.length) return list[0];
        await sleep(250);
    }
    return null;
};
const pollWikiDraftByToken = async (token, tries = 24) => {
    for (let i = 0; i < tries; i++) {
        const list = await getJson('/api/requests?taskType=WikiDraft&limit=50');
        const hit = (Array.isArray(list) ? list : []).find((r) => (r.subject ?? '').includes(token));
        if (hit) return hit;
        await sleep(250);
    }
    return null;
};
// Waits for a request to reach one of the given statuses. The executor scan loop runs
// at the harness cadence (requests__executeScanSeconds=2) so `completed` lands within
// seconds; the budget stays generous for loaded machines.
const pollRequestStatus = async (taskType, id, statuses, tries = 80) => {
    for (let i = 0; i < tries; i++) {
        const detail = await getJson(`/api/requests/${taskType}/${id}`);
        if (detail && statuses.includes(detail.status)) return detail;
        await sleep(500);
    }
    return null;
};

// -- todo-crud: quick-add earns a TodoFollowUp request (≥1 proposed action); CRUD -------
try {
    const problems = [];
    const created = await postJson('/api/todos', { title: `${unique}-crud`, body: 'qa crud body' });
    if (created.code !== 201 || !created.body?.id) throw new Error(`POST /api/todos → HTTP ${created.code}`);
    const todoId = created.body.id;
    // §5.5 proposal guarantee (Phase 10D-2a): the proposals live in the request
    // pipeline — a TodoFollowUp request born-proposed with sourceRef = the todo id.
    const req = await pollRequestBySourceRef('TodoFollowUp', todoId);
    let reqActionCount = 0;
    if (!req) {
        problems.push('no TodoFollowUp request for the new todo (sourceRef lookup)');
    } else {
        if (req.status !== 'proposed') problems.push(`request status=${req.status} (expected proposed)`);
        reqActionCount = req.actions?.length ?? 0;
        if (reqActionCount < 1) problems.push('request carries no proposed action (§5.5)');
        const detail = await getJson(`/api/requests/TodoFollowUp/${req.id}`);
        if (detail?.sourceReference !== todoId) problems.push(`detail sourceReference=${JSON.stringify(detail?.sourceReference)} (expected the todo id)`);
    }
    const got = await getJson(`/api/todos/${todoId}`);
    if (got.id !== todoId) problems.push('GET one mismatch');
    const patched = await patchJson(`/api/todos/${todoId}`, { title: `${unique}-crud-edited` });
    if (patched.code !== 200) problems.push(`PATCH title → HTTP ${patched.code}`);
    else if (patched.body?.title !== `${unique}-crud-edited`) problems.push('PATCH title not applied');
    const donePatched = await patchJson(`/api/todos/${todoId}`, { status: 'done' });
    if (donePatched.code !== 200 || donePatched.body?.status !== 'done') problems.push(`PATCH status done → HTTP ${donePatched.code} ${donePatched.body?.status}`);
    const badPatch = await patchJson(`/api/todos/${todoId}`, { status: 'bogus' });
    if (badPatch.code !== 400) problems.push(`invalid status → HTTP ${badPatch.code} (expected 400)`);
    const miss = await fetch(`${base}/api/todos/qa-does-not-exist-000`);
    if (miss.status !== 404) problems.push(`unknown id → HTTP ${miss.status}`);
    const delCode = await deleteJson(`/api/todos/${todoId}`);
    if (delCode !== 204) problems.push(`DELETE → HTTP ${delCode}`);
    const afterDel = await fetch(`${base}/api/todos/${todoId}`);
    if (afterDel.status !== 404) problems.push(`GET after delete → HTTP ${afterDel.status}`);
    record('todo-crud', problems.length === 0, problems.length === 0
        ? `quick-add 201 → TodoFollowUp request proposed (sourceRef=todo id, ${reqActionCount} action(s)); read/PATCH(title)/PATCH(done) 200, invalid status 400, unknown 404, DELETE 204, GET-after-delete 404`
        : problems.join('; '));
} catch (err) {
    record('todo-crud', false, err.message);
}

// -- todo-doit: the TodoFollowUp request's reminder proposal → approve → the executor
//    scan loop runs it (SPECS2 §7) → executed action + request completed + SSE frames ----
try {
    const created = await postJson('/api/todos', { title: `${unique}-doit`, due: '2027-06-01' });
    if (created.code !== 201) throw new Error(`POST /api/todos → HTTP ${created.code}`);
    const todoId = created.body.id;
    const req = await pollRequestBySourceRef('TodoFollowUp', todoId);
    if (!req) throw new Error('no TodoFollowUp request for the due-dated todo');
    const action = (req.actions || []).find((a) => a.skill === 'todo.schedule_reminder' && a.status === 'proposed');
    if (!action) throw new Error(`no proposed schedule_reminder action on a due-dated todo (actions=${JSON.stringify(req.actions?.map((a) => a.skill))})`);

    const sse = startEventSse();
    await sleep(600);
    const approve = await sendJson('POST', `/api/requests/TodoFollowUp/${req.id}/approve`, {});
    if (approve.code !== 200) throw new Error(`approve → HTTP ${approve.code} ${JSON.stringify(approve.json)?.slice(0, 120)}`);
    const done = await pollRequestStatus('TodoFollowUp', req.id, ['completed', 'failed']);
    await sleep(800);
    sse.stop();
    const problems = [];
    if (!done) problems.push('request never reached a terminal state (executor loop)');
    else if (done.status !== 'completed') problems.push(`final status=${done.status} (expected completed: ${done.actions?.[0]?.result ?? '?'})`);
    else {
        const act = (done.actions || []).find((a) => a.id === action.id);
        if (act?.status !== 'executed') problems.push(`action status '${act?.status}' after execution`);
        if (!/Reminder set/.test(act?.result ?? '')) problems.push(`action result '${(act?.result ?? '').slice(0, 80)}' lacks the reminder outcome`);
    }
    const sseHit = sse.frames.find((f) => f.type === 'request-updated' && f.payload?.id === req.id);
    if (!sseHit) problems.push('no request-updated SSE frame for the approved request');
    record('todo-doit', problems.length === 0, problems.length === 0
        ? `approve → executor ran todo.schedule_reminder ("${(done.actions?.find((a) => a.id === action.id)?.result ?? '').slice(0, 60)}"), action executed + request completed, request-updated SSE observed`
        : problems.join('; '));
    await deleteJson(`/api/todos/${todoId}`);
} catch (err) {
    record('todo-doit', false, err.message);
}

// -- requests-lifecycle: manual intake → proposer scan loop proposes (MockProvider:
//    todo.create) → approve → executor scan loop runs it → a real todo appears ----------
//    (§6.10 end-to-end; both loops run at the harness cadence, no E2E seam needed.)
//    The ids are exported for the requests-ui browser check (rich completed detail).
let lifecycleReqId = null;
let lifecycleSubject = null;
try {
    const subject = `${unique}-req-life`;
    lifecycleSubject = subject;
    const created = await sendJson('POST', '/api/requests', { taskType: 'General', subject, body: 'manual intake from the QA harness' });
    const problems = [];
    if (created.code !== 201 || !created.json?.id) {
        problems.push(`POST /api/requests → HTTP ${created.code} ${JSON.stringify(created.json)?.slice(0, 120)}`);
    } else {
        const reqId = created.json.id;
        lifecycleReqId = reqId;
        if (created.json.status !== 'requested') problems.push(`create status=${JSON.stringify(created.json.status)} (expected requested)`);
        // the proposer scan loop (requests__proposeScanSeconds=3) proposes within seconds
        let detail = null;
        for (let i = 0; i < 40 && !detail; i++) {
            await sleep(500);
            const d = await getJson(`/api/requests/General/${reqId}`);
            if (d?.status === 'proposed') detail = d;
        }
        if (!detail) problems.push('request never reached proposed (proposer scan loop)');
        else {
            const a = detail.actions?.[0];
            if (a?.skill !== 'todo.create') problems.push(`proposed skill=${JSON.stringify(a?.skill)} (expected todo.create)`);
            const approve = await sendJson('POST', `/api/requests/General/${reqId}/approve`, {});
            if (approve.code !== 200) problems.push(`approve → HTTP ${approve.code}`);
            const done = await pollRequestStatus('General', reqId, ['completed', 'failed']);
            if (!done || done.status !== 'completed') problems.push(`final status=${done?.status} (expected completed)`);
            else if (!/Todo created/.test(done.actions?.[0]?.result ?? '')) problems.push(`result '${(done.actions?.[0]?.result ?? '').slice(0, 80)}' lacks the todo.create outcome`);
        }
        // the handler created a real todo — findable via the todo list q filter
        const todos = await getJson(`/api/todos?q=${encodeURIComponent(unique)}`);
        if (!Array.isArray(todos) || !todos.some((t) => (t.title ?? '').includes(subject))) problems.push('no todo created by the executed todo.create action');
    }
    record('requests-lifecycle', problems.length === 0, problems.length === 0
        ? `manual intake → proposer loop (todo.create) → approve → executor loop → completed; real todo "${subject}" in the list`
        : problems.join('; '));
} catch (err) {
    record('requests-lifecycle', false, err.message);
}

// -- collector-e2e (Phase 10E): the config-driven graph collector (fake adapter,
//    REQUESTS__COLLECTORS__GRAPHFAKE__ENABLED=true) files the pipeline from
//    requests/<Type>/config.json seeds — stable canned externalIds, attachment
//    round-trip into the data folder (§6.10). Dedup/re-report is covered in xUnit
//    (the 60-min due gate cannot re-fire inside a harness run). --------------------
try {
    const problems = [];
    const pollList = async (taskType, tries = 60) => {
        for (let i = 0; i < tries; i++) {
            const list = await getJson(`/api/requests?taskType=${taskType}&limit=50`);
            if (Array.isArray(list) && list.length) return list;
            await sleep(500);
        }
        return [];
    };
    const mails = await pollList('Mails');
    const byExt = (list, ext) => (list || []).find((r) => r.externalId === ext);
    const mailIds = [
        'graph:inbox:msg-1001', 'graph:inbox:msg-1002', 'graph:inbox:msg-1003',
    ];
    for (const ext of mailIds) {
        const hit = byExt(mails, ext);
        if (!hit) problems.push(`no Mails request with externalId ${ext} (collector did not file)`);
        else if (!['requested', 'proposed'].includes(hit.status)) {
            problems.push(`${ext} status=${JSON.stringify(hit.status)} (expected requested|proposed)`);
        }
    }
    const teams = await pollList('Teams');
    const teamsHit = byExt(teams, 'graph:chat:19:fakechat1@thread.tacv2:19:msg_fake_1');
    if (!teamsHit) problems.push('no Teams request with the canned externalId');
    // Attachment round-trip: msg-1002 carries invoice-4711.txt → the data folder holds
    // the file + the `## Attachments` reference in request.md (self-contained folder).
    const withAttachment = byExt(mails, 'graph:inbox:msg-1002');
    if (withAttachment) {
        const [y, m, d, seq] = withAttachment.id.split('-');
        const dataDir = path.join(vaultDir, 'requests', 'Mails', 'Data', y, m, d, seq);
        const attFile = path.join(dataDir, 'attachments', 'invoice-4711.txt');
        let attOk = false;
        let reqMdRef = false;
        try {
            const stat = readdirSync(dataDir + '/attachments').includes('invoice-4711.txt');
            attOk = stat;
            const md = readFileSync(path.join(dataDir, 'request.md'), 'utf8');
            reqMdRef = md.includes('## Attachments') && md.includes('invoice-4711.txt');
        } catch { /* missing folder — reported below */ }
        if (!attOk) problems.push('attachment invoice-4711.txt missing from the data folder');
        if (!reqMdRef) problems.push('request.md lacks the ## Attachments reference');
    } else if (!problems.length) {
        problems.push('cannot verify the attachment without the msg-1002 request');
    }
    record('collector-e2e', problems.length === 0, problems.length === 0
        ? `graph-fake collector filed 3 Mails + 1 Teams (config-driven, .seen.json dedup); attachment invoice-4711.txt in the data folder + request.md reference`
        : problems.join('; '));
} catch (err) {
    record('collector-e2e', false, err.message);
}

// -- counter-backlog (Phase 10E-c, §5.6): the mail/teams tiles count the 01-Requests
//    backlog — API value must equal the top-level .ptr count in the vault (event-driven
//    refresh converges; the proposer may move pointers meanwhile, so the comparison
//    retries until both sides agree). ----------------------------------------------------------------
try {
    const countPtrs = (taskType) => {
        const dir = path.join(vaultDir, 'requests', taskType, 'Workflow', '01-Requests');
        try { return readdirSync(dir).filter((f) => f.endsWith('.ptr')).length; }
        catch { return 0; }
    };
    let consistent = false;
    let detail = '';
    for (let i = 0; i < 40 && !consistent; i++) {
        const state = await getJson('/api/state');
        const tiles = Object.fromEntries((state?.counters || []).map((c) => [c.id, c]));
        const mailVault = countPtrs('Mails');
        const teamsVault = countPtrs('Teams');
        const mailApi = tiles.mail?.value;
        const teamsApi = tiles.teams?.value;
        detail = `api mail=${JSON.stringify(mailApi)}/teams=${JSON.stringify(teamsApi)} vs vault ${mailVault}/${teamsVault}`;
        if (mailApi === mailVault && teamsApi === teamsVault && !tiles.mail?.stale && !tiles.teams?.stale) {
            consistent = true;
            break;
        }
        await sleep(500);
    }
    record('counter-backlog', consistent, consistent
        ? `mail/teams tiles = 01-Requests backlog (${detail}); event-driven cache refresh consistent with the vault`
        : `tiles never matched the vault backlog: ${detail}`);
} catch (err) {
    record('counter-backlog', false, err.message);
}

// -- chat-confirm-bound: "ok, please do this" executes the PENDING action bound to the conv --
try {
    const { frames } = await streamChat({ text: `bind probe ${unique}` });
    const convA = frames[0]?.payload?.conversationId;
    if (!convA) throw new Error('no conversation id from the bind probe');
    const created = await postJson('/api/todos', { title: `${unique}-confirm` });
    if (created.code !== 201) throw new Error(`POST /api/todos → HTTP ${created.code}`);
    const todoId = created.body.id;
    const attach = await postJson(`/api/todos/${todoId}/actions`, {
        handlerId: 'todo.schedule_reminder',
        title: 'QA bound reminder',
        context: { dueAt: '2027-06-01T09:00:00Z' },
        conversationId: convA,
    });
    if (attach.code !== 201 || !attach.body?.id) throw new Error(`attach bound action → HTTP ${attach.code}`);
    const actionId = attach.body.id;

    const conf = await streamChat({ text: 'ok, please do this', conversationId: convA });
    const problems = [];
    const confTokens = conf.frames.filter((f) => f.type === 'chat-token').map((f) => f.payload?.text || '').join('');
    const confLast = conf.frames[conf.frames.length - 1];
    if (conf.frames.some((f) => f.type === 'chat-error')) problems.push('chat-error frame');
    if (!confLast || confLast.type !== 'chat-done') problems.push(`stream did not end with chat-done (${confLast?.type})`);
    if (!confTokens.includes('Done')) problems.push(`confirmation answer lacks "Done": '${confTokens.slice(0, 80)}'`);
    const after = await getJson(`/api/todos/${todoId}`);
    const act = (after.actions || []).find((a) => a.id === actionId);
    if (act?.status !== 'executed') problems.push(`bound action status '${act?.status}' after confirmation`);
    if (!/Reminder set/.test(act?.outcomeText || '')) problems.push(`outcome text '${act?.outcomeText}'`);
    const conv = await getJson(`/api/conversations/${convA}`);
    const msgs = conv.messages || [];
    const last = msgs[msgs.length - 1];
    if (last?.role !== 'assistant' || !last.content.includes('Done')) problems.push('confirmation outcome not persisted in the conversation');
    record('chat-confirm-bound', problems.length === 0, problems.length === 0
        ? `"ok, please do this" executed the conversation-bound reminder (outcome "${act.outcomeText.slice(0, 40)}…"), persisted as the assistant turn`
        : problems.join('; '));
    await deleteJson(`/api/todos/${todoId}`);
} catch (err) {
    record('chat-confirm-bound', false, err.message);
}

// -- chat-confirm-unbound: a fresh conversation confirms NOTHING (clarification only) --------
try {
    const { frames } = await streamChat({ text: `fresh ${unique}` });
    const convB = frames[0]?.payload?.conversationId;
    if (!convB) throw new Error('no conversation id from the fresh probe');
    const created = await postJson('/api/todos', { title: `${unique}-unbound` });
    if (created.code !== 201) throw new Error(`POST /api/todos → HTTP ${created.code}`);
    const todoId = created.body.id;
    const attach = await postJson(`/api/todos/${todoId}/actions`, {
        handlerId: 'todo.schedule_reminder',
        title: 'QA unbound reminder',
        context: { dueAt: '2027-06-01T09:00:00Z' },
    });
    if (attach.code !== 201) throw new Error(`attach unbound action → HTTP ${attach.code}`);
    const actionId = attach.body.id;

    const conf = await streamChat({ text: 'ok, please do this', conversationId: convB });
    const problems = [];
    const confTokens = conf.frames.filter((f) => f.type === 'chat-token').map((f) => f.payload?.text || '').join('');
    if (!confTokens.includes('No pending action proposals')) problems.push(`clarification missing: '${confTokens.slice(0, 80)}'`);
    const after = await getJson(`/api/todos/${todoId}`);
    const act = (after.actions || []).find((a) => a.id === actionId);
    if (act?.status !== 'pending') problems.push(`unbound action executed anyway? status '${act?.status}'`);
    const conv = await getJson(`/api/conversations/${convB}`);
    const msgs = conv.messages || [];
    const last = msgs[msgs.length - 1];
    if (last?.role !== 'assistant' || !last.content.includes('No pending action proposals')) problems.push('clarification not persisted');
    record('chat-confirm-unbound', problems.length === 0, problems.length === 0
        ? 'unbound confirmation clarified (nothing executed, action stays pending, clarification persisted)'
        : problems.join('; '));
    await deleteJson(`/api/todos/${todoId}`);
} catch (err) {
    record('chat-confirm-unbound', false, err.message);
}

// -- 6. Phase-6 wiki API contract (§5.5 tab 4, §6.8 inbox review) ----------------------
// The full wiki surface against the MockProvider backend: manual create → wiki-draft
// turn (explicit draftWiki flag — Wave 2b removed the template system; readable preview,
// raw JSON never leaks) → request review (approve → executor → completed) → FTS search
// (pending proposals are NEVER searchable) → chat-context toggle → optimistic
// concurrency (expectedHash → 409).
const vaultWikiDir = path.join(vaultDir, 'wiki');
const vaultInboxDir = path.join(vaultWikiDir, 'inbox');
const uniq = (n) => `wkn${n}${Date.now().toString(36)}${Math.random().toString(36).slice(2, 6)}`;
const dirCount = (dir) => {
    try { return readdirSync(dir).filter((f) => f.endsWith('.md')).length; } catch { return -1; }
};
const commitCount = () => {
    try { return parseInt(execSync(`git -C "${vaultDir}" rev-list --count HEAD`, { encoding: 'utf8' }).trim(), 10); }
    catch { return -1; }
};
// A wiki-draft turn (Wave 2b: the explicit draftWiki flag replaces the retired
// template-3 intent): streams the chat, returns the preview + frame facts.
const wikiDraftTurn = async (text) => {
    const { frames } = await streamChat({ text, draftWiki: true });
    const preview = frames.filter((f) => f.type === 'chat-token' && f.payload?.text)
        .map((f) => f.payload.text).join('');
    const err = frames.find((f) => f.type === 'chat-error');
    const done = frames.some((f) => f.type === 'chat-done');
    return { preview, done, error: err ? JSON.stringify(err.payload ?? {}).slice(0, 120) : null };
};
const manualToken = uniq('m');
let manualId = null;
let draftRequest = null;
let draftRequestToken = null;

try {
    // 6a. wiki-manual-create — POST → 201 + Location; durable file; commit; listable.
    const commitsBefore = commitCount();
    const acceptedBefore = dirCount(vaultWikiDir);
    const created = await sendJson('POST', '/api/wiki', {
        title: `QA Wiki ${manualToken}`, body: `Knowledge about ${manualToken} for the QA harness.`,
        tags: ['qa', 'harness'], source: 'manual',
    });
    const problems = [];
    if (created.code !== 201) problems.push(`POST /api/wiki → HTTP ${created.code} (expected 201)`);
    const manual = created.json;
    if (!manual?.id) {
        problems.push('201 body carries no id');
    } else {
        manualId = manual.id;
        const fetched = await getJson(`/api/wiki/${manual.id}`);
        if (fetched.title !== `QA Wiki ${manualToken}`) problems.push(`GET id → title ${JSON.stringify(fetched.title)}`);
        if (!fetched.hash) problems.push('entry DTO carries no hash (expectedHash token)');
        const listed = await getJson('/api/wiki?tag=qa');
        if (!Array.isArray(listed) || !listed.some((e) => e.id === manual.id)) problems.push('tag=qa list misses the new entry');
    }
    if (dirCount(vaultWikiDir) <= acceptedBefore) problems.push('no accepted file appeared under vault/wiki/');
    if (commitCount() <= commitsBefore) problems.push('no vault commit for the manual create (§6.8 save=commit)');
    record('wiki-manual-create', problems.length === 0, problems.length === 0
        ? `POST → 201 + Location; entry ${String(manualId).slice(0, 8)}… durable in vault/wiki/ with a commit; tag list + GET ok`
        : problems.join('; '));
} catch (err) {
    record('wiki-manual-create', false, err.message);
}

try {
    // 6b. wiki-draft-request — draftWiki turn: readable preview + a born-proposed
    //     WikiDraft REQUEST (Phase 10D-2a: the request pipeline is the ONLY wiki producer;
    //     the legacy inbox is frozen and must stay empty).
    const inboxBefore = dirCount(vaultInboxDir);
    const inboxApiBefore = (await getJson('/api/wiki/inbox')).length;
    const token = uniq('d');
    const turn = await wikiDraftTurn(`Draft a knowledge entry about ${token} for the wiki test.`);
    const problems = [];
    if (!turn.done) problems.push('no chat-done frame');
    if (turn.error) problems.push(`chat-error: ${turn.error}`);
    if (!turn.preview.includes('Saved as a **Wiki draft request** for review')) problems.push('preview lacks the request note');
    if (turn.preview.includes('{"title"')) problems.push('raw draft JSON leaked into the preview');
    draftRequest = await pollWikiDraftByToken(token);
    draftRequestToken = token;
    if (!draftRequest) {
        problems.push('no WikiDraft request after the draft turn');
    } else {
        if (draftRequest.status !== 'proposed') problems.push(`status=${draftRequest.status} (expected proposed)`);
        const detail = await getJson(`/api/requests/WikiDraft/${draftRequest.id}`);
        if (detail?.sourceKind !== 'chat') problems.push(`sourceKind=${JSON.stringify(detail?.sourceKind)} (expected chat)`);
        const a = detail?.actions?.[0];
        if (!a || a.skill !== 'wiki.create_entry') problems.push(`action skill=${JSON.stringify(a?.skill)} (expected wiki.create_entry)`);
        // legacy inbox frozen (10D-2a): nothing new may land there — API list + vault dir
        const inboxApi = (await getJson('/api/wiki/inbox')).length;
        if (inboxApi !== inboxApiBefore) problems.push(`legacy inbox grew ${inboxApiBefore}→${inboxApi} (freeze violated)`);
        if (dirCount(vaultInboxDir) > inboxBefore) problems.push('vault wiki/inbox/ grew (legacy writer not frozen)');
        // the proposal is NOT searchable until the request is approved + executed
        const search = await getJson(`/api/wiki/search?q=${encodeURIComponent(token)}`);
        if ((search.hits?.length ?? 0) > 0) problems.push('pending request IS searchable (§6.8 exclusion violated)');
    }
    record('wiki-draft-request', problems.length === 0, problems.length === 0
        ? `draftWiki turn → readable preview (no raw JSON) + WikiDraft request ${String(draftRequest?.id).slice(0, 8)}… (source=chat, born-proposed); legacy inbox stays empty; pending not searchable`
        : problems.join('; '));
} catch (err) {
    record('wiki-draft-request', false, err.message);
}

try {
    // 6c. wiki-draft-approve — approve moves the pointer 02→03 (ONE commit); the executor
    //     scan loop runs wiki.create_entry → the FINAL accepted entry appears in
    //     vault/wiki/ (request approval IS the review gate — no inbox, no second gate).
    if (!draftRequest) throw new Error('no WikiDraft request from the draftWiki check');
    const commitsBefore = commitCount();
    const acceptedBefore = dirCount(vaultWikiDir);
    const approve = await sendJson('POST', `/api/requests/WikiDraft/${draftRequest.id}/approve`, {});
    const problems = [];
    if (approve.code !== 200) problems.push(`approve → HTTP ${approve.code} ${JSON.stringify(approve.json)?.slice(0, 120)}`);
    else if (approve.json?.status !== 'approved') problems.push(`approve body status=${JSON.stringify(approve.json?.status)} (expected approved)`);
    const done = await pollRequestStatus('WikiDraft', draftRequest.id, ['completed', 'failed']);
    if (!done) problems.push('request never reached a terminal state (executor loop)');
    else if (done.status !== 'completed') problems.push(`final status=${done.status} (expected completed: ${done.actions?.[0]?.result ?? '?'})`);
    else {
        const act = done.actions?.[0];
        if (act?.status !== 'executed') problems.push(`action status='${act?.status}' (expected executed)`);
        if (dirCount(vaultWikiDir) <= acceptedBefore) problems.push('no accepted file appeared under vault/wiki/');
        if (commitCount() <= commitsBefore) problems.push('no vault commit for the approved draft (§6.8 save=commit)');
        const search = await getJson(`/api/wiki/search?q=${encodeURIComponent(draftRequestToken ?? '')}`);
        if (!(search.hits?.length > 0)) problems.push('approved entry not searchable');
    }
    record('wiki-draft-approve', problems.length === 0, problems.length === 0
        ? `approve → 200; executor wrote the final accepted entry (+${dirCount(vaultWikiDir) - acceptedBefore} file(s), +${commitCount() - commitsBefore} commit(s)); searchable afterwards`
        : problems.join('; '));
} catch (err) {
    record('wiki-draft-approve', false, err.message);
}

try {
    // 6d. wiki-draft-refine — PATCH rewrites the proposed action (action-NN.md), then
    //     approve: the accepted entry carries the REFINED title+body (edit&approve).
    const token = uniq('e');
    // The suffix keeps the token inside the MockProvider title (it cuts at the last
    // space within 80 chars — a trailing token would be dropped; same pattern as the
    // wiki-draft-request check).
    await wikiDraftTurn(`Draft a knowledge entry about ${token} for the refine check.`);
    const req = await pollWikiDraftByToken(token);
    if (!req) throw new Error('no WikiDraft request for the refine check');
    const actionId = req.actions?.[0]?.id;
    if (!actionId) throw new Error('request carries no proposed action');
    const editedTitle = `QA Refined ${token}`;
    const payload = `title: "${editedTitle}"\nbody: "Refined body ${token}."`;
    const refine = await sendJson('PATCH', `/api/requests/WikiDraft/${req.id}/actions/${actionId}`, { summary: editedTitle, payload });
    const problems = [];
    if (refine.code !== 200) problems.push(`refine → HTTP ${refine.code} ${JSON.stringify(refine.json)?.slice(0, 120)}`);
    else if (refine.json?.summary !== editedTitle) problems.push(`refined summary ${JSON.stringify(refine.json?.summary)} not echoed`);
    const approve = await sendJson('POST', `/api/requests/WikiDraft/${req.id}/approve`, {});
    if (approve.code !== 200) problems.push(`approve → HTTP ${approve.code}`);
    const done = await pollRequestStatus('WikiDraft', req.id, ['completed', 'failed']);
    if (!done || done.status !== 'completed') problems.push(`final status=${done?.status} (expected completed)`);
    else {
        const search = await getJson(`/api/wiki/search?q=${encodeURIComponent(token)}`);
        const hit = search.hits?.[0];
        if (!hit) problems.push('refined entry not searchable');
        else {
            const entry = await getJson(`/api/wiki/${hit.id}`);
            if (entry.title !== editedTitle) problems.push(`entry title ${JSON.stringify(entry.title)} — refine not applied`);
            if (!(entry.body ?? '').includes(`Refined body ${token}`)) problems.push('refined body not applied');
        }
    }
    record('wiki-draft-refine', problems.length === 0, problems.length === 0
        ? `draft → PATCH action (summary+payload) → approve → 200; accepted entry carries the refined title+body`
        : problems.join('; '));
} catch (err) {
    record('wiki-draft-refine', false, err.message);
}

try {
    // 6e. wiki-draft-reject — reject deletes the pointer (02), keeps the data folder,
    //     flips the status; nothing was ever written to the wiki.
    const token = uniq('x');
    // Suffix pattern — see the refine check (the MockProvider title cuts at the
    // last space; a trailing token would be dropped from the subject).
    await wikiDraftTurn(`Draft a knowledge entry about ${token} for the reject check.`);
    const req = await pollWikiDraftByToken(token);
    if (!req) throw new Error('no WikiDraft request for the reject check');
    const res = await sendJson('POST', `/api/requests/WikiDraft/${req.id}/reject`, undefined);
    const problems = [];
    if (res.code !== 200) problems.push(`reject → HTTP ${res.code} (expected 200)`);
    else if (res.json?.status !== 'rejected') problems.push(`status=${JSON.stringify(res.json?.status)} (expected rejected)`);
    const detail = await getJson(`/api/requests/WikiDraft/${req.id}`);
    if (!detail?.log?.some((l) => l.event === 'request.rejected')) problems.push('no request.rejected log event');
    const search = await getJson(`/api/wiki/search?q=${encodeURIComponent(token)}`);
    if ((search.hits?.length ?? 0) > 0) problems.push('rejected request is searchable (nothing should have been written)');
    record('wiki-draft-reject', problems.length === 0, problems.length === 0
        ? `reject → 200 status=rejected; log carries request.rejected; never searchable, no wiki write`
        : problems.join('; '));
} catch (err) {
    record('wiki-draft-reject', false, err.message);
}

try {
    // 6f. wiki-search-fts — accepted entry findable w/ snippet; hostile query degrades.
    const problems = [];
    const search = await getJson(`/api/wiki/search?q=${encodeURIComponent(manualToken)}`);
    const hit = search.hits?.find((h) => h.id === manualId);
    if (!hit) problems.push(`no hit for the manual entry token (mode=${search.searchMode})`);
    else if (!hit.snippet) problems.push('hit carries no snippet');
    if (!['fts', 'hybrid'].includes(search.searchMode)) problems.push(`searchMode=${JSON.stringify(search.searchMode)}`);
    const advRes = await fetch(`${base}/api/wiki/search?q=${encodeURIComponent('NEAR("a b" OR ((( ')}`);
    if (advRes.status >= 500) problems.push(`hostile FTS query → HTTP ${advRes.status} (must degrade, never 5xx)`);
    record('wiki-search-fts', problems.length === 0, problems.length === 0
        ? `q=<manual token> → hit w/ snippet (searchMode=${search.searchMode}); hostile query → HTTP ${advRes.status} (degraded, no 5xx)`
        : problems.join('; '));
} catch (err) {
    record('wiki-search-fts', false, err.message);
}

try {
    // 6g. wiki-context-toggle — the §5.5 chat-grounding toggle. Wave 2b: the template
    // render route that used to PROVE the fill end-to-end is retired; the toggle API
    // itself stays covered here, and grounding-to-LLM (plain turns: leading system
    // message; draft turns: draft context) is unit-proven in WikiContextTests.
    if (!manualId) throw new Error('no manual entry from the create check');
    const on = await sendJson('POST', `/api/wiki/${manualId}/context`, undefined); // no body = toggle
    const problems = [];
    if (on.code !== 200 || on.json?.context !== true) problems.push(`toggle on → HTTP ${on.code} context=${JSON.stringify(on.json?.context)}`);
    const off = await sendJson('POST', `/api/wiki/${manualId}/context`, { context: false });
    if (off.code !== 200 || off.json?.context !== false) problems.push(`toggle off → HTTP ${off.code} context=${JSON.stringify(off.json?.context)}`);
    record('wiki-context-toggle', problems.length === 0, problems.length === 0
        ? 'toggle on → context=true (feeds chat grounding); toggle off → context=false (entry leaves the context)'
        : problems.join('; '));
} catch (err) {
    record('wiki-context-toggle', false, err.message);
}

try {
    // 6h. wiki-conflict — expectedHash optimistic concurrency (409) + 404 shape.
    if (!manualId) throw new Error('no manual entry from the create check');
    const fetched = await getJson(`/api/wiki/${manualId}`);
    const problems = [];
    const wrong = await sendJson('PATCH', `/api/wiki/${manualId}`, { title: 'QA Conflict Probe', expectedHash: 'deadbeef' });
    if (wrong.code !== 409) problems.push(`stale expectedHash → HTTP ${wrong.code} (expected 409)`);
    const ok = await sendJson('PATCH', `/api/wiki/${manualId}`,
        { title: `QA Manual ${manualToken} v2`, expectedHash: fetched.hash });
    if (ok.code !== 200) problems.push(`current expectedHash → HTTP ${ok.code} (expected 200)`);
    const after = await getJson(`/api/wiki/${manualId}`);
    if (after.title !== `QA Manual ${manualToken} v2`) problems.push('PATCH did not apply the new title');
    const nf = await sendJson('PATCH', '/api/wiki/qa-does-not-exist-000', { title: 'x' });
    if (nf.code !== 404) problems.push(`unknown id → HTTP ${nf.code} (expected 404)`);
    record('wiki-conflict', problems.length === 0, problems.length === 0
        ? `stale hash → 409; current hash → 200 (title applied); unknown id → 404`
        : problems.join('; '));
} catch (err) {
    record('wiki-conflict', false, err.message);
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
            // Wave 2b (CR 2026-12-25): the interim always-on pipeline writes ENTRIES only —
            // no segments are ever produced anymore (the retired toggle was their only
            // source; Wave 3 owns the segment model). Bands render from HISTORICAL data
            // exclusively, so zero bands on a fresh vault is the CORRECT count — the old
            // hard assertion predates the retirement.
            record('worklog-ui', problems.length === 0,
                (problems.length === 0
                    ? `Work Log tab active: ${entryCount} entry row(s), ${bandCount} historical band(s) (entries-only interim model), degraded banner visible → worklog-screenshot.png`
                    : problems.join('; ')) + rangeProbe);
        } catch (err) {
            record('worklog-ui', false, err.message);
        }

        // -- Phase-5: TODO tab (§5.5 tab 1) — quick-add, the TodoFollowUp suggestion
        // band (Phase 10D-2a), per-row "Do it" = whole-request approve (lead decision
        // D1). The VOICE request (left PROPOSED by the bash roundtrip in qa/run.sh
        // §5f) is reviewed in Tab 5 now (the legacy TODO-tab voice band is gone), so
        // todo-voice-accept below approves it through Tab 5.
        try {
            await page.goto(`${base}/`, { waitUntil: 'load', timeout: 20000 });
            const todoTabBtn = page.locator('.eva-tab-btn', { hasText: 'TODO' });
            await todoTabBtn.click();
            let todoActive = false;
            for (let attempt = 0; attempt < 10 && !todoActive; attempt++) {
                if (attempt > 0) await todoTabBtn.click({ trial: false }).catch(() => {});
                todoActive = await page.evaluate(() => {
                    const btn = [...document.querySelectorAll('.eva-tab-btn')].find((b) => b.textContent.includes('TODO'));
                    return !!btn && btn.classList.contains('active');
                });
                if (!todoActive) await sleep(300);
            }
            if (!todoActive) throw new Error('TODO tab did not become active — circuit is inert');
            await page.waitForSelector('.todo-panel', { timeout: 15000 });
            await page.waitForSelector('.todo-toolbar', { timeout: 15000 });

            // quick-add through the UI
            await page.fill('.todo-quickadd', `${unique}-ui`);
            await page.click('.todo-actions .worklog-btn.primary');
            await page.waitForSelector(`.todo-row:has-text("${unique}-ui")`, { timeout: 15000 });

            // §5.5 suggestion band — proposed TodoFollowUp requests (Phase 10D-2a)
            await page.waitForSelector('.request-suggestions', { timeout: 15000 });
            const bandTitle = (await page.textContent('.request-suggestions-title'))?.trim() || '';
            const bandCards = await page.locator('.request-suggestion').count();
            if (bandCards < 1) throw new Error('suggestion band rendered with zero cards');
            await page.screenshot({ path: path.join(outDirArg, 'todo-band-screenshot.png'), fullPage: true });
            shots.todoBand = true;

            // per-row "Do it" on a due-dated todo (schedule_reminder — headless-safe)
            // → whole-request approve (D1) → the executor scan loop runs it. No inline
            // outcome chip anymore (10D-2b): the outcome is visible in Tab 5, so the
            // check polls the request through the API instead.
            const doit = await postJson('/api/todos', { title: `${unique}-uideit`, due: '2027-06-01' });
            if (doit.code !== 201) throw new Error(`doit todo create → HTTP ${doit.code}`);
            const doitId = doit.body.id;
            await page.waitForSelector(`.todo-row:has-text("${unique}-uideit")`, { timeout: 15000 });
            const doitRow = page.locator('.todo-row', { hasText: `${unique}-uideit` });
            await doitRow.locator('.todo-doit').first().click();
            const doitReq = await pollRequestBySourceRef('TodoFollowUp', doitId);
            if (!doitReq) throw new Error('no TodoFollowUp request for the Do it todo');
            const doitDone = await pollRequestStatus('TodoFollowUp', doitReq.id, ['completed', 'failed'], 60);
            const uiProblems = [];
            if (!doitDone || doitDone.status !== 'completed') {
                uiProblems.push(`Do it → request status '${doitDone?.status}' (expected completed)`);
            } else {
                const act = (doitDone.actions || []).find((a) => a.skill === 'todo.schedule_reminder');
                if (act?.status !== 'executed') uiProblems.push(`Do it action status '${act?.status}' (expected executed)`);
            }
            await page.screenshot({ path: path.join(outDirArg, 'todo-screenshot.png'), fullPage: true });
            shots.todo = true;

            record('todo-ui', uiProblems.length === 0, uiProblems.length === 0
                ? `quick-add row rendered, band "${bandTitle}" with ${bandCards} card(s), per-row "Do it" → whole-request approve → executor ran the reminder → completed → todo-screenshot.png + todo-band-screenshot.png`
                : uiProblems.join('; '));
            // cleanup (the voice todo stays — DoD evidence; the vault dir is run-isolated)
            await deleteJson(`/api/todos/${doitId}`);
        } catch (err) {
            record('todo-ui', false, err.message);
        }

        // -- todo-voice-accept: the VOICE request (left PROPOSED by the bash roundtrip)
        // is reviewed in Tab 5 now (Phase 10D-2a switch-over) — approve it through the
        // UI → the executor runs todo.create → a source=voice todo appears (§5.4 DoD).
        try {
            let voiceReq = null;
            for (let i = 0; i < 16 && !voiceReq; i++) {
                const list = await getJson('/api/requests?taskType=Voice&limit=50');
                voiceReq = (Array.isArray(list) ? list : []).find((r) => (r.subject ?? '').includes('quarterly'));
                if (!voiceReq) await sleep(500);
            }
            if (!voiceReq) throw new Error('no Voice request with the override subject');

            await page.goto(`${base}/`, { waitUntil: 'load', timeout: 20000 });
            const reqTabBtn = page.locator('.eva-tab-btn', { hasText: 'Requests' });
            await reqTabBtn.click();
            let reqTabActive = false;
            for (let attempt = 0; attempt < 10 && !reqTabActive; attempt++) {
                if (attempt > 0) await reqTabBtn.click({ trial: false }).catch(() => {});
                reqTabActive = await page.evaluate(() => {
                    const btn = [...document.querySelectorAll('.eva-tab-btn')].find((b) => b.textContent.includes('Requests'));
                    return !!btn && btn.classList.contains('active');
                });
                if (!reqTabActive) await sleep(300);
            }
            if (!reqTabActive) throw new Error('Requests tab did not become active — circuit is inert');
            await page.waitForSelector('.request-panel', { timeout: 15000 });
            await page.waitForSelector(`.request-panel .request-row:has-text("quarterly")`, { timeout: 15000 });

            // open the detail + "✓ Approve all" (no checkbox subset selected)
            await page.locator('.request-panel .request-row', { hasText: 'quarterly' }).first().click();
            await page.waitForSelector('.request-panel .request-approve', { timeout: 10000 });
            await page.click('.request-panel .request-approve');

            const vtProblems = [];
            const done = await pollRequestStatus('Voice', voiceReq.id, ['completed', 'failed'], 60);
            if (!done || done.status !== 'completed') vtProblems.push(`Tab-5 approve → request status '${done?.status}' (expected completed)`);
            let vt = null;
            for (let i = 0; i < 40 && !vt; i++) {
                const vtList = await getJson('/api/todos?q=quarterly');
                vt = (Array.isArray(vtList) ? vtList : []).find((t) => t.source === 'voice');
                if (!vt) await sleep(500);
            }
            if (!vt) vtProblems.push('no source=voice todo after the Tab-5 approve (§6.7 provenance)');
            record('todo-voice-accept', vtProblems.length === 0, vtProblems.length === 0
                ? `Tab 5 approve of the Voice request → executor ran todo.create → source=voice todo "${(vt?.title ?? '').slice(0, 60)}" (§5.4 DoD)`
                : vtProblems.join('; '));
        } catch (err) {
            record('todo-voice-accept', false, err.message);
        }

        // -- requests-ui: Tab 5 (§5.5 Tab 5 / §6.10 ReviewApp) — stage views, list rows
        // with status chips, the detail column with action cards + the durable log
        // trail, and SSE-driven live refresh (an API-created request surfaces WITHOUT
        // a reload).
        try {
            await page.goto(`${base}/`, { waitUntil: 'load', timeout: 20000 });
            const reqTabBtn2 = page.locator('.eva-tab-btn', { hasText: 'Requests' });
            await reqTabBtn2.click();
            let reqTab2Active = false;
            for (let attempt = 0; attempt < 10 && !reqTab2Active; attempt++) {
                if (attempt > 0) await reqTabBtn2.click({ trial: false }).catch(() => {});
                reqTab2Active = await page.evaluate(() => {
                    const btn = [...document.querySelectorAll('.eva-tab-btn')].find((b) => b.textContent.includes('Requests'));
                    return !!btn && btn.classList.contains('active');
                });
                if (!reqTab2Active) await sleep(300);
            }
            if (!reqTab2Active) throw new Error('Requests tab did not become active — circuit is inert');
            await page.waitForSelector('.request-panel', { timeout: 15000 });
            await page.waitForSelector('.request-panel .request-row', { timeout: 15000 });
            const problems = [];
            const count = ((await page.textContent('.request-panel .request-count')) ?? '').trim();
            if (!count) problems.push('request count missing');

            // the completed lifecycle request shows the rich detail: executed action +
            // ok result + the durable log.jsonl trail. EXACT title match: the handler
            // created a real todo, whose TodoFollowUp request subject CONTAINS the
            // lifecycle subject — a hasText substring would click that (proposed) row.
            if (!lifecycleReqId) throw new Error('no lifecycle request id from the API check');
            await page.locator('.request-panel .request-row')
                .filter({ has: page.locator(`.request-row-title:text-is("${lifecycleSubject}")`) })
                .first().click();
            await page.waitForSelector('.request-panel .worklog-detail', { timeout: 10000 });
            await page.waitForSelector('.request-panel .request-action.executed', { timeout: 10000 });
            const okResults = await page.locator('.request-panel .request-action-result.ok').count();
            if (okResults < 1) problems.push('executed action shows no ok result');
            const logEvents = await page.locator('.request-panel .request-log-event').count();
            if (logEvents < 3) problems.push(`log trail shows ${logEvents} event(s) (expected ≥3)`);

            // SSE live refresh: an API-created request surfaces without a reload
            const liveSubject = `${unique}-live`;
            await sendJson('POST', '/api/requests', { taskType: 'General', subject: liveSubject, body: 'live SSE probe' });
            await page.waitForSelector(`.request-panel .request-row:has-text("${liveSubject}")`, { timeout: 15000 });

            await page.screenshot({ path: path.join(outDirArg, 'requests-screenshot.png'), fullPage: true });
            shots.requests = true;
            record('requests-ui', problems.length === 0, problems.length === 0
                ? `Tab 5: "${count}" listed, lifecycle detail (executed action + ok result + ${logEvents} log events), live row via SSE → requests-screenshot.png`
                : problems.join('; '));
        } catch (err) {
            record('requests-ui', false, err.message);
        }

        // -- Phase-6: Wiki tab (§5.5 tab 4) — the inbox band is GONE (Phase 10D-2a:
        // review lives in Tab 5 now); the entry list/search/detail/context toggle and
        // the manual create must be fully intact. The approved entry used here comes
        // from the wiki-draft-approve API check (draftRequestToken).
        try {
            await page.goto(`${base}/`, { waitUntil: 'load', timeout: 20000 });
            const wikiTabBtn = page.locator('.eva-tab-btn', { hasText: 'Wiki' });
            await wikiTabBtn.click();
            let wikiUiActive = false;
            for (let attempt = 0; attempt < 10 && !wikiUiActive; attempt++) {
                if (attempt > 0) await wikiTabBtn.click({ trial: false }).catch(() => {});
                wikiUiActive = await page.evaluate(() => {
                    const btn = [...document.querySelectorAll('.eva-tab-btn')].find((b) => b.textContent.includes('Wiki'));
                    return !!btn && btn.classList.contains('active');
                });
                if (!wikiUiActive) await sleep(300);
            }
            if (!wikiUiActive) throw new Error('Wiki tab did not become active — circuit is inert');
            await page.waitForSelector('.wiki-panel', { timeout: 15000 });
            await page.waitForSelector('.wiki-panel .worklog-toolbar', { timeout: 15000 });

            const problems = [];
            // the legacy inbox band must not render anymore (10D-2a switch-over)
            const bandCount = await page.locator('.wiki-panel .todo-suggestions').count();
            if (bandCount > 0) problems.push(`legacy inbox band still renders in the Wiki tab (${bandCount} node(s))`);

            // the approved WikiDraft entry (API check wiki-draft-approve) is listed +
            // openable: search → row → detail body.
            const uiToken = uniq('u');
            if (draftRequestToken) {
                await page.fill('.wiki-panel .wiki-search-input', draftRequestToken);
                await page.waitForSelector('.wiki-panel .wiki-results-head', { timeout: 15000 });
                const approvedRows = await page.locator('.wiki-panel .wiki-row').count();
                if (approvedRows < 1) problems.push(`search for the approved draft token returned ${approvedRows} row(s) (expected ≥1)`);
                await page.locator('.wiki-panel .wiki-row').first().click();
                await page.waitForSelector('.wiki-panel .wiki-body', { timeout: 15000 });
                const bodyText = (await page.textContent('.wiki-panel .wiki-body')) ?? '';
                if (!bodyText.includes('Mock wiki body')) problems.push(`detail body lacks the approved draft body (got '${bodyText.slice(0, 60)}')`);

                // §5.5 context toggle in the detail — API is the source of truth.
                const found = await getJson(`/api/wiki/search?q=${encodeURIComponent(draftRequestToken)}`);
                const target = found.hits?.[0];
                if (!target) problems.push('approved draft entry not findable via API after the UI flow');
                else {
                    await page.click('.wiki-panel .wiki-context-row .wiki-context-chip');
                    let ctxOn = false;
                    for (let i = 0; i < 30 && !ctxOn; i++) {
                        const fresh = await getJson(`/api/wiki/${target.id}`);
                        ctxOn = fresh.context === true;
                        if (!ctxOn) await sleep(200);
                    }
                    if (!ctxOn) problems.push('context chip click did not flip the entry to context=true (API)');
                }
            } else {
                problems.push('no draftRequestToken from the wiki-draft-request check');
            }

            // Manual create through the UI form → directly accepted (source=manual).
            await page.fill('.wiki-panel .wiki-search-input', '');
            await page.click('.wiki-panel .todo-actions .worklog-btn.primary');
            await page.waitForSelector('.wiki-panel .wiki-create', { timeout: 10000 });
            const createTitle = `QA Wiki Create ${uiToken}`;
            await page.locator('.wiki-panel .wiki-create-fields input').nth(0).fill(createTitle);
            await page.locator('.wiki-panel .wiki-create-fields input').nth(1).fill('qa, harness');
            await page.locator('.wiki-panel .wiki-create textarea').fill(`Created through the wiki UI with ${uiToken}.`);
            await page.click('.wiki-panel .wiki-create-actions .worklog-btn.primary');
            await page.waitForSelector(`.wiki-panel .wiki-row:has-text("${createTitle}")`, { timeout: 15000 });
            const created = (await getJson('/api/wiki?tag=qa')).find((e) => e.title === createTitle);
            if (!created) problems.push('manually created entry missing from the API list (tag=qa)');
            else if (created.source !== 'manual') problems.push(`manual create → source=${created.source} (expected manual)`);

            // Search through the UI — embeddings are OFF in the harness run, so the
            // honest mode badge must read "keyword" (FTS5); scores are never rendered.
            await page.fill('.wiki-panel .wiki-search-input', uiToken);
            await page.waitForSelector('.wiki-panel .wiki-results-head', { timeout: 15000 });
            const badge = ((await page.textContent('.wiki-panel .wiki-mode-badge')) ?? '').trim();
            if (badge !== 'keyword') problems.push(`search mode badge '${badge}' (expected 'keyword' with embeddings off)`);
            const hitRows = await page.locator('.wiki-panel .wiki-row').count();
            if (hitRows < 1) problems.push(`search for ${uiToken} returned ${hitRows} row(s) (expected ≥1: the created entry)`);

            // Final shot in a rich state: list + open detail (ui-reviewer's input).
            await page.fill('.wiki-panel .wiki-search-input', '');
            await page.waitForSelector(`.wiki-panel .wiki-row:has-text("${createTitle}")`, { timeout: 15000 });
            await page.locator(`.wiki-panel .wiki-row:has-text("${createTitle}")`).first().click();
            await page.waitForSelector('.wiki-panel .wiki-body', { timeout: 10000 });
            await page.screenshot({ path: path.join(outDirArg, 'wiki-screenshot.png'), fullPage: true });
            shots.wiki = true;

            record('wiki-ui', problems.length === 0, problems.length === 0
                ? `inbox band gone (10D-2a), approved draft entry listed + detail body + context toggle (API-verified), manual create (source=manual), search badge 'keyword' → wiki-screenshot.png`
                : problems.join('; '));
        } catch (err) {
            record('wiki-ui', false, err.message);
        }

        // -- Phase-5: German TODO-tab render spot-check (§10) — second backend (EVA_LANGUAGE=de)
        if (deBase) {
            try {
                const pageDe = await browser.newPage({ viewport: { width: 1280, height: 800 } });
                pageDe.on('console', (msg) => { if (msg.type() === 'error') noteBrowserError('console(de)', msg.text()); });
                pageDe.on('pageerror', (err) => noteBrowserError('pageerror(de)', err.message));
                await pageDe.goto(`${deBase}/`, { waitUntil: 'load', timeout: 20000 });
                await pageDe.waitForSelector('.eva-tab-btn', { timeout: 10000 });
                const todoBtnDe = pageDe.locator('.eva-tab-btn', { hasText: 'TODO' });
                await todoBtnDe.click();
                let activeDe = false;
                for (let attempt = 0; attempt < 10 && !activeDe; attempt++) {
                    if (attempt > 0) await todoBtnDe.click({ trial: false }).catch(() => {});
                    activeDe = await pageDe.evaluate(() => {
                        const btn = [...document.querySelectorAll('.eva-tab-btn')].find((b) => b.textContent.includes('TODO'));
                        return !!btn && btn.classList.contains('active');
                    });
                    if (!activeDe) await sleep(300);
                }
                if (!activeDe) throw new Error('TODO tab did not become active on the German backend');
                await pageDe.waitForSelector('.todo-panel', { timeout: 15000 });
                const placeholder = await pageDe.getAttribute('.todo-quickadd', 'placeholder');
                const addLabel = (await pageDe.textContent('.todo-actions .worklog-btn.primary'))?.trim() || '';
                const seeded = await pageDe.locator('.todo-row', { hasText: 'QA Deutsch Todo' }).count();
                const problems = [];
                if (placeholder !== 'Neuer Todo-Titel…') problems.push(`quick-add placeholder '${placeholder}' (expected 'Neuer Todo-Titel…')`);
                if (!addLabel.includes('Hinzufügen')) problems.push(`add button '${addLabel}' (expected to contain 'Hinzufügen')`);
                if (seeded === 0) problems.push('seeded todo row missing');
                await pageDe.screenshot({ path: path.join(outDirArg, 'todo-german-screenshot.png'), fullPage: true });
                shots.todoGerman = true;
                record('todo-german', problems.length === 0, problems.length === 0
                    ? `German TODO tab: localized placeholder + add label, seeded row rendered → todo-german-screenshot.png`
                    : problems.join('; '));
                await pageDe.close();
            } catch (err) {
                record('todo-german', false, err.message);
            }
        } else {
            record('todo-german', true, 'SKIPPED — no German backend port passed (see qa/run.sh §5g)');
        }

        // -- Phase-6: German Wiki-tab render spot-check (§10) — same second backend.
        // Seeds one accepted entry through the DE backend's REST API (the run.sh todo
        // seed pattern) so the list has a rendered row.
        if (deBase) {
            try {
                const seedRes = await fetch(`${deBase}/api/wiki`, {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ title: 'QA Deutsch Wiki', body: 'Deutscher Render-Test des Wiki-Tabs.', tags: ['qa'], source: 'manual' }),
                });
                if (seedRes.status !== 201) throw new Error(`DE wiki seed → HTTP ${seedRes.status}`);
                const pageWikiDe = await browser.newPage({ viewport: { width: 1280, height: 800 } });
                pageWikiDe.on('console', (msg) => { if (msg.type() === 'error') noteBrowserError('console(de-wiki)', msg.text()); });
                pageWikiDe.on('pageerror', (err) => noteBrowserError('pageerror(de-wiki)', err.message));
                await pageWikiDe.goto(`${deBase}/`, { waitUntil: 'load', timeout: 20000 });
                await pageWikiDe.waitForSelector('.eva-tab-btn', { timeout: 10000 });
                const wikiBtnDe = pageWikiDe.locator('.eva-tab-btn', { hasText: 'Wiki' });
                await wikiBtnDe.click();
                let activeWikiDe = false;
                for (let attempt = 0; attempt < 10 && !activeWikiDe; attempt++) {
                    if (attempt > 0) await wikiBtnDe.click({ trial: false }).catch(() => {});
                    activeWikiDe = await pageWikiDe.evaluate(() => {
                        const btn = [...document.querySelectorAll('.eva-tab-btn')].find((b) => b.textContent.includes('Wiki'));
                        return !!btn && btn.classList.contains('active');
                    });
                    if (!activeWikiDe) await sleep(300);
                }
                if (!activeWikiDe) throw new Error('Wiki tab did not become active on the German backend');
                await pageWikiDe.waitForSelector('.wiki-panel', { timeout: 15000 });
                const problems = [];
                const placeholder = await pageWikiDe.getAttribute('.wiki-panel .wiki-search-input', 'placeholder');
                if (placeholder !== 'Wiki durchsuchen…') problems.push(`search placeholder '${placeholder}' (expected 'Wiki durchsuchen…')`);
                const newLabel = ((await pageWikiDe.textContent('.wiki-panel .todo-actions .worklog-btn.primary')) ?? '').trim();
                if (!newLabel.includes('Neuer Eintrag')) problems.push(`new-entry button '${newLabel}' (expected to contain 'Neuer Eintrag')`);
                // the legacy inbox band must be gone (Phase 10D-2a) and the new Tab 5
                // label must render localized
                const bandGoneDe = (await pageWikiDe.locator('.wiki-panel .todo-suggestions').count()) === 0;
                if (!bandGoneDe) problems.push('legacy inbox band still renders on the German Wiki tab');
                const tabTextsDe = await pageWikiDe.locator('.eva-tab-btn').allTextContents();
                if (!tabTextsDe.some((t) => t.includes('Anfragen'))) problems.push(`German tab bar misses the localized Requests label (tabs: ${JSON.stringify(tabTextsDe)})`);
                const seeded = await pageWikiDe.locator('.wiki-panel .wiki-row', { hasText: 'QA Deutsch Wiki' }).count();
                if (seeded === 0) problems.push('seeded wiki row missing');
                await pageWikiDe.screenshot({ path: path.join(outDirArg, 'wiki-german-screenshot.png'), fullPage: true });
                shots.wikiGerman = true;
                record('wiki-german', problems.length === 0, problems.length === 0
                    ? `German Wiki tab: localized placeholder + create label, inbox band gone, localized Requests tab label, seeded row rendered → wiki-german-screenshot.png`
                    : problems.join('; '));
                await pageWikiDe.close();
            } catch (err) {
                record('wiki-german', false, err.message);
            }
        } else {
            record('wiki-german', true, 'SKIPPED — no German backend port passed (see qa/run.sh §5g)');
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
