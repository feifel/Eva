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
//      must execute (window.Blazor) and a real click on a tab must move the
//      .active/aria-selected state and the panel visibility — SSR alone no longer
//      passes. Wave 5b: the tab bar is Requests · Chats · Wiki · WorkLog (no
//      dedicated TODO tab — todos live in the Requests tab's ToDo subtab).
//
// Requires: playwright (repo node_modules) with a chromium browser installed.
import { chromium } from 'playwright';
import { readFileSync, writeFileSync, readdirSync, mkdirSync } from 'node:fs';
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
const shots = { main: false, chat: false, worklog: false, todo: false, todoDetail: false, todoGerman: false };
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

// -- request-pipeline helpers (Phase 10D-2b): the wiki draft flow lives in the request
//    pipeline — these poll /api/requests with generous budgets so a slow disk (or the
//    accelerated harness scan loops) can never flake a check. Wave 5a: the todo band's
//    sourceRef helper is gone — a todo IS a ToDo request, addressed by its own id. ---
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

// -- todo-crud: quick-add makes the todo a ToDo request (§16, Wave 5a) — the ≥1
//    proposal is its OWN proposed action; CRUD + delete=discard (404 after) --------
try {
    const problems = [];
    const created = await postJson('/api/todos', { title: `${unique}-crud`, body: 'qa crud body' });
    if (created.code !== 201 || !created.body?.id) throw new Error(`POST /api/todos → HTTP ${created.code}`);
    const todoId = created.body.id;
    // §5.5 proposal guarantee (Wave 5a): the todo IS the ToDo request — the endpoint
    // awaits the guarantee, so its OWN request is proposed and carries ≥1 action
    // (the legacy TodoFollowUp follow-up request is retired).
    const req = await getJson(`/api/requests/ToDo/${todoId}`);
    if (req?.status !== 'proposed') problems.push(`todo request status=${req?.status} (expected proposed)`);
    const reqActionCount = req?.actions?.length ?? 0;
    if (reqActionCount < 1) problems.push('todo request carries no proposed action (§5.5)');
    const wireActions = created.body?.actions?.length ?? 0;
    if (wireActions < 1) problems.push(`todo DTO carries no pending action (wire shape, got ${wireActions})`);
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
        ? `quick-add 201 → todo IS a ToDo request (proposed, ${reqActionCount} own action(s), wire ${wireActions} pending); read/PATCH(title)/PATCH(done) 200, invalid status 400, unknown 404, DELETE 204 → discard (GET-after-delete 404)`
        : problems.join('; '));
} catch (err) {
    record('todo-crud', false, err.message);
}

// -- todo-doit: the todo's OWN reminder proposal → approve the ToDo request → the
//    executor scan loop runs it (SPECS2 §7) → executed action + request completed + SSE frames ----
try {
    const created = await postJson('/api/todos', { title: `${unique}-doit`, due: '2027-06-01' });
    if (created.code !== 201) throw new Error(`POST /api/todos → HTTP ${created.code}`);
    const todoId = created.body.id;
    // Wave 5a: the proposal is the todo's OWN request action (no follow-up request).
    const req = await getJson(`/api/requests/ToDo/${todoId}`);
    const action = (req?.actions || []).find((a) => a.skill === 'todo.schedule_reminder' && a.status === 'proposed');
    if (!action) throw new Error(`no proposed schedule_reminder action on the todo request (actions=${JSON.stringify(req?.actions?.map((a) => a.skill))})`);

    const sse = startEventSse();
    await sleep(600);
    const approve = await sendJson('POST', `/api/requests/ToDo/${todoId}/approve`, {});
    if (approve.code !== 200) throw new Error(`approve → HTTP ${approve.code} ${JSON.stringify(approve.json)?.slice(0, 120)}`);
    const done = await pollRequestStatus('ToDo', todoId, ['completed', 'failed']);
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
    const sseHit = sse.frames.find((f) => f.type === 'request-updated' && f.payload?.id === todoId);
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
// -- body-prefill-api (body-prefill round): a request WITH a ## Body lands as
//    PROPOSED with a todo.create action whose payload leaves the body-like
//    `body` field EMPTY (missing key) — the browser-phase block then proves
//    (1) the authoring-time prefill (card field + provenance hint, clear-sticks
//    across Save→re-Sync) and (2) the execution-time fallback (approve →
//    executor injects the request body → action.body_resolved audit + the
//    executed card's provenance line). The request stays PROPOSED until the
//    browser phase approves it. ---------------------------------------------
let bodyProofId = null;
const bodyProofSubject = `${unique}-req-bodyproof`;
const bodyProofBody = `BODYPROOF ${unique} — the informational body the execution-time fallback must resolve into the empty action field.`;
try {
    const created = await sendJson('POST', '/api/requests', { taskType: 'General', subject: bodyProofSubject, body: bodyProofBody });
    if (created.code !== 201 || !created.json?.id) {
        record('body-prefill-api', false, `POST /api/requests → HTTP ${created.code} ${JSON.stringify(created.json)?.slice(0, 120)}`);
    } else {
        bodyProofId = created.json.id;
        let proposed = false;
        for (let i = 0; i < 40 && !proposed; i++) {
            await sleep(500);
            const d = await getJson(`/api/requests/General/${bodyProofId}`).catch(() => null);
            if (d?.status === 'proposed') proposed = true;
        }
        if (!proposed) {
            record('body-prefill-api', false, 'bodyproof request never reached proposed (proposer scan loop)');
        } else {
            // Control the payload: title set, the body-like `body` field left EMPTY
            // (missing key) — the fallback's trigger condition. The MockProvider's
            // own proposal may carry a body; this PATCH pins the trigger shape.
            const patch = await sendJson('PATCH', `/api/requests/General/${bodyProofId}/actions/action-01`, {
                skill: 'todo.create',
                summary: 'Create the bodyproof todo',
                payload: 'title: "BODYPROOF todo"',
            });
            if (patch.code !== 200) {
                record('body-prefill-api', false, `payload refine → HTTP ${patch.code} ${JSON.stringify(patch.json)?.slice(0, 120)}`);
            } else {
                const detail = await getJson(`/api/requests/General/${bodyProofId}`);
                const a1 = (detail?.actions || []).find((a) => a.id === 'action-01');
                if (a1?.skill !== 'todo.create') {
                    record('body-prefill-api', false, `action-01 skill=${JSON.stringify(a1?.skill)} (expected todo.create)`);
                } else if (/(^|\n)\s*body\s*:/i.test(a1.payload ?? '')) {
                    record('body-prefill-api', false, `action-01 payload still carries a body key: '${(a1.payload ?? '').replace(/\s+/g, ' ').slice(0, 120)}'`);
                } else {
                    record('body-prefill-api', true, `bodyproof ${bodyProofId} proposed; action-01 (todo.create) payload '${(a1.payload ?? '').replace(/\s+/g, ' ').trim()}' — body-like field EMPTY, ready for the browser-phase prefill + fallback proof`);
                }
            }
        }
    }
} catch (err) {
    record('body-prefill-api', false, err.message);
}


// -- collector-e2e (Phase 10E): the config-driven graph collector (fake adapter,
//    REQUESTS__COLLECTORS__GRAPHFAKE__ENABLED=true) files the pipeline from
//    requests/<Type>/config.json seeds — stable canned externalIds, attachment
//    round-trip into the data folder (§6.10). Dedup/re-report is covered in xUnit
//    (the 60-min due gate cannot re-fire inside a harness run). --------------------

// Shared request-list pollers (collector-e2e / gitlab-collector-e2e / the Wave-7a
// extensibility proof): poll the API list until non-empty (the collector's first
// scan fires seconds after startup; a loaded machine gets the generous budget).
// Wave 12: a fresh harness vault gets the 16 demo requests at startup (the seeder
// runs — the pre-seeded GitLab config folder no longer blocks it), so "non-empty"
// is no longer a sufficient exit condition for the COLLECTOR checks: pass a
// `ready(list)` predicate to wait for the specific externalIds instead.
const pollList = async (taskType, tries = 60, ready = null) => {
    for (let i = 0; i < tries; i++) {
        const list = await getJson(`/api/requests?taskType=${taskType}&limit=50`);
        if (Array.isArray(list) && list.length && (!ready || ready(list))) return list;
        await sleep(500);
    }
    return [];
};
const byExt = (list, ext) => (list || []).find((r) => r.externalId === ext);

try {
    const problems = [];
    const mailIds = [
        'graph:inbox:msg-1001', 'graph:inbox:msg-1002', 'graph:inbox:msg-1003',
    ];
    // Wave 12: wait for the COLLECTED externalIds (not merely a non-empty list —
    // the demo-seeded vault already carries Mails demo requests at startup).
    const mails = await pollList('Mails', 60, (list) =>
        mailIds.every((ext) => list.some((r) => r.externalId === ext)));
    for (const ext of mailIds) {
        const hit = byExt(mails, ext);
        if (!hit) problems.push(`no Mails request with externalId ${ext} (collector did not file)`);
        else if (!['requested', 'proposed'].includes(hit.status)) {
            problems.push(`${ext} status=${JSON.stringify(hit.status)} (expected requested|proposed)`);
        }
    }
    // same ready-predicate as the Mails poll (demo seeding makes the raw list
    // non-empty at startup — wait for the CANNED item, not merely a non-empty list).
    const teams = await pollList('Teams', 60, (list) =>
        list.some((r) => r.externalId === 'graph:chat:19:fakechat1@thread.tacv2:19:msg_fake_1'));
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

// -- demo-seeding (§16 Wave 12): a FRESH vault is seeded at startup with exactly TWO
//    demo requests per known UI task type (one PENDING born-proposed — pointer in 02,
//    ≥2 actions — one DONE via proposed→rejected), marked "[Demo] " + source kind
//    `seed`. This proves the STARTUP WIRING end-to-end — most importantly that the
//    product's own collector-config seed folders (requests/<Type>/config.json, written
//    BEFORE the seeder runs) do NOT block the fresh-vault rule (a regression that
//    would have permanently disabled the feature in production). The marker file
//    (written only after ALL types succeeded) is the completion signal. ----------------
try {
    if ((process.env.REQUESTS__SEEDDEMOREQUESTS ?? 'true').toLowerCase() === 'false') {
        record('demo-seeding', true, 'SKIPPED — requests__seedDemoRequests=false (xUnit DemoRequestSeederTests cover the contract)');
    } else {
    const problems = [];
    const types = ['ToDo', 'Mails', 'Teams', 'JiraTickets', 'GitLab', 'ToBeDocumented', 'WorkLogSubmission', 'WikiDraft'];
    const markerPath = path.join(vaultDir, 'requests', '.demoSeed.json');
    // The seeder runs async after the vault rebuild — wait for the marker (the last
    // write of a successful seed pass; a partial pass leaves no marker → the budget
    // expires and the check fails loudly, which is the honest behaviour).
    let marker = null;
    for (let i = 0; i < 120 && marker === null; i++) {
        try {
            const m = JSON.parse(readFileSync(markerPath, 'utf8'));
            if (m && m.seededAt) marker = m;
        } catch { /* not written yet */ }
        if (marker === null) await sleep(500);
    }
    if (marker === null) problems.push('requests/.demoSeed.json missing after 60 s — the seeder never completed');
    else {
        if (!Array.isArray(marker.taskTypes) || marker.taskTypes.length !== 8)
            problems.push(`marker taskTypes=${JSON.stringify(marker.taskTypes)} (expected the 8 UI types)`);
        for (const t of types) {
            const list = (await getJson(`/api/requests?taskType=${t}&limit=50`)) ?? [];
            const demos = list.filter((r) => (r.subject ?? '').startsWith('[Demo] '));
            if (demos.length !== 2) { problems.push(`${t}: ${demos.length} demo request(s), expected 2`); continue; }
            const pending = demos.find((r) => r.status === 'proposed');
            const done = demos.find((r) => r.status === 'rejected');
            if (!pending) problems.push(`${t}: no proposed demo request (the pending one must sit in 02)`);
            if (!done) problems.push(`${t}: no rejected demo request (the done one)`);
            // sourceKind rides the DETAIL DTO for non-ToDo types (the list row gates
            // it to ToDo) — one detail probe per type is enough signal.
            if (pending) {
                const detail = await getJson(`/api/requests/${t}/${pending.id}`);
                if (detail?.sourceKind !== 'seed') problems.push(`${t}: demo pending sourceKind=${JSON.stringify(detail?.sourceKind)} (expected seed)`);
                if ((detail?.actions ?? []).length < 2) problems.push(`${t}: demo pending carries ${detail?.actions?.length ?? 0} action(s) (expected ≥2)`);
            }
        }
    }
    record('demo-seeding', problems.length === 0, problems.length === 0
        ? `fresh vault seeded at startup: 2 demo requests × 8 types (8 proposed w/ ≥2 actions + 8 rejected, "[Demo] " prefix, sourceKind=seed), marker requests/.demoSeed.json durable — collector-config folders did not block the fresh rule`
        : problems.join('; '));
    }
} catch (err) {
    record('demo-seeding', false, err.message);
}

// -- gitlab-collector-e2e (Wave 7a §14.1 row 7): the config-driven GitLab collector
//    (fake adapter, REQUESTS__COLLECTORS__GITLABFAKE__ENABLED=true + the run.sh
//    pre-seeded fake/proj project — the product seed ships an EMPTY project list,
//    the due gate only allows the startup poll inside a harness run) files the stale
//    MR + stale branch with STABLE externalIds; the fresh canned MR/branch are
//    dropped by the adapter's client-side staleness filter. -------------------------
try {
    const problems = [];
    // Convergent: the two items commit SEQUENTIALLY (one vault commit each) — a bare
    // non-empty poll can catch the intermediate state (1 of 2). Wait until both
    // externalIds are present (or the budget expires), then assert.
    let gitlab = await pollList('GitLab', 90);
    for (let i = 0; i < 30; i++) {
        const hasMr = gitlab.some((r) => r.externalId === 'gitlab:mr:fake/proj:7');
        const hasBranch = gitlab.some((r) => r.externalId === 'gitlab:branch:fake/proj:feature/old-thing');
        if (hasMr && hasBranch) break;
        await sleep(500);
        gitlab = await getJson('/api/requests?taskType=GitLab&limit=50') ?? [];
    }
    const mr = byExt(gitlab, 'gitlab:mr:fake/proj:7');
    const branch = byExt(gitlab, 'gitlab:branch:fake/proj:feature/old-thing');
    if (!mr) problems.push('no GitLab request with the stale-MR externalId gitlab:mr:fake/proj:7 (collector did not file)');
    if (!branch) problems.push('no GitLab request with the stale-branch externalId');
    for (const hit of [mr, branch].filter(Boolean)) {
        if (!['requested', 'proposed'].includes(hit.status)) {
            problems.push(`${hit.externalId} status=${JSON.stringify(hit.status)} (expected requested|proposed)`);
        }
    }
    // The fresh canned MR (iid 8, dated 2099) must NEVER file — the client-side
    // staleness filter is the proof (the fake ignores created_before).
    if (byExt(gitlab, 'gitlab:mr:fake/proj:8')) problems.push('the FRESH MR filed anyway (staleness filter broken)');
    // request.md carries the Views marker (the 7b saved-view-chips seam) + the
    // canned facts — read straight from the data folder.
    const mdOf = async (hit) => {
        const [y, m, d, seq] = hit.id.split('-');
        return readFileSync(path.join(vaultDir, 'requests', 'GitLab', 'Data', y, m, d, seq, 'request.md'), 'utf8');
    };
    if (mr) {
        try {
            const md = await mdOf(mr);
            if (!md.includes('Views: old-mrs')) problems.push('MR request.md lacks the "Views: old-mrs" marker');
            if (!md.includes('Refactor the export pipeline')) problems.push('MR request.md lacks the canned title');
        } catch (e) { problems.push(`GitLab MR data folder unreadable: ${e.message}`); }
    }
    if (branch) {
        try {
            const md = await mdOf(branch);
            if (!md.includes('Views: old-branches')) problems.push('branch request.md lacks the "Views: old-branches" marker');
        } catch (e) { problems.push(`GitLab branch data folder unreadable: ${e.message}`); }
    }
    record('gitlab-collector-e2e', problems.length === 0, problems.length === 0
        ? `gitlab-fake collector filed the stale MR (!7) + stale branch (feature/old-thing) with stable externalIds; fresh MR/branch filtered; Views markers + canned facts in request.md`
        : problems.join('; '));
} catch (err) {
    record('gitlab-collector-e2e', false, err.message);
}

// -- jira-extensibility (Wave 7a §14.1 row 7 DoD): a NEW task type built from ONLY
//    a config.json + a Skill.md dropped into the vault — no code, no recompile —
//    gets collected (jiraFake adapter) and PROPOSED by the running proposer loop.
//    The write is mid-run on purpose: a NEW task type has no due-gate history, so
//    the first collector scan after the write files it immediately. ----------------
try {
    const problems = [];
    const cfgDir = path.join(vaultDir, 'requests', 'MyJiraView');
    const skillDir = path.join(vaultDir, 'skills', 'QaProbeView');
    mkdirSync(cfgDir, { recursive: true });
    mkdirSync(skillDir, { recursive: true });
    writeFileSync(path.join(cfgDir, 'config.json'), JSON.stringify({
        taskType: 'MyJiraView',
        adapter: 'jira',
        pollIntervalMinutes: 1,
        settings: { 'view.qa': 'project = MP AND labels = Veracode' },
    }, null, 2) + '\n');
    writeFileSync(path.join(skillDir, 'Skill.md'), [
        '---',
        'name: QaProbeView',
        'purpose: "QA probe skill — the Wave-7a extensibility proof"',
        'whenToUse: "never in production"',
        'taskTypes: [MyJiraView]',
        'implementedBy: "none"',
        '---',
        '',
        '# Skill: QaProbeView',
        '',
        '## Input contract',
        'none',
        '',
        '## Validation rules',
        'none',
        '',
        '## Safety',
        'no side effects (implementedBy none)',
        '',
    ].join('\n'));

    // Convergent: the two items commit SEQUENTIALLY — wait until both landed.
    let list = await pollList('MyJiraView', 90);
    for (let i = 0; i < 30 && list.length !== 2; i++) {
        await sleep(500);
        list = await getJson('/api/requests?taskType=MyJiraView&limit=50') ?? [];
    }
    if (list.length !== 2) problems.push(`expected the 2 canned jira items (EVA-101/EVA-102), got ${list.length}`);
    for (const ext of ['jira:EVA-101', 'jira:EVA-102']) {
        if (!byExt(list, ext)) problems.push(`no MyJiraView request with ${ext}`);
    }
    // The proposer loop (3 s scan) moves the pointers 01 → 02: the MockProvider
    // answers the proposal prompt with a contract-valid proposal — no model, §13.
    let proposed = false;
    for (let i = 0; i < 60 && !proposed; i++) {
        const cur = await getJson('/api/requests?taskType=MyJiraView&limit=50');
        if (Array.isArray(cur) && cur.length === 2 && cur.every((r) => r.status === 'proposed')) {
            proposed = true;
            break;
        }
        await sleep(500);
    }
    if (!proposed) problems.push('the proposer loop never moved MyJiraView 01 → 02 (proposal missing)');
    // The 02 pointers are the durable proof.
    try {
        const ptrDir = path.join(vaultDir, 'requests', 'MyJiraView', 'Workflow', '02-AiActionProposals');
        const ptrs = readdirSync(ptrDir).filter((f) => f.endsWith('.ptr'));
        if (ptrs.length !== 2) problems.push(`02-AiActionProposals holds ${ptrs.length} pointer(s), expected 2`);
    } catch (e) { problems.push(`MyJiraView 02 folder unreadable: ${e.message}`); }
    record('jira-extensibility', problems.length === 0, problems.length === 0
        ? `NEW task type from config.json + Skill.md ONLY → jiraFake collected 2 items → proposer loop proposed both (01 → 02 pointers durable) — the §14.1 row 7 extensibility DoD`
        : problems.join('; '));
} catch (err) {
    record('jira-extensibility', false, err.message);
}

// -- jira-create-issue-e2e (Wave 7a §6.8/§14.1 row 7): the jira.create_issue handler
//    end-to-end through the REAL pipeline — manual intake → proposal → approve →
//    executor → fake JIRA → the created issue key in the action outcome.
//    Real JIRA traffic verifies on Windows (§14.1 row 7); this proves the wiring.
//    If the proposer wins the race, refine its proposal to the Jira create skill.
try {
    const problems = [];
    let reqId = null;
    for (let attempt = 0; attempt < 3 && !reqId; attempt++) {
        const subject = `${unique} create_issue proof${attempt ? `-${attempt}` : ''}`;
        const intake = await postJson('/api/requests', {
            taskType: 'JiraTickets',
            subject,
            body: 'Harness proof for the jira.create_issue handler.',
        });
        if (intake.code !== 201 || !intake.body?.id) {
            problems.push(`intake → HTTP ${intake.code} ${JSON.stringify(intake.body)?.slice(0, 120)}`);
            break;
        }
        const id = intake.body.id;
        const qaPayload = [
            'title: "QA probe: jira.create_issue end-to-end"',
            'body: "Filed by the Wave-7a harness proof."',
            'issuetype: Task',
            'labels: qa-probe, wave7a',
        ].join('\n');
        const propose = await sendJson('POST', `/api/requests/JiraTickets/${id}/propose`, {
            actions: [{ skill: 'jira.create_issue', summary: 'Create the QA probe issue', payload: qaPayload }],
        });
        if (propose.code === 200) {
            reqId = id; // the seam won the race — its proposal is in
        } else if (propose.code === 409) {
            const refine = await sendJson('PATCH', `/api/requests/JiraTickets/${id}/actions/action-01`, {
                skill: 'jira.create_issue', summary: 'Create the QA probe issue', payload: qaPayload,
            });
            if (refine.code === 200) reqId = id;
            else await sendJson('POST', `/api/requests/JiraTickets/${id}/reject`, {});
        } else {
            problems.push(`propose → HTTP ${propose.code} ${JSON.stringify(propose.json)?.slice(0, 120)}`);
            break;
        }
    }
    if (!reqId && problems.length === 0)
        problems.push('could not land the jira.create_issue proposal (proposer loop raced 3×)');

    if (reqId) {
        const approve = await sendJson('POST', `/api/requests/JiraTickets/${reqId}/approve`, { actions: ['action-01'] });
        if (approve.code !== 200) problems.push(`approve → HTTP ${approve.code} ${JSON.stringify(approve.json)?.slice(0, 120)}`);
        const done = await pollRequestStatus('JiraTickets', reqId, ['completed', 'failed']);
        if (!done) problems.push('request never reached a terminal state (executor loop)');
        else {
            if (done.status !== 'completed') problems.push(`final status '${done.status}' (expected completed)`);
            const a1 = (done.actions || []).find((a) => a.id === 'action-01');
            if (a1?.status !== 'executed') problems.push(`action-01 status '${a1?.status}' (expected executed)`);
            else if (!(a1.result ?? '').includes('EVAFAKE-1')) {
                problems.push(`action-01 result '${(a1.result ?? '').slice(0, 120)}' lacks the created issue key (EVAFAKE-1)`);
            }
        }
    }
    record('jira-create-issue-e2e', problems.length === 0, problems.length === 0
        ? `manual intake → proposal (seam) → approve → executor → fake JIRA created EVAFAKE-1; the action outcome carries the issue key`
        : problems.join('; '));
} catch (err) {
    record('jira-create-issue-e2e', false, err.message);
}

// -- counter-backlog (Phase 10E-c, §5.6; PENDING semantics per the 2027-01-01 §16 row):
//    the mail/teams tiles count PENDING requests — API value must equal the sum of the
//    top-level .ptr counts across the workflow stages 01-Requests + 02-AiActionProposals
//    + 03-ApprovedActions (quarantine subfolders are never counted; missing stage = 0;
//    event-driven refresh converges; the proposer may move pointers meanwhile, so the
//    comparison retries until both sides agree). ------------------------------------------------------
try {
    const countPtrs = (taskType) => {
        let total = 0;
        for (const stage of ['01-Requests', '02-AiActionProposals', '03-ApprovedActions']) {
            const dir = path.join(vaultDir, 'requests', taskType, 'Workflow', stage);
            try { total += readdirSync(dir).filter((f) => f.endsWith('.ptr')).length; }
            catch { /* missing stage folder contributes 0 */ }
        }
        return total;
    };
    let consistent = false;
    let detail = '';
    // Wave 7a: jira_new/roadmap_ready JOINED the backlog-owned tiles (the JIRA mock
    // providers retired) — all four tiles are compared against the vault.
    const tiles2check = [
        { tile: 'mail', taskType: 'Mails' },
        { tile: 'teams', taskType: 'Teams' },
        { tile: 'jira_new', taskType: 'JiraTickets' },
        { tile: 'roadmap_ready', taskType: 'RoadmapReady' },
    ];
    for (let i = 0; i < 40 && !consistent; i++) {
        const state = await getJson('/api/state');
        const tiles = Object.fromEntries((state?.counters || []).map((c) => [c.id, c]));
        const parts = [];
        let allMatch = true;
        for (const { tile, taskType } of tiles2check) {
            const vaultCount = countPtrs(taskType);
            const apiValue = tiles[tile]?.value;
            parts.push(`${tile}=${JSON.stringify(apiValue)}/${vaultCount}`);
            if (apiValue !== vaultCount || tiles[tile]?.stale) allMatch = false;
        }
        detail = parts.join(' ');
        if (allMatch) {
            consistent = true;
            break;
        }
        await sleep(500);
    }
    record('counter-backlog', consistent, consistent
        ? `mail/teams/jira_new/roadmap_ready tiles = pending (01+02+03 pointers) (${detail}); event-driven cache refresh consistent with the vault`
        : `tiles never matched the vault pending count: ${detail}`);
} catch (err) {
    record('counter-backlog', false, err.message);
}

// -- requests-counts-full-set (Wave 9, §5.1/§16): GET /api/requests/counts returns
//    the FULL type union (code-registered TaskTypeNames.Known ∪ collector-seeder
//    defaults ∪ present folders) — every known type renders ONE widget icon even on
//    a fresh vault (missing folder = backlog 0, never a missing icon). ----------------
try {
    const counts = await getJson('/api/requests/counts');
    const known = ['Voice', 'WikiDraft', 'TodoFollowUp', 'ToDo', 'WorkLogSubmission', 'ToBeDocumented'];
    const seeded = ['Mails', 'Teams', 'JiraTickets', 'RoadmapReady', 'GitLab'];
    const problems = [];
    for (const t of [...known, ...seeded]) {
        if (typeof counts?.[t] !== 'number' || counts[t] < 0)
            problems.push(`${t}=${JSON.stringify(counts?.[t])} (expected non-negative int)`);
    }
    record('requests-counts-full-set', problems.length === 0, problems.length === 0
        ? `GET /api/requests/counts → all ${known.length + seeded.length} known + seeded types present with non-negative backlog (widget icon row always complete, §5.1 Wave 9)`
        : problems.join('; '));
} catch (err) {
    record('requests-counts-full-set', false, err.message);
}

// -- worklog-submission-e2e (Wave 6, §6.10/§16 row 1092; Wave 7a flip): the
//    built-in daily collector — seeded manual worklog entry (+ Jira ticket) → the
//    e2e-gated collect seam (force bypasses the hour gate, time-of-day independent)
//    → born-proposed request (02 pointer, FIXED sequence 00000, request.md = the
//    day's worklog, proposal.md = the AI cleanup, the two deterministic actions)
//    → approve BOTH → Wave 7a: action-01 books the REAL Tempo submission through
//    the jiraFake seam (the run.sh pre-seeded CLOSED timed entry carries EVA-4711 —
//    POST /api/worklog entries stay open with honest zero duration and are skipped;
//    the no-fake honest failure path stays xUnit-covered), action-02 creates a REAL
//    wiki entry; both succeed → the request finalizes 'completed'. The loop itself
//    is disabled in the harness (requests__worklogSubmission__enabled=false) so the
//    seam drives it deterministically; the loop is xUnit-covered.
//    Same-day dedup re-proven with a second collect call. -----------------------
try {
    const problems = [];
    const day = new Date().toISOString().slice(0, 10); // the collector's UTC day anchor
    const entryText = `${unique} wave6 submission task`;
    let submittedId = null;

    // 1. Seed a manual worklog entry WITH a Jira ticket (the Tempo anchor, §6.1).
    const seeded = await postJson('/api/worklog', { text: entryText, jiraTicket: 'EVA-4711' });
    if (seeded.code !== 201) problems.push(`POST /api/worklog → HTTP ${seeded.code} ${JSON.stringify(seeded.body)?.slice(0, 120)}`);

    // 2. Trigger the collect seam (requests:e2e gated; force bypasses the hour gate).
    const collect = await sendJson('POST', '/api/requests/worklog-submission/collect', { force: true });
    if (collect.code !== 200 || collect.json?.created !== true) {
        problems.push(`collect seam → HTTP ${collect.code} ${JSON.stringify(collect.json)?.slice(0, 160)}`);
    } else {
        submittedId = collect.json.requestId;
        if (!submittedId?.endsWith('-00000')) problems.push(`requestId '${submittedId}' lacks the FIXED 00000 sequence (§16)`);

        // 3. Vault shape: pointer in 02, fixed-sequence data folder, all five files.
        const [y, m, d, seq] = (submittedId ?? '').split('-');
        const dataDir = path.join(vaultDir, 'requests', 'WorkLogSubmission', 'Data', y, m, d, seq);
        const ptrDir = path.join(vaultDir, 'requests', 'WorkLogSubmission', 'Workflow', '02-AiActionProposals');
        let ptrOk = false;
        try { ptrOk = readdirSync(ptrDir).includes(`${submittedId}.ptr`); } catch { /* reported below */ }
        if (!ptrOk) problems.push('no 02-AiActionProposals pointer for the born-proposed request');
        for (const f of ['metadata.json', 'request.md', 'proposal.md', 'action-01.md', 'action-02.md']) {
            let ok = false;
            try { ok = readdirSync(dataDir).includes(f); } catch { /* reported below */ }
            if (!ok) problems.push(`data folder lacks ${f}`);
        }

        // 4. Content: request.md = the day's worklog (entry + ticket), proposal.md
        //    always lands a file, the two deterministic actions carry the right skills.
        try {
            const reqMd = readFileSync(path.join(dataDir, 'request.md'), 'utf8');
            if (!reqMd.includes(entryText)) problems.push('request.md lacks the seeded entry text');
            if (!reqMd.includes('EVA-4711')) problems.push('request.md lacks the Jira ticket (Tempo anchor)');
            const proposal = readFileSync(path.join(dataDir, 'proposal.md'), 'utf8');
            if (!proposal.trim()) problems.push('proposal.md is empty (the cleanup leg must always land a file)');
            const a01 = readFileSync(path.join(dataDir, 'action-01.md'), 'utf8');
            if (!a01.includes('jira.tempo.submit')) problems.push('action-01 is not jira.tempo.submit');
            const a02 = readFileSync(path.join(dataDir, 'action-02.md'), 'utf8');
            if (!a02.includes('worklog.report')) problems.push('action-02 is not worklog.report');
        } catch (e) { problems.push(`vault content unreadable: ${e.message}`); }

        // 5. Dedup on the DATE: a second same-day pass reports already-collected.
        const again = await sendJson('POST', '/api/requests/worklog-submission/collect', { force: true });
        if (again.json?.reason !== 'already-collected') problems.push(`second collect → reason '${again.json?.reason}' (expected already-collected)`);

        // 6. Approve BOTH actions in ONE subset approve — Wave 7a: action-01 books
        //    the REAL Tempo submission through the jiraFake seam (the pre-seeded
        //    CLOSED timed entry carries EVA-4711; the open POSTed entry contributes
        //    honest zero duration inside the same ticket group), action-02 creates
        //    the REAL wiki entry → the request finalizes 'completed'.
        const approve = await sendJson('POST', `/api/requests/WorkLogSubmission/${submittedId}/approve`, { actions: ['action-01', 'action-02'] });
        if (approve.code !== 200) problems.push(`approve → HTTP ${approve.code} ${JSON.stringify(approve.json)?.slice(0, 120)}`);
        const done = await pollRequestStatus('WorkLogSubmission', submittedId, ['completed', 'failed']);
        if (!done) problems.push('request never reached a terminal state (executor loop)');
        else {
            if (done.status !== 'completed') problems.push(`final status '${done.status}' (expected completed — action-01 books the real Tempo submission via the fake seam)`);
            const a1 = (done.actions || []).find((a) => a.id === 'action-01');
            const a2 = (done.actions || []).find((a) => a.id === 'action-02');
            if (a1?.status !== 'executed') problems.push(`action-01 status '${a1?.status}' (expected executed)`);
            else if (!/Submitted 1 worklog\(s\) to Tempo/.test(a1.result ?? '') || !(a1.result ?? '').includes('EVA-4711')) {
                problems.push(`action-01 result '${(a1.result ?? '').slice(0, 120)}' lacks the Tempo submission outcome (Submitted 1 worklog(s) to Tempo … EVA-4711)`);
            }
            if (a2?.status !== 'executed') problems.push(`action-02 status '${a2?.status}' (expected executed)`);
            else if (!/Wiki report created/.test(a2.result ?? '')) problems.push(`action-02 result '${(a2.result ?? '').slice(0, 120)}' lacks the wiki outcome`);
        }

        // 7. The wiki entry is REAL: listed via the API, titled for the day.
        let wikiFound = false;
        for (let i = 0; i < 20 && !wikiFound; i++) {
            const wiki = await getJson('/api/wiki');
            wikiFound = (Array.isArray(wiki) ? wiki : []).some((e) => e.title === `Worklog ${day}`);
            if (!wikiFound) await sleep(500);
        }
        if (!wikiFound) problems.push(`no wiki entry titled "Worklog ${day}" (action-02 target wiki)`);
    }
    record('worklog-submission-e2e', problems.length === 0, problems.length === 0
        ? `manual entry (+EVA-4711) → collect seam (force) → born-proposed WorkLogSubmission/${submittedId} (02 pointer, 00000, request.md entry+ticket, proposal.md, 2 actions); dedup re-proven; approve both → action-01 REAL Tempo submission via jiraFake (Submitted 1 worklog(s) … EVA-4711) + action-02 REAL wiki entry "Worklog ${day}"; request finalized completed`
        : problems.join('; '));
} catch (err) {
    record('worklog-submission-e2e', false, err.message);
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
        await page.waitForSelector('.eva-tab-btn', { timeout: 10000 });

        // Wave 5b: the last tab is remembered in localStorage — checks that need a
        // specific tab CLICK it (bounded retry; a dead circuit fails here) instead of
        // relying on the default.
        const clickTab = async (targetPage, name) => {
            const btn = targetPage.locator('.eva-tab-btn', { hasText: name });
            await btn.click();
            let active = false;
            for (let attempt = 0; attempt < 10 && !active; attempt++) {
                if (attempt > 0) await btn.click({ trial: false }).catch(() => {});
                active = await targetPage.evaluate((n) => {
                    const b = [...document.querySelectorAll('.eva-tab-btn')].find((x) => x.textContent.includes(n));
                    return !!b && b.classList.contains('active');
                }, name);
                if (!active) await sleep(300);
            }
            return active;
        };
        // Wave 5b (CR 2026-12-25): NO app title in the header — the maximized view is
        // the tab bar + the active panel, nothing else.
        const headerCount = await page.locator('.eva-header, .eva-logo, .eva-subtitle').count();
        if (headerCount > 0) throw new Error(`header title elements still render (${headerCount}) — CR requires no app title`);
        // §5.5: FOUR tabs in this order — Requests · Chats · Wiki · WorkLog. There is
        // NO dedicated Todo tab (todos live in the Requests tab as task type ToDo).
        const tabTexts = (await page.locator('.eva-tab-btn').allTextContents()).map((t) => t.trim());
        if (tabTexts.length !== 4) throw new Error(`expected 4 tab buttons, got ${tabTexts.length}: ${JSON.stringify(tabTexts)}`);
        if (!tabTexts[0].includes('Requests') || !tabTexts[1].includes('Chat')
            || !tabTexts[2].includes('Wiki') || !tabTexts[3].includes('Work Log')) {
            throw new Error(`tab order wrong (expected Requests · Chat · Wiki · WorkLog): ${JSON.stringify(tabTexts)}`);
        }
        if (tabTexts.some((t) => /\bTODO\b/.test(t))) {
            throw new Error(`dedicated TODO tab still renders (Wave 5b dissolved it): ${JSON.stringify(tabTexts)}`);
        }

        // C1 regression guard: blazor.web.js must execute AND a click must switch tabs.
        // (With a 404'd blazor.web.js every assertion above still passes on the SSR
        // DOM — only the circuit-dependent steps below catch an inert page.)
        try {
            await page.waitForFunction(() => !!window.Blazor, undefined, { timeout: 15000 });
            const before = await page.evaluate(() =>
                [...document.querySelectorAll('.eva-tab-btn')].map((b) => ({ text: b.textContent.trim(), active: b.classList.contains('active') })));
            const chatBtn = page.locator('.eva-tab-btn', { hasText: 'Chat' });
            await chatBtn.click();
            // The circuit may still be attaching handlers; retry the click until the
            // active state actually moves (bounded — a dead circuit fails here).
            let moved = false;
            for (let attempt = 0; attempt < 10 && !moved; attempt++) {
                if (attempt > 0) await chatBtn.click({ trial: false }).catch(() => {});
                moved = await page.evaluate(() => {
                    const btn = [...document.querySelectorAll('.eva-tab-btn')].find((b) => b.textContent.includes('Chat'));
                    return !!btn && btn.classList.contains('active') && btn.getAttribute('aria-selected') === 'true';
                });
                if (!moved) await sleep(300);
            }
            if (!moved) throw new Error('Chat tab did not become active after 10 clicks — circuit is inert');
            const panels = await page.evaluate(() =>
                [...document.querySelectorAll('.eva-tabpage')].map((p) => p.style.display));
            const visible = panels.filter((d) => d === 'flex');
            if (visible.length !== 1) throw new Error(`expected exactly one visible panel after tab switch, got ${visible.length} (${panels.join(',')})`);
            const activeBtn = before.find((b) => b.active);
            record('blazor-interactive', true,
                `window.Blazor up; Chat click moved .active/aria-selected (was '${activeBtn?.text ?? '?'}'); one panel visible (${panels.join(',')})`);
        } catch (err) {
            record('blazor-interactive', false, err.message);
        }

        // Main shot: the new default view — Requests tab with its ToDo subtab (§5.5).
        await clickTab(page, 'Requests').catch(() => {});
        await page.waitForSelector('.request-panel', { timeout: 15000 }).catch(() => {});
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
            // scoped: .worklog-toolbar is a SHARED class (WorkLog + Wiki + Requests
            // filter bars) and the Requests panel now sits first in the DOM — an
            // unscoped wait would grab the hidden Requests toolbar instead.
            await page.waitForSelector('.worklog-panel .worklog-toolbar', { timeout: 15000 });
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

        // -- Wave 12 (§5.5): the todo surface IS the shared request workspace —
        // quick-add lives in the ToDo overview toolbar, rows are workspace rows.
        // The Wave-12 removals must be ABSENT: no todo-panel, no suggestion band,
        // no per-row "Do it" (the direct-execution affordance left the UI; the API
        // seam stays for chat-confirm/reminders — proven below at API level:
        // POST /api/actions/{actionId}/execute?todoId= flips the action to executed
        // WITHOUT moving the request's stage, no pointer to 03).
        try {
            await page.goto(`${base}/`, { waitUntil: 'load', timeout: 20000 });
            // §5.5: a previous check may have left another tab in localStorage —
            // click into Requests explicitly, then prove the ToDo subtab is the
            // default subtab of that tab.
            if (!await clickTab(page, 'Requests')) throw new Error('Requests tab did not become active — circuit is inert');
            await page.waitForSelector('.request-panel .request-subtabs', { timeout: 15000 });
            await page.waitForSelector('.request-panel .request-workspace', { timeout: 15000 });
            await page.waitForSelector('.request-panel .request-overview', { timeout: 15000 });
            await page.waitForSelector('.request-panel .todo-toolbar', { timeout: 15000 });
            const subtabActive = await page.evaluate(() => {
                const btn = [...document.querySelectorAll('.request-subtab')].find((b) => b.classList.contains('active'));
                return btn?.textContent ?? '';
            });
            if (!/ToDo/.test(subtabActive)) throw new Error(`ToDo subtab not active by default (got '${subtabActive}')`);

            // the Wave-12 dead surfaces must not render anywhere in the panel
            const dead = await page.evaluate(() => ({
                todoPanel: document.querySelectorAll('.todo-panel').length,
                suggestions: document.querySelectorAll('.request-suggestions').length,
                doit: document.querySelectorAll('.todo-doit').length,
                filetabs: document.querySelectorAll('.request-filetab').length,
            }));
            if (dead.todoPanel || dead.suggestions || dead.doit || dead.filetabs)
                throw new Error(`Wave-12 dead surfaces still render: ${JSON.stringify(dead)}`);

            // quick-add through the UI → the row lands in the workspace overview
            await page.fill('.todo-quickadd', `${unique}-ui`);
            await page.click('.request-panel .todo-actions .worklog-btn.primary');
            await page.waitForSelector(`.request-overview-list .request-row:has-text("${unique}-ui")`, { timeout: 15000 });

            // OVERVIEW shot BEFORE the detail opens (wave12e/f bug: this shot was taken
            // after the double-click, duplicating todo-detail-screenshot.png byte for
            // byte — the ui-review never saw the ToDo overview at all).
            await page.screenshot({ path: path.join(outDirArg, 'todo-screenshot.png'), fullPage: true });
            shots.todo = true;

            // double-click opens the detail workspace tab — exactly the five §5.5 sections
            await page.locator(`.request-overview-list .request-row:has-text("${unique}-ui")`).first().dblclick();
            await page.waitForSelector('.request-panel .request-wstab-detail.active', { timeout: 10000 });
            // the inner workspace renders asynchronously (detail fetch + generation guard);
            // sampling right after the outer tab activates reads tabs: [] (race, runs c+d).
            await page.waitForFunction(() => document.querySelectorAll('.request-panel .request-detail-tab').length >= 5, { timeout: 15000 });
            const detailTabs = await page.locator('.request-panel .request-detail-tab').allTextContents();
            for (const expected of ['Metadata', 'Request', 'Proposal', 'Actions', 'Logs']) {
                if (!detailTabs.some((t) => t.includes(expected)))
                    throw new Error(`detail tab '${expected}' missing (tabs: ${JSON.stringify(detailTabs)})`);
            }
            await page.screenshot({ path: path.join(outDirArg, 'todo-detail-screenshot.png'), fullPage: true });
            shots.todoDetail = true;

            // API-level proof of the DIRECT execution seam (§16 Wave 5a): a due todo
            // gets the reminder proposal (headless-safe); execute it directly — the
            // action flips to executed, the outcome books onto action-NN.md + log.jsonl,
            // and the request's stage does NOT move (still proposed, no 03 pointer).
            const doit = await postJson('/api/todos', { title: `${unique}-uideit`, due: '2027-06-01' });
            if (doit.code !== 201) throw new Error(`doit todo create → HTTP ${doit.code}`);
            const doitId = doit.body.id;
            const doitReq = await getJson(`/api/requests/ToDo/${doitId}`);
            const act = (doitReq?.actions || []).find((a) => a.skill === 'todo.schedule_reminder');
            if (!act) throw new Error(`no reminder action on the todo request (actions=${JSON.stringify(doitReq?.actions?.map((a) => a.skill))})`);

            const exec = await sendJson('POST', `/api/actions/${encodeURIComponent(act.id)}/execute?todoId=${encodeURIComponent(doitId)}`, {});
            if (exec.code !== 200) throw new Error(`direct execute → HTTP ${exec.code} ${JSON.stringify(exec.json)?.slice(0, 120)}`);

            // the action reaches 'executed' on the request (stage stays proposed)
            let executedAction = null;
            for (let i = 0; i < 60 && !executedAction; i++) {
                const d = await getJson(`/api/requests/ToDo/${doitId}`);
                executedAction = (d?.actions || []).find((a) => a.id === act.id && a.status === 'executed');
                if (!executedAction) await sleep(500);
            }
            const uiProblems = [];
            if (!executedAction) {
                uiProblems.push('direct-executed action never reached status=executed');
            } else {
                const after = await getJson(`/api/requests/ToDo/${doitId}`);
                if (after?.status !== 'proposed') {
                    uiProblems.push(`request stage moved to '${after?.status}' (expected 'proposed' — direct booking never moves the pointer, §16 Wave 5a)`);
                }
                if (!/reminder/i.test(executedAction.result ?? '')) {
                    uiProblems.push(`executed action result '${(executedAction.result ?? '').slice(0, 80)}' lacks the reminder outcome`);
                }
            }
            record('todo-ui', uiProblems.length === 0, uiProblems.length === 0
                ? `Requests tab → ToDo subtab (default): shared workspace (dead surfaces absent), quick-add row → double-click → 5 detail tabs → todo-screenshot.png/todo-detail-screenshot.png; API: direct execute flipped the reminder action to executed, outcome booked, request stage stayed proposed (§16 Wave 5a + Wave 12)`
                : uiProblems.join('; '));
            // cleanup (the voice todo stays — DoD evidence; the vault dir is run-isolated)
            await deleteJson(`/api/todos/${doitId}`);
        } catch (err) {
            record('todo-ui', false, err.message);
        }

        // -- todo-approve-live (Wave 12 rewrite of the Wave-5b m1 "waiting cue"
        //    check): the row-level "waiting in 03" cue + "Do it" strip are GONE with
        //    the old todo panel — the honest state now lives in the workspace row's
        //    status chip (class = status), refreshed LIVE via SSE (no reload). The
        //    check proves the lifecycle is visible with ZERO direct-execution
        //    affordances: create a due todo → approve via the API → the overview row
        //    flips its chip to approved. The executor loop (requests__executeScanSeconds=2)
        //    books it within ~2 s, so the transient window is raced with fresh todos
        //    (the original check's discipline); losing the race to the executor is
        //    an accepted fallback (the row honestly moved to the Done view). --------
        try {
            await page.goto(`${base}/`, { waitUntil: 'load', timeout: 20000 });
            if (!await clickTab(page, 'Requests')) throw new Error('Requests tab did not become active — circuit is inert');
            await page.waitForSelector('.request-panel .request-workspace', { timeout: 15000 });

            let caught = false;
            let caughtTitle = '';
            let executorWon = false;
            for (let attempt = 0; attempt < 5 && !caught && !executorWon; attempt++) {
                const title = `${unique}-wait-${attempt}`;
                const created = await postJson('/api/todos', { title, due: '2027-06-01' });
                if (created.code !== 201) throw new Error(`todo create → HTTP ${created.code}`);
                const approve = await sendJson('POST', `/api/requests/ToDo/${created.body.id}/approve`, {});
                if (approve.code !== 200) throw new Error(`approve → HTTP ${approve.code} ${JSON.stringify(approve.json)?.slice(0, 120)}`);
                // NO reload — poll the row's chip (class = status) for the transient
                // approved state; the SSE loop must deliver it without a refresh.
                const row = page.locator(`.request-overview-list .request-row:has-text("${title}")`);
                let seenApproved = false;
                for (let i = 0; i < 30 && !seenApproved; i++) {
                    if (await row.locator('.request-status-chip.approved').count() > 0) { seenApproved = true; break; }
                    if (await row.count() === 0) break; // the executor booked it already → done view
                    await sleep(300);
                }
                if (seenApproved) { caught = true; caughtTitle = title; }
                else if (await row.count() === 0) executorWon = true;
                // still pending-rendered but no approved chip yet → next attempt
            }
            if (!caught && !executorWon)
                throw new Error('the approved state never rendered across 5 approve→UI cycles');
            // The Wave-12 invariant: the direct-execution affordance is gone everywhere.
            const doitCount = await page.evaluate(() =>
                document.querySelectorAll('.todo-doit, .request-action-approve, .todo-panel').length);
            if (doitCount > 0) throw new Error(`${doitCount} direct-execution affordance(s) still render`);
            await page.screenshot({ path: path.join(outDirArg, 'todo-waiting-screenshot.png'), fullPage: true });
            record('todo-approve-live', true, caught
                ? `todo "${caughtTitle}" row chip flipped to approved LIVE via SSE (no reload), zero direct-execution affordances (m1 lineage) → todo-waiting-screenshot.png`
                : `the executor booked before the first paint on all 5 attempts (row moved to the Done view honestly); zero direct-execution affordances → todo-waiting-screenshot.png`);
        } catch (err) {
            record('todo-approve-live', false, err.message);
        }

        // -- todo-voice-accept: Wave 5a (§16) — the voice extraction pass files a ToDo
        // request DIRECTLY (source=voice; the legacy Voice-request hop is gone). The
        // §5.4 DoD: the voice todo appears with its ≥1 proposal, and approving the
        // todo's own request runs the suggestion through the executor (SPECS2 §7).
        // The deterministic fallback for a due-less voice todo is text.copy — which
        // needs wl-copy/xclip (absent in a headless harness): the check asserts the
        // FULL pipeline (approve → executor → outcome booked → terminal) and accepts
        // the honest outcome either way — completed where a clipboard tool exists,
        // failed with the "no clipboard tool" outcome on headless (same seam, same
        // proof of the approve→execute→book path; the reminder execution leg is
        // proven headless-safe by todo-doit / chat-confirm-bound).
        try {
            let vt = null;
            for (let i = 0; i < 40 && !vt; i++) {
                const vtList = await getJson('/api/todos?q=quarterly');
                vt = (Array.isArray(vtList) ? vtList : []).find((t) => t.source === 'voice');
                if (!vt) await sleep(500);
            }
            if (!vt) throw new Error('no source=voice todo after the voice E2E seam (§5.4)');

            const vtProblems = [];
            const vtReq = await getJson(`/api/requests/ToDo/${vt.id}`);
            const vtActions = vtReq?.actions?.length ?? 0;
            if (vtActions < 1) vtProblems.push('voice todo carries no proposal on its request (§5.5)');
            if (vtReq?.sourceKind !== 'voice') vtProblems.push(`sourceKind=${vtReq?.sourceKind} (expected voice)`);

            const vtApprove = await sendJson('POST', `/api/requests/ToDo/${vt.id}/approve`, {});
            if (vtApprove.code !== 200) vtProblems.push(`approve → HTTP ${vtApprove.code}`);
            const vtDone = await pollRequestStatus('ToDo', vt.id, ['completed', 'failed'], 60);
            if (!vtDone) vtProblems.push('request never reached a terminal state (executor loop)');
            else if (vtDone.status === 'failed') {
                // Headless-honest failure is ONLY acceptable with the clipboard outcome.
                const vtAct = (vtDone.actions || [])[0];
                if (!/no clipboard tool/i.test(vtAct?.result ?? '')) {
                    vtProblems.push(`failed with unexpected outcome '${(vtAct?.result ?? '').slice(0, 80)}'`);
                }
            }
            const vtOutcome = vtDone?.status === 'completed'
                ? 'completed (clipboard tool present)'
                : vtDone?.status === 'failed'
                    ? 'failed — "no clipboard tool" (headless-honest; completed on a desktop)'
                    : 'no terminal state';
            record('todo-voice-accept', vtProblems.length === 0, vtProblems.length === 0
                ? `voice E2E → ToDo request source=voice "${(vt?.title ?? '').slice(0, 60)}" with ${vtActions} proposal(s) → approve → executor ran ${(vtDone?.actions?.[0]?.skill ?? '?')} → ${vtOutcome} (§5.4 DoD)`
                : vtProblems.join('; '));
        } catch (err) {
            record('todo-voice-accept', false, err.message);
        }

        // -- Wave 12 requests-ui (§5.5 Tab 1 shared workspace): the subtab bar with
        // NN backlog counts, the Wave-7a collected Jira/GitLab items, the workspace
        // detail of the completed lifecycle request (taskType General — a DYNAMIC
        // subtab) and the SSE-driven live refresh. The demo-seeded vault adds two
        // [Demo] requests to every fixed subtab (pending + done) — the chip
        // comparisons therefore run under the All filter (full API-list scope) and
        // the status filter itself gets a live exercise (Pending → Done → All).
        try {
            await page.goto(`${base}/`, { waitUntil: 'load', timeout: 20000 });
            // §5.5: a previous check may have left another tab in localStorage —
            // click into Requests explicitly (the circuit proof).
            if (!await clickTab(page, 'Requests')) throw new Error('Requests tab did not become active — circuit is inert');
            await page.waitForSelector('.request-panel', { timeout: 15000 });
            await page.waitForSelector('.request-panel .request-subtabs', { timeout: 15000 });
            const problems = [];

            // the fixed subtab set (§5.5): ToDo · E-Mails · Teams · Jira · GitLab ·
            // ToBeDocumented · WorkLogSubmissions · WikiDraft — each "Name NN".
            // C13 (ui-review): the EN labels are FRIENDLY renderings of the task-type
            // identifiers ("To Be Documented", "Work Log Submissions") — presentation
            // wins over the raw §5.5 identifiers; the harness follows the labels.
            const subtabs = await page.locator('.request-panel .request-subtab').allTextContents();
            for (const expected of ['ToDo', 'E-Mails', 'Teams', 'Jira', 'GitLab', 'To Be Documented', 'Work Log Submissions', 'WikiDraft']) {
                if (!subtabs.some((t) => t.includes(expected))) problems.push(`subtab '${expected}' missing (bar: ${JSON.stringify(subtabs)})`);
            }
            // every subtab carries a numeric NN count
            const counts = await page.locator('.request-panel .request-subtab-count').allTextContents();
            if (counts.some((c) => !/^\d+$/.test(c.trim()))) problems.push(`non-numeric subtab counts: ${JSON.stringify(counts)}`);

            // Wave 7a: the Jira/GitLab adapters LANDED (§14.1 row 7) — the subtabs
            // render the collector's filed items (the fake seam proves the wiring):
            // the Jira subtab carries the canned JQL-view issues, the GitLab subtab
            // the stale MR + stale branch. (The Wave-5b not-configured pane with its
            // placeholder view chips is SUPERSEDED — 7b renders the per-item
            // saved-view chips from the RequestDto.view projection.)
            await page.locator('.request-panel .request-subtab', { hasText: 'Jira' }).first().click();
            try {
                await page.waitForSelector('.request-panel .request-row:has-text("Veracode scan findings")', { timeout: 10000 });
            } catch {
                problems.push('Jira subtab shows no collected item (Veracode scan findings — the jiraFake did not land in the UI)');
            }
            // H2 (Wave-7a fixes, QA): the collected JIRA items get their OWN shot —
            // reviewers see the real surface, not just a selector pass.
            try {
                await page.screenshot({ path: path.join(outDirArg, 'jira-subtab-screenshot.png'), fullPage: true });
                console.log('jira-subtab-screenshot.png captured');
            } catch { /* the shot is evidence, not the assertion — the row wait above is */ }

            // Wave 12: the status filter is server-side (page endpoint) — exercise it
            // live: Done shows ONLY the done-set demo request, All converges on the
            // full API list (the chip comparisons below mirror that scope).
            try {
                await page.locator('.request-panel .request-filter[data-filter="done"]').click();
                await page.waitForSelector('.request-panel .request-row:has-text("demo — done")', { timeout: 10000 });
                await page.locator('.request-panel .request-filter[data-filter="all"]').click();
                const jiraScope = (await getJson('/api/requests?taskType=JiraTickets&limit=200')) ?? [];
                for (let i = 0; i < 40; i++) {
                    if (await page.locator('.request-panel .request-row').count() === jiraScope.length) break;
                    await sleep(300);
                }
            } catch (err) {
                problems.push(`Jira status-filter exercise failed: ${err.message}`);
                // Restore the ALL filter so this failure does NOT cascade into the
                // chip assertions below — they compare the chip-filtered set over
                // the FULL loaded list (a stuck Done filter would starve them).
                try { await page.locator('.request-panel .request-filter[data-filter="all"]').click(); }
                catch { /* best-effort restore */ }
            }

            // -- Wave 7b (§5.5 saved-view chips): the Jira/GitLab subtabs carry their
            //    saved views as INTERACTIVE filter chips — click = filter the list to
            //    the view's items, click the active chip again = deselect. The chip
            //    keys are the collector's view identities; the matched identity rides
            //    the list DTO's view field (the backend's first-line Views: marker
            //    projection — comma-joined, ELEMENT-wise match on the client). -----
            const chipWait = async (label, wantActive) => {
                for (let i = 0; i < 40; i++) {
                    const chip = page.locator('.request-panel .request-view-chip', { hasText: label });
                    if (await chip.count() > 0 &&
                        await chip.first().evaluate((el) => el.classList.contains('active')) === wantActive) {
                        return true;
                    }
                    await sleep(250);
                }
                return false;
            };
            const rowTitles = async () => {
                const titles = await page.locator('.request-panel .request-row .request-row-title').allTextContents();
                return titles.map((t) => t.trim()).sort();
            };
            const viewsOf = (r) => String(r.view ?? '').split(',').map((s) => s.trim()).filter(Boolean);
            // Mirror of the row's title fallback (Subject ?? Id) — expected sets and
            // rendered rows must compare EXACTLY.
            const titleOf = (r) => String(r.subject ?? '').trim() !== '' ? String(r.subject).trim() : String(r.id ?? '').trim();

            // Jira: the jiraFake serves the SAME canned page for every JQL, so the
            // collector's cross-view merge files each issue carrying ALL FOUR view
            // keys — the element-wise filter must render exactly the view-matching
            // items (an equality/substring mis-wiring would render zero rows here).
            try {
                const jiraList = (await getJson('/api/requests?taskType=JiraTickets&limit=200')) ?? [];
                const expectedOpen = jiraList.filter((r) => viewsOf(r).includes('veracode-open')).map(titleOf).sort();
                if (expectedOpen.length === 0) {
                    problems.push('API carries no JiraTickets item with the veracode-open view — the chip filter has nothing to prove');
                }
                const chipCount = await page.locator('.request-panel .request-view-chip').count();
                if (chipCount !== 4) {
                    problems.push(`Jira subtab renders ${chipCount} saved-view chips (expected the §5.5 four)`);
                } else if (expectedOpen.length > 0) {
                    const jiraChip = page.locator('.request-panel .request-view-chip', { hasText: 'Open Veracode tickets' }).first();
                    await jiraChip.click();
                    if (!await chipWait('Open Veracode tickets', true)) {
                        problems.push('"Open Veracode tickets" chip did not become active after the click');
                    }
                    const filtered = await rowTitles();
                    if (JSON.stringify(filtered) !== JSON.stringify(expectedOpen)) {
                        problems.push(`veracode-open filter shows ${JSON.stringify(filtered)} — expected the view-matching items ${JSON.stringify(expectedOpen)}`);
                    }
                    // Click the active chip again → deselect: every Jira item renders.
                    await jiraChip.click();
                    if (!await chipWait('Open Veracode tickets', false)) {
                        problems.push('"Open Veracode tickets" chip stayed active after the second click (deselect)');
                    }
                    const allTitles = await rowTitles();
                    const wantAll = jiraList.map(titleOf).sort();
                    if (JSON.stringify(allTitles) !== JSON.stringify(wantAll)) {
                        problems.push(`after deselect the Jira list shows ${JSON.stringify(allTitles)} — expected all items ${JSON.stringify(wantAll)}`);
                    }
                }
            } catch (err) {
                problems.push(`jira view-chip check failed: ${err.message}`);
            }

            await page.locator('.request-panel .request-subtab', { hasText: 'GitLab' }).first().click();
            try {
                await page.waitForSelector('.request-panel .request-row:has-text("Refactor the export pipeline")', { timeout: 10000 });
            } catch {
                problems.push('GitLab subtab shows no collected stale MR (Refactor the export pipeline — the gitlabFake did not land in the UI)');
            }
            // H2: the collected GitLab items get their OWN shot too.
            try {
                await page.screenshot({ path: path.join(outDirArg, 'gitlab-subtab-screenshot.png'), fullPage: true });
                console.log('gitlab-subtab-screenshot.png captured');
            } catch { /* evidence, not the assertion */ }

            // GitLab: the chips filter DISCRIMINATELY — the fake files one stale MR
            // (Views: old-mrs) + one stale branch (Views: old-branches), so each chip
            // must show EXACTLY its own item and hide the other (the Jira subtab's
            // armed filter must NOT leak across subtabs — it is task-type-gated).
            try {
                const glList = (await getJson('/api/requests?taskType=GitLab&limit=50')) ?? [];
                const expectedMrs = glList.filter((r) => viewsOf(r).includes('old-mrs')).map(titleOf).sort();
                const expectedBranches = glList.filter((r) => viewsOf(r).includes('old-branches')).map(titleOf).sort();
                if (expectedMrs.length === 0 || expectedBranches.length === 0) {
                    problems.push(`GitLab API carries no old-mrs/old-branches items (mrs=${JSON.stringify(expectedMrs)} branches=${JSON.stringify(expectedBranches)}) — the chip filter has nothing to prove`);
                }
                // Wave 12: All-filter scope — the demo rows join the comparison (the
                // chip filter is view-based, so the demo items never leak INTO a
                // chip-filtered comparison; they only broaden the unfiltered sets).
                await page.locator('.request-panel .request-filter[data-filter="all"]').click();
                for (let i = 0; i < 40; i++) {
                    if (await page.locator('.request-panel .request-row').count() === glList.length) break;
                    await sleep(300);
                }
                // Before any chip click the FULL list renders (no leak from the Jira
                // subtab's armed view filter — it is task-type-gated).
                const wantAllGl = glList.map(titleOf).sort();
                const unfiltered = await rowTitles();
                if (JSON.stringify(unfiltered) !== JSON.stringify(wantAllGl)) {
                    problems.push(`GitLab subtab before chip clicks shows ${JSON.stringify(unfiltered)} — expected ${JSON.stringify(wantAllGl)}`);
                }
                // "Old unmerged merge requests" → ONLY the stale MR renders.
                await page.locator('.request-panel .request-view-chip', { hasText: 'Old unmerged merge requests' }).first().click();
                if (!await chipWait('Old unmerged merge requests', true)) problems.push('old-mrs chip did not become active');
                let shown = await rowTitles();
                if (JSON.stringify(shown) !== JSON.stringify(expectedMrs)) {
                    problems.push(`old-mrs filter shows ${JSON.stringify(shown)} — expected only ${JSON.stringify(expectedMrs)}`);
                }
                // H2: the ACTIVE chip state gets its own shot (the reviewer sees the
                // filter affordance, not just a selector pass).
                try {
                    await page.screenshot({ path: path.join(outDirArg, 'gitlab-view-chip-active-screenshot.png'), fullPage: true });
                    console.log('gitlab-view-chip-active-screenshot.png captured');
                } catch { /* evidence, not the assertion */ }
                // Switch to "Old unmerged branches" → ONLY the stale branch renders
                // (chip-to-chip switch: the old-mrs arm must drop).
                await page.locator('.request-panel .request-view-chip', { hasText: 'Old unmerged branches' }).first().click();
                if (!await chipWait('Old unmerged branches', true)) problems.push('old-branches chip did not become active');
                shown = await rowTitles();
                if (JSON.stringify(shown) !== JSON.stringify(expectedBranches)) {
                    problems.push(`old-branches filter shows ${JSON.stringify(shown)} — expected only ${JSON.stringify(expectedBranches)}`);
                }
                // Click the active chip again → deselect: the full list renders again.
                await page.locator('.request-panel .request-view-chip', { hasText: 'Old unmerged branches' }).first().click();
                if (!await chipWait('Old unmerged branches', false)) problems.push('old-branches chip stayed active after deselect');
                shown = await rowTitles();
                if (JSON.stringify(shown) !== JSON.stringify(wantAllGl)) {
                    problems.push(`after deselect the GitLab list shows ${JSON.stringify(shown)} — expected ${JSON.stringify(wantAllGl)}`);
                }
            } catch (err) {
                problems.push(`gitlab view-chip check failed: ${err.message}`);
            }

            // the completed lifecycle request lives in the DYNAMIC "General" subtab —
            // the workspace DETAIL (five §5.5 sections) + the durable log trail + the
            // executed action. It is DONE (completed) → the All filter surfaces it.
            // EXACT title match: the handler created a real todo, whose request subject
            // CONTAINS the lifecycle subject — a hasText substring would click that row.
            if (!lifecycleReqId) throw new Error('no lifecycle request id from the API check');
            await page.locator('.request-panel .request-subtab', { hasText: 'General' }).first().click();
            await page.locator('.request-panel .request-filter[data-filter="all"]').click();
            const lifecycleRow = page.locator('.request-panel .request-row')
                .filter({ has: page.locator(`.request-row-title:text-is("${lifecycleSubject}")`) })
                .first();
            await lifecycleRow.waitFor({ state: 'visible', timeout: 10000 });
            // Wave 12: single-click SELECTS, double-click OPENS a detail tab.
            await lifecycleRow.dblclick();
            await page.waitForSelector('.request-panel .request-wstab-detail.active', { timeout: 10000 });
            // the detail workspace: exactly the five §5.5 sections in order
            await page.waitForSelector('.request-panel .request-detail-tab', { timeout: 10000 });
            const detailTabs = await page.locator('.request-panel .request-detail-tab').allTextContents();
            for (const expected of ['Metadata', 'Request', 'Proposal', 'Actions', 'Logs']) {
                if (!detailTabs.some((t) => t.includes(expected))) problems.push(`detail section '${expected}' missing (tabs: ${JSON.stringify(detailTabs)})`);
            }
            // the Request section is the default — the body renders (sanitized
            // Markdown in a div.request-body.markdown-body since 2026-12-26)
            await page.waitForSelector('.request-panel .request-body', { timeout: 10000 });
            // the Actions section shows the executed action + its booked ok result
            await page.locator('.request-panel .request-detail-tab', { hasText: 'Actions' }).first().click();
            await page.waitForSelector('.request-panel .request-action-card.executed', { timeout: 10000 });
            const okResults = await page.locator('.request-panel .request-action-result.ok').count();
            if (okResults < 1) problems.push('executed action shows no ok result');
            // the Logs section shows the durable trail
            await page.locator('.request-panel .request-detail-tab', { hasText: 'Logs' }).first().click();
            await page.waitForSelector('.request-panel .request-log-event', { timeout: 10000 });
            const logEvents = await page.locator('.request-panel .request-log-event').count();
            if (logEvents < 3) problems.push(`log trail shows ${logEvents} event(s) (expected ≥3)`);
            // the Metadata section renders the raw vault file
            await page.locator('.request-panel .request-detail-tab', { hasText: 'Metadata' }).first().click();
            await page.waitForSelector('.request-panel pre.request-body', { timeout: 10000 });
            const metaText = (await page.textContent('.request-panel pre.request-body')) ?? '';
            if (!/"status"\s*:/.test(metaText)) problems.push(`metadata section shows no status field (got '${metaText.slice(0, 60)}')`);

            // SSE live refresh: an API-created request surfaces in the overview
            // without a reload. The workspace renders EITHER the overview OR the
            // active detail — click back to the Overview tab first.
            await page.locator('.request-panel .request-wstab-overview').click();
            const liveSubject = `${unique}-live`;
            await sendJson('POST', '/api/requests', { taskType: 'General', subject: liveSubject, body: 'live SSE probe' });
            await page.waitForSelector(`.request-panel .request-overview-list .request-row:has-text("${liveSubject}")`, { timeout: 15000 });

            await page.screenshot({ path: path.join(outDirArg, 'requests-screenshot.png'), fullPage: true });
            shots.requests = true;
            record('requests-ui', problems.length === 0, problems.length === 0
                ? `Requests tab: 8 fixed subtabs with NN counts, Wave-7a collected Jira/GitLab items rendered (→ jira-subtab-screenshot.png + gitlab-subtab-screenshot.png), status filter exercised live (Pending→Done→All), Wave-7b saved-view chips filter under All scope (Jira veracode-open click→API-matched set→deselect; GitLab old-mrs/old-branches discriminating filter→active shot→deselect, no cross-subtab leak), General subtab → lifecycle workspace detail (5 §5.5 sections), executed action + ok result + ${logEvents} log events, live row via SSE → requests-screenshot.png`
                : problems.join('; '));
        } catch (err) {
            record('requests-ui', false, err.message);
        }

        // -- requests-action-approve-confirm (Wave 12 rewrite of the Wave-5b M1
        //    check): the per-action "Approve this action" buttons are GONE — the
        //    review core is now ONE top-level approve button ("✓ Approve selected
        //    (N)") driven by the PERSISTED selection checkboxes (default ON). The
        //    check proves the subset contract: uncheck one card → the button count
        //    drops + the card mutes (.unselected) → approve → the unselected action
        //    flips to rejected in the SAME transition (the hint line names that
        //    consequence). Blazor runs a SERVER circuit, so the proof is STATE-based. -----
        try {
            // setup: a General request with TWO proposed actions (propose seam; the
            // proposer scan loop may race it — reject + recreate on a 409).
            let twoStep = null;
            // The proposer loop (harness cadence requests__proposeScanSeconds=3) can
            // beat the seam's propose with its own 1-action mock proposal — the seam
            // then 409s (EnsureStatus conflict + compensating abort-commit, per
            // contract). Each attempt is roughly a coin flip against a 3 s scan +
            // ~4 s propose leg, so 3 attempts lost 3× straight in wave14 (~12 %
            // unlucky); 7 attempts + a short backoff drop the residual to <1 %
            // (wave14 retro, MINOR harness). The 409 reason is carried into the
            // final error for triage.
            let lastConflict = '';
            for (let attempt = 0; attempt < 7 && !twoStep; attempt++) {
                if (attempt > 0) await sleep(400);
                const subject = `${unique}-twostep-${attempt}`;
                const created = await sendJson('POST', '/api/requests', { taskType: 'General', subject, body: 'two-step approve probe' });
                if (created.code !== 201) throw new Error(`create → HTTP ${created.code}`);
                const proposed = await sendJson('POST', `/api/requests/General/${created.json.id}/propose`, {
                    actions: [
                        { skill: 'todo.create', summary: 'two-step A (approved by the probe)' },
                        { skill: 'wiki.create_entry', summary: 'two-step B (must flip to rejected)' },
                    ],
                });
                if (proposed.code === 200) twoStep = { id: created.json.id, subject };
                else if (proposed.code === 409) {
                    lastConflict = String(proposed.json?.error ?? '').slice(0, 120);
                    await sendJson('POST', `/api/requests/General/${created.json.id}/reject`, {}); // the loop beat us — retry clean
                } else throw new Error(`propose → HTTP ${proposed.code} ${JSON.stringify(proposed.json)?.slice(0, 120)}`);
            }
            if (!twoStep) throw new Error(`could not set up a two-proposed-action request (proposer loop raced 7×; last 409: ${lastConflict || 'n/a'})`);

            await page.goto(`${base}/`, { waitUntil: 'load', timeout: 20000 });
            if (!await clickTab(page, 'Requests')) throw new Error('Requests tab did not become active — circuit is inert');
            await page.waitForSelector('.request-panel .request-subtabs', { timeout: 15000 });
            await page.locator('.request-panel .request-subtab', { hasText: 'General' }).first().click();
            // the request is proposed → the default Pending view surfaces it; the
            // EXACT title match keeps the real todo (subject CONTAINS this) out.
            const row = page.locator('.request-panel .request-row')
                .filter({ has: page.locator(`.request-row-title:text-is("${twoStep.subject}")`) })
                .first();
            await row.waitFor({ state: 'visible', timeout: 10000 });
            await row.dblclick(); // Wave 12: double-click opens the detail tab
            await page.waitForSelector('.request-panel .request-wstab-detail.active', { timeout: 10000 });
            await page.locator('.request-panel .request-detail-tab', { hasText: 'Actions' }).first().click();

            // the actions bar: ONE top-level approve + the subset-consequence hint
            const approveBtn = page.locator('.request-panel .request-approve-btn').first();
            await approveBtn.waitFor({ state: 'visible', timeout: 10000 });
            await page.waitForSelector('.request-panel .request-approve-hint', { timeout: 10000 });
            // both actions start SELECTED (the persisted-selection default)
            await page.waitForFunction(() =>
                document.querySelectorAll('.request-panel .request-action-card .request-action-check:checked').length === 2,
                undefined, { timeout: 10000 });

            // uncheck the second card (action-02 — cards render in proposal order) →
            // the card mutes (.unselected) and the button count drops to (1).
            await page.locator('.request-panel .request-action-card').nth(1).locator('.request-action-check').click();
            await page.waitForFunction(() => {
                const cards = document.querySelectorAll('.request-panel .request-action-card');
                const btn = document.querySelector('.request-panel .request-approve-btn');
                return cards.length === 2 && cards[1].classList.contains('unselected')
                    && btn && btn.textContent.includes('(1)') && !btn.disabled;
            }, undefined, { timeout: 5000 });
            // The approve button + subset-consequence hint live at the TOP of the
            // Actions pane; Playwright's click on card 2 scrolled the pane down, so
            // the shot showed mid-content with the safety-critical affordances
            // off-frame (ui-review E1). Scroll the pane back to the top first.
            await page.evaluate(() => {
                const pane = document.querySelector('.request-panel .request-detail-pane');
                if (pane) pane.scrollTop = 0;
            });
            await page.waitForTimeout(200);
            await page.screenshot({ path: path.join(outDirArg, 'requests-approve-confirm-screenshot.png'), fullPage: true });

            // approve — single click; the SELECTION is the explicit intent.
            await approveBtn.click();
            // Subset semantics (Wave-5b M1): action-02 (unselected) flips to rejected in
            // the SAME commit. action-01 is asserted as `approved` OR `executed`: the
            // executor scan (harness-accelerated, requests__executeScanSeconds) may
            // legitimately execute it within ~a second of the approve — `executed` never
            // reverts to `approved`, so a strict equality would race and flake (observed
            // 2026-12-25: decline landed in the same transition per log.jsonl, but the
            // executor beat the first poll). The invariant under test is the SUBSET
            // decline; action-01's execution is proven by requests-lifecycle.
            let flipped = false;
            for (let i = 0; i < 40 && !flipped; i++) {
                const d = await getJson(`/api/requests/General/${twoStep.id}`);
                const a1 = (d?.actions || []).find((a) => a.id === 'action-01');
                const a2 = (d?.actions || []).find((a) => a.id === 'action-02');
                if (a2?.status === 'rejected' && (a1?.status === 'approved' || a1?.status === 'executed')) flipped = true;
                else await sleep(500);
            }
            if (!flipped) throw new Error('after the selection approve, action-02 did not flip to rejected (subset semantics)');
            record('requests-action-approve-confirm', true, `selection-based approve proven: both actions start selected → unchecking card 2 mutes it (.unselected) + the top-level button drops to "(1)" → approve → unselected action-02 flipped to rejected in the same transition, action-01 approved (executor may already show it executed); per-action approve buttons gone → requests-approve-confirm-screenshot.png`);
        } catch (err) {
            record('requests-action-approve-confirm', false, err.message);
        }

        // -- requests-save-empty-optional (Wave 12 review M1 regression): the seeded
        //    WorkLogSubmission pending demo carries jira.tempo.submit whose OPTIONAL
        //    `unticketed` (number) field the payload never fills — saving the card
        //    UNTOUCHED must not 400. The pre-M1 wire shipped "" for every empty
        //    optional field (number/date/json/email/url/boolean) and the server type
        //    check rejected it; the fix skips empty non-text fields (absent = no
        //    value). Proof: untouched Save → no .request-field-error, the action stays
        //    proposed, the seeded groups/tickets survive. --------------------------------
        try {
            await page.goto(`${base}/`, { waitUntil: 'load', timeout: 20000 });
            if (!await clickTab(page, 'Requests')) throw new Error('Requests tab did not become active — circuit is inert');
            await page.waitForSelector('.request-panel .request-subtabs', { timeout: 15000 });
            await page.locator('.request-panel .request-subtab', { hasText: 'Work Log Submissions' }).first().click();
            // the seeded pending demo (proposed → the default Pending view shows it);
            // the NotConfigured strip is bypassed because the type carries requests.
            const demoSubject = '[Demo] WorkLogSubmission demo — pending request (review the proposal)';
            const row = page.locator('.request-panel .request-row')
                .filter({ has: page.locator(`.request-row-title:text-is("${demoSubject}")`) })
                .first();
            await row.waitFor({ state: 'visible', timeout: 10000 });
            await row.dblclick(); // Wave 12: double-click opens the detail tab
            await page.waitForSelector('.request-panel .request-wstab-detail.active', { timeout: 10000 });
            await page.locator('.request-panel .request-detail-tab', { hasText: 'Actions' }).first().click();
            await page.waitForSelector('.request-panel .request-action-card', { timeout: 10000 });

            const list = (await getJson('/api/requests?taskType=WorkLogSubmission&limit=100')) ?? [];
            const demo = list.find((r) => r.subject === demoSubject);
            if (!demo) throw new Error(`seeded WorkLogSubmission pending demo not found via the API (rows: ${list.length})`);

            // card 1 = action-01 (jira.tempo.submit, proposal order). Save untouched.
            const saveBtn = page.locator('.request-panel .request-action-card').first().locator('.request-action-save');
            await saveBtn.waitFor({ state: 'visible', timeout: 10000 });
            await saveBtn.click();
            // busy clears when the refine PATCH settles (success OR failure) — then
            // the error element decides.
            await page.waitForFunction(() => {
                const b = document.querySelector('.request-panel .request-action-card .request-action-save');
                return b && !b.disabled;
            }, undefined, { timeout: 15000 });
            const errCount = await page.locator('.request-panel .request-field-error').count();
            if (errCount !== 0) throw new Error('untouched Save on the seeded demo produced a field error — the empty-optional-fields 400 is back');

            const after = await getJson(`/api/requests/WorkLogSubmission/${demo.id}`);
            const a1 = (after?.actions || []).find((a) => a.id === 'action-01');
            if (a1?.status !== 'proposed') throw new Error(`action-01 status after Save: ${a1?.status} (expected proposed)`);
            if (!(a1?.payload || '').includes('DEMO-1')) throw new Error('action-01 payload lost the seeded groups/tickets after Save');
            record('requests-save-empty-optional', true, `M1 regression proven: untouched Save on the seeded WorkLogSubmission demo (optional unticketed number field empty) refines cleanly — no field error, action stays proposed, seeded groups/tickets survive`);
        } catch (err) {
            record('requests-save-empty-optional', false, err.message);
        }

        // -- requests-workspace-contract (Wave 12 acceptance checklist): the four items
        //    that had no dedicated check until now — (8) an open detail tab survives a
        //    top-level tab switch, (10) a request attachment is visible AND downloadable
        //    from the detail Request tab, (19) add + remove a proposed action through the
        //    UI, (22) no request CONTENT lives in localStorage (only the remembered
        //    top-level tab). Uses the seeded demo ToDo (pending, ≥2 actions, untouched by
        //    the approve checks) and the collector's msg-1002 (invoice attachment). -----
        try {
            const problems = [];
            await page.goto(`${base}/`, { waitUntil: 'load', timeout: 20000 });
            if (!await clickTab(page, 'Requests')) throw new Error('Requests tab did not become active');
            await page.waitForSelector('.request-panel .request-workspace', { timeout: 15000 });

            // --- the demo ToDo request: id + subject via the API first (the localStorage
            //     scan needs them), then its row in the overview (default Pending view).
            const todoList = await getJson('/api/requests?taskType=ToDo&limit=100');
            const demo = (todoList || []).find((r) => (r.subject || '').startsWith('[Demo]')
                && ['requested', 'proposed'].includes(r.status));
            if (!demo) throw new Error('no pending [Demo] ToDo request found via the API');
            const demoRow = page.locator('.request-panel .request-overview-list .request-row')
                .filter({ has: page.locator('.request-row-title', { hasText: demo.subject }) }).first();
            await demoRow.waitFor({ state: 'visible', timeout: 10000 });
            await demoRow.dblclick();
            await page.waitForSelector('.request-panel .request-wstab-detail.active', { timeout: 10000 });

            // (22) no request CONTENT in localStorage — the app may remember only the
            // top-level tab id (Wave 5b). Scan every stored value for the demo subject
            // and request id.
            const ls = await page.evaluate(() => Object.entries(localStorage));
            const leaks = ls.filter(([, v]) => (v || '').includes(demo.subject) || (v || '').includes(demo.id));
            if (leaks.length) problems.push(`localStorage carries request content: ${JSON.stringify(leaks).slice(0, 160)}`);

            // (8) top-level tab switch away and back — the detail tab must survive.
            if (!await clickTab(page, 'Work Log')) problems.push('Work Log tab did not activate');
            if (!await clickTab(page, 'Requests')) problems.push('Requests tab did not re-activate');
            await page.waitForSelector('.request-panel .request-workspace', { timeout: 15000 });
            let survived = await page.locator('.request-panel .request-wstab-detail.active').count();
            if (!survived) problems.push('the open detail tab did NOT survive the top-level tab switch');
            if (!survived) {
                // keep (19) testable even when (8) failed: re-open the detail tab.
                const subtab = page.locator('.request-panel .request-subtab', { hasText: 'ToDo' }).first();
                if (await subtab.count()) await subtab.click();
                await demoRow.waitFor({ state: 'visible', timeout: 10000 }).catch(() => {});
                await page.locator('.request-panel .request-overview-list .request-row')
                    .filter({ has: page.locator('.request-row-title', { hasText: demo.subject }) }).first()
                    .dblclick().catch(() => {});
                await page.waitForSelector('.request-panel .request-wstab-detail.active', { timeout: 10000 }).catch(() => {});
                survived = await page.locator('.request-panel .request-wstab-detail.active').count();
            }

            // (19) add + remove a proposed action through the Actions tab.
            const actionsTab = page.locator('.request-panel .request-detail-tab', { hasText: 'Actions' }).first();
            await actionsTab.click();
            // The detail can still be LOADING right after the top-level tab switch —
            // and a mid-load count lies (the loading state even shares classes with
            // the settled one). The ＋Add button renders only once the detail AND the
            // skill list are loaded, so it is the settle signal; afterwards require a
            // STABLE card count before using it as the baseline.
            await page.waitForSelector('.request-panel .request-action-add-btn', { timeout: 15000 });
            let cardsBefore = await page.locator('.request-panel .request-action-card').count();
            for (let i = 0; i < 10; i++) {
                await sleep(400);
                const n = await page.locator('.request-panel .request-action-card').count();
                if (n === cardsBefore) break;
                cardsBefore = n;
            }
            // server-side truth helpers — the UI assertions below must not rest on
            // transient DOM states alone (a mid-load count once made this check pass
            // without ever submitting the add).
            const serverActionCount = async () => {
                const d = await getJson(`/api/requests/${encodeURIComponent(demo.taskType)}/${encodeURIComponent(demo.id)}`)
                    .catch(() => null);
                return Array.isArray(d?.actions) ? d.actions.length : null;
            };
            const pollServerActions = async (want, ms) => {
                const t0 = Date.now();
                while (Date.now() - t0 < ms) {
                    if (await serverActionCount() === want) return true;
                    await sleep(400);
                }
                return false;
            };
            await page.locator('.request-panel .request-action-add-btn').first().click();
            await page.waitForSelector('.request-panel .request-add-action-form', { timeout: 5000 });
            const addProbe = `wscontract-add-${Date.now()}`;
            let added = false;
            const skillCount = await page.locator('.request-panel .request-action-skill option').count().catch(() => 0);
            for (let si = 0; si < Math.min(skillCount, 4); si++) {
                await page.locator('.request-panel .request-action-skill').selectOption({ index: si }).catch(() => {});
                const sumInput = page.locator('.request-panel .request-add-action-form .worklog-input').first();
                if (await sumInput.count()) await sumInput.fill(addProbe);
                await page.locator('.request-panel .request-add-action-buttons .worklog-btn.primary').click();
                try {
                    await page.waitForFunction((n) =>
                        document.querySelectorAll('.request-panel .request-action-card').length > n,
                        cardsBefore, { timeout: 8000 });
                    added = true;
                    break;
                } catch {
                    if (await page.locator('.request-panel .request-add-action-form .worklog-save-error').count()) continue;
                    break; // no field error and no new card — give up, report below
                }
            }
            if (!added) problems.push('adding an action through the UI did not produce a new action card');
            else if (!(await pollServerActions(cardsBefore + 1, 10000))) {
                problems.push(`the UI showed a new action card but the server still carries ${await serverActionCount()} actions (expected ${cardsBefore + 1})`);
            }
            // stage tracking for the remove dance (diagnostics only): a compact DOM
            // fingerprint of the Actions tab, so a failure tells us WHICH card was
            // armed/removed instead of guessing from a screenshot.
            const stages = [];
            const domFingerprint = async () => {
                const cards = await page.locator('.request-panel .request-action-card')
                    .evaluateAll((els) => els.map((e) => {
                        const t = (e.textContent || '').replace(/\s+/g, ' ').trim();
                        return (t.slice(0, 40)
                            + (e.querySelector('.request-action-remove.todo-delete') ? ' [CONFIRM]' : ''));
                    })).catch(() => []);
                return `${cards.length}: ${cards.join(' | ')}`;
            };
            if (added) {
                stages.push(`afterAdd ${await domFingerprint()}`);
                const lastCard = page.locator('.request-panel .request-action-card').last();
                const confirmBtn = lastCard.locator('.request-action-remove.todo-delete');
                // two-step remove: click 🗑, then the confirm button. An SSE refresh
                // landing between the two clicks used to reset the pending confirm —
                // retry the first click so the check stays deterministic.
                let confirmed = false;
                for (let attempt = 0; attempt < 3 && !confirmed; attempt++) {
                    stages.push(`armTry${attempt} ${await domFingerprint()}`);
                    await lastCard.locator('.request-action-remove:not(.todo-delete)').first().click();
                    try {
                        await confirmBtn.waitFor({ state: 'visible', timeout: 2000 });
                        confirmed = true;
                    } catch { /* confirm was reset by a refresh — click again */ }
                }
                stages.push(`afterArm ${await domFingerprint()}`);
                if (!confirmed) problems.push('the remove-confirm button never appeared after clicking 🗑'
                    + ` (stages=${JSON.stringify(stages).slice(0, 700)})`);
                else {
                    await confirmBtn.click();
                    stages.push(`afterConfirmClick ${await domFingerprint()}`);
                    // server truth first: the removed action must leave the detail
                    // view's action list (the UI timeline below asserts the DOM).
                    if (!(await pollServerActions(cardsBefore, 10000))) {
                        problems.push(`the server still lists ${await serverActionCount()} actions after the remove-confirm click (expected ${cardsBefore})`);
                    }
                    // sample the DOM count for 8 s (400 ms steps) so the failure
                    // message carries the exact timeline instead of a boolean.
                    const timeline = [];
                    const t0 = Date.now();
                    let ok = false;
                    for (let i = 0; i < 20 && !ok; i++) {
                        await sleep(400);
                        const n = await page.evaluate(() =>
                            document.querySelectorAll('.request-panel .request-action-card').length);
                        timeline.push(`${Date.now() - t0}:${n}`);
                        if (n <= cardsBefore) ok = true;
                    }
                    stages.push(`timeline ${timeline.join(',')}`);
                    if (!ok) {
                        // diagnostics: is it the UI that kept the card, or the server?
                        const cardErrs = await page.locator('.request-panel .request-action-card .worklog-save-error, .request-panel .request-action-card .request-field-error').allTextContents().catch(() => []);
                        const serverDetail = await getJson(`/api/requests/${encodeURIComponent(demo.taskType)}/${encodeURIComponent(demo.id)}`).catch(() => null);
                        const serverActions = serverDetail?.actions || null;
                        const shot = path.join(outDirArg, 'requests-workspace-contract-remove-fail.png');
                        await page.screenshot({ path: shot, fullPage: true }).catch(() => {});
                        problems.push('removing the added action did not take it off the Actions tab'
                            + ` (stages=${JSON.stringify(stages).slice(0, 700)}`
                            + `; cardErrors=${JSON.stringify(cardErrs).slice(0, 200)}`
                            + `; serverActions=${JSON.stringify((serverActions || []).map((a) => ({ id: a.id, status: a.status })))})`);
                    }
                }
            }

            // (10) attachment visible + downloadable from the msg-1002 detail (Request tab).
            const mails = await getJson('/api/requests?taskType=Mails&limit=100');
            const withAtt = (mails || []).find((r) => r.externalId === 'graph:inbox:msg-1002');
            if (!withAtt) problems.push('msg-1002 (the attachment carrier) missing via the API');
            else {
                const mailsSubtab = page.locator('.request-panel .request-subtab', { hasText: 'Mails' }).first();
                await mailsSubtab.click();
                // the workspace may still show a surviving detail tab (mutually
                // exclusive with the overview list) — go back to the overview first.
                const overviewTab = page.locator('.request-panel .request-wstab-overview').first();
                if (await overviewTab.count()) await overviewTab.click();
                const attRow = page.locator('.request-panel .request-overview-list .request-row')
                    .filter({ has: page.locator('.request-row-title', { hasText: withAtt.subject }) }).first();
                await attRow.waitFor({ state: 'visible', timeout: 10000 });
                await attRow.dblclick();
                await page.waitForSelector('.request-panel .request-wstab-detail.active', { timeout: 10000 });
                const reqTab = page.locator('.request-panel .request-detail-tab', { hasText: 'Request' }).first();
                await reqTab.click();
                const attCard = page.locator('.request-panel .request-attachment-card').first();
                await attCard.waitFor({ state: 'visible', timeout: 10000 });
                const attName = (await attCard.locator('.request-attachment-name').textContent().catch(() => '')) || '';
                if (!attName.includes('invoice-4711.txt')) problems.push(`attachment card shows '${attName}' (expected invoice-4711.txt)`);
                const [download] = await Promise.all([
                    page.waitForEvent('download', { timeout: 15000 }),
                    attCard.locator('.request-attachment-download').first().click(),
                ]);
                const dlBytes = readFileSync(await download.path());
                const expected = Buffer.from('Eva fake attachment — invoice 4711.\n', 'utf8');
                if (!dlBytes.equals(expected)) problems.push(`downloaded attachment bytes mismatch (${dlBytes.length} bytes)`);
            }

            record('requests-workspace-contract', problems.length === 0, problems.length === 0
                ? `detail tab survives the top-level tab switch (8); demo ToDo action add→remove through the UI (${cardsBefore}→+1→${cardsBefore} cards) (19); msg-1002 attachment visible + downloaded byte-exact (invoice-4711.txt) (10); no request content in localStorage (22)`
                : problems.join('; '));
        } catch (err) {
            record('requests-workspace-contract', false, err.message);
        }
        // -- Body-prefill evidence (body-prefill round DoD): the PROPOSED bodyproof
        //    request from body-prefill-api — THREE surfaces, each with its own shot:
        //      1. body-prefill-card-screenshot.png — the Actions card's body-like
        //         field arrives PREFILLED from the request's ## Body + the provenance
        //         hint;
        //      2. body-prefill-clear-sticks-screenshot.png — clearing the field +
        //         Save keeps it EMPTY across the re-Sync (review M1 ClearedFromBody);
        //      3. body-resolved-provenance-screenshot.png — after approve → executor,
        //         the executed card carries the action.body_resolved provenance line.
        try {
            if (!bodyProofId) throw new Error('no bodyproof request id from the body-prefill-api check');
            const problems = [];
            const openBodyProofActions = async () => {
                await page.goto(`${base}/`, { waitUntil: 'load', timeout: 20000 });
                if (!await clickTab(page, 'Requests')) throw new Error('Requests tab did not become active');
                await page.waitForSelector('.request-panel .request-workspace', { timeout: 15000 });
                await page.locator('.request-panel .request-subtab', { hasText: 'General' }).first().click();
                await page.locator('.request-panel .request-filter[data-filter="all"]').click();
                const row = page.locator('.request-panel .request-row')
                    .filter({ has: page.locator(`.request-row-title:text-is("${bodyProofSubject}")`) })
                    .first();
                await row.waitFor({ state: 'visible', timeout: 10000 });
                await row.dblclick();
                await page.waitForSelector('.request-panel .request-wstab-detail.active', { timeout: 10000 });
                await page.locator('.request-panel .request-detail-tab', { hasText: 'Actions' }).first().click();
                await page.waitForSelector('.request-panel .request-action-card', { timeout: 10000 });
            };
            await openBodyProofActions();
            // todo.create renders EXACTLY ONE textarea — the optional body field.
            const card = page.locator('.request-panel .request-action-card').first();
            const bodyTa = card.locator('textarea.request-action-textarea').first();
            await bodyTa.waitFor({ state: 'visible', timeout: 10000 });

            // (1) authoring-time prefill: value + provenance hint.
            const prefillHint = card.locator('.request-field-prefill-hint');
            const taValue = await bodyTa.inputValue();
            if (!taValue.includes(`BODYPROOF ${unique}`)) {
                problems.push(`the body textarea was NOT prefilled from the request body (value '${taValue.slice(0, 120)}')`);
            }
            if (await prefillHint.count() !== 1) {
                problems.push(`the prefill hint is missing/ambiguous (${await prefillHint.count()} — expected exactly 1)`);
            } else {
                const hintText = (await prefillHint.first().textContent()) || '';
                if (!hintText.includes('Prefilled from the request body')) {
                    problems.push(`prefill hint text '${hintText.trim()}' unexpected (expected the request.prefilledFromBody key)`);
                }
            }
            await page.screenshot({ path: path.join(outDirArg, 'body-prefill-card-screenshot.png'), fullPage: true });
            console.log('body-prefill-card-screenshot.png captured');

            // (2) clear-sticks (review M1): clear → the hint retires → Save →
            //     the re-Sync must NOT resurrect the prefill. Server truth first,
            //     then a 3 s DOM sample so a resurrection inside the re-Sync fails.
            await bodyTa.fill('');
            for (let i = 0; i < 10 && await prefillHint.count() > 0; i++) await sleep(200);
            if (await prefillHint.count() !== 0) problems.push('the prefill hint stayed after clearing the prefilled field');
            await card.locator('.request-action-save').click();
            let serverSettled = false;
            for (let i = 0; i < 20 && !serverSettled; i++) {
                await sleep(500);
                const sd = await getJson(`/api/requests/General/${bodyProofId}`).catch(() => null);
                const sa1 = (sd?.actions || []).find((a) => a.id === 'action-01');
                if (sa1 && !/(^|\n)\s*body\s*:\s*\S/i.test(sa1.payload ?? '')) serverSettled = true;
            }
            if (!serverSettled) problems.push('the server payload regained a non-empty body after the clear+Save');
            let clearStuck = true;
            for (let i = 0; i < 6; i++) {
                await sleep(500);
                const v = await bodyTa.inputValue().catch(() => null);
                if (v !== '' || await prefillHint.count() > 0) { clearStuck = false; break; }
            }
            if (!clearStuck) problems.push('the cleared body field did NOT stay empty across the Save + re-Sync (prefill resurrected — review M1)');
            const saveErr = await card.locator('.worklog-save-error').count().catch(() => 0);
            if (saveErr) problems.push('the clear+Save produced a field error');
            await page.screenshot({ path: path.join(outDirArg, 'body-prefill-clear-sticks-screenshot.png'), fullPage: true });
            console.log('body-prefill-clear-sticks-screenshot.png captured');

            // (3) execution-time fallback: approve → executor loop → the injected
            //     body is audited as action.body_resolved and the executed card
            //     carries the provenance line (the persisted action-NN.md is never
            //     rewritten — the log event + the card line ARE the proof).
            const approve = await sendJson('POST', `/api/requests/General/${bodyProofId}/approve`, {});
            if (approve.code !== 200) problems.push(`approve → HTTP ${approve.code} ${JSON.stringify(approve.json)?.slice(0, 120)}`);
            const done = await pollRequestStatus('General', bodyProofId, ['completed', 'failed']);
            if (!done || done.status !== 'completed') {
                problems.push(`final status=${done?.status} (expected completed)`);
            } else {
                const a1 = (done.actions || []).find((a) => a.id === 'action-01');
                if (a1?.status !== 'executed') problems.push(`action-01 status '${a1?.status}' (expected executed)`);
                const br = (done.log || []).filter((e) => e.event === 'action.body_resolved' && e.action === 'action-01');
                if (br.length !== 1) {
                    problems.push(`detail log carries ${br.length} action.body_resolved event(s) for action-01 (expected exactly 1)`);
                } else if (!/field=body\b/.test(br[0].detail ?? '')) {
                    problems.push(`body_resolved detail '${br[0].detail}' lacks field=body`);
                }
            }
            // fresh navigation — the executed card re-renders from the server state.
            await openBodyProofActions();
            const prov = page.locator('.request-panel .request-action-body-resolved');
            try { await prov.first().waitFor({ state: 'visible', timeout: 10000 }); } catch { /* reported below */ }
            if (await prov.count() !== 1) {
                problems.push(`the executed card shows ${await prov.count()} action.body_resolved provenance block(s) (expected exactly 1)`);
            } else {
                const provLabel = (await prov.first().locator('.request-action-body-resolved-label').textContent().catch(() => '')) || '';
                if (!provLabel.includes('Body resolved from the request at execution')) {
                    problems.push(`provenance label '${provLabel.trim()}' unexpected (expected the request.bodyResolved key)`);
                }
            }
            await page.screenshot({ path: path.join(outDirArg, 'body-resolved-provenance-screenshot.png'), fullPage: true });
            console.log('body-resolved-provenance-screenshot.png captured');

            record('body-prefill-ui', problems.length === 0, problems.length === 0
                ? `card body field prefilled from the request body + hint (body-prefill-card-screenshot.png); clear+Save stays empty across the re-Sync — review M1 (body-prefill-clear-sticks-screenshot.png); approve → executor → action.body_resolved (field=body) + the executed card's provenance line (body-resolved-provenance-screenshot.png)`
                : problems.join('; '));
        } catch (err) {
            record('body-prefill-ui', false, err.message);
        }
        // Cold-circuit safety (harness-fixes run evidence): a freshly (re)loaded Blazor
        // Server page can stay non-interactive for seconds — Playwright cannot see the
        // circuit state, so clicks fired before connect are silently dropped (the DE
        // subtab click was lost and the panel only re-fetched ~15 s later). Every
        // click-until-verified action retries up to ~44 s.
        const clickUntilActive = async (pg, selector, matchText) => {
            for (let i = 0; i < 40; i++) {
                await pg.locator(selector, matchText ? { hasText: matchText } : undefined).first().click().catch(() => {});
                const active = await pg.evaluate(([sel, txt]) => {
                    const els = [...document.querySelectorAll(sel)];
                    const el = txt ? els.find((x) => x.textContent.includes(txt)) : els[0];
                    return !!el && el.classList.contains('active');
                }, [selector, matchText || null]).catch(() => false);
                if (active) return true;
                await sleep(1000);
            }
            return false;
        };

        // -- body-prefill-markdown (ui-reviewer evidence gap 1, additive evidence):
        //    the prefill hint under a MARKDOWN-type field — the type carrying the
        //    raw/rendered toggle. Same intake as body-prefill-api, but action-01 is
        //    reskilled to wiki.create_entry (body = schema type markdown). One shot,
        //    no behaviour assertion beyond hint + toggle presence. ----------------
        try {
            const mdSubject = `${unique}-req-mdproof`;
            const created = await sendJson('POST', '/api/requests', { taskType: 'General', subject: mdSubject, body: `MDPROOF ${unique} — the body the markdown-field prefill must show.` });
            if (created.code !== 201) throw new Error(`POST /api/requests → HTTP ${created.code}`);
            const mdId = created.json.id;
            let mdProposed = false;
            for (let i = 0; i < 40 && !mdProposed; i++) {
                await sleep(500);
                const d = await getJson(`/api/requests/General/${mdId}`).catch(() => null);
                if (d?.status === 'proposed') mdProposed = true;
            }
            if (!mdProposed) throw new Error('mdproof request never reached proposed');
            const mdPatch = await sendJson('PATCH', `/api/requests/General/${mdId}/actions/action-01`, {
                skill: 'wiki.create_entry',
                summary: 'Create the markdownproof wiki entry',
                payload: 'title: "MDPROOF wiki"',
            });
            if (mdPatch.code !== 200) throw new Error(`reskill PATCH → HTTP ${mdPatch.code} ${JSON.stringify(mdPatch.json)?.slice(0, 120)}`);
            await page.goto(`${base}/`, { waitUntil: 'load', timeout: 20000 });
            if (!await clickTab(page, 'Requests')) throw new Error('Requests tab did not become active');
            await page.waitForSelector('.request-panel .request-workspace', { timeout: 15000 });
            if (!await clickUntilActive(page, '.request-panel .request-subtab', 'General')) throw new Error('the General subtab never became active');
            if (!await clickUntilActive(page, '.request-panel .request-filter[data-filter="all"]', null)) throw new Error('the all filter never became active');
            const mdRow = page.locator('.request-panel .request-row')
                .filter({ has: page.locator(`.request-row-title:text-is("${mdSubject}")`) }).first();
            await mdRow.waitFor({ state: 'visible', timeout: 20000 });
            await mdRow.dblclick();
            await page.waitForSelector('.request-panel .request-wstab-detail.active', { timeout: 10000 });
            await page.locator('.request-panel .request-detail-tab', { hasText: 'Actions' }).first().click();
            await page.waitForSelector('.request-panel .request-action-card', { timeout: 10000 });
            await page.waitForSelector('.request-panel .request-field-prefill-hint', { timeout: 10000 });
            const mdToggles = await page.locator('.request-panel .request-md-toggle').count();
            const mdHintText = (await page.locator('.request-panel .request-field-prefill-hint').first().textContent()) || '';
            if (mdToggles < 1) throw new Error('markdown field renders no raw/rendered toggle');
            await page.screenshot({ path: path.join(outDirArg, 'body-prefill-markdown-screenshot.png'), fullPage: true });
            record('body-prefill-markdown', mdHintText.includes('Prefilled'),
                `markdown-field card (wiki.create_entry): prefill hint "${mdHintText.trim().slice(0, 80)}" + ${mdToggles} raw/rendered toggle(s) present → body-prefill-markdown-screenshot.png`);
        } catch (err) {
            record('body-prefill-markdown', false, err.message);
        }

        // -- body-prefill-evidence-de (ui-reviewer evidence gap 2, additive evidence):
        //    the two German strings are 30–40 % longer than EN and the detail column
        //    is narrow — prove (a) the DE prefill hint wraps cleanly (≤2 lines, no
        //    collision with the next label) and (b) the executed card's DE provenance
        //    line wraps without horizontal overflow. Runs against the German backend
        //    (deBase); its proposer/executor scan loops keep their defaults, so the
        //    waits below are bounded (~110 s / ~40 s). ----------------------------
        try {
            if (!deBase) throw new Error('no German backend (DE_ARG empty)');
            const deJson = async (method, p, body) => {
                const res = await fetch(deBase + p, {
                    method,
                    headers: { 'Content-Type': 'application/json' },
                    body: body === undefined ? undefined : JSON.stringify(body),
                });
                let json = null;
                try { json = await res.json(); } catch { /* empty body */ }
                return { code: res.status, json };
            };
            const deSubject = `${unique}-de-mdproof`;
            const deCreated = await deJson('POST', '/api/requests', { taskType: 'General', subject: deSubject, body: `MDDE ${unique} — the German body whose hint + provenance must wrap cleanly.` });
            if (deCreated.code !== 201) throw new Error(`DE POST /api/requests → HTTP ${deCreated.code}`);
            const deId = deCreated.json?.id;
            let deProposed = false;
            for (let i = 0; i < 55 && !deProposed; i++) {   // DE proposer scan keeps its 60 s default
                await sleep(2000);
                const d = await deJson('GET', `/api/requests/General/${deId}`).catch(() => null);
                if (d?.json?.status === 'proposed') deProposed = true;
            }
            if (!deProposed) throw new Error('DE request never reached proposed within 110 s');
            const dePatch = await deJson('PATCH', `/api/requests/General/${deId}/actions/action-01`, {
                skill: 'wiki.create_entry', summary: 'Den Markdownproof-Wiki-Eintrag anlegen', payload: 'title: "MDDE wiki"',
            });
            if (dePatch.code !== 200) throw new Error(`DE reskill PATCH → HTTP ${dePatch.code} ${JSON.stringify(dePatch.json)?.slice(0, 120)}`);
            const problemsDe = [];
            const pageDe2 = await browser.newPage({ viewport: { width: 1280, height: 800 } });
            pageDe2.on('console', (msg) => { if (msg.type() === 'error') noteBrowserError('console(de-prefill)', msg.text()); });
            pageDe2.on('pageerror', (err) => noteBrowserError('pageerror(de-prefill)', err.message));
            await pageDe2.goto(`${deBase}/`, { waitUntil: 'load', timeout: 20000 });
            await pageDe2.waitForSelector('.request-panel .request-workspace', { timeout: 20000 });
            if (!await clickUntilActive(pageDe2, '.request-panel .request-subtab', 'General')) throw new Error('the General subtab never became active (cold-circuit race?)');
            await clickUntilActive(pageDe2, '.request-panel .request-filter[data-filter="all"]', null);
            const deRow = pageDe2.locator('.request-panel .request-row')
                .filter({ has: pageDe2.locator(`.request-row-title:text-is("${deSubject}")`) }).first();
            await deRow.waitFor({ state: 'visible', timeout: 20000 });
            await deRow.dblclick();
            await pageDe2.waitForSelector('.request-panel .request-wstab-detail.active', { timeout: 10000 });
            await pageDe2.locator('.request-panel .request-detail-tab').nth(3).click();  // Actions (fixed 5-tab order, both locales)
            await pageDe2.waitForSelector('.request-panel .request-action-card', { timeout: 10000 });
            const deHint = pageDe2.locator('.request-panel .request-field-prefill-hint').first();
            await deHint.waitFor({ state: 'visible', timeout: 10000 });
            const wrap = await deHint.evaluate((el) => {
                const cs = getComputedStyle(el);
                const r = el.getBoundingClientRect();
                const lh = parseFloat(cs.lineHeight) || parseFloat(cs.fontSize) * 1.4;
                const next = el.nextElementSibling;
                return { height: r.height, lineHeight: lh, overlap: next ? r.bottom - next.getBoundingClientRect().top : null, text: el.textContent.trim() };
            });
            if (!(wrap.height <= wrap.lineHeight * 2 + 2)) problemsDe.push(`DE hint wraps to >2 lines (${wrap.height.toFixed(0)}px vs line ${wrap.lineHeight.toFixed(0)}px)`);
            if (wrap.overlap !== null && wrap.overlap > 1) problemsDe.push(`DE hint collides with the next label by ${wrap.overlap.toFixed(0)}px`);
            if (!wrap.text.includes('vorausgefüllt')) problemsDe.push(`DE hint text '${wrap.text.slice(0, 60)}' misses 'vorausgefüllt'`);
            await pageDe2.screenshot({ path: path.join(outDirArg, 'body-prefill-de-card-screenshot.png'), fullPage: true });
            const deApprove = await deJson('POST', `/api/requests/General/${deId}/approve`, {});
            if (deApprove.code !== 200) throw new Error(`DE approve → HTTP ${deApprove.code} ${JSON.stringify(deApprove.json)?.slice(0, 120)}`);
            let deExecuted = false;
            for (let i = 0; i < 40 && !deExecuted; i++) {
                await sleep(1000);
                const d = await deJson('GET', `/api/requests/General/${deId}`);
                deExecuted = (d.json?.actions || []).some((a) => a.id === 'action-01' && a.status === 'executed');
            }
            if (!deExecuted) throw new Error('DE action-01 never executed within 40 s');
            // No second goto: a full reload builds a NEW circuit — the cold-circuit
            // race this block just fixed once more. The open detail refreshes through
            // the panel's SSE; wait for the provenance block on the live card and
            // fall back to one Actions-tab click as a re-render trigger.
            const deProv = pageDe2.locator('.request-panel .request-action-body-resolved').first();
            try {
                await deProv.waitFor({ state: 'visible', timeout: 15000 });
            } catch {
                await pageDe2.locator('.request-panel .request-detail-tab').nth(3).click().catch(() => {});
                await deProv.waitFor({ state: 'visible', timeout: 8000 });
            }
            const provInfo = await deProv.evaluate((el) => ({ overflow: el.scrollWidth - el.clientWidth, text: el.textContent.trim() }));
            if (provInfo.overflow > 1) problemsDe.push(`DE provenance block overflows horizontally by ${provInfo.overflow}px`);
            if (!provInfo.text.includes('aufgelöst')) problemsDe.push(`DE provenance text '${provInfo.text.slice(0, 80)}' misses 'aufgelöst'`);
            await pageDe2.screenshot({ path: path.join(outDirArg, 'body-prefill-de-provenance-screenshot.png'), fullPage: true });
            await pageDe2.close();
            record('body-prefill-evidence-de', problemsDe.length === 0, problemsDe.length === 0
                ? `DE Actions tab: prefill hint wraps ≤2 lines (${wrap.height.toFixed(0)}px, no collision, 'vorausgefüllt' present) → body-prefill-de-card-screenshot.png; executed card DE provenance '${provInfo.text.slice(0, 60)}' without horizontal overflow → body-prefill-de-provenance-screenshot.png`
                : problemsDe.join('; '));
        } catch (err) {
            record('body-prefill-evidence-de', false, err.message);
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

        // -- Wave 12: German Requests-tab/ToDo-subtab render spot-check (§10) —
        // second backend (EVA_LANGUAGE=de). The todo surface IS the shared request
        // workspace now; the ToDo subtab is the default.
        if (deBase) {
            try {
                const pageDe = await browser.newPage({ viewport: { width: 1280, height: 800 } });
                pageDe.on('console', (msg) => { if (msg.type() === 'error') noteBrowserError('console(de)', msg.text()); });
                pageDe.on('pageerror', (err) => noteBrowserError('pageerror(de)', err.message));
                await pageDe.goto(`${deBase}/`, { waitUntil: 'load', timeout: 20000 });
                await pageDe.waitForSelector('.eva-tab-btn', { timeout: 10000 });
                // the German tab bar localizes the four tabs (Requests → "Anfragen")
                // and the dedicated TODO tab is GONE (Wave 5b dissolution).
                const tabTextsDe = (await pageDe.locator('.eva-tab-btn').allTextContents()).map((t) => t.trim());
                const problems = [];
                if (!tabTextsDe.some((t) => t.includes('Anfragen'))) problems.push(`German tab bar misses "Anfragen" (tabs: ${JSON.stringify(tabTextsDe)})`);
                if (tabTextsDe.some((t) => /\bTODO\b/.test(t))) problems.push(`dedicated TODO tab still renders on the German backend: ${JSON.stringify(tabTextsDe)}`);
                // Requests is the default tab; the ToDo subtab renders the shared
                // workspace with German chrome (Wave 12: no todo-panel anymore)
                await pageDe.waitForSelector('.request-panel .request-subtabs', { timeout: 15000 });
                await pageDe.waitForSelector('.request-panel .request-workspace', { timeout: 15000 });
                await pageDe.waitForSelector('.request-panel .request-overview', { timeout: 15000 });
                const subtabTextsDe = await pageDe.locator('.request-panel .request-subtab').allTextContents();
                if (!subtabTextsDe.some((t) => t.includes('Zu dokumentieren'))) problems.push(`German subtab labels missing (bar: ${JSON.stringify(subtabTextsDe)})`);
                const placeholder = await pageDe.getAttribute('.todo-quickadd', 'placeholder');
                const addLabel = (await pageDe.textContent('.request-panel .todo-actions .worklog-btn.primary'))?.trim() || '';
                const seeded = await pageDe.locator('.request-panel .request-overview-list .request-row', { hasText: 'QA Deutsch Todo' }).count();
                if (placeholder !== 'Neuer Todo-Titel…') problems.push(`quick-add placeholder '${placeholder}' (expected 'Neuer Todo-Titel…')`);
                if (!addLabel.includes('Hinzufügen')) problems.push(`add button '${addLabel}' (expected to contain 'Hinzufügen')`);
                if (seeded === 0) problems.push('seeded todo row missing');
                await pageDe.screenshot({ path: path.join(outDirArg, 'todo-german-screenshot.png'), fullPage: true });
                shots.todoGerman = true;
                record('todo-german', problems.length === 0, problems.length === 0
                    ? `German Requests tab → ToDo subtab (shared workspace): localized subtab labels + quick-add placeholder + add label, seeded row rendered → todo-german-screenshot.png`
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
