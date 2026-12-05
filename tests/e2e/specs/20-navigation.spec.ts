import { test, expect } from '@playwright/test';
import { signIn, expectShell, watchErrors, expectNoBlazorError } from './helpers';

// Every entry of the menu, as the administrator sees it: the page opens,
// shows its title, raises no error in the browser and is reached in a
// reasonable time.
const MODULES: [string, RegExp][] = [
  ['', /Vue d'ensemble/],
  ['production/tableau-de-bord', /Tableau de bord/],
  ['poste', /Mon poste/],
  ['production/conditionnement', /Conditionnement/],
  ['production/dechets', /Déchets/],
  ['maintenance/arrets', /Arrêts/],
  ['maintenance/qualification-arrets', /Qualification des arrêts/],
  ['maintenance/statistiques-arrets', /Statistiques des arrêts/],
  ['maintenance/planification', /Planification des arrêts/],
  ['saisie/pointage', /Pointage/],
  ['equipes/heures-sup', /Heures supplémentaires/],
  ['rh/absences', /Absences et retards/],
  ['rh/calendrier', /Calendrier des présences/],
  ['rh/polyvalence', /Polyvalence/],
  ['admin/parametres', /Paramètres/],
  ['admin/acces', /Utilisateurs et rôles/],
  ['admin/personnel', /Personnel et lignes/],
  ['admin/regles', /Règles/],
  ['admin/sources', /Sources de données/],
  ['admin/audit', /Journal d'audit/],
];

test.describe('navigation', () => {
  test('the menu lists every module of the administrator', async ({ page }) => {
    await signIn(page);
    await expectShell(page);
    const routes = await page.$$eval('nav a.nav', as => as.map(a => a.getAttribute('href')));
    for (const [route] of MODULES)
      expect(routes).toContain(route);
  });

  for (const [route, title] of MODULES) {
    test(`menu entry "${route || '/'}" opens its page without error`, async ({ page }) => {
      const errors = watchErrors(page);
      await signIn(page);
      await expectShell(page);
      const started = Date.now();
      await page.click(`nav a.nav[href="${route}"]`);
      await expect(page.locator('main.view h1').first()).toHaveText(title, { timeout: 20_000 });
      const elapsed = Date.now() - started;
      await expect(page.locator(`nav a.nav[href="${route}"]`)).toHaveClass(/active/);
      await expect(page.locator('.crumb')).toContainText('Usine');
      await page.waitForTimeout(1500);
      await expectNoBlazorError(page);
      await expect(page.locator('main.view')).not.toContainText('Exception');
      expect(errors).toEqual([]);
      expect(elapsed, `page ${route} took ${elapsed} ms`).toBeLessThan(15_000);
    });
  }

  test('an unknown address shows « Page introuvable » inside the application', async ({ page }) => {
    await signIn(page);
    await expectShell(page);
    await page.goto('/no/such/screen');
    await expectShell(page);
    await expect(page.getByRole('heading', { name: 'Page introuvable' })).toBeVisible();
    await page.click('text=Retour à l\'accueil');
    await expect(page.locator('main.view h1').first()).toHaveText(/Vue d'ensemble/);
  });

  test('an unknown module key and odd characters in the address do not break the page', async ({ page }) => {
    const errors = watchErrors(page);
    await signIn(page);
    await expectShell(page);
    for (const url of ['/module/unknown-module', '/module/%3Cscript%3Ealert(1)%3C%2Fscript%3E', "/module/'%20OR%201=1", '/production/historique?from=garbage&to=9999-99-99']) {
      await page.goto(url);
      await expectShell(page);
      await expectNoBlazorError(page);
    }
    await expect(page.locator('script:has-text("alert(1)")')).toHaveCount(0);
    expect(errors).toEqual([]);
  });

  test('the theme switch turns the page dark and stays after a sign-in again', async ({ page }) => {
    await signIn(page);
    await expectShell(page);
    const root = page.locator('.spiga-root:not(#boot)');
    const before = await root.getAttribute('data-theme');
    await page.click('header.ctx button:has-text("Mode")');
    await expect(root).not.toHaveAttribute('data-theme', before!);
    const after = await root.getAttribute('data-theme');
    await page.reload();
    await expect(page.locator('.spiga-root:not(#boot)')).toHaveAttribute('data-theme', after!, { timeout: 20_000 });
    // Back to the original theme for the other tests.
    await expect(page.locator('header.ctx button:has-text("Mode")')).toBeVisible({ timeout: 20_000 });
    await page.click('header.ctx button:has-text("Mode")');
    await expect(page.locator('.spiga-root:not(#boot)')).toHaveAttribute('data-theme', before!);
  });

  test('the account page shows the account and changes the password with checks', async ({ page }) => {
    await signIn(page);
    await expectShell(page);
    await page.click('header.ctx a:has-text("Mon compte")');
    await expect(page.locator('#pwd-current')).toBeVisible();
    const alert = page.locator('.notice.error[role=alert]');
    await page.fill('#pwd-current', 'not-my-password1');
    await page.fill('#pwd-new', 'Another2026pass');
    await page.fill('#pwd-confirm', 'Another2026pass');
    await page.click('button:has-text("Enregistrer le mot de passe")');
    await expect(alert).toContainText('actuel est incorrect');
  });
});
