import { test, expect } from '@playwright/test';
import { ADMIN, open, toLogin, submitLogin, signIn, expectShell, signOut, watchErrors, createUser } from './helpers';

const INVALID = 'Identifiant ou mot de passe incorrect.';

test.describe('sign-in', () => {
  test('welcome screen shows the clock and the poste, and any click leads to the form', async ({ page }) => {
    const errors = watchErrors(page);
    await open(page);
    await expect(page.locator('.welcome')).toBeVisible();
    await expect(page.locator('.wl-clock')).toHaveText(/^\d{2}:\d{2}$/);
    await expect(page.locator('.wl-shift')).toContainText('Poste');
    await page.locator('.welcome').click();
    await expect(page.locator('#login')).toBeFocused();
    expect(errors).toEqual([]);
  });

  test('a key press on the welcome screen also leads to the form', async ({ page }) => {
    await open(page);
    await page.locator('.welcome').focus();
    await page.keyboard.press('Enter');
    await expect(page.locator('#login')).toBeVisible();
  });

  test('unknown login and wrong password give the same message', async ({ page }) => {
    await open(page);
    await toLogin(page);
    await submitLogin(page, 'nobody-here', 'Whatever2026x');
    const alert = page.locator('.notice.error[role=alert]');
    await expect(alert).toHaveText(INVALID);
    await submitLogin(page, ADMIN.login, 'Wrong2026password');
    await expect(alert).toHaveText(INVALID);
  });

  test('empty fields are refused without a server error', async ({ page }) => {
    const errors = watchErrors(page);
    await open(page);
    await toLogin(page);
    await submitLogin(page, '', '');
    await expect(page.locator('.notice.error[role=alert]')).toHaveText(INVALID);
    expect(errors).toEqual([]);
  });

  test('the password field is masked and emptied after a failed attempt', async ({ page }) => {
    await open(page);
    await toLogin(page);
    await expect(page.locator('#password')).toHaveAttribute('type', 'password');
    await expect(page.locator('#password')).toHaveAttribute('autocomplete', 'current-password');
    await submitLogin(page, ADMIN.login, 'Wrong2026password');
    await expect(page.locator('.notice.error')).toBeVisible();
    await expect(page.locator('#password')).toHaveValue('');
  });

  test('markup typed in the login field is shown as text, never run', async ({ page }) => {
    let dialog = false;
    page.on('dialog', d => { dialog = true; d.dismiss(); });
    await open(page);
    await toLogin(page);
    await submitLogin(page, '<img src=x onerror=alert(1)>', '"><script>alert(2)</script>');
    await expect(page.locator('.notice.error')).toHaveText(INVALID);
    await expect(page.locator('img[src=x]')).toHaveCount(0);
    expect(dialog).toBe(false);
  });

  test('SQL typed in the login field is just a wrong login', async ({ page }) => {
    await open(page);
    await toLogin(page);
    await submitLogin(page, "admin' OR '1'='1' --", "' OR '1'='1");
    await expect(page.locator('.notice.error')).toHaveText(INVALID);
    await expect(page.locator('nav.navwrap')).toHaveCount(0);
  });

  test('the administrator signs in, chooses the application and signs out', async ({ page }) => {
    const errors = watchErrors(page);
    await signIn(page);
    await expectShell(page);
    await expect(page.locator('.me b')).toHaveText(ADMIN.name);
    await expect(page.locator('.me')).toContainText("Toute l'usine");
    await signOut(page);
    // Back after sign-out: no application screen comes back.
    await page.goBack();
    await page.waitForTimeout(1000);
    await expect(page.locator('nav.navwrap')).toHaveCount(0);
    expect(errors).toEqual([]);
  });

  test('a reload keeps the session of the tab, a new tab asks to sign in', async ({ page, context }) => {
    await signIn(page);
    await expectShell(page);
    await page.reload();
    await expect(page.locator('nav.navwrap, .mode-card').first()).toBeVisible({ timeout: 20_000 });

    const second = await context.newPage();
    await open(second);
    await expect(second.locator('nav.navwrap')).toHaveCount(0);
    await expect(second.locator('.welcome, #login').first()).toBeVisible();
    await second.close();
  });

  test('the session token in the browser storage is encrypted, never the user id or password in clear', async ({ page }) => {
    await signIn(page);
    await expectShell(page);
    const stored = await page.evaluate(() => JSON.stringify({ s: { ...sessionStorage }, l: { ...localStorage } }));
    expect(stored).not.toContain(ADMIN.password);
    expect(stored).not.toMatch(/"UserId"\s*:/);
    expect(stored).not.toContain('LastActivity');
  });

  test('a deep link opened while signed out lands on the sign-in, not on the page', async ({ page }) => {
    await open(page, '/admin/acces');
    await expect(page.locator('nav.navwrap')).toHaveCount(0);
    await expect(page.getByRole('heading', { name: 'Utilisateurs et rôles' })).toHaveCount(0);
  });
});

test.describe('lockout', () => {
  test('an account locks after five wrong passwords and an administrator unlocks it', async ({ page, browser }) => {
    await signIn(page);
    await expectShell(page);
    const temp = await createUser(page, 'e2e.lock', 'Compte à bloquer', 'Direction');

    const victim = await browser.newPage();
    await open(victim);
    await toLogin(victim);
    for (let i = 0; i < 4; i++) {
      await submitLogin(victim, 'e2e.lock', `Wrong${i}2026xx`);
      await expect(victim.locator('.notice.error')).toHaveText(INVALID);
    }
    await submitLogin(victim, 'e2e.lock', 'Wrong52026xx');
    await expect(victim.locator('.notice.error')).toContainText('bloqué');
    // Even the right password is refused now.
    await submitLogin(victim, 'e2e.lock', temp);
    await expect(victim.locator('.notice.error')).toContainText('bloqué');

    // The administrator sees and lifts the lock.
    await page.goto('/admin/acces');
    await page.click('button[role=tab]:has-text("Utilisateurs")');
    await page.locator('tr', { hasText: 'e2e.lock' }).locator('button').first().click();
    await page.click('button:has-text("Débloquer")');
    await expect(page.locator('.notice').first()).toBeVisible();

    await submitLogin(victim, 'e2e.lock', temp);
    await expect(victim.locator('#pwd-new')).toBeVisible();
    await victim.close();
  });
});
