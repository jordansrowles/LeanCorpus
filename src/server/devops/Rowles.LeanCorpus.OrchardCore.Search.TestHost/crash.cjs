// Run against the built Orchard test host only. Each trial owns a temporary tenant.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawn } = require('node:child_process');
const { once } = require('node:events');
const { createInterface } = require('node:readline');
const { setTimeout: delay } = require('node:timers/promises');
const { chromium } = require('playwright-core');

const dll = path.resolve(process.argv[2]);
const repeats = Number(process.argv[3] || 1);
assert(Number.isSafeInteger(repeats) && repeats > 0);
const profile = 'LeanCorpus/Search-LeanCorpus';
const ordinal = (a, b) => a.localeCompare(b, 'en');
const cursor = 'indexes/' + profile + '/cursor';
const processTasks = 'indexing/process/' + profile;
const rebuild = 'indexes/' + profile + '/rebuild';
const writes = ['AfterSchemaPublishBeforeCommit', 'BeforeDocumentWrite', 'AfterDocumentWriteBeforeCommit',
    'AfterCommitBeforeRefresh', 'AfterCommitBeforeCursor', 'DuringCursorWrite',
    'AfterCursorFlushBeforePublish', 'AfterCursorPublish'];
const swaps = new Set(['ReplacementReady', 'CursorRewound', 'PreviousMoved', 'ReplacementInstalled',
    'ReplacementSchemaPublished', 'PreviousRemoved']);

async function trial(iteration) {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'orchard-crash-'));
    const marker = path.join(root, 'paused');
    let child, url;
    async function start() {
        // A developer or CI tool environment supplies the dotnet host on PATH.
        child = spawn('dotnet', [dll, '--crash-host', root], { // NOSONAR
            env: { ...process.env, ORCHARD_CRASH_MARKER: marker }, stdio: ['ignore', 'pipe', 'inherit']
        });
        const lines = createInterface({ input: child.stdout });
        const timeout = setTimeout(() => child.kill('SIGKILL'), 90000);
        try {
            for await (const line of lines) {
                if (line.startsWith('CRASH_HOST ')) {
                    url = line.substring(11).trim();
                    child.stdout.resume();
                    return;
                }
            }
            throw new Error('Host exited before startup');
        } finally { clearTimeout(timeout); }
    }
    async function stop() {
        if (child?.exitCode !== null || child.signalCode) return;
        const exit = once(child, 'exit');
        if (!child.kill('SIGKILL')) {
            if (child.exitCode !== null || child.signalCode) return;
            throw new Error('Could not kill host ' + child.pid);
        }
        await exit;
    }
    async function request(route, { method = 'GET', body } = {}) {
        const response = await fetch(url + '__test/' + route, {
            method, body: JSON.stringify(body), headers: { 'Content-Type': 'application/json' },
            signal: AbortSignal.timeout(90000)
        });
        if (!response.ok) throw new Error(route + ' ' + response.status + ' ' + (await response.text()).slice(0, 300));
        return response.status === 204 ? null : response.json();
    }
    const post = (route, body) => request(route, { method: 'POST', body });
    const expected = [];
    async function interrupt(point, action) {
        const before = await request(cursor);
        await post('failures/' + point);
        const pending = action().then(() => new Error('Operation finished before ' + point), error => error);
        const deadline = Date.now() + 90000;
        while (!fs.existsSync(marker)) {
            if (Date.now() > deadline) throw new Error('No marker for ' + point);
            const error = await Promise.race([pending, delay(40)]);
            if (error) throw error;
        }
        assert.equal(fs.readFileSync(marker, 'utf8'), point);
        const killed = child.pid;
        await stop();
        await pending;
        fs.unlinkSync(marker);
        await start();
        const recovered = await request(cursor);
        const deleting = point === 'AfterDeleteCommitBeforeCursor';
        if (deleting)
            assert(recovered.latestTaskId > before.latestTaskId);
        else
            assert.equal(recovered.latestTaskId, before.latestTaskId);
        // A rebuild rewinds the cursor once it is past ReplacementReady; a published cursor keeps its new value.
        let expectedCursor = before.lastTaskId;
        if (swaps.has(point) && point !== 'ReplacementReady')
            expectedCursor = 0;
        else if (point === 'AfterCursorPublish')
            expectedCursor = before.latestTaskId;
        assert.equal(recovered.lastTaskId, expectedCursor);
        if (deleting) {
            // Orchard removes the document directly. Its content queue advances only
            // when a batch contains an indexable update, so check both stages.
            const remaining = await request('recovery/ids/Search-LeanCorpus');
            assert.deepEqual(remaining.toSorted(ordinal), expected.toSorted(ordinal));
            await post(processTasks);
            const idle = await request(cursor);
            assert.equal(idle.lastTaskId, before.lastTaskId);
            assert(idle.hasPendingContentTasks);
            const next = await post('articles', { title: 'After removal', body: 'coastline' });
            expected.push(next.contentItemId);
        }
        await post(processTasks);
        const after = await request(cursor);
        const documents = await request('recovery/ids/Search-LeanCorpus');
        assert.deepEqual(documents.toSorted(ordinal), expected.toSorted(ordinal));
        if (deleting)
            assert(after.latestTaskId > recovered.latestTaskId);
        else
            assert.equal(after.latestTaskId, before.latestTaskId);
        assert.equal(after.lastTaskId, after.latestTaskId);
        assert.equal(after.hasPendingContentTasks, false);
        const hits = await request('search/' + profile + '?terms=coastline&start=0&size=100');
        assert(hits.success);
        assert.equal(hits.totalCount, expected.length);
        assert.deepEqual(hits.contentItemIds.toSorted(ordinal), expected.toSorted(ordinal));
        console.log(JSON.stringify({ iteration, point, killed, restarted: child.pid, before, recovered, after,
            ids: hits.contentItemIds }));
    }
    try {
        await start();
        const browser = await chromium.launch();
        try {
            const page = await browser.newPage();
            await page.goto(url, { timeout: 90000 });
            if (await page.locator('#SubmitButton').count()) {
                await page.fill('#SiteName', 'Crash test');
                await page.click('#recipeButton');
                await page.click('[data-recipe-name=LeanCorpusSearchTest]');
                await page.selectOption('#SiteTimeZone', 'Europe/London');
                await page.fill('#UserName', 'admin');
                await page.fill('#Email', 'admin@example.test');
                const password = require('node:crypto').randomUUID() + 'Aa1!';
                await page.fill('#Password', password);
                await page.fill('#PasswordConfirmation', password);
                await page.click('#SubmitButton', { timeout: 120000 });
                await page.locator('#SubmitButton').waitFor({ state: 'detached', timeout: 120000 });
            }
        } finally { await browser.close(); }
        await post(rebuild);
        for (const point of writes) {
            const article = await post('recovery/articles', { title: point, body: 'coastline' });
            expected.push(article.contentItemId);
            await post('recovery/tasks/' + article.contentItemId + '/Update');
            await interrupt(point, () => post(processTasks));
        }
        for (const point of swaps) await interrupt(point, () => post(rebuild));
        const removed = expected.pop();
        await interrupt('AfterDeleteCommitBeforeCursor', () => request('articles/' + removed, { method: 'DELETE' }));
    } finally {
        // Report a cleanup failure without replacing the trial's own error.
        try { await stop(); } catch (error) { console.error('Cleanup failed', error); process.exitCode = 1; }
        fs.rmSync(root, { recursive: true, force: true, maxRetries: 5 });
    }
}

(async () => {
    for (let iteration = 1; iteration <= repeats; iteration++) await trial(iteration);
})().catch(error => { console.error(error); process.exitCode = 1; });
