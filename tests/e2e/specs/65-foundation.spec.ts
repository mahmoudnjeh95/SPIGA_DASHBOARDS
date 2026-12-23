import { test, expect, Page } from '@playwright/test';
import { ADMIN, open, toLogin, submitLogin, signIn, expectShell, createUser, watchErrors } from './helpers';

// What every screen stands on (docs/ui-foundation.md): the menu on a small
// screen, messages, tables, and the inactivity lock.

// The account chooses its own password at its first sign-in.
async function firstSignIn(page: Page, login: string, temporary: string) {
  await submitLogin(page, login, temporary);
  await page.locator('#pwd-new, nav.navwrap').first().waitFor({ timeout: 15_000 });
}

const scrollTop = (page: Page) => page.evaluate(() => document.querySelector('.main')!.scrollTop || document.scrollingElement!.scrollTop);

test.describe('small screen', () => {
  test.use({ viewport: { width: 390, height: 844 } });

  test('the menu is a drawer: opened by its button, closed by Escape, by the shade and by choosing a page', async ({ page }) => {
    const errors = watchErrors(page);
    await signIn(page);
    const menu = page.locator('nav.navwrap');
    const button = page.locator('.ctx-menu');
    // Beside the screen and out of the keyboard's reach.
    const closed = async () => {
      await expect(menu).not.toBeInViewport();
      await expect(page.locator('#menu')).toHaveAttribute('inert');
    };
    await expect(button).toBeVisible();
    await closed();
    // One line only: the page starts right under it.
    expect((await page.locator('header.ctx').boundingBox())!.height).toBeLessThanOrEqual(60);

    await button.click();
    await expect(menu).toBeInViewport();
    await expect(page.locator('#menu')).not.toHaveAttribute('inert');
    await expect(button).toHaveAttribute('aria-expanded', 'true');
    await page.keyboard.press('Escape');
    await closed();
    await expect(button).toBeFocused();

    await button.click();
    await page.mouse.click(380, 400);
    await closed();

    await button.click();
    await page.click('nav a.nav[href="maintenance/arrets"]');
    await expect(page.locator('h1')).toContainText('Arrêts');
    await closed();
    await expect(page.locator('.crumb b')).toHaveText('Arrêts');
    expect(errors).toEqual([]);
  });

  test('no page is wider than the screen', async ({ page }) => {
    await signIn(page);
    await expect(page.locator('.ctx-menu')).toBeVisible();
    for (const route of ['production/conditionnement', 'maintenance/arrets', 'rh/calendrier', 'admin/parametres']) {
      await page.goto('/' + route);
      await expect(page.locator('h1')).toBeVisible({ timeout: 15_000 });
      await page.waitForTimeout(1500);
      const over = await page.evaluate(() => {
        const main = document.querySelector('.main')!;
        return Math.max(main.scrollWidth - main.clientWidth, document.documentElement.scrollWidth - innerWidth);
      });
      expect(over, route).toBeLessThanOrEqual(1);
    }
  });
});

test.describe('shell and tables', () => {
  test('a page opens at its top, and a folded group of the menu stays folded after a reload', async ({ page }) => {
    await signIn(page);
    await expectShell(page);
    await page.click('nav a.nav[href="admin/parametres"]');
    await expect(page.locator('h1')).toContainText('Paramètres');
    await page.waitForTimeout(800);
    await expect(page.locator('.main table tbody tr').first()).toBeVisible();
    await page.mouse.move(900, 500);
    await page.mouse.wheel(0, 600);
    await expect.poll(() => scrollTop(page)).toBeGreaterThan(0);
    await page.click('nav a.nav[href="production/conditionnement"]');
    await expect(page.locator('h1')).toContainText('Conditionnement');
    await expect.poll(() => scrollTop(page)).toBe(0);

    const group = page.locator('nav button.grp', { hasText: 'Maintenance' });
    await group.click();
    await expect(group).toHaveAttribute('aria-expanded', 'false');
    await expect(page.locator('nav a.nav[href="maintenance/arrets"]')).toBeHidden();
    await page.reload();
    await expectShell(page);
    await expect(group).toHaveAttribute('aria-expanded', 'false');
    await group.click();
    await expect(page.locator('nav a.nav[href="maintenance/arrets"]')).toBeVisible();
  });

  test('table titles sort with the keyboard and never cover a row', async ({ page }) => {
    await signIn(page);
    await expectShell(page);
    await page.click('nav a.nav[href="admin/audit"]');
    const sort = page.locator('.th-sort').first();
    await sort.waitFor();
    await sort.focus();
    await page.keyboard.press('Enter');
    await expect(page.locator('thead th').first()).toHaveAttribute('aria-sort', /ascending|descending/);

    for (const width of [1440, 1280, 1024, 700]) {
      await page.setViewportSize({ width, height: 800 });
      await page.evaluate(() => { document.querySelector('.main')!.scrollTop = 0; });
      await page.waitForTimeout(400);
      const covered = await page.evaluate(() => {
        const head = Math.max(...[...document.querySelectorAll('.main thead th')].map(h => h.getBoundingClientRect().bottom));
        return head - document.querySelector('.main tbody tr')!.getBoundingClientRect().top;
      });
      expect(covered, `width ${width}`).toBeLessThanOrEqual(1.5);
    }
  });
});

test.describe('inactivity lock', () => {
  test.setTimeout(200_000);

  test('the lock hides everything, keeps what was typed, and another person finds nothing of it', async ({ page, context }) => {
    const errors = watchErrors(page);
    await signIn(page);
    await expectShell(page);
    const temporary = await createUser(page, 'e2e.relais', 'Relais E2E', 'Direction');

    await page.click('button[role=tab]:has-text("Règles de sécurité")');
    const before = await page.inputValue('#p-idle');
    await page.fill('#p-idle', '1');
    await page.click('form button[type=submit]:has-text("Enregistrer")');
    await expect(page.locator('.toast.ok', { hasText: 'Règles de sécurité enregistrées' })).toBeVisible();

    // The new time applies from the next sign-in.
    await page.click('button:has-text("Se déconnecter")');
    await expect(page.locator('.welcome, #login').first()).toBeVisible();
    await signIn(page);
    await expectShell(page);
    await page.click('nav a.nav[href="admin/acces"]');
    await page.click('button[role=tab]:has-text("Utilisateurs")');
    await page.click('button:has-text("Nouvel utilisateur")');
    await page.fill('#u-name', 'Brouillon secret');

    // Warned first; staying is one click.
    const warning = page.locator('dialog[open]', { hasText: 'toujours là' });
    await expect(warning).toBeVisible({ timeout: 45_000 });
    await warning.locator('button').click();
    await expect(warning).toBeHidden();
    await expect(page.locator('#u-name')).toHaveValue('Brouillon secret');

    await expect(page.locator('#unlock')).toBeVisible({ timeout: 80_000 });
    await expect(page.locator('#unlock')).toBeFocused();
    // Out of the document, not only out of sight, and not to be called back.
    const left = () => page.evaluate(() => {
      (window as any).spigaUnder.show('');
      return { shell: document.querySelectorAll('nav.navwrap, #u-name, table').length, title: document.title };
    });
    expect(await left()).toEqual({ shell: 0, title: 'Session verrouillée · SPIGA' });
    await page.evaluate(() => (window as any).Blazor.navigateTo('/production/dechets'));
    await page.waitForTimeout(500);
    expect((await left()).shell).toBe(0);

    // The tab's stored sign-in, copied to another tab, is over too.
    const stored = await page.evaluate(() => JSON.stringify(sessionStorage));
    const copy = await context.newPage();
    await copy.goto('/health');
    await copy.evaluate(s => { for (const [k, v] of Object.entries(JSON.parse(s))) sessionStorage.setItem(k, v as string); }, stored);
    await copy.goto('/admin/acces');
    await expect(copy.locator('.welcome, #login').first()).toBeVisible({ timeout: 30_000 });
    await expect(copy.locator('nav.navwrap')).toHaveCount(0);
    await copy.close();

    await page.fill('#unlock', 'mauvais');
    await page.keyboard.press('Enter');
    await expect(page.getByRole('alert')).toBeVisible();
    await page.fill('#unlock', ADMIN.password);
    await page.keyboard.press('Enter');
    await expect(page.locator('#u-name')).toHaveValue('Brouillon secret');
    expect(page.url()).toContain('/admin/acces');

    // Locked again: somebody else takes the PC.
    await expect(page.locator('#unlock')).toBeVisible({ timeout: 80_000 });
    await page.click("text=Changer d'utilisateur");
    await expect(page.locator('.welcome, #login').first()).toBeVisible();
    expect(new URL(page.url()).pathname).toBe('/');
    await toLogin(page);
    await firstSignIn(page, 'e2e.relais', temporary);
    expect(await page.content()).not.toContain('Brouillon secret');
    expect(new URL(page.url()).pathname).toBe('/');
    await page.goBack().catch(() => { });
    await page.waitForTimeout(800);
    expect(await page.content()).not.toContain('Brouillon secret');

    // Put back for the tests that follow.
    const admin = await context.newPage();
    await signIn(admin);
    await expectShell(admin);
    await admin.goto('/admin/acces');
    await admin.click('button[role=tab]:has-text("Règles de sécurité")');
    await admin.fill('#p-idle', before);
    await admin.click('form button[type=submit]:has-text("Enregistrer")');
    await expect(admin.locator('.toast.ok')).toBeVisible();
    await admin.close();
    expect(errors).toEqual([]);
  });
});
