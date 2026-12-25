import { expect, Page, ConsoleMessage } from '@playwright/test';

export const ADMIN = { login: 'admin', name: 'Administrateur E2E', password: 'Admin2026secure' };

// Console noise that is not the application's: Chromium reports the
// "unload" listener of blazor.web.js under the default permissions policy.
const IGNORED_CONSOLE = [/Permissions policy violation: unload/];

// Collects the console errors and uncaught exceptions of a page; a test
// asserts at the end that there were none.
export function watchErrors(page: Page): string[] {
  const errors: string[] = [];
  page.on('console', (m: ConsoleMessage) => {
    if (m.type() === 'error' && !IGNORED_CONSOLE.some(r => r.test(m.text())))
      errors.push(`console: ${m.text()}`);
  });
  page.on('pageerror', e => errors.push(`pageerror: ${e.message}`));
  return errors;
}

// The Blazor circuit is up once the first interactive screen is drawn.
export async function open(page: Page, url = '/') {
  await page.goto(url);
  await expect(page.locator('.welcome, .gate-card, .shell, .kiosk, .tv').first()).toBeVisible({ timeout: 30_000 });
  // Interactive render: inputs answer only once the circuit is connected.
  await page.waitForFunction(() => (window as any).Blazor !== undefined);
  await page.waitForTimeout(300);
}

// Welcome screen → sign-in form.
export async function toLogin(page: Page) {
  const welcome = page.locator('.welcome');
  if (await welcome.isVisible()) {
    await welcome.click();
  }
  await expect(page.locator('#login')).toBeVisible();
}

export async function submitLogin(page: Page, login: string, password: string) {
  await page.fill('#login', login);
  await page.fill('#password', password);
  await page.click('form.gate-card button[type=submit]');
}

// Signs in and, when the account may open several things, opens the
// complete application.
export async function signIn(page: Page, login = ADMIN.login, password = ADMIN.password) {
  await open(page);
  await toLogin(page);
  await submitLogin(page, login, password);
  await expect(page.locator('.mode-card, nav.navwrap, #pwd-new').first()).toBeVisible({ timeout: 15_000 });
  const chooser = page.locator('.mode-opt', { hasText: 'SPIGA Suivi Production' });
  if (await chooser.isVisible())
    await chooser.click();
}

export async function expectShell(page: Page) {
  await expect(page.locator('nav.navwrap')).toBeVisible({ timeout: 15_000 });
}

export async function navigate(page: Page, route: string) {
  await page.click(`nav a.nav[href="${route}"]`);
  await expect(page.locator('#blazor-error-ui')).toBeHidden();
}

export async function expectNoBlazorError(page: Page) {
  await expect(page.locator('#blazor-error-ui')).toBeHidden();
}

// Creates an account in Utilisateurs et rôles; returns its temporary password.
export async function createUser(page: Page, login: string, name: string, roleName: string, team?: string): Promise<string> {
  await page.goto('/admin/acces');
  await expectShell(page);
  await page.click('button[role=tab]:has-text("Utilisateurs")');
  await page.click('button:has-text("Nouvel utilisateur")');
  await page.fill('#u-login', login);
  await page.fill('#u-name', name);
  await page.click('button[type=submit]:has-text("Continuer")');
  await page.selectOption('#a0-role', { label: roleName });
  // 'first': the first team of the plant (team-bound roles need one).
  if (team === 'first')
    await page.selectOption('#a0-team', { index: 1 });
  else if (team)
    await page.selectOption('#a0-team', { label: team });
  await page.click('button[type=submit]:has-text("Continuer")');
  await page.click('button[type=submit]:has-text("Créer le compte")');
  const secret = page.locator('.notice.info .secret');
  await expect(secret).toBeVisible();
  const password = (await secret.innerText()).trim();
  await page.click('button:has-text("C\'est noté")');
  return password;
}

// Sign-out from the shell (account menu) or from a gate card.
export async function signOut(page: Page) {
  const button = page.locator('button:has-text("Se déconnecter"), button:has-text("Déconnexion")').first();
  if (!(await button.isVisible())) {
    const menu = page.locator('.account-menu, .user-chip, button[aria-label*="compte" i]').first();
    if (await menu.isVisible()) await menu.click();
  }
  await page.locator('button:has-text("Se déconnecter"), button:has-text("Déconnexion")').first().click();
  await expect(page.locator('.welcome, #login').first()).toBeVisible();
}
