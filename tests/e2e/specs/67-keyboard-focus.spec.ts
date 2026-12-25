import { test, expect, Page } from '@playwright/test';
import { signIn, expectShell, watchErrors } from './helpers';

// Pointage and the employee card used with the keyboard alone: what opens
// takes the focus, what closes gives it back.

const day = (offset: number) => {
  const d = new Date(Date.now() + offset * 86_400_000);
  return d.toISOString().slice(0, 10);
};

// Two people in each team, whoever works yesterday's postes.
async function importPeople(page: Page) {
  await page.goto('/admin/personnel');
  await expectShell(page);
  await page.locator('.card', { hasText: 'Importer une liste' }).getByRole('button', { name: 'Ouvrir' }).click();
  const lines = ['A', 'B', 'C', 'D'].flatMap(t => [`CLAVIER Un ${t}\t\t${t}\tNettoyage\t`, `CLAVIER Deux ${t}\t\t${t}\tNettoyage\t`]);
  await page.fill('#pe-import', lines.join('\n'));
  await page.fill('#pe-import-from', day(-20));
  await page.click('button:text-is("Vérifier")');
  await page.click('button:text-is("Importer 8 employés")');
  await expect(page.locator('table')).toContainText(['CLAVIER Un A']);
}

test('the keyboard is never lost in the pointage nor in the employee card', async ({ page }) => {
  test.setTimeout(120_000);
  const errors = watchErrors(page);
  await signIn(page);
  await expectShell(page);
  await importPeople(page);

  await page.goto('/saisie/pointage');
  await expectShell(page);
  await page.click('.seg:text-is("Hier")');
  // The day is marked once today's sheet is gone.
  await expect(page.locator('.seg.on', { hasText: 'Hier' })).toBeVisible();
  const row = page.locator('table.pt tbody tr', { hasText: 'CLAVIER Un' }).first();
  await expect(row).toBeVisible({ timeout: 20_000 });

  await test.step('the hours editor', async () => {
    await row.locator('.pt-hours').focus();
    await page.keyboard.press('Enter');
    await expect(page.getByLabel('Entrée : heure')).toBeFocused();
    await row.getByRole('button', { name: 'OK' }).focus();
    await page.keyboard.press('Enter');
    await expect(page.locator('.pt-times')).toHaveCount(0);
    await expect(row.locator('.pt-hours')).toBeFocused();
  });

  await test.step('the permutation panel', async () => {
    const button = row.getByRole('button', { name: 'Permuter…' });
    const panel = page.locator('.pt-perm');
    await button.focus();
    await page.keyboard.press('Enter');
    const search = panel.getByLabel('Rechercher un nom');
    await expect(search).toBeFocused();
    await page.keyboard.press('Escape');
    await expect(panel).toHaveCount(0);
    await expect(button).toBeFocused();

    // A name typed: asked first, and « Annuler » keeps it.
    await page.keyboard.press('Enter');
    await expect(search).toBeFocused();
    await page.keyboard.type('clav');
    await page.keyboard.press('Escape');
    const question = page.locator('dialog[open]');
    await expect(question).toContainText('Fermer la permutation ?');
    await question.getByRole('button', { name: 'Annuler' }).click();
    await expect(search).toHaveValue('clav');
    await expect(search).toBeFocused();
    await page.keyboard.press('Escape');
    await question.getByRole('button', { name: 'Fermer' }).click();
    await expect(panel).toHaveCount(0);
    await expect(button).toBeFocused();
  });

  await test.step('validating, for the person to have a card', async () => {
    await page.locator('.pt-tools .pt-all').click();
    const validate = page.getByRole('button', { name: 'Valider le pointage' });
    await expect(validate).toBeEnabled();
    await validate.focus();
    await page.keyboard.press('Enter');
    await expect(page.getByRole('button', { name: 'Retour' })).toBeFocused();
    await page.keyboard.press('Enter');
    await expect(validate).toBeFocused();
    await page.keyboard.press('Enter');
    await page.getByRole('button', { name: 'Confirmer', exact: true }).click();
    await expect(page.locator('.chip', { hasText: 'Validée par' })).toBeVisible();
  });

  await test.step('the employee card', async () => {
    await page.goto('/rh/polyvalence');
    await expectShell(page);
    const person = page.locator('tr.clickable', { hasText: 'CLAVIER Un' }).first();
    await expect(person).toBeVisible({ timeout: 30_000 });
    await person.focus();
    await page.keyboard.press('Enter');
    const card = page.locator('dialog[open]');
    await expect(card).toContainText('CLAVIER Un');
    await expect(card.getByRole('tab', { name: 'Synthèse' })).toBeFocused();
    // More steps than the card has buttons. Between the last and the first
    // the browser may stop on its own bar (body), never on the page behind.
    for (let i = 0; i < 25; i++) {
      await page.keyboard.press('Tab');
      expect(await page.evaluate(() => {
        const a = document.activeElement;
        return !a || a === document.body || a.closest('dialog[open]') !== null;
      }), `Tab ${i + 1}`).toBe(true);
    }
    await page.keyboard.press('Escape');
    await expect(card).toHaveCount(0);
    await expect(person).toBeFocused();
  });

  expect(errors).toEqual([]);
});
