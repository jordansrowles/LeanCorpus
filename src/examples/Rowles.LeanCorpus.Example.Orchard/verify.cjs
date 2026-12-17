// Run against a newly built local example. All tenant data stays in a temporary directory.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');
const { spawn } = require('node:child_process');
const { once } = require('node:events');
const { randomBytes } = require('node:crypto');
const { setTimeout: delay } = require('node:timers/promises');
const { chromium } = require('playwright-core');

const name = 'Rowles.LeanCorpus.Example.Orchard';
const ordinal = (a, b) => a.localeCompare(b, 'en');
const output = path.resolve(process.argv[2] || path.join(__dirname, '../../../artifacts/bin', name, 'release'));
const deps = JSON.parse(fs.readFileSync(path.join(output, name + '.deps.json')));
const libraries = Object.keys(deps.libraries);
assert(libraries.some(id => id.includes('LeanCorpus.OrchardCore.Search/')));
assert.deepEqual([...libraries, ...fs.readdirSync(output, { recursive: true })].filter(id => /lucene/i.test(id)), []);

const root = fs.mkdtempSync(path.join(os.tmpdir(), 'orchard-search-'));
const password = randomBytes(20).toString('hex') + 'Aa1!';
const evidence = process.env.ORCHARD_EVIDENCE;
let host, browser, baseURL, admin, visitor;

async function start() {
    // A developer or CI tool environment supplies the dotnet host on PATH.
    host = spawn('dotnet', [path.join(output, name + '.dll'), '--urls', 'http://127.0.0.1:0'], // NOSONAR
        { cwd: root, stdio: ['ignore', 'pipe', 'inherit'] });
    host.stdout.pipe(fs.createWriteStream(path.join(root, 'host.log'), { flags: 'a' }));
    baseURL = await new Promise((resolve, reject) => {
        const timer = setTimeout(() => reject(new Error('Host startup timed out')), 30000);
        host.once('exit', code => { clearTimeout(timer); reject(new Error('Host exited ' + code)); });
        host.stdout.on('data', data => {
            const url = data.toString().match(/Now listening on: (http:\/\/127\.0\.0\.1:\d+)/);
            if (url) { clearTimeout(timer); resolve(url[1]); }
        });
    });
    admin = await browser.newPage({ baseURL });
    visitor = await browser.newPage({ baseURL });
}

async function stop() {
    if (host?.exitCode === null && !host.signalCode) {
        const exited = once(host, 'exit');
        host.kill('SIGTERM');
        await exited;
    }
}

async function setup() {
    await admin.goto('/');
    await admin.fill('#SiteName', 'Orchard Search');
    await admin.click('#recipeButton');
    await admin.click('[data-recipe-name=OrchardSearch]');
    await admin.selectOption('#SiteTimeZone', 'Europe/London');
    await admin.fill('#UserName', 'admin');
    await admin.fill('#Email', 'admin@example.test');
    await admin.fill('#Password', password);
    await admin.fill('#PasswordConfirmation', password);
    await admin.click('#SubmitButton', { timeout: 90000 });
    await admin.locator('#SubmitButton').waitFor({ state: 'detached', timeout: 90000 });
}

async function login() {
    await admin.goto('/Login');
    await admin.fill('[name="LoginForm.UserName"]', 'admin');
    await admin.fill('[name="LoginForm.Password"]', password);
    await admin.locator('button[type=submit]').first().click();
}

async function article(title, body, action = 'Publish', url = '/Admin/Contents/ContentTypes/Article/Create') {
    await admin.goto(url);
    await admin.fill('[name="TitlePart.Title"]', title);
    await admin.fill('[name="Article.Body.Text"]', body);
    await admin.click('[name="submit.' + action + '"]');
    await admin.goto('/Admin/Contents/ContentItems');
    return admin.getByRole('link', { name: title, exact: true }).first().getAttribute('href');
}

async function confirmAction(url, selector, button) {
    await admin.goto(url);
    const link = admin.locator(selector);
    const target = await link.getAttribute('href');
    const posted = admin.waitForResponse(response => response.request().method() === 'POST'
        && new URL(response.url()).pathname === new URL(target, baseURL).pathname);
    await link.evaluate(element => element.click());
    if (button)
        await admin.getByRole('button', { name: button, exact: true }).click();
    assert.equal((await posted).status(), 302);
    await admin.waitForLoadState('domcontentloaded');
}

async function search(term, expected) {
    const deadline = Date.now() + 90000;
    do {
        const response = await visitor.goto('/search?terms=' + encodeURIComponent(term));
        assert.equal(response.status(), 200);
        await visitor.locator('input[name=Terms]').waitFor();
        const titles = await visitor.locator('h2 a').allTextContents();
        if (JSON.stringify(titles.toSorted(ordinal)) === JSON.stringify(expected.toSorted(ordinal))) {
            console.log(term, titles);
            return;
        }
        await delay(1000);
    } while (Date.now() < deadline);
    throw new Error(await visitor.innerText('body'));
}

async function verify() {
    fs.cpSync(path.join(__dirname, 'Recipes'), path.join(root, 'Recipes'), { recursive: true });
    fs.mkdirSync(path.join(root, 'wwwroot'));
    browser = await chromium.launch();
    await start();
    await setup();
    await login();
    const title = 'Coastal walks', control = 'Island paths';
    const edit = await article(title, 'seaglass wintertide');
    await article(control, 'seaglass lighthouse');
    await article('Hidden draft', 'seaglass wintertide', 'Save');
    await search('seaglass', [title, control]);
    await search('coastal', [title]);
    await visitor.goto('/search');
    const input = visitor.locator('input[name=Terms]');
    await input.fill('wintertide');
    await input.press('Enter');
    await visitor.getByRole('link', { name: title }).waitFor();
    assert.deepEqual(await visitor.locator('h2 a').allTextContents(), [title]);
    if (evidence) {
        fs.mkdirSync(evidence, { recursive: true });
        fs.writeFileSync(path.join(evidence, 'libraries.json'), JSON.stringify(libraries.toSorted(ordinal), null, 2));
        await visitor.screenshot({ path: path.join(evidence, 'search.png') });
    }
    await visitor.getByRole('link', { name: title }).click();
    assert.match(await visitor.innerText('body'), /wintertide/);
    await article(title, 'seaglass driftwood', 'Publish', edit);
    await search('driftwood', [title]);
    await search('wintertide', []);
    const item = edit.split('/Edit')[0];
    const list = '/Admin/Contents/ContentItems';
    await confirmAction(list, 'a[href^="' + item + '/Unpublish"]', 'Yes');
    await search('seaglass', [control]);
    await confirmAction(list, 'a[href^="' + item + '/Delete"]', 'Ok');
    assert.equal(await admin.getByRole('link', { name: title, exact: true }).count(), 0);
    await stop();
    await start();
    await search('seaglass', [control]);
    await login();
    await confirmAction('/Admin/Indexing', 'a[href*="/rebuild/"]');
    await search('seaglass', [control]);
    await search('driftwood', []);
    console.log('Orchard search verified');
}

verify().finally(async () => {
    await browser?.close();
    await stop();
    fs.rmSync(root, { recursive: true, force: true });
}).catch(error => { console.error(error); process.exitCode = 1; });
