import { test, expect, Page } from '@playwright/test';
import { open, toLogin, signIn, expectShell } from './helpers';

// Basic accessibility checks of the screens used by everyone (labels,
// keyboard, alternative texts, zoom and small screens).
async function everyFieldHasALabel(page: Page) {
  // In one step ($$eval takes two): the page may change between the fields and their labels.
  const unlabelled = await page.evaluate(() =>
    [...document.querySelectorAll('input:not([type=hidden]):not([type=checkbox]), select, textarea')].filter(el => {
      const id = el.getAttribute('id');
      const byFor = id && document.querySelector(`label[for="${id}"]`);
      const wrapped = el.closest('label');
      return !byFor && !wrapped && !el.getAttribute('aria-label') && !el.getAttribute('aria-labelledby');
    }).map(el => el.outerHTML.slice(0, 120)));
  expect(unlabelled).toEqual([]);
}

test.describe('accessibility', () => {
  test('the sign-in form is fully labelled and works with the keyboard alone', async ({ page }) => {
    await open(page);
    await toLogin(page);
    await everyFieldHasALabel(page);
    await page.keyboard.type('admin');
    await page.keyboard.press('Tab');
    await expect(page.locator('#password')).toBeFocused();
    await page.keyboard.type('Admin2026secure');
    await page.keyboard.press('Enter');
    await expect(page.locator('.mode-card, nav.navwrap').first()).toBeVisible({ timeout: 15_000 });
  });

  test('error messages are announced (role=alert)', async ({ page }) => {
    await open(page);
    await toLogin(page);
    await page.fill('#login', 'x');
    await page.press('#password', 'Enter');
    await expect(page.getByRole('alert')).toBeVisible();
  });

  test('images carry an alternative text', async ({ page }) => {
    await signIn(page);
    await expectShell(page);
    const missing = await page.$$eval('img', imgs => imgs.filter(i => !i.hasAttribute('alt')).map(i => i.outerHTML.slice(0, 120)));
    expect(missing).toEqual([]);
  });

  test('the navigation is a labelled landmark and the page has one main region', async ({ page }) => {
    await signIn(page);
    await expectShell(page);
    await expect(page.getByRole('navigation', { name: 'Modules' })).toBeVisible();
    await expect(page.locator('main')).toHaveCount(1);
  });

  test('the forms of Utilisateurs et rôles are labelled', async ({ page }) => {
    await signIn(page);
    await expectShell(page);
    await page.goto('/admin/acces');
    await page.click('button[role=tab]:has-text("Utilisateurs")');
    await page.click('button:has-text("Nouvel utilisateur")');
    await expect(page.locator('#u-login')).toBeVisible();
    await everyFieldHasALabel(page);
    await page.fill('#u-login', 'e2e.etiquettes');
    await page.fill('#u-name', 'Étiquettes');
    await page.click('button[type=submit]:has-text("Continuer")');
    await expect(page.locator('#a0-role')).toBeVisible();
    await everyFieldHasALabel(page);
    await page.click('button[role=tab]:has-text("Règles de sécurité")');
    await expect(page.locator('#p-len')).toBeVisible();
    await everyFieldHasALabel(page);
  });

  test('the sign-in fits a phone screen without horizontal scrolling', async ({ browser }) => {
    const page = await browser.newPage({ viewport: { width: 375, height: 740 }, isMobile: true, hasTouch: true });
    await open(page);
    await page.locator('.welcome').tap();
    await expect(page.locator('#login')).toBeVisible();
    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
    expect(overflow).toBeLessThanOrEqual(1);
    await page.close();
  });

  test('the sign-in stays usable at 200 % zoom', async ({ browser }) => {
    const page = await browser.newPage({ viewport: { width: 720, height: 450 }, deviceScaleFactor: 2 });
    await open(page);
    await toLogin(page);
    await expect(page.locator('form.gate-card button[type=submit]')).toBeVisible();
    await page.locator('form.gate-card button[type=submit]').scrollIntoViewIfNeeded();
    await expect(page.locator('form.gate-card button[type=submit]')).toBeInViewport();
    await page.close();
  });
});
