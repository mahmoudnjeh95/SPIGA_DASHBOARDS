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

  // Hardening expected for a deployment at a tier-1 customer; the host does
  // not send these headers yet (see TEST_REPORT.md, finding WEB-01).
  test('security headers: nosniff, referrer policy and content security policy', async ({ request }) => {
    test.fail(true, 'WEB-01: Spiga.Web sends no X-Content-Type-Options, Referrer-Policy or Content-Security-Policy');
    const h = (await request.get('/')).headers();
    expect(h['x-content-type-options']).toBe('nosniff');
    expect(h['referrer-policy']).toBeTruthy();
    expect(h['content-security-policy']).toBeTruthy();
  });

  test('the server banner does not name the web server', async ({ request }) => {
    test.fail(true, 'WEB-02: Kestrel sends "Server: Kestrel" (AddServerHeader is not turned off)');
    const h = (await request.get('/')).headers();
    expect(h['server']).toBeUndefined();
  });
});
