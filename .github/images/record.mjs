import assert from 'node:assert/strict';
import { execFileSync, spawn } from 'node:child_process';
import { existsSync, openSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { chromium } from 'playwright';

const { WORK, BASE_URL, HOOK_PORT, ADMIN_KEY, ENGINE, DB } = process.env;
const fps = 25;
const view = { width: 960, height: 593 };

const browser = await chromium.launch();
const context = await browser.newContext({
    viewport: view,
    deviceScaleFactor: 2,
    colorScheme: 'light',
    reducedMotion: 'reduce'
});
context.setDefaultTimeout(5000);
let webshop = 200;
const hooks = createServer((request, response) => {
    request.resume().on('end', () => response.writeHead(request.headers.host.startsWith('webshop') ? webshop : 200).end());
}).listen(HOOK_PORT);
const log = openSync(`${WORK}/trignis.log`, 'w');
const trignis = spawn('./Trignis', { stdio: ['ignore', log, log] });
process.on('exit', () => trignis.kill());

const until = async (what, check) => {
    for (let attempt = 0; attempt < 80; attempt++) {
        const result = await check().catch(() => null);
        if (result) return result;
        await new Promise((resolve) => setTimeout(resolve, 250));
    }
    throw new Error(`timed out: ${what}`);
};
const get = async (path) => (await context.request.get(BASE_URL + path)).json();
const sql = (statement) =>
    execFileSync(ENGINE, ['exec', 'trignis-record', 'psql', '-h', '127.0.0.1', '-U', 'postgres', 'demo', '-c', statement], { encoding: 'utf8' }).trim();

const synced = (count) =>
    until(`${count} synced objects`, async () => {
        const { environments } = await get('/health/state');
        return environments.flatMap((environment) => environment.objects).length === count;
    });
await synced(1);
const { csrf } = await get('/ui/api/auth/csrf');
const signIn = await context.request.post(`${BASE_URL}/ui/api/auth`, { data: { csrf, apiKey: ADMIN_KEY } });
assert.ok(signIn.ok(), `sign in: ${signIn.status()}`);
// fit the narrow recording viewport
await context.addInitScript(() => {
    const sheet = new CSSStyleSheet();
    sheet.replaceSync('h1 { white-space: nowrap }');
    document.adoptedStyleSheets = [sheet];
    // a release number dates the recording
    new MutationObserver(() => {
        for (const label of document.querySelectorAll('#healthVersion'))
            if (/\d/.test(label.textContent)) label.textContent = 'Latest';
    }).observe(document, { childList: true, subtree: true });
});
const dashboard = await context.newPage();
const terminal = await context.newPage();
let page = terminal;

let now = 0;
const shots = [];
const moves = [{ from: 0, to: 0, x: 760, y: 500 }];
const clicks = [];
const zooms = [{ from: 0, to: 0, scale: 1, x: 480, y: 296 }];

const hold = (ms) => (now += ms);
const snap = async (fade = 0, settle = 250) => {
    await page.waitForTimeout(settle);
    shots.push({ at: now, fade, png: (await page.screenshot()).toString('base64') });
};
const zoom = (scale, x, y, ms) => zooms.push({ from: now, to: now + ms, scale, x, y });
const moveTo = async (target, ms = 640) => {
    const box = await target.boundingBox();
    const x = box.x + Math.min(box.width / 2, 120);
    const y = box.y + box.height / 2;
    moves.push({ from: now, to: now + ms, x, y });
    hold(ms);
    await page.mouse.move(x, y);
    await snap(80);
    hold(120);
};
const click = async (target, fade = 160, settle = 500) => {
    await moveTo(target);
    clicks.push(now);
    await target.click();
    hold(100);
    await snap(fade, settle);
};
const type = async (text, pace = 64) => {
    for (const key of text) {
        await page.keyboard.type(key);
        hold(pace);
        await snap(0, 60);
    }
};

const button = (name) => page.getByRole('button', { name, exact: true }).and(page.locator(':visible')).first();
const nav = (name) => page.locator('.nav-item').filter({ hasText: name });

const escape = (text) => text.replace(/&/g, '&amp;').replace(/</g, '&lt;');

// Config file: one source, two tables, two destinations
const config = `provider: postgres
databases:
  shop: "${DB}"

tables:
  - name: Items
    database: shop
    table: public.items
    procedure: web.get_items_sync
  - name: Orders
    database: shop
    table: public.orders
    procedure: web.get_orders_sync

destinations:
  - name: archive
    type: file
    path: "exports/{object}/changes-{timestamp}.json"
  - name: webshop-api
    type: http
    url: "http://webshop.localhost:${HOOK_PORT}/api/changes"
`;
const shown = config.replace(DB, 'Host=db;Database=shop;Username=trignis;Password=********').replace(`.localhost:${HOOK_PORT}`, '.example');
const editor = await context.newPage();
page = editor;
await editor.setContent(`<!doctype html><style>
body { margin: 0; background: #17181d; color: #ececf1; font: 16px/1.5 'IBM Plex Mono', 'Cascadia Code', 'DejaVu Sans Mono', monospace; }
header { padding: 9px 30px; background: #22242b; font-size: 15px; } header i { font-style: normal; color: #a3a5b1; float: right }
pre { margin: 0; padding: 14px 30px; font: inherit } b { color: #f3a79d; font-weight: 400 } u { text-decoration: none; background: #ececf1 }
</style><header>environments/webshop.yaml<i></i></header><pre></pre>`);
const lines = shown.trimEnd().split('\n').map((line) => escape(line).replace(/^([ -]*)(\w+:)/, '$1<b>$2</b>'));
for (let count = 0; count <= lines.length; count++) {
    await editor.locator('pre').evaluate((node, html) => (node.innerHTML = html), lines.slice(0, count).join('\n') + '<u> </u>');
    await snap(0, 0);
    hold(count ? 130 : 600);
}
hold(900);
writeFileSync('environments/webshop.yaml', config);
await synced(3);
await editor.locator('header i').evaluate((node) => (node.textContent = 'Saved'));
await snap(160);
const configStill = (await editor.screenshot()).toString('base64');
await editor.setViewportSize({ width: 960, height: 611 });
const siteStill = (await editor.screenshot()).toString('base64');
await editor.setViewportSize(view);
hold(1900);
page = terminal;

// Terminal: change one row, read the exported file
await terminal.setContent(`<!doctype html><style>
body { margin: 0; background: #17181d; color: #ececf1; }
pre { margin: 0; padding: 26px 30px; font: 19px/1.6 'IBM Plex Mono', 'Cascadia Code', 'DejaVu Sans Mono', monospace; white-space: pre-wrap; }
b { color: #f3a79d; font-weight: 400 } i { font-style: normal; color: #a3a5b1 } u { text-decoration: none; background: #ececf1 }
</style><pre></pre>`);
let printed = '';
const print = (html) => terminal.locator('pre').evaluate((node, value) => (node.innerHTML = value), (printed += html) + '<u> </u>');
const command = async (text) => {
    for (const key of text) {
        await print(escape(key));
        hold(30);
        await snap(0, 0);
    }
    hold(250);
};
const answer = async (text) => {
    await print(`\n<i>${escape(text)}</i>\n\n<b>$</b> `);
    await snap(0, 50);
};
const statement = "UPDATE items SET price = 24.50 WHERE sku = 'CB-2041'";
await print('<b>$</b> ');
await snap(260);
hold(700);
await command(`psql -c "${statement}"`);
await answer(sql(statement));
const file = await until('export file', async () => existsSync('exports/Items') && readdirSync('exports/Items').find((name) => name.endsWith('.json')));
hold(1100);
await command(`cat exports/Items/${file}`);
await answer(readFileSync(`exports/Items/${file}`, 'utf8').trim());
hold(2200);

// Dashboard: position per table
page = dashboard;
await until('connection check', async () => {
    await page.goto(`${BASE_URL}/ui/dashboard`);
    await page.locator('#connHealthBody').getByText('Healthy').first().waitFor({ timeout: 1000 });
    return true;
});
await page.locator('#syncBody').getByText('Items').waitFor();
await snap(320, 800);
hold(1500);
await page.locator('main table').last().scrollIntoViewIfNeeded();
await snap(300);
hold(1900);

// Dead letter: the webshop was down for one change
webshop = 503;
sql("UPDATE orders SET status = 'Shipped' WHERE id = 1001");
await until('dead letter', async () => (await get('/ui/api/deadletters')).total === 1);
webshop = 200;
await click(nav('Dead Letters'), 200, 900);
hold(900);
await click(page.locator('#tableBody tr').first(), 200, 700);
hold(1700);
const stills = { 'screenshot-config': configStill, 'screenshot-site': siteStill };
const still = async (name, path, prepare) => {
    const tab = await context.newPage();
    await tab.setViewportSize(view);
    await tab.goto(BASE_URL + path);
    await tab.waitForTimeout(1000);
    await prepare?.(tab);
    await tab.waitForTimeout(500);
    stills[name] = (await tab.screenshot()).toString('base64');
    await tab.close();
};
await still('screenshot-deadletter', '/ui/deadletters', async (tab) => {
    await tab.locator('#tableBody tr').first().click();
    await tab.locator('#replayBtn').scrollIntoViewIfNeeded();
});
await button('Replay').scrollIntoViewIfNeeded();
await snap(300);
hold(1500);
await click(button('Replay'), 200, 1200);
await page.getByText('No dead letters found').waitFor();
await snap(160);
hold(1900);
const open = async (tab) => {
    await tab.locator('.row-link').filter({ hasText: 'webshop' }).click();
    await tab.getByText('webshop-api').waitFor();
};
await still('screenshot', '/ui/dashboard');
await still('screenshot-environments', '/ui/environments', open);

moves.push({ from: now, to: now + 700, x: moves[0].x, y: moves[0].y });
hold(100);
shots.push({ at: now, fade: 500, png: shots[0].png });
hold(600);

const openStage = async (deviceScaleFactor) => {
    const stage = await browser.newPage({ viewport: { width: 1200, height: 795 }, deviceScaleFactor });
    await stage.setContent(`<!doctype html><style>
* { margin: 0; box-sizing: border-box; }
body { width: 1200px; height: 795px; overflow: hidden; background:
  linear-gradient(135deg, #ed887e 0%, #f3a69c 35%, #f9beb4 62%, #fbd8cf 82%, #fde6e0 100%); }
#window { position: absolute; left: 36px; top: 36px; width: 1128px; height: 723px; border-radius: 12px; overflow: hidden; background: #fff; }
#shade { position: absolute; left: 36px; top: 36px; width: 1128px; height: 723px; border-radius: 12px; box-shadow: 0 24px 56px -8px #6b201859; }
#bar { height: 26px; background: #ebebed; display: flex; align-items: center; gap: 7px; padding-left: 12px; }
#bar i { width: 8px; height: 8px; border-radius: 50%; background: #c3c5c9; }
#screen { position: relative; width: 1128px; height: 697px; }
#screen img { position: absolute; inset: 0; width: 100%; height: 100%; }
#cursor { position: absolute; left: 0; top: 0; width: 24px; height: 24px; transform-origin: 4px 3px; filter: drop-shadow(0 1px 2px #0006); }
#ring { position: absolute; width: 32px; height: 32px; margin: -16px; border-radius: 50%; background: #c2410c; }
#camera { position: absolute; inset: 0; }
</style><div id="camera"><div id="shade"></div><div id="window"><div id="bar"><i></i><i></i><i></i></div>
<div id="screen"><img id="under"><img id="over"><div id="ring"></div>
<svg id="cursor" viewBox="0 0 24 24"><path d="M4 3v16.5l4.3-4 2.7 6.2 3-1.3-2.7-6.1H17z" fill="#0f1f2b" stroke="#fff" stroke-width="1.5" stroke-linejoin="round"/></svg></div></div></div>`);
    await stage.evaluate(
        async (data) => {
            const images = await Promise.all(
                data.shots.map(async ({ png }) => {
                    const image = new Image();
                    image.src = `data:image/png;base64,${png}`;
                    await image.decode();
                    return image.src;
                })
            );
            const $ = (id) => document.getElementById(id);
            const ease = (p) => (p < 0.5 ? 4 * p ** 3 : 1 - (2 - 2 * p) ** 3 / 2);
            const at = (keys, time, props) => {
                const index = keys.findLastIndex((key) => key.from <= time);
                const key = keys[index];
                const previous = keys[index - 1] ?? key;
                const p = key.to > key.from ? ease(Math.min(1, (time - key.from) / (key.to - key.from))) : 1;
                return props.map((prop) => previous[prop] + (key[prop] - previous[prop]) * p);
            };
            const ratio = 1128 / data.width;
            window.render = async (time) => {
                const index = data.shots.findLastIndex((shot) => shot.at <= time);
                const { at: start, fade } = data.shots[index];
                $('under').src = images[Math.max(0, index - 1)];
                $('over').src = images[index];
                $('over').style.opacity = fade ? Math.min(1, (time - start) / fade) : 1;
                const [x, y] = at(data.moves, time, ['x', 'y']);
                const since = time - (data.clicks.findLast((click) => click <= time) ?? -1e9);
                const press = since < 200 ? 1 - 0.14 * Math.sin((Math.PI * since) / 200) : 1;
                $('cursor').style.transform = `translate(${x * ratio - 4}px, ${y * ratio - 3}px) scale(${press})`;
                $('ring').style.cssText =
                    `left:${x * ratio}px;top:${y * ratio}px;opacity:${since < 360 ? 0.28 * (1 - since / 360) : 0};transform:scale(${0.4 + Math.min(1, since / 360) * 0.8})`;
                const [scale, cx, cy] = at(data.zooms, time, ['scale', 'x', 'y']);
                $('camera').style.transformOrigin = `${36 + cx * ratio}px ${62 + cy * ratio}px`;
                $('camera').style.transform = `scale(${scale})`;
                await Promise.all([$('under').decode(), $('over').decode()]);
            };
        },
        { shots, moves, clicks, zooms, width: view.width }
    );
    return stage;
};

const poster = await openStage(2);
await poster.addStyleTag({ content: '#cursor, #ring { display: none; }' });
const { 'screenshot-site': site, ...wide } = stills;
for (const [name, png] of [...Object.entries(wide), ['screenshot-site', site]]) {
    if (name === 'screenshot-site') {
        await poster.setViewportSize({ width: 1200, height: 900 });
        await poster.addStyleTag({ content: 'body { height: 900px } #window, #shade { top: 78px; height: 744px } #screen { height: 718px }' });
    }
    await poster.evaluate(async (data) => {
        const over = document.getElementById('over');
        over.src = `data:image/png;base64,${data}`;
        over.style.opacity = 1;
        await over.decode();
    }, png);
    await poster.screenshot({ path: `${WORK}/${name}.png` });
}
await poster.close();

const frames = Math.floor((now / 1000) * fps);
const workers = 4;
await Promise.all(
    Array.from({ length: workers }, async (_, worker) => {
        const stage = await openStage(1);
        for (let frame = worker; frame < frames; frame += workers) {
            await stage.evaluate((time) => window.render(time), (frame * 1000) / fps);
            await stage.screenshot({ path: `${WORK}/frames/${String(frame).padStart(4, '0')}.png` });
        }
    })
);
await browser.close();
hooks.close();
trignis.kill();
console.log(`${frames} frames, ${(now / 1000).toFixed(1)} s`);
