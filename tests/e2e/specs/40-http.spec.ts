import { test, expect } from '@playwright/test';

// What the server sends, before any script runs.
test.describe('HTTP', () => {
  test('the application page is served with the French language and no cache', async ({ request }) => {
    const r = await request.get('/');
    expect(r.status()).toBe(200);
    const html = await r.text();
    expect(html).toContain('<html lang="fr">');
    expect(html).toContain('name="viewport"');
    expect(r.headers()['cache-control']).toContain('no-store');
  });

  test('the page cannot be framed by another site (clickjacking)', async ({ request }) => {
    const r = await request.get('/');
    expect(r.headers()['x-frame-options']).toMatch(/SAMEORIGIN|DENY/i);
  });

  test('the antiforgery cookie is HttpOnly and SameSite=Strict', async ({ request }) => {
    const r = await request.get('/');
    const cookie = r.headersArray().filter(h => h.name.toLowerCase() === 'set-cookie').map(h => h.value).join('\n');
    expect(cookie).toMatch(/Antiforgery/);
    expect(cookie).toMatch(/httponly/i);
    expect(cookie).toMatch(/samesite=strict/i);
  });

  test('the server does not reveal application data before sign-in', async ({ request }) => {
    const html = await (await request.get('/admin/acces')).text();
    expect(html).not.toContain('Nouvel utilisateur');
    expect(html).not.toContain('pbkdf2');
  });

  test('static assets are served and cache-busted', async ({ request }) => {
    const html = await (await request.get('/')).text();
    const assets = [...html.matchAll(/(?:href|src)="(_content\/[^"]+\?v=[^"]+)"/g)].map(m => m[1]);
    expect(assets.length).toBeGreaterThanOrEqual(5);
    for (const asset of assets) {
      const r = await request.get('/' + asset);
      expect(r.status(), asset).toBe(200);
    }
    expect((await request.get('/_framework/blazor.web.js')).status()).toBe(200);
  });

  test('files of the server are not reachable', async ({ request }) => {
    for (const path of ['/appsettings.json', '/appsettings.Development.json', '/Spiga.Web.dll', '/web.config', '/../database/spiga_suivi.db', '/database/spiga_dashboards.db', '/.env'])
      expect([404, 400], path).toContain((await request.get(path)).status());
    // An address without extension is a screen (« Page introuvable »): the
    // application page comes back, never the file.
    for (const path of ['/.git/config', '/database/schema']) {
      const body = await (await request.get(path)).text();
      expect(body, path).toContain('<html lang="fr">');
      expect(body, path).not.toMatch(/\[core\]|repositoryformatversion|CREATE TABLE|ConnectionString/i);
    }
  });

  test('a POST without antiforgery token is refused', async ({ request }) => {
    const r = await request.post('/', { form: { login: 'admin', password: 'x' } });
    expect(r.status()).toBeGreaterThanOrEqual(400);
  });

  // WEB-01 (fixed): hardening expected for a deployment at a tier-1 customer.
  for (const url of ['/', '/_content/Spiga.UI/spiga.js', '/health']) {
    test(`security headers on ${url}: nosniff, referrer policy, permissions and content security policy`, async ({ request }) => {
      const h = (await request.get(url)).headers();
      expect(h['x-content-type-options']).toBe('nosniff');
      expect(h['referrer-policy']).toBe('same-origin');
      expect(h['permissions-policy']).toContain('camera=()');
      const csp = h['content-security-policy'];
      expect(csp).toContain("script-src 'self';");
      expect(csp).not.toMatch(/script-src[^;]*unsafe-(inline|eval)/);
      expect(csp).toContain("object-src 'none'");
      expect(csp).toContain('frame-ancestors');
    });
  }

  // The policy is not only sent: the whole application works under it.
  test('no page breaks the content security policy', async ({ page }) => {
    const violations: string[] = [];
    page.on('console', m => { if (/Content Security Policy|Refused to/i.test(m.text())) violations.push(m.text()); });
    await page.goto('/');
    await expect(page.locator('.welcome, .gate-card, .shell').first()).toBeVisible({ timeout: 30_000 });
    await page.waitForFunction(() => (window as any).Blazor !== undefined);
    expect(violations).toEqual([]);
    // An injected inline script and an onclick= attribute do not run.
    await page.evaluate(() => {
      const s = document.createElement('script');
      s.textContent = 'window.__inline = 1';
      document.head.appendChild(s);
      const b = document.createElement('button');
      b.setAttribute('onclick', 'window.__onclick = 1');
      document.body.appendChild(b);
      b.click();
    });
    expect(await page.evaluate(() => [(window as any).__inline, (window as any).__onclick])).toEqual([undefined, undefined]);
    expect(violations.length).toBeGreaterThan(0);
  });

  // WEB-02 (fixed).
  test('the server banner does not name the web server', async ({ request }) => {
    const h = (await request.get('/')).headers();
    expect(h['server']).toBeUndefined();
  });
});
