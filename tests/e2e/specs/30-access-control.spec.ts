import { test, expect, Page } from '@playwright/test';
import { signIn, expectShell, createUser, open, toLogin, submitLogin, watchErrors } from './helpers';

const OPERATOR = { login: 'e2e.operateur', name: 'Opérateur E2E', password: 'Operator2026pass' };

// First sign-in with the temporary password, then the forced change.
async function firstSignIn(page: Page, login: string, temporary: string, chosen: string) {
  await open(page);
  await toLogin(page);
  await submitLogin(page, login, temporary);
  await expect(page.getByRole('heading', { name: 'Nouveau mot de passe' })).toBeVisible();
  // Nothing of the application is reachable before the change.
  await expect(page.locator('nav.navwrap')).toHaveCount(0);
  await page.fill('#pwd-current', temporary);
  await page.fill('#pwd-new', chosen);
  await page.fill('#pwd-confirm', chosen);
  await page.click('button:has-text("Enregistrer le mot de passe")');
}

test.describe.configure({ mode: 'serial' });

test.describe('access control', () => {
  let temporary = '';

  test('the administrator creates an operator; the temporary password is shown once', async ({ page }) => {
    await signIn(page);
    await expectShell(page);
    temporary = await createUser(page, OPERATOR.login, OPERATOR.name, 'Opérateur de saisie', 'first');
    expect(temporary).toMatch(/^[A-HJ-NP-Za-km-z2-9]{12}$/);
    // Duplicate login refused, whatever the case.
    await page.click('button:has-text("Nouvel utilisateur")');
    await page.fill('#u-login', OPERATOR.login.toUpperCase());
    await page.fill('#u-name', 'Doublon');
    await page.click('button[type=submit]:has-text("Continuer")');
    await expect(page.locator('.notice.error').first()).toContainText('déjà utilisé');
    // Said beside the field too, and the step is not left.
    await expect(page.locator('#u-login[aria-invalid=true]')).toBeFocused();
    await expect(page.locator('#a0-role')).toHaveCount(0);
    // Leaving the page and coming back: the temporary password is gone.
    // The refused account is still typed: the page asks first.
    await page.click('nav a.nav[href=""]');
    await page.click('dialog[open] button:has-text("Quitter sans enregistrer")');
    await page.click('nav a.nav[href="admin/acces"]');
    await expect(page.locator('.notice.info .secret')).toHaveCount(0);
  });

  test('an operator account bound to no team is refused', async ({ page }) => {
    await signIn(page);
    await expectShell(page);
    await page.goto('/admin/acces');
    await page.click('button[role=tab]:has-text("Utilisateurs")');
    await page.click('button:has-text("Nouvel utilisateur")');
    await page.fill('#u-login', 'e2e.noteam');
    await page.fill('#u-name', 'Sans équipe');
    await page.click('button[type=submit]:has-text("Continuer")');
    await page.selectOption('#a0-role', { label: 'Opérateur de saisie' });
    await page.click('button[type=submit]:has-text("Continuer")');
    await expect(page.locator('.notice.error').first()).toContainText('équipe');
    await expect(page.locator('#a0-team[aria-invalid=true]')).toBeVisible();
    await expect(page.locator('button:has-text("Créer le compte")')).toHaveCount(0);
  });

  test('first sign-in forces a new password, with the policy checked', async ({ page }) => {
    await open(page);
    await toLogin(page);
    await submitLogin(page, OPERATOR.login, temporary);
    await expect(page.getByRole('heading', { name: 'Nouveau mot de passe' })).toBeVisible();
    const alert = page.locator('.notice.error[role=alert]');

    await page.fill('#pwd-current', temporary);
    await page.fill('#pwd-new', 'short1');
    await page.fill('#pwd-confirm', 'short1');
    await page.click('button:has-text("Enregistrer le mot de passe")');
    await expect(alert).toContainText('caractères');

    await page.fill('#pwd-current', temporary);
    await page.fill('#pwd-new', OPERATOR.password);
    await page.fill('#pwd-confirm', OPERATOR.password + 'x');
    await page.click('button:has-text("Enregistrer le mot de passe")');
    await expect(alert).toBeVisible();

    await page.fill('#pwd-current', temporary);
    await page.fill('#pwd-new', temporary);
    await page.fill('#pwd-confirm', temporary);
    await page.click('button:has-text("Enregistrer le mot de passe")');
    // Refused: as "not different", or first by the letter-and-digit rule when
    // the random temporary password happens to hold no digit.
    await expect(alert).toContainText(/différent|lettre et un chiffre/);
    await expect(page.getByRole('heading', { name: 'Nouveau mot de passe' })).toBeVisible();

    await page.fill('#pwd-current', temporary);
    await page.fill('#pwd-new', OPERATOR.password);
    await page.fill('#pwd-confirm', OPERATOR.password);
    await page.click('button:has-text("Enregistrer le mot de passe")');
    await expect(page.locator('nav.navwrap, .mode-card').first()).toBeVisible();
  });

  test('the temporary password no longer works once changed', async ({ page }) => {
    await open(page);
    await toLogin(page);
    await submitLogin(page, OPERATOR.login, temporary);
    await expect(page.locator('.notice.error')).toHaveText('Identifiant ou mot de passe incorrect.');
  });

  test('the operator sees only its modules and its team', async ({ page }) => {
    const errors = watchErrors(page);
    await signIn(page, OPERATOR.login, OPERATOR.password);
    await expectShell(page);
    const routes = await page.$$eval('nav a.nav', as => as.map(a => a.getAttribute('href')));
    expect(routes).toEqual(expect.arrayContaining(['production/conditionnement', 'production/dechets']));
    for (const forbidden of ['admin/acces', 'admin/audit', 'admin/parametres', 'admin/personnel', 'rh/absences', 'saisie/pointage', 'equipes/heures-sup'])
      expect(routes).not.toContain(forbidden);
    await expect(page.locator('.me')).toContainText('Opérateur de saisie');
    await expect(page.locator('.me')).not.toContainText("Toute l'usine");
    expect(errors).toEqual([]);
  });

  for (const url of ['/admin/acces', '/admin/audit', '/admin/parametres', '/admin/personnel', '/admin/sources', '/admin/regles',
                     '/rh/absences', '/rh/calendrier', '/rh/polyvalence', '/equipes/heures-sup', '/saisie/pointage', '/maintenance/planification']) {
    test(`typing ${url} as an operator is refused`, async ({ page }) => {
      await signIn(page, OPERATOR.login, OPERATOR.password);
      await expectShell(page);
      await page.goto(url);
      await expectShell(page);
      // Either the page refuses access, or it is not a screen of the account.
      await expect(page.locator('main.view')).toContainText(/Accès refusé|introuvable|ne donnent pas/i, { timeout: 15_000 });
      await expect(page.locator('main.view')).not.toContainText(/Nouvel utilisateur|Enregistrer les règles/);
    });
  }

  test('the change made by the administrator applies to the open session of the user', async ({ page, browser }) => {
    // The operator is signed in.
    await signIn(page, OPERATOR.login, OPERATOR.password);
    await expectShell(page);

    // The administrator disables the account.
    const admin = await browser.newPage();
    await signIn(admin);
    await expectShell(admin);
    await admin.goto('/admin/acces');
    await admin.click('button[role=tab]:has-text("Utilisateurs")');
    await admin.locator('tr', { hasText: OPERATOR.login }).locator('button').first().click();
    await admin.locator('label.check:has-text("Compte actif") input').uncheck();
    await admin.click('button[type=submit]:has-text("Enregistrer")');
    await admin.click('dialog[open] button:has-text("Désactiver")');
    await expect(admin.locator('.toast.ok')).toBeVisible();

    // Next navigation of the operator: signed out.
    await page.click('nav a.nav[href="production/dechets"]');
    await expect(page.locator('nav.navwrap')).toHaveCount(0, { timeout: 15_000 });

    // And the account can no longer sign in.
    await open(page);
    await toLogin(page);
    await submitLogin(page, OPERATOR.login, OPERATOR.password);
    await expect(page.locator('.notice.error')).toContainText('désactivé');

    // Put back for any later run.
    await admin.locator('label.check:has-text("Compte actif") input').check();
    await admin.click('button[type=submit]:has-text("Enregistrer")');
    await admin.close();
  });

  test('every sign-in, failure and change is in the audit trail', async ({ page }) => {
    await signIn(page);
    await expectShell(page);
    await page.click('nav a.nav[href="admin/audit"]');
    const journal = page.locator('main.view');
    await expect(journal).toContainText('Utilisateur créé');
    await expect(journal).toContainText('Mot de passe modifié');
    await expect(journal).toContainText('Échec de connexion');
    await expect(journal).toContainText('Installation : premier administrateur');
  });
});

export { firstSignIn };
