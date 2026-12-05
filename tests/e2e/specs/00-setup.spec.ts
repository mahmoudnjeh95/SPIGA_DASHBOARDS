import { test, expect } from '@playwright/test';
import { ADMIN, open, watchErrors } from './helpers';

// First start on an empty application database: the only screen reachable
// is the creation of the first administrator, whatever the address.
test.describe.configure({ mode: 'serial' });

test('every address shows the first-run setup while no account exists', async ({ page }) => {
  for (const url of ['/', '/admin/acces', '/admin/audit', '/compte', '/does-not-exist']) {
    await open(page, url);
    await expect(page.getByRole('heading', { name: 'Première mise en service' })).toBeVisible();
    await expect(page.locator('nav.navwrap')).toHaveCount(0);
  }
});

test('setup form refuses mismatched, weak and malformed input', async ({ page }) => {
  const errors = watchErrors(page);
  await open(page);
  const alert = page.locator('.notice.error[role=alert]');

  await page.fill('#setup-name', ADMIN.name);
  await page.fill('#setup-pwd', ADMIN.password);
  await page.fill('#setup-pwd2', ADMIN.password + 'x');
  await page.click('button[type=submit]');
  await expect(alert).toHaveText('Les deux mots de passe ne sont pas identiques.');

  await page.fill('#setup-pwd', 'short1');
  await page.fill('#setup-pwd2', 'short1');
  await page.click('button[type=submit]');
  await expect(alert).toContainText('10 caractères');

  await page.fill('#setup-pwd', 'onlyletterspassword');
  await page.fill('#setup-pwd2', 'onlyletterspassword');
  await page.click('button[type=submit]');
  await expect(alert).toContainText('une lettre et un chiffre');

  await page.fill('#setup-pwd', ADMIN.password);
  await page.fill('#setup-pwd2', ADMIN.password);
  for (const login of ['ab', 'Admin Space', "admin'--", '<script>', '']) {
    await page.fill('#setup-login', login);
    await page.click('button[type=submit]');
    await expect(alert).toContainText('3 à 40 caractères');
  }

  await page.fill('#setup-login', ADMIN.login);
  await page.fill('#setup-name', '   ');
  await page.click('button[type=submit]');
  await expect(alert).toContainText("nom de l'administrateur");

  // Still on the setup page: nothing was created.
  await expect(page.getByRole('heading', { name: 'Première mise en service' })).toBeVisible();
  expect(errors).toEqual([]);
});

test('setup creates the administrator, signs in and cannot be replayed', async ({ page, browser }) => {
  await open(page);
  // Upper case and spaces are normalised: the login is stored in lower case.
  await page.fill('#setup-login', '  ADMIN ');
  await page.fill('#setup-name', ADMIN.name);
  await page.fill('#setup-pwd', ADMIN.password);
  await page.fill('#setup-pwd2', ADMIN.password);
  await page.click('button[type=submit]');
  await expect(page.getByRole('heading', { name: `Bonjour ${ADMIN.name}` })).toBeVisible();
  await expect(page.locator('.mode-opt')).toHaveCount(3);

  // A second browser, after the setup: sign-in only, no setup form.
  const other = await browser.newPage();
  await open(other);
  await expect(other.getByRole('heading', { name: 'Première mise en service' })).toHaveCount(0);
  await other.close();
});
