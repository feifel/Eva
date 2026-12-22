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

// -- todo-crud: quick-add carries ≥1 pending proposal; read/edit/done/delete ----------------
try {
    const problems = [];
    const created = await postJson('/api/todos', { title: `${unique}-crud`, body: 'qa crud body' });
    if (created.code !== 201 || !created.body?.id) throw new Error(`POST /api/todos → HTTP ${created.code}`);
    const todoId = created.body.id;
    const pending = (created.body.actions || []).filter((a) => a.status === 'pending');
    if (pending.length === 0) problems.push('201 body carries no pending proposal (§5.5)');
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
        ? `quick-add 201 with ${pending.length} pending proposal → read/PATCH(title)/PATCH(done) 200, invalid status 400, unknown 404, DELETE 204, GET-after-delete 404`
        : problems.join('; '));
} catch (err) {
    record('todo-crud', false, err.message);
}

// -- todo-doit: execute a headless-safe reminder proposal → outcome + todo-updated SSE ------
try {
    const created = await postJson('/api/todos', { title: `${unique}-doit`, due: '2027-06-01' });
    if (created.code !== 201) throw new Error(`POST /api/todos → HTTP ${created.code}`);
    const todoId = created.body.id;
    const action = (created.body.actions || []).find((a) => a.handlerId === 'todo.schedule_reminder' && a.status === 'pending');
    if (!action) throw new Error(`no pending schedule_reminder proposal on a due-dated todo (actions=${JSON.stringify(created.body.actions?.map((a) => a.handlerId))})`);

    const sse = startEventSse();
    await sleep(600);
    const exec = await postJson(`/api/actions/${action.id}/execute`);
    if (exec.code !== 200 || exec.body?.success !== true) throw new Error(`execute → HTTP ${exec.code} ${JSON.stringify(exec.body)?.slice(0, 120)}`);
    if (!/Reminder set/.test(exec.body.outcomeText || '')) throw new Error(`outcome text '${exec.body.outcomeText}'`);
    const after = await getJson(`/api/todos/${todoId}`);
    const act = (after.actions || []).find((a) => a.id === action.id);
    if (act?.status !== 'executed') throw new Error(`action status '${act?.status}' after execute`);
    if (!act.executedAt) throw new Error('executedAt missing on the executed action');
    await sleep(800);
    const sseHit = sse.frames.find((f) => f.type === 'todo-updated' && f.payload?.id === todoId);
    sse.stop();
    record('todo-doit', !!sseHit, sseHit
        ? `execute → 200 success ("${exec.body.outcomeText}"), action executed + executedAt, todo-updated SSE frame observed`
        : 'execute succeeded but NO todo-updated SSE frame for the todo');
    await deleteJson(`/api/todos/${todoId}`);
} catch (err) {
    record('todo-doit', false, err.message);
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
// The full wiki surface against the MockProvider backend: manual create → template-3
// draft turn (readable preview, raw JSON never leaks) → inbox review (approve / edit &
// approve / discard — each a durable vault commit) → FTS search (pending proposals are
// NEVER searchable) → chat-context toggle ({wiki_context} render fill) → optimistic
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
// A template-3 wiki draft turn: streams the chat, returns the preview + frame facts.
const wikiDraftTurn = async (text) => {
    const { frames } = await streamChat({ text, templateId: 'wiki-entry' });
    const preview = frames.filter((f) => f.type === 'chat-token' && f.payload?.text)
        .map((f) => f.payload.text).join('');
    const err = frames.find((f) => f.type === 'chat-error');
    const done = frames.some((f) => f.type === 'chat-done');
    return { preview, done, error: err ? JSON.stringify(err.payload ?? {}).slice(0, 120) : null };
};
// Waits for a NEW inbox proposal id (the draft turn persists it before chat-done, but
// poll briefly so a slow disk cannot flake the check).
const newInboxItem = async (beforeIds) => {
    for (let i = 0; i < 20; i++) {
        const list = await getJson('/api/wiki/inbox');
        const fresh = (Array.isArray(list) ? list : []).filter((p) => !beforeIds.has(p.id));
        if (fresh.length) return fresh[0];
        await sleep(250);
    }
    return null;
};

const manualToken = uniq('m');
let manualId = null;
let draftProposal = null;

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
    // 6b. wiki-inbox-template3 — template-3 draft turn: readable preview + inbox proposal.
    const before = new Set((await getJson('/api/wiki/inbox')).map((p) => p.id));
    const inboxBefore = dirCount(vaultInboxDir);
    const token = uniq('d');
    const turn = await wikiDraftTurn(`Draft a knowledge entry about ${token} for the wiki test.`);
    const problems = [];
    if (!turn.done) problems.push('no chat-done frame');
    if (turn.error) problems.push(`chat-error: ${turn.error}`);
    if (!turn.preview.includes('Saved to the **Wiki Inbox**')) problems.push('preview lacks the inbox note');
    if (turn.preview.includes('{"title"')) problems.push('raw draft JSON leaked into the preview');
    draftProposal = await newInboxItem(before);
    if (!draftProposal) {
        problems.push('no new inbox proposal after the draft turn');
    } else {
        if (draftProposal.source !== 'chat') problems.push(`source=${draftProposal.source} (expected chat)`);
        if (!draftProposal.title) problems.push('proposal carries no title');
        if (dirCount(vaultInboxDir) <= inboxBefore) problems.push('no durable inbox file (§6.7 wiki/inbox/)');
        const search = await getJson(`/api/wiki/search?q=${encodeURIComponent(token)}`);
        if ((search.hits?.length ?? 0) > 0) problems.push('pending proposal IS searchable (§6.8 exclusion violated)');
        if (!['fts', 'hybrid'].includes(search.searchMode)) problems.push(`searchMode=${JSON.stringify(search.searchMode)}`);
    }
    record('wiki-inbox-template3', problems.length === 0, problems.length === 0
        ? `template-3 turn → readable preview (no raw JSON) + inbox proposal ${String(draftProposal?.id).slice(0, 8)}… (source=chat, durable file); pending not searchable`
        : problems.join('; '));
} catch (err) {
    record('wiki-inbox-template3', false, err.message);
}

try {
    // 6c. wiki-inbox-approve — approve moves inbox→accepted as ONE commit; then searchable.
    if (!draftProposal) throw new Error('no proposal from the template-3 check');
    const commitsBefore = commitCount();
    const inboxBefore = dirCount(vaultInboxDir);
    const approved = await sendJson('POST', `/api/wiki/inbox/${draftProposal.id}/approve`, {});
    const problems = [];
    if (approved.code !== 200) problems.push(`approve → HTTP ${approved.code} (expected 200)`);
    const entry = approved.json;
    if (!entry?.id) {
        problems.push('approve body carries no entry DTO');
    } else {
        const fetched = await getJson(`/api/wiki/${entry.id}`);
        if (fetched.title !== draftProposal.title) problems.push('approved title differs from proposal (no overrides sent)');
    }
    const inbox = await getJson('/api/wiki/inbox');
    if (inbox.some((p) => p.id === draftProposal.id)) problems.push('proposal still listed after approve');
    if (dirCount(vaultInboxDir) >= inboxBefore) problems.push('inbox file not removed by the move');
    if (commitCount() <= commitsBefore) problems.push('approve made no vault commit (one-commit move, §6.8)');
    // The approved proposal title carries the draft topic → now searchable.
    const topicWord = String(draftProposal.title).split(/\s+/).find((w) => w.length >= 6) ?? '';
    if (topicWord) {
        const search = await getJson(`/api/wiki/search?q=${encodeURIComponent(topicWord)}`);
        if (!search.hits?.some((h) => h.id === entry?.id)) problems.push('approved entry not searchable');
    }
    record('wiki-inbox-approve', problems.length === 0, problems.length === 0
        ? `approve → 200 entry ${String(entry?.id).slice(0, 8)}…; inbox file gone, accepted file + commit in vault; searchable afterwards`
        : problems.join('; '));
} catch (err) {
    record('wiki-inbox-approve', false, err.message);
}

try {
    // 6d. wiki-inbox-edit-approve — approve WITH overrides writes the edited record.
    const before = new Set((await getJson('/api/wiki/inbox')).map((p) => p.id));
    const token = uniq('e');
    await wikiDraftTurn(`Draft a knowledge entry about ${token}.`);
    const proposal = await newInboxItem(before);
    if (!proposal) throw new Error('no inbox proposal for the edit&approve check');
    const editedTitle = `QA Edited ${token}`;
    const res = await sendJson('POST', `/api/wiki/inbox/${proposal.id}/approve`,
        { title: editedTitle, body: `Edited body ${token}.` });
    const problems = [];
    if (res.code !== 200) problems.push(`edit&approve → HTTP ${res.code} (expected 200)`);
    if (res.json?.id) {
        const fetched = await getJson(`/api/wiki/${res.json.id}`);
        if (fetched.title !== editedTitle) problems.push(`edited title ${JSON.stringify(fetched.title)} not applied`);
        if (!(fetched.body ?? '').includes(token)) problems.push('edited body not applied');
    } else {
        problems.push('approve body carries no entry DTO');
    }
    record('wiki-inbox-edit-approve', problems.length === 0, problems.length === 0
        ? `draft → approve {title,body} → 200; accepted entry carries the edited title+body`
        : problems.join('; '));
} catch (err) {
    record('wiki-inbox-edit-approve', false, err.message);
}

try {
    // 6e. wiki-inbox-discard — discard removes the proposal durably (204 → 404).
    const before = new Set((await getJson('/api/wiki/inbox')).map((p) => p.id));
    const token = uniq('x');
    await wikiDraftTurn(`Draft a knowledge entry about ${token}.`);
    const proposal = await newInboxItem(before);
    if (!proposal) throw new Error('no inbox proposal for the discard check');
    const inboxBefore = dirCount(vaultInboxDir);
    const res = await sendJson('POST', `/api/wiki/inbox/${proposal.id}/discard`, undefined);
    const problems = [];
    if (res.code !== 204) problems.push(`discard → HTTP ${res.code} (expected 204)`);
    const gone = await sendJson('GET', `/api/wiki/inbox/${proposal.id}`, undefined);
    if (gone.code !== 404) problems.push(`GET discarded proposal → HTTP ${gone.code} (expected 404)`);
    if (dirCount(vaultInboxDir) >= inboxBefore) problems.push('inbox file survived the discard');
    const search = await getJson(`/api/wiki/search?q=${encodeURIComponent(token)}`);
    if ((search.hits?.length ?? 0) > 0) problems.push('discarded proposal is searchable');
    record('wiki-inbox-discard', problems.length === 0, problems.length === 0
        ? `discard → 204; proposal 404s, inbox file removed from the vault, never searchable`
        : problems.join('; '));
} catch (err) {
    record('wiki-inbox-discard', false, err.message);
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
    // 6g. wiki-context-toggle — the §5.5 chat toggle feeds {wiki_context} renders.
    if (!manualId) throw new Error('no manual entry from the create check');
    const on = await sendJson('POST', `/api/wiki/${manualId}/context`, undefined); // no body = toggle
    const problems = [];
    if (on.code !== 200 || on.json?.context !== true) problems.push(`toggle on → HTTP ${on.code} context=${JSON.stringify(on.json?.context)}`);
    const render = await sendJson('POST', '/api/templates/wiki-entry/render', { text: 'probe' });
    if (render.code !== 200) problems.push(`render → HTTP ${render.code}`);
    else if (!(render.json?.body ?? '').includes(manualToken)) problems.push('{wiki_context} render misses the toggled entry');
    const off = await sendJson('POST', `/api/wiki/${manualId}/context`, { context: false });
    if (off.code !== 200 || off.json?.context !== false) problems.push(`toggle off → HTTP ${off.code} context=${JSON.stringify(off.json?.context)}`);
    const render2 = await sendJson('POST', '/api/templates/wiki-entry/render', { text: 'probe' });
    if (render2.code === 200 && (render2.json?.body ?? '').includes(manualToken)) problems.push('toggled-off entry still in {wiki_context}');
    record('wiki-context-toggle', problems.length === 0, problems.length === 0
        ? `toggle on → context feeds {wiki_context} render; toggle off → entry gone from the context`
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
            if (bandCount === 0) problems.push('no segment bands (.worklog-band) rendered');
            record('worklog-ui', problems.length === 0,
                (problems.length === 0
                    ? `Work Log tab active: ${entryCount} entry row(s), ${bandCount} band(s), degraded banner visible → worklog-screenshot.png`
                    : problems.join('; ')) + rangeProbe);
        } catch (err) {
            record('worklog-ui', false, err.message);
        }

        // -- Phase-5: TODO tab (§5.5 tab 1) — quick-add, suggestion band, UI accept, "Do it" --
        // The PENDING voice proposal (left by the bash roundtrip in qa/run.sh §5f) must
        // render in the §5.4 suggestion band; accepting it through the UI is what turns
        // it into the source=voice todo asserted via the API. "Do it" runs on a fresh
        // future-dated todo (schedule_reminder — headless-safe, no side effects).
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

            // quick-add through the UI (the 201 body carries its own proposal)
            await page.fill('.todo-quickadd', `${unique}-ui`);
            await page.click('.todo-actions .worklog-btn.primary');
            await page.waitForSelector(`.todo-row:has-text("${unique}-ui")`, { timeout: 15000 });

            // §5.4 suggestion band — the pending voice proposal from the E2E roundtrip
            await page.waitForSelector('.todo-suggestions', { timeout: 15000 });
            const bandTitle = (await page.textContent('.todo-suggestions-title'))?.trim() || '';
            const bandCards = await page.locator('.todo-suggestion').count();
            if (bandCards < 1) throw new Error('suggestion band rendered with zero cards');
            await page.screenshot({ path: path.join(outDirArg, 'todo-band-screenshot.png'), fullPage: true });
            shots.todoBand = true;

            // one-click accept through the UI → voice todo in the list + API shape
            await page.click('.todo-suggestion .todo-btn.primary');
            await page.waitForSelector('.todo-row:has-text("quarterly")', { timeout: 15000 });
            // Poll for the pending action instead of a single immediate query: the
            // created SSE event can surface the row before EnsureProposalsAsync has
            // attached the proposal (the follow-up updated event converges the UI —
            // eventual consistency by design; one immediate read just races it).
            let vt = null;
            for (let i = 0; i < 40; i++) {
                const vtList = await getJson('/api/todos?q=quarterly');
                vt = vtList.find((t) => t.source === 'voice');
                if (vt && (vt.actions || []).some((a) => a.status === 'pending')) break;
                await new Promise((r) => setTimeout(r, 500));
            }
            const vtProblems = [];
            if (!vt) vtProblems.push('no source=voice todo after the UI accept');
            else if (!(vt.actions || []).some((a) => a.status === 'pending')) vtProblems.push('voice todo carries no pending action');

            // "Do it" through the UI on a fresh future-dated todo (reminder proposal)
            const doit = await postJson('/api/todos', { title: `${unique}-uideit`, due: '2027-06-01' });
            if (doit.code !== 201) throw new Error(`doit todo create → HTTP ${doit.code}`);
            const doitId = doit.body.id;
            await page.waitForSelector(`.todo-row:has-text("${unique}-uideit")`, { timeout: 15000 });
            const doitRow = page.locator('.todo-row', { hasText: `${unique}-uideit` });
            await doitRow.locator('.todo-doit').first().click();
            await page.waitForSelector(`.todo-row:has-text("${unique}-uideit") .todo-action-strip.outcome.ok`, { timeout: 15000 });
            await page.screenshot({ path: path.join(outDirArg, 'todo-screenshot.png'), fullPage: true });
            shots.todo = true;

            const uiProblems = vtProblems;
            record('todo-ui', uiProblems.length === 0, uiProblems.length === 0
                ? `quick-add row rendered, band "${bandTitle}" with ${bandCards} card(s), UI accept → source=voice todo with pending action, UI "Do it" → ✓ outcome strip → todo-screenshot.png + todo-band-screenshot.png`
                : uiProblems.join('; '));
            record('todo-voice-accept', vtProblems.length === 0, vtProblems.length === 0
                ? `§5.4 one-click accept turned the pending voice proposal into a source=voice todo (≥1 pending action)`
                : vtProblems.join('; '));
            // cleanup (the voice todo stays — DoD evidence; the vault dir is run-isolated)
            await deleteJson(`/api/todos/${doitId}`);
        } catch (err) {
            record('todo-ui', false, err.message);
            record('todo-voice-accept', false, err.message);
        }

        // -- Phase-6: Wiki tab (§5.5 tab 4) — inbox review through the UI, detail,
        // context toggle, manual create, search. The fresh proposal is created via the
        // template-3 API path (same as check 6b); the open panel must pick it up over
        // SSE (inbox_added) WITHOUT a reload — that is the live-refresh proof.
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
            // Section 6 consumed every proposal (approve / edit&approve / discard) —
            // the band must show its designed "inbox zero" strip, not vanish.
            const inboxEmptySeen = await page.isVisible('.wiki-panel .wiki-inbox-empty');
            if (!inboxEmptySeen) problems.push('inbox band did not show the inbox-zero strip (expected empty after the section-6 checks)');

            // Fresh template-3 proposal → the band refreshes over SSE (no reload).
            const uiToken = uniq('u');
            const beforeIds = new Set((await getJson('/api/wiki/inbox')).map((p) => p.id));
            const turn = await wikiDraftTurn(`Draft a knowledge entry about ${uiToken} for the wiki UI check.`);
            if (!turn.done) throw new Error(`template-3 draft turn did not complete (error: ${turn.error})`);
            const proposal = await newInboxItem(beforeIds);
            if (!proposal) throw new Error('no inbox proposal after the draft turn');
            await page.waitForSelector(`.wiki-panel .todo-suggestion:has-text("${uiToken}")`, { timeout: 15000 });

            // Edit & approve through the UI: inline form prefetched from the inbox
            // detail endpoint, approve sends the edited overrides.
            const card = page.locator('.wiki-panel .todo-suggestion', { hasText: uiToken });
            await card.locator('.todo-btn', { hasText: 'Edit' }).click();
            const editedTitle = `QA Wiki UI ${uiToken}`;
            const inboxTitleInput = card.locator('.todo-suggestion-edit input').first();
            await inboxTitleInput.fill(editedTitle);
            await card.locator('.todo-suggestion-edit-actions .todo-btn.primary').click();
            await page.waitForSelector(`.wiki-panel .wiki-row:has-text("${editedTitle}")`, { timeout: 15000 });

            // Detail: row click opens the body (whitespace-preserving block).
            await page.locator(`.wiki-panel .wiki-row:has-text("${editedTitle}")`).first().click();
            await page.waitForSelector('.wiki-panel .wiki-body', { timeout: 15000 });
            const bodyText = (await page.textContent('.wiki-panel .wiki-body')) ?? '';
            if (!bodyText.includes('Mock wiki body')) problems.push(`detail body lacks the proposal body (got '${bodyText.slice(0, 60)}')`);

            // §5.5 context toggle in the detail — API is the source of truth.
            const entries = await getJson('/api/wiki?sort=updated');
            const target = entries.find((e) => e.title === editedTitle);
            if (!target) throw new Error('edited entry not found via API after the UI approve');
            await page.click('.wiki-panel .wiki-context-row .wiki-context-chip');
            let ctxOn = false;
            for (let i = 0; i < 30 && !ctxOn; i++) {
                const fresh = await getJson(`/api/wiki/${target.id}`);
                ctxOn = fresh.context === true;
                if (!ctxOn) await sleep(200);
            }
            if (!ctxOn) problems.push('context chip click did not flip the entry to context=true (API)');

            // Manual create through the UI form → directly accepted (source=manual).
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
            if (hitRows < 2) problems.push(`search for ${uiToken} returned ${hitRows} row(s) (expected ≥2: the approved + created entry)`);

            // Final shot in a rich state: list + open detail (ui-reviewer's input).
            await page.fill('.wiki-panel .wiki-search-input', '');
            await page.waitForSelector(`.wiki-panel .wiki-row:has-text("${editedTitle}")`, { timeout: 15000 });
            await page.locator(`.wiki-panel .wiki-row:has-text("${editedTitle}")`).first().click();
            await page.waitForSelector('.wiki-panel .wiki-body', { timeout: 10000 });
            await page.screenshot({ path: path.join(outDirArg, 'wiki-screenshot.png'), fullPage: true });
            shots.wiki = true;

            record('wiki-ui', problems.length === 0, problems.length === 0
                ? `inbox-zero strip, SSE-delivered proposal card, edit&approve → accepted row, detail body, context toggle (API-verified), manual create (source=manual), search badge 'keyword' → wiki-screenshot.png`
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
                const inboxTitle = ((await pageWikiDe.textContent('.wiki-panel .todo-suggestions-title')) ?? '').trim();
                if (!inboxTitle.includes('Inbox')) problems.push(`inbox title '${inboxTitle}' (expected to contain 'Inbox')`);
                const seeded = await pageWikiDe.locator('.wiki-panel .wiki-row', { hasText: 'QA Deutsch Wiki' }).count();
                if (seeded === 0) problems.push('seeded wiki row missing');
                await pageWikiDe.screenshot({ path: path.join(outDirArg, 'wiki-german-screenshot.png'), fullPage: true });
                shots.wikiGerman = true;
                record('wiki-german', problems.length === 0, problems.length === 0
                    ? `German Wiki tab: localized placeholder + create/inbox labels, seeded row rendered → wiki-german-screenshot.png`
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
