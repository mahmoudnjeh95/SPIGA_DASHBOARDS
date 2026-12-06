import { test, expect, Browser, BrowserContext, Page } from '@playwright/test';
import { spawn, ChildProcess } from 'child_process';
import * as http from 'http';
import * as path from 'path';
import * as fs from 'fs';
import { open, signIn, expectShell, watchErrors } from './helpers';

// A deployment restarts the site. The open pages (kiosks, TVs, office PCs)
// lose their Blazor connection; they must come back by themselves on the new
// version, still signed in, without anyone touching them (spiga.js
// spigaReconnect, /health, Data Protection keys kept outside the site).

const repo = path.resolve(__dirname, '..', '..', '..');
const webProject = path.join(repo, 'src', 'Spiga.Web');
const webDll = path.join(webProject, 'bin', 'Debug', 'net8.0', 'Spiga.Web.dll');
const redeployPort = Number(process.env.SPIGA_E2E_REDEPLOY_PORT ?? 5197);
const B = `http://127.0.0.1:${redeployPort}`;

test.describe('after a deployment', () => {
  test('/health answers 200 "ok", is never cached and says nothing else', async ({ request }) => {
    const r = await request.get('/health');
    expect(r.status()).toBe(200);
    expect(await r.text()).toBe('ok');
    expect(r.headers()['cache-control']).toContain('no-store');
  });

  test('a page told the server is new waits while the site answers 503, then reloads once it answers 200', async ({ page }) => {
    let offline = true;
    await page.route('**/health', route => offline
      ? route.fulfill({ status: 503, contentType: 'text/html', body: '<h1>Site en maintenance</h1>' })
      : route.continue());
    await open(page);
    await page.evaluate(() => { (window as any).__beforeDeploy = 1; });

    // What Blazor does when the circuit is unknown to the server (new version).
    await page.evaluate(() => document.getElementById('components-reconnect-modal')!.className = 'reconnect-bar components-reconnect-rejected');
    await expect(page.locator('#components-reconnect-modal')).toBeVisible();
    await expect(page.locator('#components-reconnect-modal')).toContainText('Mise à jour du site');

    // Still offline (app_offline.htm): the page must NOT reload onto the 503 answer.
    await page.waitForTimeout(7_000);
    expect(await page.evaluate(() => (window as any).__beforeDeploy)).toBe(1);

    // The new version answers: the page reloads by itself.
    offline = false;
    await page.waitForFunction(() => (window as any).__beforeDeploy === undefined, null, { timeout: 15_000 });
    await expect(page.locator('.welcome, .gate-card, .shell').first()).toBeVisible({ timeout: 30_000 });
  });

  test.describe('restart of the server under open screens', () => {
    test.describe.configure({ timeout: 240_000 });

    let server: ChildProcess | undefined;
    let log = '';

    function start() {
      if (!fs.existsSync(webDll)) throw new Error(`Build Spiga.Web first: ${webDll}`);
      log = '';
      server = spawn('dotnet', [webDll], {
        cwd: webProject,
        env: {
          ...process.env,
          ASPNETCORE_ENVIRONMENT: 'Development',
          ASPNETCORE_URLS: B,
          Spiga__AppDatabase__SqliteFile: process.env.SPIGA_E2E_APPDB!,
          Spiga__DataProtection__KeysFolder: process.env.SPIGA_E2E_KEYS!,
        },
        stdio: ['ignore', 'pipe', 'pipe'],
      });
      server.stdout!.on('data', d => { log += d; });
      server.stderr!.on('data', d => { log += d; });
    }

    async function waitUp() {
      for (let i = 0; i < 120; i++) {
        try {
          const ok = await new Promise<boolean>(resolve => {
            http.get(`${B}/health`, r => { r.resume(); resolve(r.statusCode === 200); }).on('error', () => resolve(false));
          });
          if (ok) return;
        } catch { /* not yet */ }
        await new Promise(r => setTimeout(r, 500));
      }
      throw new Error(`The second host did not start:\n${log}`);
    }

    async function stop() {
      if (!server || server.exitCode !== null) return;
      const exited = new Promise(r => server!.once('exit', r));
      server.kill('SIGTERM');
      await exited;
    }

    // What IIS shows while app_offline.htm is in place.
    function offlinePage(): Promise<http.Server> {
      return new Promise(resolve => {
        const s = http.createServer((_, res) => { res.writeHead(503, { 'Content-Type': 'text/html' }); res.end('<h1>Site en maintenance</h1>'); });
        s.listen(redeployPort, '127.0.0.1', () => resolve(s));
      });
    }

    async function newContext(browser: Browser): Promise<BrowserContext> {
      return browser.newContext({ baseURL: B, locale: 'fr-FR', timezoneId: 'Africa/Tunis', viewport: { width: 1440, height: 900 } });
    }

    test.afterAll(async () => { await stop(); });

    test('a signed-in page and a kiosk come back on the new version by themselves, still signed in', async ({ browser }) => {
      start();
      await waitUp();

      const office = await (await newContext(browser)).newPage();
      const errors = watchErrors(office);
      await signIn(office);
      await expectShell(office);
      await office.goto('/admin/acces');
      await expectShell(office);
      const url = office.url();

      const kiosk = await (await newContext(browser)).newPage();
      await open(kiosk, '/?ecran=kiosk');
      await expect(kiosk.locator('.kiosk')).toBeVisible();

      for (const p of [office, kiosk])
        await p.evaluate(() => { (window as any).__beforeDeploy = 1; });

      // Deployment: the site stops, IIS answers 503 for a while, the new version starts.
      await stop();
      const offline = await offlinePage();
      await expect(office.locator('#components-reconnect-modal')).toBeVisible({ timeout: 15_000 });
      // The kiosk keeps its last screen, without any banner over it.
      await expect(kiosk.locator('#components-reconnect-modal')).toBeHidden();
      await expect(kiosk.locator('.kiosk')).toBeVisible();
      await new Promise(r => setTimeout(r, 6_000));
      expect(await office.evaluate(() => (window as any).__beforeDeploy)).toBe(1);
      await new Promise<void>(r => offline.close(() => r()));
      start();
      await waitUp();

      // Both pages reload by themselves (Blazor retries every 20 s).
      for (const p of [office, kiosk])
        await p.waitForFunction(() => (window as any).__beforeDeploy === undefined, null, { timeout: 90_000, polling: 1_000 });

      // Same page, still signed in: the sign-in kept in the tab is readable by the new version.
      await expectShell(office);
      expect(office.url()).toBe(url);
      await expect(office.locator('#login')).toHaveCount(0);
      await expect(office.locator('#components-reconnect-modal')).toBeHidden();
      await expect(kiosk.locator('.kiosk')).toBeVisible();

      // Only the expected noise of a lost connection while the server was away.
      const unexpected = errors.filter(e => !/WebSocket|connection|Connection|reconnect|_blazor|Failed to load resource|ERR_CONNECTION|503|negotiat/i.test(e));
      expect(unexpected).toEqual([]);
    });
  });
});
